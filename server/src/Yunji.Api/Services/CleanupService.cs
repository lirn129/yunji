using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Services;

/// <summary>定时清理过期/墓碑数据，默认每小时一次。</summary>
public sealed class CleanupService(IServiceScopeFactory scopeFactory, ILogger<CleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                logger.LogError(e, "清理任务执行失败");
            }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<YunjiDbContext>();
        var now = DateTime.UtcNow;

        var challenges = await db.AuthChallenges.Where(c => c.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync(ct);
        var idem = await db.IdempotencyKeys.Where(k => k.CreatedAt < now.AddDays(-7)).ExecuteDeleteAsync(ct);
        var tokens = await db.RefreshTokens.Where(t => t.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync(ct);
        var tombstones = await db.Items.Where(i => i.Deleted && i.UpdatedAt < now.AddDays(-30)).ExecuteDeleteAsync(ct);
        var invites = await db.OrgInvites.Where(i => i.ExpiresAt < now.AddDays(-30)).ExecuteDeleteAsync(ct);
        var versions = await db.ItemVersions.Where(v => v.CreatedAt < now.AddDays(-90)).ExecuteDeleteAsync(ct);

        if (challenges + idem + tokens + tombstones + invites > 0)
            logger.LogInformation("清理完成：challenges={C} idem={I} tokens={T} tombstones={S} invites={V} versions={R}",
                challenges, idem, tokens, tombstones, invites, versions);
    }
}
