using System.Security.Cryptography;
using Knot.Api.Infrastructure;
using Knot.Api.Security;
using Knot.Core.Crypto;
using Knot.Core.Entities;
using Knot.Data;
using Microsoft.EntityFrameworkCore;

namespace Knot.Api.Endpoints;

public static class AuthEndpoints
{
    private static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(5);

    public record ChallengeRequest(string? AccountId);
    public record VerifyRequest(string? ChallengeId, string? Signature, string? DeviceId, string? DeviceName, string? Platform, string? PublicKey);
    public record RefreshRequest(string? RefreshToken);
    public record RenameRequest(string? DisplayName);

    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/auth/challenge", ChallengeAsync).RequireRateLimiting("auth");
        group.MapPost("/auth/verify", VerifyAsync).RequireRateLimiting("auth");
        group.MapPost("/auth/refresh", RefreshAsync).RequireRateLimiting("auth");
        group.MapPost("/auth/logout", LogoutAsync).RequireAuthorization();
        group.MapGet("/me", MeAsync).RequireAuthorization();
        group.MapPatch("/me", RenameAsync).RequireAuthorization();
        group.MapDelete("/me/devices/{deviceId}", RevokeDeviceAsync).RequireAuthorization();
        group.MapGet("/me/keyring", GetKeyringAsync).RequireAuthorization();
        group.MapPut("/me/keyring/{orgId}", PutKeyringAsync).RequireAuthorization();
        return group;
    }

    public record KeyringPutRequest(string? Wrapped);

    private static async Task<IResult> GetKeyringAsync(KnotDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var rows = await db.AccountKeyrings.Where(k => k.AccountId == accountId).ToListAsync(ct);
        return Results.Json(rows.Select(k => new
        {
            orgId = k.OrgId,
            wrapped = Convert.ToBase64String(k.Wrapped),
            updatedAt = k.UpdatedAt,
        }));
    }

    /// <summary>
    /// 上传本账号对某组织 OMK 的自封装副本（X25519 密封盒）。
    /// 服务端不可解，仅作为「同身份串换设备」时的密钥搬运。
    /// </summary>
    private static async Task<IResult> PutKeyringAsync(string orgId, KeyringPutRequest req, KnotDbContext db, HttpContext ctx, CancellationToken ct)
    {
        if (!Guid.TryParse(orgId, out _)) return ApiError.BadRequest("orgId 必须是 UUID");
        var accountId = ctx.User.AccountId();

        var member = await db.FindMembershipAsync(orgId, accountId);
        if (member is null) return ApiError.Forbidden("不是该组织成员");

        byte[] wrapped;
        try { wrapped = Convert.FromBase64String(req.Wrapped ?? string.Empty); }
        catch (FormatException) { return ApiError.BadRequest("wrapped 必须是 Base64"); }
        if (wrapped.Length < 32 + 12 + 16) return ApiError.BadRequest("wrapped 长度不正确");

        var now = DateTime.UtcNow;
        var row = await db.AccountKeyrings.FirstOrDefaultAsync(k => k.AccountId == accountId && k.OrgId == orgId, ct);
        if (row is null)
        {
            db.AccountKeyrings.Add(new AccountKeyring
            {
                AccountId = accountId,
                OrgId = orgId,
                Wrapped = wrapped,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        else
        {
            row.Wrapped = wrapped;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return Results.Json(new { orgId, updatedAt = now }, statusCode: 201);
    }

    private static async Task<IResult> ChallengeAsync(ChallengeRequest req, KnotDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.AccountId))
            return ApiError.BadRequest("accountId 不能为空");

        byte[] pubKey;
        try { pubKey = Identity.DecodeAccountId(req.AccountId.Trim()); }
        catch (FormatException e) { return ApiError.BadRequest(e.Message); }

        var now = DateTime.UtcNow;
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == req.AccountId, ct);
        if (account is null)
        {
            account = new Account
            {
                Id = req.AccountId,
                SignPk = pubKey,
                CreatedAt = now,
                LastSeenAt = now,
            };
            db.Accounts.Add(account);
        }
        else
        {
            account.LastSeenAt = now;
        }

        var challenge = new AuthChallenge
        {
            Id = Guid.NewGuid().ToString("N"),
            AccountId = account.Id,
            Nonce = RandomNumberGenerator.GetBytes(32),
            ExpiresAt = now.Add(ChallengeTtl),
        };
        db.AuthChallenges.Add(challenge);
        await db.SaveChangesAsync(ct);

        return Results.Json(new
        {
            challengeId = challenge.Id,
            nonce = Convert.ToBase64String(challenge.Nonce),
            expiresAt = challenge.ExpiresAt,
        }, statusCode: 201);
    }

    private static async Task<IResult> VerifyAsync(VerifyRequest req, KnotDbContext db, TokenService tokens, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.ChallengeId) || string.IsNullOrWhiteSpace(req.Signature)
            || string.IsNullOrWhiteSpace(req.DeviceId) || string.IsNullOrWhiteSpace(req.PublicKey))
            return ApiError.BadRequest("challengeId / signature / deviceId / publicKey 均为必填");

        if (!Guid.TryParse(req.DeviceId, out _)) return ApiError.BadRequest("deviceId 必须是 UUID");
        if (req.DeviceName?.Length > 64) return ApiError.BadRequest("deviceName 过长");
        var platform = string.IsNullOrWhiteSpace(req.Platform) ? "unknown" : req.Platform.Trim().ToLowerInvariant();
        if (platform.Length > 16) return ApiError.BadRequest("platform 过长");

        byte[] signature, publicKey;
        try
        {
            signature = Convert.FromBase64String(req.Signature);
            publicKey = Convert.FromBase64String(req.PublicKey);
        }
        catch (FormatException) { return ApiError.BadRequest("signature / publicKey 必须是 Base64"); }

        var now = DateTime.UtcNow;
        var challenge = await db.AuthChallenges.FirstOrDefaultAsync(c => c.Id == req.ChallengeId, ct);
        if (challenge is null || challenge.Used || challenge.ExpiresAt < now)
            return ApiError.Unauthorized("挑战不存在、已使用或已过期");

        challenge.Used = true;
        await db.SaveChangesAsync(ct);

        var account = await db.Accounts.FirstAsync(a => a.Id == challenge.AccountId, ct);
        if (!CryptographicOperations.FixedTimeEquals(account.SignPk, publicKey))
            return ApiError.Unauthorized("公钥与账号不匹配");

        var message = Signatures.AuthMessage(challenge.Id, challenge.Nonce);
        if (!Signatures.Verify(account.SignPk, message, signature))
            return ApiError.Unauthorized("签名校验失败");

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == req.DeviceId && d.AccountId == account.Id, ct);
        if (device is null)
        {
            device = new Device
            {
                Id = req.DeviceId,
                AccountId = account.Id,
                Name = string.IsNullOrWhiteSpace(req.DeviceName) ? platform : req.DeviceName.Trim(),
                Platform = platform,
                LastSeenAt = now,
            };
            db.Devices.Add(device);
        }
        else
        {
            device.Name = string.IsNullOrWhiteSpace(req.DeviceName) ? device.Name : req.DeviceName.Trim();
            device.Platform = platform;
            device.LastSeenAt = now;
            device.Revoked = false;
        }

        account.LastSeenAt = now;

        var (refreshToken, refreshId, hash) = TokenService.NewRefreshToken();
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = refreshId,
            AccountId = account.Id,
            DeviceId = device.Id,
            TokenHash = hash,
            ExpiresAt = now.AddDays(30),
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);

        var (accessToken, expiresAt) = tokens.CreateAccessToken(account.Id, device.Id);
        return Results.Json(new
        {
            accessToken,
            refreshToken,
            expiresIn = (long)(expiresAt - now).TotalSeconds,
            account = new { id = account.Id, displayName = account.DisplayName },
        });
    }

    private static async Task<IResult> RefreshAsync(RefreshRequest req, KnotDbContext db, TokenService tokens, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.RefreshToken)) return ApiError.BadRequest("refreshToken 不能为空");

        var parts = req.RefreshToken.Split('.', 2);
        if (parts.Length != 2) return ApiError.Unauthorized("刷新令牌格式不正确");

        var record = await db.RefreshTokens.FirstOrDefaultAsync(t => t.Id == parts[0], ct);
        if (record is null || record.Revoked || record.ExpiresAt < DateTime.UtcNow)
            return ApiError.Unauthorized("刷新令牌无效或已过期");

        var hash = TokenService.HashToken(parts[1]);
        if (!CryptographicOperations.FixedTimeEquals(record.TokenHash, hash))
            return ApiError.Unauthorized("刷新令牌校验失败");

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == record.DeviceId, ct);
        if (device is null || device.Revoked) return ApiError.Unauthorized("设备已被撤销");

        record.Revoked = true;
        var now = DateTime.UtcNow;
        var (newToken, newId, newHash) = TokenService.NewRefreshToken();
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = newId,
            AccountId = record.AccountId,
            DeviceId = record.DeviceId,
            TokenHash = newHash,
            ExpiresAt = now.AddDays(30),
            CreatedAt = now,
        });
        device.LastSeenAt = now;
        await db.SaveChangesAsync(ct);

        var account = await db.Accounts.FirstAsync(a => a.Id == record.AccountId, ct);
        var (accessToken, expiresAt) = tokens.CreateAccessToken(account.Id, device.Id);
        return Results.Json(new
        {
            accessToken,
            refreshToken = newToken,
            expiresIn = (long)(expiresAt - now).TotalSeconds,
            account = new { id = account.Id, displayName = account.DisplayName },
        });
    }

    private static async Task<IResult> LogoutAsync(RefreshRequest req, KnotDbContext db, HttpContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.RefreshToken)) return Results.NoContent();
        var parts = req.RefreshToken.Split('.', 2);
        if (parts.Length == 2)
        {
            var record = await db.RefreshTokens.FirstOrDefaultAsync(t => t.Id == parts[0] && t.AccountId == ctx.User.AccountId(), ct);
            if (record is not null) { record.Revoked = true; await db.SaveChangesAsync(ct); }
        }
        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(KnotDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return ApiError.NotFound("账号不存在");

        var devices = await db.Devices.Where(d => d.AccountId == accountId)
            .OrderByDescending(d => d.LastSeenAt)
            .Select(d => new { id = d.Id, name = d.Name, platform = d.Platform, lastSeenAt = d.LastSeenAt, revoked = d.Revoked })
            .ToListAsync(ct);

        return Results.Json(new
        {
            id = account.Id,
            displayName = account.DisplayName,
            createdAt = account.CreatedAt,
            devices,
        });
    }

    private static async Task<IResult> RenameAsync(RenameRequest req, KnotDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var name = req.DisplayName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 32) return ApiError.BadRequest("displayName 长度需在 1~32 之间");

        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == ctx.User.AccountId(), ct);
        if (account is null) return ApiError.NotFound("账号不存在");
        account.DisplayName = name;
        await db.SaveChangesAsync(ct);
        return Results.Json(new { id = account.Id, displayName = account.DisplayName });
    }

    private static async Task<IResult> RevokeDeviceAsync(string deviceId, KnotDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        if (!Guid.TryParse(deviceId, out _)) return ApiError.BadRequest("deviceId 必须是 UUID");
        if (deviceId == ctx.User.DeviceId()) return ApiError.BadRequest("不能撤销当前设备");

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.AccountId == accountId, ct);
        if (device is null) return ApiError.NotFound("设备不存在");

        device.Revoked = true;
        var tokens = await db.RefreshTokens.Where(t => t.DeviceId == deviceId && !t.Revoked).ToListAsync(ct);
        foreach (var t in tokens) t.Revoked = true;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
