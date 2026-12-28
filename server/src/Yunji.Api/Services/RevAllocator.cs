using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Services;

public static class RevAllocator
{
    /// <summary>
    /// 原子分配组织内下一个 rev。PG 依赖行锁，SQLite 依赖写锁；
    /// 调用方应在事务外使用，允许因失败产生空洞（rev 只需单调唯一）。
    /// </summary>
    public static async Task<long?> AllocateAsync(YunjiDbContext db, string orgId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Orgs
            .Where(o => o.Id == orgId && o.DeletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.RevCounter, o => o.RevCounter + 1), ct);
        if (rows == 0)
        {
            await tx.RollbackAsync(ct);
            return null;
        }

        var rev = await db.Orgs.Where(o => o.Id == orgId).Select(o => o.RevCounter).SingleAsync(ct);
        await tx.CommitAsync(ct);
        return rev;
    }
}
