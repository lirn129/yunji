using Knot.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Knot.Data;

/// <summary>
/// 设计时工厂（dotnet ef）。默认走 PostgreSQL 生成迁移；
/// 可用环境变量 KNOT_PROVIDER=sqlite 生成 SQLite 迁移（当前 SQLite 用 EnsureCreated）。
/// </summary>
public sealed class KnotDbContextFactory : IDesignTimeDbContextFactory<KnotDbContext>
{
    public KnotDbContext CreateDbContext(string[] args)
    {
        var provider = Environment.GetEnvironmentVariable("KNOT_PROVIDER") ?? "postgres";
        var connection = Environment.GetEnvironmentVariable("KNOT_CONNECTION")
                         ?? "Host=localhost;Port=5432;Database=knot_design;Username=postgres;Password=postgres";

        var builder = new DbContextOptionsBuilder<KnotDbContext>();
        if (provider.Equals("postgres", StringComparison.OrdinalIgnoreCase))
            builder.UseNpgsql(connection);
        else
            builder.UseSqlite(connection);

        return new KnotDbContext(builder.Options);
    }
}
