using Yunji.Api.Infrastructure;
using Yunji.Api.Services;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

/// <summary>条目评论。服务端只存密文，作者可删自己的，管理员可删任意。</summary>
public static class CommentEndpoints
{
    public record CommentRequest(string? Id, string? Ciphertext);

    public static RouteGroupBuilder MapCommentEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/orgs/{orgId}/items/{itemId}/comments", ListAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/items/{itemId}/comments", PostAsync).RequireAuthorization();
        group.MapDelete("/orgs/{orgId}/items/{itemId}/comments/{commentId}", DeleteAsync).RequireAuthorization();
        return group;
    }

    private static object ToDto(ItemComment c) => new
    {
        id = c.Id,
        authorId = c.AuthorId,
        deviceId = c.DeviceId,
        createdAt = c.CreatedAt,
        deleted = c.DeletedAt is not null,
        ciphertext = c.DeletedAt is null ? Convert.ToBase64String(c.Ciphertext) : null,
    };

    private static async Task<IResult> ListAsync(string orgId, string itemId, int? take, string? before, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!await db.Items.AnyAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct))
            return ApiError.NotFound("条目不存在");
        if (!await ItemPermissions.CanReadAsync(db, orgId, itemId, ctx.User.AccountId(), me.Role))
            return ApiError.Forbidden("没有查看该条目的权限");

        var limit = Math.Clamp(take ?? 100, 1, 200);
        var query = db.ItemComments.Where(c => c.OrgId == orgId && c.ItemId == itemId);
        if (DateTime.TryParse(before, out var beforeAt))
            query = query.Where(c => c.CreatedAt < beforeAt);

        var rows = await query.OrderByDescending(c => c.CreatedAt).Take(limit).ToListAsync(ct);
        return Results.Json(rows.Select(ToDto));
    }

    private static async Task<IResult> PostAsync(string orgId, string itemId, CommentRequest req, YunjiDbContext db, ChangeHub hub, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var me = await db.FindMembershipAsync(orgId, accountId);
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (!await db.Items.AnyAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct))
            return ApiError.NotFound("条目不存在");
        if (!await ItemPermissions.CanReadAsync(db, orgId, itemId, accountId, me.Role))
            return ApiError.Forbidden("没有查看该条目的权限");

        byte[] ciphertext;
        try { ciphertext = Convert.FromBase64String(req.Ciphertext ?? string.Empty); }
        catch (FormatException) { return ApiError.BadRequest("ciphertext 必须是 Base64"); }
        if (ciphertext.Length is < 16 or > 64 * 1024) return ApiError.BadRequest("评论长度不正确");

        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id;
        if (!Guid.TryParse(id, out _)) return ApiError.BadRequest("id 必须是 UUID");

        var existing = await db.ItemComments.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (existing is not null) return Results.Json(ToDto(existing));

        var row = new ItemComment
        {
            Id = id,
            OrgId = orgId,
            ItemId = itemId,
            AuthorId = accountId,
            DeviceId = ctx.User.DeviceId(),
            CreatedAt = DateTime.UtcNow,
            Ciphertext = ciphertext,
        };
        db.ItemComments.Add(row);
        await db.SaveChangesAsync(ct);
        hub.Publish(new ChangeEvent(orgId, 0, itemId, false, ctx.User.DeviceId(), "comment", row.Id));
        return Results.Json(ToDto(row), statusCode: 201);
    }

    private static async Task<IResult> DeleteAsync(string orgId, string itemId, string commentId, YunjiDbContext db, ChangeHub hub, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var me = await db.FindMembershipAsync(orgId, accountId);
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var row = await db.ItemComments.FirstOrDefaultAsync(
            c => c.Id == commentId && c.OrgId == orgId && c.ItemId == itemId, ct);
        if (row is null) return ApiError.NotFound("评论不存在");

        var canDelete = row.AuthorId == accountId || OrgRoles.CanManage(me.Role);
        if (!canDelete) return ApiError.Forbidden("只能删除自己的评论");

        row.DeletedAt ??= DateTime.UtcNow;
        row.Ciphertext = [];
        await db.SaveChangesAsync(ct);
        hub.Publish(new ChangeEvent(orgId, 0, itemId, false, ctx.User.DeviceId(), "comment", row.Id));
        return Results.NoContent();
    }
}
