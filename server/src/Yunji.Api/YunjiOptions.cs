namespace Yunji.Api;

public sealed class YunjiOptions
{
    public string ConnectionString { get; init; } = "Data Source=yunji.db";
    public string Provider { get; init; } = "sqlite"; // postgres | sqlite
    public string JwtSecret { get; init; } = string.Empty;
    public string JwtIssuer { get; init; } = "yunji";
    public int AccessTokenHours { get; init; } = 24;
    public int RefreshTokenDays { get; init; } = 30;
    public string BlobRoot { get; init; } = "data/blobs";
    public long MaxItemBytes { get; init; } = 1024 * 1024;
    public long MaxBlobBytes { get; init; } = 100L * 1024 * 1024;
    /// <summary>单个组织可占用的附件密文总空间，默认 5 GiB。</summary>
    public long OrgQuotaBytes { get; init; } = 5L * 1024 * 1024 * 1024;
    public string AdminDatabase { get; init; } = string.Empty;
    public int AuthRequestsPerMinute { get; init; } = 30;

    public static YunjiOptions FromConfiguration(IConfiguration config, ILogger? logger = null)
    {
        var section = config.GetSection("Yunji");
        var provider = (section["Provider"] ?? InferProvider(section["ConnectionString"])).ToLowerInvariant();
        var secret = section["JwtSecret"];

        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            logger?.LogWarning("未配置 Yunji:JwtSecret，已生成临时密钥（重启后所有令牌失效）。生产环境必须配置。");
        }

        return new YunjiOptions
        {
            ConnectionString = section["ConnectionString"] ?? "Data Source=yunji.db",
            Provider = provider,
            JwtSecret = secret,
            JwtIssuer = section["JwtIssuer"] ?? "yunji",
            AccessTokenHours = int.TryParse(section["AccessTokenHours"], out var ah) ? ah : 24,
            RefreshTokenDays = int.TryParse(section["RefreshTokenDays"], out var rd) ? rd : 30,
            BlobRoot = section["BlobRoot"] ?? "data/blobs",
            MaxItemBytes = long.TryParse(section["MaxItemBytes"], out var mi) ? mi : 1024 * 1024,
            MaxBlobBytes = long.TryParse(section["MaxBlobBytes"], out var mb) ? mb : 100L * 1024 * 1024,
            OrgQuotaBytes = long.TryParse(section["OrgQuotaBytes"], out var oq) ? oq : 5L * 1024 * 1024 * 1024,
            AdminDatabase = section["AdminDatabase"] ?? string.Empty,
            AuthRequestsPerMinute = int.TryParse(section["AuthRequestsPerMinute"], out var ar) ? ar : 30,
        };
    }

    private static string InferProvider(string? connectionString)
        => connectionString is not null && (connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase)
                                            || connectionString.Contains("Server=", StringComparison.OrdinalIgnoreCase))
            ? "postgres"
            : "sqlite";
}
