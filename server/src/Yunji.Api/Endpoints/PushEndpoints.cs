using Yunji.Api.Infrastructure;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

/// <summary>移动端推送订阅管理（token 仅服务端保存，不在响应中回传）。</summary>
public static class PushEndpoints
{
    public record PushRequest(string? Token, string? Provider, string? Platform);

    public static RouteGroupBuilder MapPushEndpoints(this RouteGroupBuilder group)
    {
        group.MapPut("/me/push/{deviceId}", PutAsync).RequireAuthorization();
        group.MapGet("/me/push", ListAsync).RequireAuthorization();
        group.MapDelete("/me/push/{deviceId}", DeleteAsync).RequireAuthorization();
        return group;
    }

    private static async Task<IResult> PutAsync(
        string deviceId, PushRequest req, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        if (!Guid.TryParse(deviceId, out _)) return ApiError.BadRequest("deviceId 必须是 UUID");
        var accountId = ctx.User.AccountId();

        var device = await db.Devices.FirstOrDefaultAsync(
            d => d.Id == deviceId && d.AccountId == accountId && !d.Revoked, ct);
        if (device is null) return ApiError.NotFound("设备不存在或已撤销");

        var token = req.Token?.Trim();
        if (string.IsNullOrEmpty(token) || token.Length > 4096)
            return ApiError.BadRequest("token 长度必须在 1~4096 之间");
        var provider = (req.Provider ?? "fcm").Trim().ToLowerInvariant();
        if (provider is not ("fcm" or "apns" or "unified"))
            return ApiError.BadRequest("provider 只能是 fcm、apns 或 unified");
        var platform = (req.Platform ?? device.Platform).Trim().ToLowerInvariant();
        if (platform.Length > 16) return ApiError.BadRequest("platform 过长");

        var now = DateTime.UtcNow;
        var row = await db.PushSubscriptions.FirstOrDefaultAsync(
            p => p.AccountId == accountId && p.DeviceId == deviceId, ct);
        if (row is null)
        {
            row = new PushSubscription
            {
                AccountId = accountId,
                DeviceId = deviceId,
                CreatedAt = now,
            };
            db.PushSubscriptions.Add(row);
        }
        row.Provider = provider;
        row.Platform = platform;
        row.Token = token;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        return Results.Json(new { deviceId, provider, platform, updatedAt = now });
    }

    private static async Task<IResult> ListAsync(YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var rows = await db.PushSubscriptions
            .Where(p => p.AccountId == accountId)
            .OrderByDescending(p => p.UpdatedAt)
            .ToListAsync(ct);
        return Results.Json(rows.Select(p => new
        {
            deviceId = p.DeviceId,
            provider = p.Provider,
            platform = p.Platform,
            updatedAt = p.UpdatedAt,
        }));
    }

    private static async Task<IResult> DeleteAsync(
        string deviceId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        if (!Guid.TryParse(deviceId, out _)) return ApiError.BadRequest("deviceId 必须是 UUID");
        var accountId = ctx.User.AccountId();
        var row = await db.PushSubscriptions.FirstOrDefaultAsync(
            p => p.AccountId == accountId && p.DeviceId == deviceId, ct);
        if (row is not null)
        {
            db.PushSubscriptions.Remove(row);
            await db.SaveChangesAsync(ct);
        }
        return Results.NoContent();
    }
}
