using System.Text;
using Yunji.Api.Infrastructure;
using Yunji.Api.Services;
using Yunji.Core.Crypto;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

public static class ItemPolicyEndpoints
{
    public record AclRuleRequest(string? PrincipalType, string? PrincipalId, bool? CanRead, bool CanEdit, bool CanDelete, bool CanAdd);
    public record AclRequest(List<AclRuleRequest>? Rules);
    public record AuditRequest(string? Id, string? Ciphertext);

    public static RouteGroupBuilder MapItemPolicyEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/orgs/{orgId}/items/{itemId}/acl", GetAclAsync).RequireAuthorization();
        group.MapPut("/orgs/{orgId}/items/{itemId}/acl", PutAclAsync).RequireAuthorization();
        group.MapGet("/orgs/{orgId}/items/{itemId}/audit", ListAuditAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/items/{itemId}/audit", PostAuditAsync).RequireAuthorization();
        group.MapGet("/orgs/{orgId}/items/{itemId}/versions", ListVersionsAsync).RequireAuthorization();
        group.MapGet("/orgs/{orgId}/items/{itemId}/versions/{versionId}", GetVersionAsync).RequireAuthorization();
        return group;
    }

    private static async Task<IResult> GetAclAsync(string orgId, string itemId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var item = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
        if (item is null) return ApiError.NotFound("条目不存在");

        var rules = await db.ItemAcls.Where(r => r.OrgId == orgId && r.ItemId == itemId).ToListAsync(ct);
        return Results.Json(new
        {
            itemId,
            createdBy = item.CreatedBy,
            canManage = ItemPermissions.CanManageAcl(item.CreatedBy, ctx.User.AccountId(), me.Role),
            defaults = new { canRead = true, canEdit = true, canDelete = false, canAdd = true },
            rules = rules.Select(r => new
            {
                principalType = r.PrincipalType,
                principalId = r.PrincipalId,
                canRead = r.CanRead,
                canEdit = r.CanEdit,
                canDelete = r.CanDelete,
                canAdd = r.CanAdd,
            }),
        });
    }

    private static async Task<IResult> PutAclAsync(string orgId, string itemId, AclRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var me = await db.FindMembershipAsync(orgId, accountId);
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var item = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
        if (item is null) return ApiError.NotFound("条目不存在");
        if (!ItemPermissions.CanManageAcl(item.CreatedBy, accountId, me.Role))
            return ApiError.Forbidden("只有创建者或管理员可以修改权限");

        var inputs = req.Rules ?? [];
        if (inputs.Count > 100) return ApiError.BadRequest("权限规则过多");

        var memberIds = await db.OrgMembers
            .Where(m => m.OrgId == orgId && m.RemovedAt == null)
            .Select(m => m.AccountId)
            .ToListAsync(ct);

        var normalized = new List<ItemAclRule>();
        var seen = new HashSet<string>();
        var now = DateTime.UtcNow;

        foreach (var rule in inputs)
        {
            var type = rule.PrincipalType?.Trim().ToLowerInvariant();
            if (type is not (PrincipalTypes.Everyone or PrincipalTypes.User))
                return ApiError.BadRequest("principalType 只能是 everyone 或 user");

            var principalId = type == PrincipalTypes.Everyone ? string.Empty : (rule.PrincipalId ?? string.Empty).Trim();
            if (type == PrincipalTypes.User)
            {
                if (!memberIds.Contains(principalId))
                    return ApiError.BadRequest($"成员不存在: {principalId}");
            }

            var key = $"{type}:{principalId}";
            if (!seen.Add(key)) return ApiError.BadRequest("重复的权限规则");

            normalized.Add(new ItemAclRule
            {
                OrgId = orgId,
                ItemId = itemId,
                PrincipalType = type,
                PrincipalId = principalId,
                CanRead = rule.CanRead ?? true,
                CanEdit = rule.CanEdit,
                CanDelete = rule.CanDelete,
                CanAdd = rule.CanAdd,
                UpdatedAt = now,
                UpdatedBy = accountId,
            });
        }

        var existing = await db.ItemAcls.Where(r => r.OrgId == orgId && r.ItemId == itemId).ToListAsync(ct);
        db.ItemAcls.RemoveRange(existing);
        await db.SaveChangesAsync(ct);
        db.ItemAcls.AddRange(normalized);
        await db.SaveChangesAsync(ct);

        return Results.Json(new
        {
            itemId,
            rules = normalized.Select(r => new
            {
                r.PrincipalType,
                r.PrincipalId,
                r.CanRead,
                r.CanEdit,
                r.CanDelete,
                r.CanAdd,
            }),
        });
    }

    private static async Task<IResult> ListVersionsAsync(string orgId, string itemId, int? take, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!await ItemPermissions.CanReadAsync(db, orgId, itemId, ctx.User.AccountId(), me.Role))
            return ApiError.Forbidden("没有查看该条目的权限");

        var limit = Math.Clamp(take ?? 30, 1, 100);
        var rows = await db.ItemVersions
            .Where(v => v.OrgId == orgId && v.ItemId == itemId)
            .OrderByDescending(v => v.Rev)
            .Take(limit)
            .ToListAsync(ct);

