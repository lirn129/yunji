using System.Text.Json;
using Yunji.Api.Infrastructure;
using Yunji.Api.Services;
using Yunji.Data;

namespace Yunji.Api.Endpoints;

public static class EventEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapEventEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/events", StreamAsync).RequireAuthorization();
        return group;
    }

    private static async Task StreamAsync(string orgId, long? since, YunjiDbContext db, ChangeHub hub, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null)
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsJsonAsync(new { error = new { code = "forbidden", message = "不是该组织成员" } }, ct);
            return;
        }

        ctx.Response.StatusCode = 200;
        ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        await ctx.Response.WriteAsync("retry: 3000\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);

        await using var sub = hub.Subscribe(orgId);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var wait = sub.Reader.WaitToReadAsync(ct).AsTask();
                var heartbeat = Task.Delay(TimeSpan.FromSeconds(25), ct);
                var completed = await Task.WhenAny(wait, heartbeat);

                if (completed == wait)
                {
                    if (!await wait) break;
                    while (sub.Reader.TryRead(out var evt))
                    {
                        // 评论事件不推进 rev，始终推送；条目变更按游标过滤
                        if (evt.Kind == "change" && evt.Rev <= (since ?? 0)) continue;
                        var eventName = evt.Kind == "comment" ? "comment" : "change";
                        var data = JsonSerializer.Serialize(evt, Json);
                        await ctx.Response.WriteAsync($"event: {eventName}\ndata: {data}\n\n", ct);
                    }
                }
                else
                {
                    await ctx.Response.WriteAsync(": ping\n\n", ct);
                }

                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { /* 客户端断线 */ }
        catch (IOException) { /* 连接被重置 */ }
    }
}
