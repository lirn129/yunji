using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Yunji.Data;

public static class DbInitializer
{
    /// <summary>
    /// PostgreSQL 走 EF Migrations；SQLite 走 EnsureCreated（单机自托管档，迁移脚本另存）。
    /// </summary>
    public static async Task InitializeAsync(YunjiDbContext db, ILogger? logger = null, CancellationToken ct = default)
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
            await ApplySqliteUpgradesAsync(db, logger, ct);
            logger?.LogInformation("SQLite 数据库已就绪（WAL 模式）");
        }
    }

    /// <summary>
    /// 单机 SQLite 没有迁移历史：对已存在的库补加新增的列与表（幂等）。
    /// </summary>
    private static async Task ApplySqliteUpgradesAsync(YunjiDbContext db, ILogger? logger, CancellationToken ct)
    {
        string[] statements =
        [
            "ALTER TABLE accounts ADD COLUMN enc_pk BLOB",
            "ALTER TABLE accounts ADD COLUMN disabled_at TEXT",
            "ALTER TABLE orgs ADD COLUMN rotation_in_progress INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE orgs ADD COLUMN rotation_started_at TEXT",
            "ALTER TABLE item_audit ADD COLUMN seq INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE item_audit ADD COLUMN prev_hash TEXT NOT NULL DEFAULT ''",
            "ALTER TABLE item_audit ADD COLUMN hash TEXT NOT NULL DEFAULT ''",
            """
            CREATE TABLE IF NOT EXISTS item_versions(
                id           TEXT PRIMARY KEY,
                org_id       TEXT NOT NULL,
                item_id      TEXT NOT NULL,
                rev          INTEGER NOT NULL,
                type         TEXT NOT NULL,
                scope        TEXT NOT NULL,
                deleted      INTEGER NOT NULL,
                key_version  INTEGER NOT NULL,
                wrapped_key  BLOB NOT NULL,
                nonce        BLOB NOT NULL,
                ciphertext   BLOB NOT NULL,
                size         INTEGER NOT NULL,
                actor_id     TEXT NOT NULL,
                device_id    TEXT NOT NULL,
                created_at   TEXT NOT NULL
            )
            """,
            "CREATE INDEX IF NOT EXISTS ix_item_versions_org_item_rev ON item_versions(org_id, item_id, rev)",
            "CREATE INDEX IF NOT EXISTS ix_item_versions_created_at ON item_versions(created_at)",
            """
            CREATE TABLE IF NOT EXISTS item_comments(
                id          TEXT PRIMARY KEY,
                org_id      TEXT NOT NULL,
                item_id     TEXT NOT NULL,
                author_id   TEXT NOT NULL,
                device_id   TEXT NOT NULL,
                created_at  TEXT NOT NULL,
                deleted_at  TEXT,
                ciphertext  BLOB NOT NULL
            )
            """,
            "CREATE INDEX IF NOT EXISTS ix_item_comments_org_item_created ON item_comments(org_id, item_id, created_at)",
            """
            CREATE TABLE IF NOT EXISTS push_subscriptions(
                account_id  TEXT NOT NULL,
                device_id   TEXT NOT NULL,
                provider    TEXT NOT NULL,
                platform    TEXT NOT NULL,
                token       TEXT NOT NULL,
                created_at  TEXT NOT NULL,
                updated_at  TEXT NOT NULL,
                PRIMARY KEY (account_id, device_id)
            )
            """,
            "CREATE INDEX IF NOT EXISTS ix_push_subscriptions_device_id ON push_subscriptions(device_id)",
            "ALTER TABLE item_acl ADD COLUMN can_read INTEGER NOT NULL DEFAULT 1",
        ];

        foreach (var sql in statements)
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(sql, ct);
            }
            catch (Exception e)
            {
                // 列已存在时 SQLite 报 duplicate column；忽略即可
                logger?.LogDebug(e, "SQLite 升级语句跳过：{Sql}", sql.Split('\n')[0]);
            }
        }
    }
}
