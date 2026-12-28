using System.Security.Cryptography;
using Yunji.Api.Infrastructure;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

public static class OrgEndpoints
{
    public record CreateOrgRequest(string? Name);
    public record RenameOrgRequest(string? Name, string? CreatePolicy);
    public record CreateInviteRequest(string? InviteId, string? SecretHash, int? ExpiresInHours, int? MaxUses, string? Label);
    public record JoinRequest(string? Secret, string? DeviceName, string? Platform);
    public record SetRoleRequest(string? Role);
    public record TransferOwnerRequest(string? AccountId);
    public record RotateBeginRequest(int? KeyVersion);
    public record RotateKeyringEntry(string? AccountId, string? Wrapped);
    public record RotateKeyringRequest(List<RotateKeyringEntry>? Entries);

    public static RouteGroupBuilder MapOrgEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/orgs", CreateAsync).RequireAuthorization();
        group.MapGet("/orgs", ListAsync).RequireAuthorization();
        group.MapGet("/orgs/{orgId}", GetAsync).RequireAuthorization();
        group.MapPatch("/orgs/{orgId}", RenameAsync).RequireAuthorization();
        group.MapDelete("/orgs/{orgId}", DeleteAsync).RequireAuthorization();
        group.MapDelete("/orgs/{orgId}/members/{accountId}", RemoveMemberAsync).RequireAuthorization();
        group.MapPatch("/orgs/{orgId}/members/{accountId}", SetRoleAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/transfer-owner", TransferOwnerAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/leave", LeaveAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/invites", CreateInviteAsync).RequireAuthorization();
        group.MapGet("/orgs/{orgId}/invites", ListInvitesAsync).RequireAuthorization();
        group.MapDelete("/orgs/{orgId}/invites/{inviteId}", RevokeInviteAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/join", JoinAsync).RequireAuthorization();
        return group;
    }

    private static async Task<IResult> CreateAsync(CreateOrgRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var name = req.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 60) return ApiError.BadRequest("组织名称长度需在 1~60 之间");

        var accountId = ctx.User.AccountId();
        var now = DateTime.UtcNow;
        var org = new Organization
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            OwnerId = accountId,
            KeyVersion = 1,
            RevCounter = 0,
            CreatePolicy = "everyone",
            CreatedAt = now,
        };
        db.Orgs.Add(org);
        db.OrgMembers.Add(new OrgMember
        {
            OrgId = org.Id,
            AccountId = accountId,
            Role = OrgRoles.Owner,
            KeyVersion = 1,
            JoinedAt = now,
        });
        await db.SaveChangesAsync(ct);

