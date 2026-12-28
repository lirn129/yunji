using Yunji.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Yunji.Data;

/// <summary>
/// 设计时工厂（dotnet ef）。默认走 PostgreSQL 生成迁移；
/// 可用环境变量 YUNJI_PROVIDER=sqlite 生成 SQLite 迁移（当前 SQLite 用 EnsureCreated）。
/// </summary>
public sealed class YunjiDbContextFactory : IDesignTimeDbContextFactory<YunjiDbContext>
{
    public YunjiDbContext CreateDbContext(string[] args)
    {
        var provider = Environment.GetEnvironmentVariable("YUNJI_PROVIDER") ?? "postgres";
        var connection = Environment.GetEnvironmentVariable("YUNJI_CONNECTION")
                         ?? "Host=localhost;Port=5432;Database=yunji_design;Username=postgres;Password=postgres";

        var builder = new DbContextOptionsBuilder<YunjiDbContext>();
        if (provider.Equals("postgres", StringComparison.OrdinalIgnoreCase))
            builder.UseNpgsql(connection);
        else
            builder.UseSqlite(connection);

        return new YunjiDbContext(builder.Options);
    }
}
