using System.Security.Cryptography;
using System.Text;
using Yunji.Api.Infrastructure;
using Yunji.Api.Security;
using Yunji.Core.Crypto;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

public static class AuthEndpoints
{
    private static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(5);

    public record VerifyRequest(string? ChallengeId, string? Signature, string? DeviceId, string? DeviceName, string? Platform, string? PublicKey);
    public record ChallengeRequest(string? AccountId, string? EncPublicKey, string? EncKeySignature);
    public record RefreshRequest(string? RefreshToken);
    public record RenameRequest(string? DisplayName);

    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/auth/challenge", ChallengeAsync).RequireRateLimiting("auth");
        group.MapPost("/auth/verify", VerifyAsync).RequireRateLimiting("auth");
        group.MapPost("/auth/refresh", RefreshAsync).RequireRateLimiting("auth");
        group.MapPost("/auth/logout", LogoutAsync).RequireAuthorization();
        group.MapGet("/me", MeAsync).RequireAuthorization();
        group.MapDelete("/me", DeleteMeAsync).RequireAuthorization();
        group.MapPatch("/me", RenameAsync).RequireAuthorization();
        group.MapDelete("/me/devices/{deviceId}", RevokeDeviceAsync).RequireAuthorization();
        group.MapGet("/me/keyring", GetKeyringAsync).RequireAuthorization();
        group.MapPut("/me/keyring/{orgId}", PutKeyringAsync).RequireAuthorization();
        group.MapPost("/me/rotate-identity", RotateIdentityAsync).RequireAuthorization();
        return group;
    }

    public record KeyringPutRequest(string? Wrapped);
    public record RotateIdentityRequest(string? NewAccountId, string? NewSignPublicKey, string? NewEncPublicKey, string? Proof);

    /// <summary>身份轮换消息：客户端用新身份的 Ed25519 私钥签名，防止误填或丢失新身份。</summary>
    public static string RotateMessage(string oldAccountId, string newAccountId)
        => $"yunji-identity-v1\n{oldAccountId}\n{newAccountId}";

    /// <summary>
    /// 把当前身份换成新身份：迁移组织成员关系、所有权、条目级授权与设备，
    /// 清空旧身份的密钥环，并停用旧身份。持有旧身份串的人从此无法再登录或访问组织。
    /// </summary>
    private static async Task<IResult> RotateIdentityAsync(RotateIdentityRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var oldAccountId = ctx.User.AccountId();
        if (string.IsNullOrWhiteSpace(req.NewAccountId) || string.IsNullOrWhiteSpace(req.NewSignPublicKey)
            || string.IsNullOrWhiteSpace(req.NewEncPublicKey) || string.IsNullOrWhiteSpace(req.Proof))
            return ApiError.BadRequest("newAccountId / newSignPublicKey / newEncPublicKey / proof 均为必填");

        byte[] newSignPk, newEncPk, proof, decoded;
        try
        {
            newSignPk = Convert.FromBase64String(req.NewSignPublicKey);
            newEncPk = Convert.FromBase64String(req.NewEncPublicKey);
            proof = Convert.FromBase64String(req.Proof);
            decoded = Identity.DecodeAccountId(req.NewAccountId.Trim());
        }
        catch (FormatException e) { return ApiError.BadRequest(e.Message); }

        if (!CryptographicOperations.FixedTimeEquals(decoded, newSignPk))
            return ApiError.BadRequest("newAccountId 与 newSignPublicKey 不匹配");
        if (newEncPk.Length != 32) return ApiError.BadRequest("newEncPublicKey 必须是 32 字节");
        if (req.NewAccountId == oldAccountId) return ApiError.BadRequest("新旧身份不能相同");

        var message = RotateMessage(oldAccountId, req.NewAccountId.Trim());
        if (!Signatures.Verify(newSignPk, System.Text.Encoding.UTF8.GetBytes(message), proof))
            return ApiError.BadRequest("新身份签名校验失败");

        var now = DateTime.UtcNow;
        var old = await db.Accounts.FirstOrDefaultAsync(a => a.Id == oldAccountId, ct);
        if (old is null || old.DisabledAt is not null) return ApiError.Unauthorized("当前身份不可用");
        if (await db.Accounts.AnyAsync(a => a.Id == req.NewAccountId, ct))
            return ApiError.Conflict("新身份对应的账号已存在，请重新生成身份串");

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var replacement = new Account
        {
            Id = req.NewAccountId.Trim(),
            SignPk = newSignPk,
            EncPk = newEncPk,
            CreatedAt = now,
            LastSeenAt = now,
        };
        db.Accounts.Add(replacement);
        // 先落新账号，避免成员行更新时外键指向尚不存在的账号
        await db.SaveChangesAsync(ct);

        // 组织成员关系（account_id 是主键的一部分，EF 不允许直接改，用 SQL 迁移）
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE org_members SET account_id = {replacement.Id} WHERE account_id = {oldAccountId}", ct);

        var owned = await db.Orgs.Where(o => o.OwnerId == oldAccountId).ToListAsync(ct);
        foreach (var org in owned) org.OwnerId = replacement.Id;

        // 条目级授权（按人配置的部分）
        var acls = await db.ItemAcls
            .Where(r => r.PrincipalType == PrincipalTypes.User && r.PrincipalId == oldAccountId)
            .ToListAsync(ct);
        foreach (var rule in acls) rule.PrincipalId = replacement.Id;

        // 把旧身份留下的内容归属一并迁移到新账号：否则普通成员轮换后会失去
        // 自己条目的创建者权限（删除/管理 ACL），团队审计与评论也会显示成已停用账号。
        await db.Items.Where(i => i.CreatedBy == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.CreatedBy, replacement.Id), ct);
        await db.Items.Where(i => i.UpdatedBy == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.UpdatedBy, replacement.Id), ct);
        await db.ItemVersions.Where(v => v.ActorId == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.ActorId, replacement.Id), ct);
        await db.ItemAudits.Where(a => a.ActorId == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ActorId, replacement.Id), ct);
        await db.ItemComments.Where(c => c.AuthorId == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.AuthorId, replacement.Id), ct);
        await db.Blobs.Where(b => b.CreatedBy == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.CreatedBy, replacement.Id), ct);
        await db.OrgInvites.Where(i => i.CreatedBy == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.CreatedBy, replacement.Id), ct);
        await db.ItemAcls.Where(r => r.UpdatedBy == oldAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedBy, replacement.Id), ct);

        // 旧身份的密钥环、刷新令牌与设备全部失效
        await db.AccountKeyrings.Where(k => k.AccountId == oldAccountId).ExecuteDeleteAsync(ct);
        await db.PushSubscriptions.Where(p => p.AccountId == oldAccountId).ExecuteDeleteAsync(ct);
        var tokens = await db.RefreshTokens.Where(t => t.AccountId == oldAccountId && !t.Revoked).ToListAsync(ct);
        foreach (var token in tokens) token.Revoked = true;
        var devices = await db.Devices.Where(d => d.AccountId == oldAccountId).ToListAsync(ct);
        foreach (var device in devices) device.Revoked = true;

        old.DisabledAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return Results.Json(new { accountId = replacement.Id, rotatedAt = now });
    }

    /// <summary>
    /// 注销账号并删除数据：仍有其他成员的组织必须先转让或删除；
    /// 只有自己的组织会被整体清除（条目、附件、审计、版本、评论、邀请）。
    /// </summary>
    private static async Task<IResult> DeleteMeAsync(YunjiDbContext db, YunjiOptions options, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return Results.NoContent();

        var owned = await db.Orgs.Where(o => o.OwnerId == accountId && o.DeletedAt == null).ToListAsync(ct);
        var blocked = new List<string>();
        foreach (var org in owned)
        {
            var others = await db.OrgMembers.CountAsync(
                m => m.OrgId == org.Id && m.RemovedAt == null && m.AccountId != accountId, ct);
            if (others > 0) blocked.Add(org.Name);
        }
        if (blocked.Count > 0)
            return ApiError.Conflict("你仍是这些组织的创建者，请先转让所有权或删除组织", new { orgs = blocked });

        var now = DateTime.UtcNow;

        foreach (var org in owned)
        {
            var blobIds = await db.Blobs.Where(b => b.OrgId == org.Id).Select(b => b.BlobId).ToListAsync(ct);
            await db.Items.Where(i => i.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.ItemAudits.Where(a => a.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.ItemVersions.Where(v => v.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.ItemComments.Where(c => c.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.ItemAcls.Where(r => r.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.OrgInvites.Where(i => i.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.AccountKeyrings.Where(k => k.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.Blobs.Where(b => b.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.OrgMembers.Where(m => m.OrgId == org.Id).ExecuteDeleteAsync(ct);
            await db.Orgs.Where(o => o.Id == org.Id).ExecuteDeleteAsync(ct);

            var dir = Path.Combine(options.BlobRoot, org.Id.Replace("-", string.Empty));
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* 文件删除失败不影响账号注销 */ }
        }

        // 其它组织：退出并清掉密钥环与针对个人的授权
        await db.OrgMembers.Where(m => m.AccountId == accountId).ExecuteDeleteAsync(ct);
        await db.AccountKeyrings.Where(k => k.AccountId == accountId).ExecuteDeleteAsync(ct);
        await db.ItemAcls
            .Where(r => r.PrincipalType == PrincipalTypes.User && r.PrincipalId == accountId)
            .ExecuteDeleteAsync(ct);

        // 自己写的评论保留占位，但清空密文
        var comments = await db.ItemComments
            .Where(c => c.AuthorId == accountId && c.DeletedAt == null)
            .ToListAsync(ct);
        foreach (var comment in comments)
        {
            comment.DeletedAt = now;
            comment.Ciphertext = [];
        }

        await db.PushSubscriptions.Where(p => p.AccountId == accountId).ExecuteDeleteAsync(ct);
        await db.RefreshTokens.Where(t => t.AccountId == accountId).ExecuteDeleteAsync(ct);
        await db.Devices.Where(d => d.AccountId == accountId).ExecuteDeleteAsync(ct);
        await db.Accounts.Where(a => a.Id == accountId).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);

        return Results.NoContent();
    }

    private static async Task<IResult> GetKeyringAsync(YunjiDbContext db, HttpContext ctx, CancellationToken ct)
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
    private static async Task<IResult> PutKeyringAsync(string orgId, KeyringPutRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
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

    private static async Task<IResult> ChallengeAsync(ChallengeRequest req, YunjiDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.AccountId))
            return ApiError.BadRequest("accountId 不能为空");

        byte[] pubKey;
        try { pubKey = Identity.DecodeAccountId(req.AccountId.Trim()); }
        catch (FormatException e) { return ApiError.BadRequest(e.Message); }

        byte[]? encPk = null;
        if (!string.IsNullOrWhiteSpace(req.EncPublicKey))
        {
            try { encPk = Convert.FromBase64String(req.EncPublicKey); }
            catch (FormatException) { return ApiError.BadRequest("encPublicKey 必须是 Base64"); }
            if (encPk.Length != 32) return ApiError.BadRequest("encPublicKey 必须是 32 字节");
        }

        var now = DateTime.UtcNow;
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == req.AccountId.Trim(), ct);
        if (account?.DisabledAt is not null)
            return ApiError.Forbidden("该身份已轮换或停用，请使用新的身份串");
        if (account is null)
        {
            account = new Account
            {
                Id = req.AccountId.Trim(),
                SignPk = pubKey,
                EncPk = encPk,
                CreatedAt = now,
                LastSeenAt = now,
            };
            db.Accounts.Add(account);
        }
        else
        {
            account.LastSeenAt = now;
            // 更换加密公钥必须由身份私钥签名，防止他人通过公开的 accountId 覆盖成员的 X25519 公钥
            if (encPk is not null && (account.EncPk is null || !CryptographicOperations.FixedTimeEquals(account.EncPk, encPk)))
            {
                if (string.IsNullOrWhiteSpace(req.EncKeySignature))
                    return ApiError.Forbidden("更新加密公钥需要签名证明");
                byte[] signature;
                try { signature = Convert.FromBase64String(req.EncKeySignature); }
                catch (FormatException) { return ApiError.BadRequest("encKeySignature 必须是 Base64"); }
                var canonicalPk = Convert.ToBase64String(encPk);
                var message = Encoding.UTF8.GetBytes($"yunji-enc-key-v1\n{account.Id}\n{canonicalPk}");
                if (!Signatures.Verify(account.SignPk, message, signature))
                    return ApiError.Forbidden("加密公钥签名校验失败");
                account.EncPk = encPk;
            }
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

    private static async Task<IResult> VerifyAsync(VerifyRequest req, YunjiDbContext db, TokenService tokens, CancellationToken ct)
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
        if (account.DisabledAt is not null)
            return ApiError.Forbidden("该身份已轮换或停用，请使用新的身份串");
        if (!CryptographicOperations.FixedTimeEquals(account.SignPk, publicKey))
            return ApiError.Unauthorized("公钥与账号不匹配");

        var message = Signatures.AuthMessage(challenge.Id, challenge.Nonce);
        if (!Signatures.Verify(account.SignPk, message, signature))
            return ApiError.Unauthorized("签名校验失败");

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == req.DeviceId, ct);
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
            // 同一安装切换了身份串：设备改挂到新账号，旧账号的其他设备不受影响
            device.AccountId = account.Id;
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

    private static async Task<IResult> RefreshAsync(RefreshRequest req, YunjiDbContext db, TokenService tokens, CancellationToken ct)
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
        if (device.AccountId != record.AccountId) return ApiError.Unauthorized("设备已绑定其他身份");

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

    private static async Task<IResult> LogoutAsync(RefreshRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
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

    private static async Task<IResult> MeAsync(YunjiDbContext db, HttpContext ctx, CancellationToken ct)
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

    private static async Task<IResult> RenameAsync(RenameRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var name = req.DisplayName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 32) return ApiError.BadRequest("displayName 长度需在 1~32 之间");

        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == ctx.User.AccountId(), ct);
        if (account is null) return ApiError.NotFound("账号不存在");
        account.DisplayName = name;
        await db.SaveChangesAsync(ct);
        return Results.Json(new { id = account.Id, displayName = account.DisplayName });
    }

    private static async Task<IResult> RevokeDeviceAsync(string deviceId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        if (!Guid.TryParse(deviceId, out _)) return ApiError.BadRequest("deviceId 必须是 UUID");
        if (deviceId == ctx.User.DeviceId()) return ApiError.BadRequest("不能撤销当前设备");

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.AccountId == accountId, ct);
        if (device is null) return ApiError.NotFound("设备不存在");

        device.Revoked = true;
        await db.PushSubscriptions.Where(p => p.AccountId == accountId && p.DeviceId == deviceId).ExecuteDeleteAsync(ct);
        var tokens = await db.RefreshTokens.Where(t => t.DeviceId == deviceId && !t.Revoked).ToListAsync(ct);
        foreach (var t in tokens) t.Revoked = true;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
