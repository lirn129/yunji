using Yunji.Api.Infrastructure;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

/// <summary>
/// 组织密钥轮换。移除成员后由创建者发起：生成新的 OMK，用新密钥重封所有条目，
/// 把新密钥分别密封给仍在该组织的成员公钥，最后提升组织密钥版本。
/// 旧成员拿到过的旧密文仍可解开，但之后写入的内容它再也读不到。
/// </summary>
public static class OrgRotationEndpoints
{
    public record BeginRequest(int? KeyVersion);
    public record KeyringEntry(string? AccountId, string? Wrapped);
    public record KeyringRequest(List<KeyringEntry>? Entries);

    public static RouteGroupBuilder MapOrgRotationEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/orgs/{orgId}/rotation/begin", BeginAsync).RequireAuthorization();
        group.MapPut("/orgs/{orgId}/rotation/keyring", KeyringAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/rotation/complete", CompleteAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/rotation/cancel", CancelAsync).RequireAuthorization();
        return group;
    }

    private static async Task<IResult> BeginAsync(string orgId, BeginRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("只有创建者可以轮换组织密钥");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");
        if (org.RotationInProgress) return ApiError.Conflict("密钥轮换已在进行中", new { keyVersion = org.KeyVersion });

        if (req.KeyVersion is not null && req.KeyVersion != org.KeyVersion)
            return ApiError.Conflict("组织密钥版本已变化，请重新同步后再试", new { keyVersion = org.KeyVersion });

        var members = await db.OrgMembers
            .Where(m => m.OrgId == orgId && m.RemovedAt == null)
            .Join(db.Accounts, m => m.AccountId, a => a.Id, (m, a) => new { m.AccountId, a.EncPk })
            .ToListAsync(ct);

        var missing = members.Where(x => x.EncPk is null || x.EncPk.Length != 32)
            .Select(x => x.AccountId).ToList();
        if (missing.Count > 0)
            return ApiError.Conflict("有成员尚未上传加密公钥，请让该成员用最新客户端登录一次", new { accounts = missing });

        org.RotationInProgress = true;
        org.RotationStartedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Json(new
        {
            keyVersion = org.KeyVersion + 1,
            fromKeyVersion = org.KeyVersion,
            startedAt = org.RotationStartedAt,
        });
    }

    private static async Task<IResult> KeyringAsync(string orgId, KeyringRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("只有创建者可以分发新的组织密钥");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");
        if (!org.RotationInProgress) return ApiError.Conflict("当前没有进行中的密钥轮换");

        var entries = req.Entries ?? [];
        if (entries.Count == 0) return ApiError.BadRequest("entries 不能为空");

        var active = await db.OrgMembers
            .Where(m => m.OrgId == orgId && m.RemovedAt == null)
            .Select(m => m.AccountId)
            .ToListAsync(ct);
        var activeSet = active.ToHashSet();

        var now = DateTime.UtcNow;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.AccountId) || !activeSet.Contains(entry.AccountId))
                return ApiError.BadRequest("只能给当前成员分发密钥");
            // accountId 是 Base58 公钥串（44 字符），不是 UUID
            if (entry.AccountId.Length > 64) return ApiError.BadRequest("accountId 过长");

            byte[] wrapped;
            try { wrapped = Convert.FromBase64String(entry.Wrapped ?? string.Empty); }
            catch (FormatException) { return ApiError.BadRequest("wrapped 必须是 Base64"); }
            if (wrapped.Length < 32 + 12 + 16) return ApiError.BadRequest("wrapped 长度不正确");

            var row = await db.AccountKeyrings
                .FirstOrDefaultAsync(k => k.AccountId == entry.AccountId && k.OrgId == orgId, ct);
            if (row is null)
            {
                db.AccountKeyrings.Add(new AccountKeyring
                {
                    AccountId = entry.AccountId,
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
        }

        await db.SaveChangesAsync(ct);
        return Results.Json(new { count = entries.Count, keyVersion = org.KeyVersion + 1 });
    }

    private static async Task<IResult> CompleteAsync(string orgId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("只有创建者可以完成密钥轮换");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");
        if (!org.RotationInProgress) return ApiError.Conflict("当前没有进行中的密钥轮换");

        var startedAt = org.RotationStartedAt ?? DateTime.UtcNow;
        var members = await db.OrgMembers
            .Where(m => m.OrgId == orgId && m.RemovedAt == null)
            .Select(m => m.AccountId)
            .ToListAsync(ct);

        var delivered = await db.AccountKeyrings
            .Where(k => k.OrgId == orgId && k.UpdatedAt >= startedAt)
            .Select(k => k.AccountId)
            .ToListAsync(ct);
        var deliveredSet = delivered.ToHashSet();

        var pending = members.Where(a => !deliveredSet.Contains(a)).ToList();
        if (pending.Count > 0)
            return ApiError.Conflict("还有成员没有收到新密钥", new { accounts = pending });

        var target = org.KeyVersion + 1;
        org.KeyVersion = target;
        org.RotationInProgress = false;
        org.RotationStartedAt = null;

        var rows = await db.OrgMembers.Where(m => m.OrgId == orgId && m.RemovedAt == null).ToListAsync(ct);
        foreach (var row in rows) row.KeyVersion = target;

        await db.SaveChangesAsync(ct);
        return Results.Json(new { keyVersion = target });
    }

    private static async Task<IResult> CancelAsync(string orgId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (me.Role != OrgRoles.Owner) return ApiError.Forbidden("只有创建者可以取消密钥轮换");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");

        org.RotationInProgress = false;
        org.RotationStartedAt = null;
        await db.SaveChangesAsync(ct);
        return Results.Json(new { keyVersion = org.KeyVersion });
    }
}
