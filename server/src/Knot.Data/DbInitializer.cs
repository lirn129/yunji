using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knot.Data;

public static class DbInitializer
{
    /// <summary>
    /// PostgreSQL 走 EF Migrations；SQLite 走 EnsureCreated（单机自托管档，迁移脚本另存）。
    /// </summary>
    public static async Task InitializeAsync(KnotDbContext db, ILogger? logger = null, CancellationToken ct = default)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.MigrateAsync(ct);
            logger?.LogInformation("PostgreSQL 迁移已应用");
        }
        else
        {
            await db.Database.EnsureCreatedAsync(ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=ON;", ct);
            logger?.LogInformation("SQLite 数据库已就绪（WAL 模式）");
        }
    }
}
