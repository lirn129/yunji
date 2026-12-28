using Yunji.Api.Infrastructure;
using Yunji.Api.Services;
using Yunji.Data;

namespace Yunji.Api.Endpoints;

public static class PresenceEndpoints
{
    public record PresenceRequest(string? ItemId);

    public static RouteGroupBuilder MapPresenceEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/orgs/{orgId}/presence", ListAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/presence", TouchAsync).RequireAuthorization();
        return group;
    }

    private static object ToDto(PresenceService.Entry e) => new
    {
        accountId = e.AccountId,
        deviceId = e.DeviceId,
        itemId = e.ItemId,
        updatedAt = e.SeenAt,
    };

    private static async Task<IResult> ListAsync(string orgId, YunjiDbContext db, PresenceService presence, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        return Results.Json(presence.List(orgId).Select(ToDto));
    }

    private static async Task<IResult> TouchAsync(string orgId, PresenceRequest req, YunjiDbContext db, PresenceService presence, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var itemId = string.IsNullOrWhiteSpace(req.ItemId) ? null : req.ItemId.Trim();
        if (itemId is not null && !Guid.TryParse(itemId, out _)) return ApiError.BadRequest("itemId 必须是 UUID");

        presence.Touch(orgId, ctx.User.AccountId(), ctx.User.DeviceId(), itemId);
        return Results.Json(presence.List(orgId).Select(ToDto));
    }
}
