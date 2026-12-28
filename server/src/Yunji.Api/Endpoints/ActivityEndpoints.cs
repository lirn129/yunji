using Yunji.Api.Infrastructure;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

/// <summary>跨组织的最近动态：按组织成员关系聚合审计记录（与后续评论共用）。</summary>
public static class ActivityEndpoints
{
    public static RouteGroupBuilder MapActivityEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/activity", ListAsync).RequireAuthorization();
        return group;
    }

    private static async Task<IResult> ListAsync(int? take, string? before, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var orgs = await db.OrgMembers
            .Where(m => m.AccountId == accountId && m.RemovedAt == null)
            .Join(db.Orgs.Where(o => o.DeletedAt == null), m => m.OrgId, o => o.Id, (m, o) => new { o.Id, o.Name })
            .ToListAsync(ct);
        if (orgs.Count == 0) return Results.Json(Array.Empty<object>());

        var ids = orgs.Select(o => o.Id).ToList();
        var names = orgs.ToDictionary(o => o.Id, o => o.Name);
        var limit = Math.Clamp(take ?? 50, 1, 100);

        var query = db.ItemAudits.Where(a => ids.Contains(a.OrgId));
        if (DateTime.TryParse(before, out var beforeAt))
            query = query.Where(a => a.CreatedAt < beforeAt);

        var audits = await query
            .OrderByDescending(a => a.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);

        var comments = await db.ItemComments
            .Where(c => ids.Contains(c.OrgId) && c.DeletedAt == null)
            .OrderByDescending(c => c.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);

        var items = audits.Select(a => new
        {
            kind = "audit",
            orgId = a.OrgId,
            orgName = names.GetValueOrDefault(a.OrgId, "组织"),
            itemId = a.ItemId,
            id = a.Id,
            actorId = a.ActorId,
            deviceId = a.DeviceId,
            createdAt = a.CreatedAt,
            createdAtMs = new DateTimeOffset(DateTime.SpecifyKind(a.CreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
            ciphertext = Convert.ToBase64String(a.Ciphertext),
        }).Concat(comments.Select(c => new
        {
            kind = "comment",
            orgId = c.OrgId,
            orgName = names.GetValueOrDefault(c.OrgId, "组织"),
            itemId = c.ItemId,
            id = c.Id,
            actorId = c.AuthorId,
            deviceId = c.DeviceId,
            createdAt = c.CreatedAt,
            createdAtMs = new DateTimeOffset(DateTime.SpecifyKind(c.CreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
            ciphertext = Convert.ToBase64String(c.Ciphertext),
        }))
            .OrderByDescending(x => x.createdAt)
            .Take(limit);

        return Results.Json(items);
    }
}
