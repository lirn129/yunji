using Yunji.Api;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Services;

public sealed record CleanupStats(
    int Challenges, int Idem, int Tokens, int Tombstones, int Invites, int Versions, int Orgs)
{
    public int Total => Challenges + Idem + Tokens + Tombstones + Invites + Versions + Orgs;
}

/// <summary>定时清理过期/墓碑/软删组织数据，默认每小时一次。</summary>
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
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<YunjiDbContext>();
                var options = scope.ServiceProvider.GetRequiredService<YunjiOptions>();
                var stats = await RunOnceAsync(db, options, DateTime.UtcNow, stoppingToken);
                if (stats.Total > 0)
                    logger.LogInformation(
                        "清理完成：challenges={C} idem={I} tokens={T} tombstones={S} invites={V} versions={R} orgs={O}",
                        stats.Challenges, stats.Idem, stats.Tokens, stats.Tombstones, stats.Invites, stats.Versions, stats.Orgs);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                logger.LogError(e, "清理任务执行失败");
            }
        }
    }

    /// <summary>执行一次清理（测试可直接调用）。</summary>
    public static async Task<CleanupStats> RunOnceAsync(
        YunjiDbContext db, YunjiOptions? options, DateTime now, CancellationToken ct = default)
    {
        var challenges = await db.AuthChallenges.Where(c => c.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync(ct);
        var idem = await db.IdempotencyKeys.Where(k => k.CreatedAt < now.AddDays(-7)).ExecuteDeleteAsync(ct);
        var tokens = await db.RefreshTokens.Where(t => t.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync(ct);
        var invites = await db.OrgInvites.Where(i => i.ExpiresAt < now.AddDays(-30)).ExecuteDeleteAsync(ct);
        var versions = await db.ItemVersions.Where(v => v.CreatedAt < now.AddDays(-90)).ExecuteDeleteAsync(ct);

        // 30 天前的墓碑条目：连同关联的审计/评论/版本/ACL 一起回收
        var oldTombs = await db.Items
            .Where(i => i.Deleted && i.UpdatedAt < now.AddDays(-30))
            .Select(i => i.ItemId)
            .ToListAsync(ct);
        var tombstones = 0;
        if (oldTombs.Count > 0)
        {
            await db.ItemAudits.Where(a => oldTombs.Contains(a.ItemId)).ExecuteDeleteAsync(ct);
            await db.ItemComments.Where(c => oldTombs.Contains(c.ItemId)).ExecuteDeleteAsync(ct);
            await db.ItemVersions.Where(v => oldTombs.Contains(v.ItemId)).ExecuteDeleteAsync(ct);
            await db.ItemAcls.Where(r => oldTombs.Contains(r.ItemId)).ExecuteDeleteAsync(ct);
            tombstones = await db.Items.Where(i => oldTombs.Contains(i.ItemId)).ExecuteDeleteAsync(ct);
        }

        // 软删超过 30 天的组织：清理全部关联数据与附件目录
        var deletedOrgs = await db.Orgs
            .Where(o => o.DeletedAt != null && o.DeletedAt < now.AddDays(-30))
            .Select(o => o.Id)
            .ToListAsync(ct);
        var orgs = 0;
        foreach (var orgId in deletedOrgs)
        {
            await db.Items.Where(i => i.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.ItemAudits.Where(a => a.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.ItemComments.Where(c => c.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.ItemVersions.Where(v => v.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.ItemAcls.Where(r => r.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.OrgInvites.Where(i => i.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.AccountKeyrings.Where(k => k.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.Blobs.Where(b => b.OrgId == orgId).ExecuteDeleteAsync(ct);
            await db.OrgMembers.Where(m => m.OrgId == orgId).ExecuteDeleteAsync(ct);
            orgs += await db.Orgs.Where(o => o.Id == orgId).ExecuteDeleteAsync(ct);

            if (options is not null && !string.IsNullOrWhiteSpace(options.BlobRoot))
            {
                var dir = Path.Combine(options.BlobRoot, orgId.Replace("-", string.Empty));
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                }
                catch (IOException) { /* 文件被占用，下次再清 */ }
                catch (UnauthorizedAccessException) { /* 权限异常不影响数据库清理 */ }
            }
        }

        return new CleanupStats(challenges, idem, tokens, tombstones, invites, versions, orgs);
    }
}