        return Results.Json(new
        {
            id = org.Id,
            name = org.Name,
            role = OrgRoles.Owner,
            keyVersion = org.KeyVersion,
            createPolicy = org.CreatePolicy,
            memberCount = 1,
            createdAt = org.CreatedAt,
        }, statusCode: 201);
    }

    private static async Task<IResult> ListAsync(YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var memberships = await db.OrgMembers
            .Where(m => m.AccountId == accountId && m.RemovedAt == null)
            .Join(db.Orgs.Where(o => o.DeletedAt == null), m => m.OrgId, o => o.Id, (m, o) => new { m, o })
            .ToListAsync(ct);

        var orgIds = memberships.Select(x => x.o.Id).ToList();
        var counts = await db.OrgMembers
            .Where(m => orgIds.Contains(m.OrgId) && m.RemovedAt == null)
            .GroupBy(m => m.OrgId)
            .Select(g => new { OrgId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.OrgId, x => x.Count, ct);
        var activity = await db.Items
            .Where(i => orgIds.Contains(i.OrgId) && !i.Deleted)
            .GroupBy(i => i.OrgId)
            .Select(g => new { OrgId = g.Key, Last = g.Max(i => i.UpdatedAt) })
            .ToDictionaryAsync(x => x.OrgId, x => x.Last, ct);

        return Results.Json(memberships
            .OrderByDescending(x => activity.TryGetValue(x.o.Id, out var last) ? last : x.o.CreatedAt)
            .Select(x => new
            {
                id = x.o.Id,
                name = x.o.Name,
                role = x.m.Role,
                keyVersion = x.o.KeyVersion,
                memberCount = counts.GetValueOrDefault(x.o.Id),
                createdAt = x.o.CreatedAt,
                lastActivityAt = activity.TryGetValue(x.o.Id, out var last2) ? last2 : x.o.CreatedAt,
            }));
    }

    private static async Task<IResult> GetAsync(string orgId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");
        var me = await db.FindMembershipAsync(orgId, accountId);
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var members = await db.OrgMembers
            .Where(m => m.OrgId == orgId && m.RemovedAt == null)
            .Join(db.Accounts, m => m.AccountId, a => a.Id, (m, a) => new { m, a })
            .ToListAsync(ct);

        var deviceCounts = await db.Devices
            .Where(d => !d.Revoked)
            .GroupBy(d => d.AccountId)
            .Select(g => new { AccountId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.AccountId, x => x.Count, ct);

        return Results.Json(new
        {
            id = org.Id,
            name = org.Name,
            role = me.Role,
            keyVersion = org.KeyVersion,
            createPolicy = org.CreatePolicy,
            revCounter = org.RevCounter,
            createdAt = org.CreatedAt,
            rotationInProgress = org.RotationInProgress,
            members = members
                .OrderBy(x => x.m.Role == OrgRoles.Owner ? 0 : x.m.Role == OrgRoles.Admin ? 1 : 2)
                .Select(x => new
                {
                    accountId = x.m.AccountId,
                    displayName = x.a.DisplayName,
                    role = x.m.Role,
                    keyVersion = x.m.KeyVersion,
                    joinedAt = x.m.JoinedAt,
                    deviceCount = deviceCounts.GetValueOrDefault(x.m.AccountId),
                    encPublicKey = x.a.EncPk is null ? null : Convert.ToBase64String(x.a.EncPk),
                }),
        });
    }

    private static async Task<IResult> RenameAsync(string orgId, RenameOrgRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!OrgRoles.CanManage(me.Role)) return ApiError.Forbidden("需要管理员权限");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");

        var name = req.Name?.Trim();
        if (name is not null)
        {
            if (name.Length is 0 or > 60) return ApiError.BadRequest("组织名称长度需在 1~60 之间");
            org.Name = name;
        }

        if (req.CreatePolicy is not null)
        {
            if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("只有创建者可以调整新建策略");
            var policy = req.CreatePolicy.Trim().ToLowerInvariant();
            if (policy is not ("everyone" or "admins")) return ApiError.BadRequest("createPolicy 只能是 everyone 或 admins");
            org.CreatePolicy = policy;
        }

        await db.SaveChangesAsync(ct);
        return Results.Json(new { id = org.Id, name = org.Name, createPolicy = org.CreatePolicy });
    }

    private static async Task<IResult> DeleteAsync(string orgId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("仅创建者可删除组织");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");
        org.DeletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveMemberAsync(string orgId, string accountId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!OrgRoles.CanManage(me.Role)) return ApiError.Forbidden("需要管理员权限");
        if (accountId == ctx.User.AccountId()) return ApiError.BadRequest("不能移除自己，请使用退出组织");
        if (accountId == (await db.RequireOrgAsync(orgId))?.OwnerId) return ApiError.BadRequest("不能移除组织创建者");

        var target = await db.FindMembershipAsync(orgId, accountId);
        if (target is null) return ApiError.NotFound("成员不存在");
        if (target.Role == OrgRoles.Owner) return ApiError.BadRequest("不能移除组织创建者");
        if (target.Role == OrgRoles.Admin && me.Role != OrgRoles.Owner)
            return ApiError.Forbidden("只有创建者能移除管理员");

        target.RemovedAt = DateTime.UtcNow;
        await db.AccountKeyrings
            .Where(k => k.AccountId == accountId && k.OrgId == orgId)
            .ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        ctx.Response.Headers["X-Recommend-Key-Rotation"] = "true";
        return Results.NoContent();
    }

    private static async Task<IResult> TransferOwnerAsync(string orgId, TransferOwnerRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("只有创建者可以转让所有权");

        var accountId = req.AccountId?.Trim();
        if (string.IsNullOrEmpty(accountId)) return ApiError.BadRequest("accountId 不能为空");
        if (accountId == me.AccountId) return ApiError.BadRequest("不能转让给自己");

        var target = await db.FindMembershipAsync(orgId, accountId);
        if (target is null) return ApiError.NotFound("目标成员不存在或已退出");
        if (target.Role == OrgRoles.Owner) return ApiError.BadRequest("目标已经是创建者");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");

        org.OwnerId = target.AccountId;
        target.Role = OrgRoles.Owner;
        me.Role = OrgRoles.Admin;
        await db.SaveChangesAsync(ct);

        return Results.Json(new { ownerId = org.OwnerId, myRole = me.Role, targetRole = target.Role });
    }

    private static async Task<IResult> SetRoleAsync(string orgId, string accountId, SetRoleRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var role = req.Role?.Trim().ToLowerInvariant();
        if (role is not (OrgRoles.Admin or OrgRoles.Member))
            return ApiError.BadRequest("role 只能是 admin 或 member");

        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("只有创建者可以调整成员角色");
        if (accountId == me.AccountId) return ApiError.BadRequest("不能修改自己的角色");

        var target = await db.FindMembershipAsync(orgId, accountId);
        if (target is null) return ApiError.NotFound("成员不存在");
        if (target.Role == OrgRoles.Owner) return ApiError.BadRequest("不能修改创建者角色");

        target.Role = role;
        await db.SaveChangesAsync(ct);
        return Results.Json(new { accountId, role });
    }

    private static async Task<IResult> LeaveAsync(string orgId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.NotFound("不是该组织成员");
        if (me.Role == OrgRoles.Owner) return ApiError.BadRequest("创建者不能退出，请先转让或删除组织");
        me.RemovedAt = DateTime.UtcNow;
        await db.AccountKeyrings
            .Where(k => k.AccountId == me.AccountId && k.OrgId == orgId)
            .ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateInviteAsync(string orgId, CreateInviteRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!OrgRoles.CanManage(me.Role)) return ApiError.Forbidden("需要管理员权限");
        if (await db.RequireOrgAsync(orgId) is null) return ApiError.NotFound("组织不存在");

        if (string.IsNullOrWhiteSpace(req.InviteId) || !Guid.TryParse(req.InviteId, out _))
            return ApiError.BadRequest("inviteId 必须是 UUID");
        byte[] secretHash;
        try { secretHash = Convert.FromBase64String(req.SecretHash ?? string.Empty); }
        catch (FormatException) { return ApiError.BadRequest("secretHash 必须是 Base64"); }
        if (secretHash.Length != 32) return ApiError.BadRequest("secretHash 必须为 32 字节 SHA-256");

        var hours = Math.Clamp(req.ExpiresInHours ?? 72, 1, 24 * 90);
        var maxUses = Math.Clamp(req.MaxUses ?? 1, 1, 1000);
        var now = DateTime.UtcNow;

        var invite = new OrgInvite
        {
            Id = req.InviteId,
            OrgId = orgId,
            SecretHash = secretHash,
            Label = req.Label?.Trim() is { Length: > 0 } label ? (label.Length > 64 ? label[..64] : label) : null,
            MaxUses = maxUses,
            Uses = 0,
            ExpiresAt = now.AddHours(hours),
            CreatedBy = ctx.User.AccountId(),
            CreatedAt = now,
        };
        db.OrgInvites.Add(invite);
        await db.SaveChangesAsync(ct);

        return Results.Json(new
        {
            inviteId = invite.Id,
            label = invite.Label,
            maxUses = invite.MaxUses,
            uses = invite.Uses,
            expiresAt = invite.ExpiresAt,
            revoked = invite.Revoked,
        }, statusCode: 201);
    }

    private static async Task<IResult> ListInvitesAsync(string orgId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var invites = await db.OrgInvites.Where(i => i.OrgId == orgId)
            .OrderByDescending(i => i.CreatedAt).ToListAsync(ct);
        return Results.Json(invites.Select(i => new
        {
            inviteId = i.Id,
            label = i.Label,
            maxUses = i.MaxUses,
            uses = i.Uses,
            expiresAt = i.ExpiresAt,
            revoked = i.Revoked,
            createdAt = i.CreatedAt,
        }));
    }

    private static async Task<IResult> RevokeInviteAsync(string orgId, string inviteId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!OrgRoles.CanManage(me.Role)) return ApiError.Forbidden("需要管理员权限");

        var invite = await db.OrgInvites.FirstOrDefaultAsync(i => i.Id == inviteId && i.OrgId == orgId, ct);
        if (invite is null) return ApiError.NotFound("邀请不存在");
        invite.Revoked = true;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> JoinAsync(string orgId, JoinRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        byte[] secret;
        try { secret = Yunji.Core.Crypto.Base58.Decode(req.Secret ?? string.Empty); }
        catch (FormatException) { return ApiError.BadRequest("邀请密钥不是合法的 Base58"); }
        if (secret.Length != 16) return ApiError.BadRequest("邀请密钥长度不正确");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");

        var hash = SHA256.HashData(secret);
        var now = DateTime.UtcNow;
        var candidates = await db.OrgInvites
            .Where(i => i.OrgId == orgId && !i.Revoked && i.Uses < i.MaxUses && i.ExpiresAt > now)
            .ToListAsync(ct);
        var invite = candidates.FirstOrDefault(i => CryptographicOperations.FixedTimeEquals(i.SecretHash, hash));
        if (invite is null) return ApiError.Conflict("邀请串无效、已过期或已用尽");

        invite.Uses += 1;

        var accountId = ctx.User.AccountId();
        var membership = await db.OrgMembers.FirstOrDefaultAsync(m => m.OrgId == orgId && m.AccountId == accountId, ct);
        if (membership is null)
        {
            db.OrgMembers.Add(new OrgMember
            {
                OrgId = orgId,
                AccountId = accountId,
                Role = OrgRoles.Member,
                KeyVersion = org.KeyVersion,
                JoinedAt = now,
            });
        }
        else if (membership.RemovedAt is not null)
        {
            membership.RemovedAt = null;
            membership.JoinedAt = now;
            membership.Role = OrgRoles.Member;
        }

        await db.SaveChangesAsync(ct);

        return Results.Json(new
        {
            orgId = org.Id,
            name = org.Name,
            role = membership?.Role ?? OrgRoles.Member,
            keyVersion = org.KeyVersion,
        }, statusCode: 201);
    }
}
