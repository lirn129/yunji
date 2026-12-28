using Yunji.Api;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Yunji.Api;

public static class DbBootstrap
{
    /// <summary>
    /// 首次部署用：连接管理库创建目标数据库（若不存在），随后应用迁移。
    /// 管理库默认为 Yunji:AdminDatabase 指定的库（不存在则报错提示）。
    /// </summary>
    public static async Task InitializeAsync(YunjiOptions options, ILogger logger, CancellationToken ct = default)
    {
        if (options.Provider == "postgres")
            await EnsurePostgresDatabaseAsync(options, logger, ct);

        var dbOptions = new DbContextOptionsBuilder<YunjiDbContext>();
        if (options.Provider == "postgres")
            dbOptions.UseNpgsql(options.ConnectionString);
        else
            dbOptions.UseSqlite(options.ConnectionString);

        await using var db = new YunjiDbContext(dbOptions.Options);
        await DbInitializer.InitializeAsync(db, logger, ct);
        logger.LogInformation("数据库初始化完成（{Provider}）", options.Provider);
    }

    /// <summary>开发用：强制删除目标数据库（含连接），便于重建。</summary>
    public static async Task DropAsync(YunjiOptions options, ILogger logger, CancellationToken ct = default)
    {
        if (options.Provider != "postgres") return;
        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString);
        var target = builder.Database;
        builder.Database = string.IsNullOrWhiteSpace(options.AdminDatabase) ? "postgres" : options.AdminDatabase;

        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{target.Replace("\"", "\"\"")}\" WITH (FORCE)", admin);
        await cmd.ExecuteNonQueryAsync(ct);
        logger.LogWarning("数据库 {Db} 已删除", target);
    }

    private static async Task EnsurePostgresDatabaseAsync(YunjiOptions options, ILogger logger, CancellationToken ct)
    {
        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString);
        var target = builder.Database;
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("PostgreSQL 连接串缺少 Database");

        try
        {
            await using var probe = new NpgsqlConnection(options.ConnectionString);
            await probe.OpenAsync(ct);
            logger.LogInformation("数据库 {Db} 已存在", target);
            return;
        }
        catch (PostgresException e) when (e.SqlState == "3D000")
        {
            logger.LogInformation("数据库 {Db} 不存在，尝试创建", target);
        }

        var adminDb = string.IsNullOrWhiteSpace(options.AdminDatabase) ? "postgres" : options.AdminDatabase;
        builder.Database = adminDb;
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await admin.OpenAsync(ct);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"无法连接管理库 {adminDb}，请设置 Yunji:AdminDatabase（例如 lirn）：{e.Message}", e);
        }

        var escaped = target.Replace("\"", "\"\"");
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{escaped}\"", admin);
        await cmd.ExecuteNonQueryAsync(ct);
        logger.LogInformation("数据库 {Db} 创建成功", target);
    }
}