        return Results.Json(rows.Select(v => new
        {
            id = v.Id,
            rev = v.Rev,
            type = v.Type,
            scope = v.Scope,
            deleted = v.Deleted,
            size = v.Size,
            actorId = v.ActorId,
            createdAt = v.CreatedAt,
        }));
    }

    private static async Task<IResult> GetVersionAsync(string orgId, string itemId, string versionId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!await ItemPermissions.CanReadAsync(db, orgId, itemId, ctx.User.AccountId(), me.Role))
            return ApiError.Forbidden("没有查看该条目的权限");

        var version = await db.ItemVersions.FirstOrDefaultAsync(
            v => v.Id == versionId && v.OrgId == orgId && v.ItemId == itemId, ct);
        if (version is null) return ApiError.NotFound("版本不存在");

        return Results.Json(new
        {
            id = version.Id,
            rev = version.Rev,
            type = version.Type,
            scope = version.Scope,
            deleted = version.Deleted,
            keyVersion = version.KeyVersion,
            wrappedKey = Convert.ToBase64String(version.WrappedKey),
            nonce = Convert.ToBase64String(version.Nonce),
            ciphertext = Convert.ToBase64String(version.Ciphertext),
            size = version.Size,
            actorId = version.ActorId,
            createdAt = version.CreatedAt,
        });
    }

    private static async Task<IResult> ListAuditAsync(string orgId, string itemId, int? take, string? before, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!await ItemPermissions.CanReadAsync(db, orgId, itemId, ctx.User.AccountId(), me.Role))
            return ApiError.Forbidden("没有查看该条目的权限");
        var exists = await db.Items.AnyAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
        if (!exists) return ApiError.NotFound("条目不存在");

        var limit = Math.Clamp(take ?? 50, 1, 200);
        var query = db.ItemAudits.Where(a => a.OrgId == orgId && a.ItemId == itemId);
        if (DateTime.TryParse(before, out var beforeAt))
            query = query.Where(a => a.CreatedAt < beforeAt);

        var rows = await query.OrderByDescending(a => a.CreatedAt).Take(limit).ToListAsync(ct);

        return Results.Json(rows.Select(a => new
        {
            id = a.Id,
            seq = a.Seq,
            prevHash = a.PrevHash,
            hash = a.Hash,
            actorId = a.ActorId,
            deviceId = a.DeviceId,
            createdAt = a.CreatedAt,
            createdAtMs = new DateTimeOffset(DateTime.SpecifyKind(a.CreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
            ciphertext = Convert.ToBase64String(a.Ciphertext),
        }));
    }

    private static async Task<IResult> PostAuditAsync(string orgId, string itemId, AuditRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var me = await db.FindMembershipAsync(orgId, accountId);
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var exists = await db.Items.AnyAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
        if (!exists) return ApiError.NotFound("条目不存在");
        if (!await ItemPermissions.CanReadAsync(db, orgId, itemId, accountId, me.Role))
            return ApiError.Forbidden("没有查看该条目的权限");

        byte[] ciphertext;
        try { ciphertext = Convert.FromBase64String(req.Ciphertext ?? string.Empty); }
        catch (FormatException) { return ApiError.BadRequest("ciphertext 必须是 Base64"); }
        if (ciphertext.Length == 0) return ApiError.BadRequest("ciphertext 不能为空");
        if (ciphertext.Length > 64 * 1024) return ApiError.BadRequest("审计记录过大");

        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id;
        if (!Guid.TryParse(id, out _)) return ApiError.BadRequest("id 必须是 UUID");

        var existing = await db.ItemAudits.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (existing is not null)
            return Results.Json(new { id = existing.Id, seq = existing.Seq, hash = existing.Hash, createdAt = existing.CreatedAt });

        var deviceId = ctx.User.DeviceId();
        for (var attempt = 0; attempt < 3; attempt += 1)
        {
            var head = await db.ItemAudits
                .Where(a => a.OrgId == orgId && a.ItemId == itemId)
                .OrderByDescending(a => a.Seq)
                .FirstOrDefaultAsync(ct);

            var row = new ItemAudit
            {
                Id = id,
                OrgId = orgId,
                ItemId = itemId,
                ActorId = accountId,
                DeviceId = deviceId,
                CreatedAt = DateTime.UtcNow,
                Ciphertext = ciphertext,
                Seq = (head?.Seq ?? 0) + 1,
                PrevHash = head?.Hash ?? string.Empty,
            };
            row.Hash = AuditChain.Compute(orgId, itemId, row.Seq, row.PrevHash, row.Id, row.ActorId, row.DeviceId, row.CreatedAt, ciphertext);
            db.ItemAudits.Add(row);

            try
            {
                await db.SaveChangesAsync(ct);
                return Results.Json(new { id = row.Id, seq = row.Seq, hash = row.Hash, createdAt = row.CreatedAt }, statusCode: 201);
            }
            catch (DbUpdateException)
            {
                // 并发写入：丢弃本次实体，重新读取链头再算一次
                db.Entry(row).State = EntityState.Detached;
                if (await db.ItemAudits.AnyAsync(a => a.Id == id, ct))
                {
                    var saved = await db.ItemAudits.FirstAsync(a => a.Id == id, ct);
                    return Results.Json(new { id = saved.Id, seq = saved.Seq, hash = saved.Hash, createdAt = saved.CreatedAt });
                }
            }
        }

        return ApiError.Conflict("审计写入冲突，请重试");
    }
}
