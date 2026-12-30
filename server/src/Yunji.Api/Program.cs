using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Yunji.Api;
using Yunji.Api.Endpoints;
using Yunji.Api.Infrastructure;
using Yunji.Api.Security;
using Yunji.Api.Services;
using Yunji.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

using var bootLoggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole());
var bootLogger = bootLoggerFactory.CreateLogger("Yunji");
var options = YunjiOptions.FromConfiguration(builder.Configuration, bootLogger);
builder.Services.AddSingleton(options);

builder.Services.AddDbContext<YunjiDbContext>(o =>
{
    if (options.Provider == "postgres")
        o.UseNpgsql(options.ConnectionString);
    else
        o.UseSqlite(options.ConnectionString);
});

builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<ChangeHub>();
builder.Services.AddSingleton<PresenceService>();
builder.Services.AddHostedService<CleanupService>();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

var signingKey = new SymmetricSecurityKey(Convert.FromBase64String(options.JwtSecret));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = options.JwtIssuer,
            ValidateAudience = false,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            IssuerSigningKey = signingKey,
            NameClaimType = "sub",
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .AllowAnyOrigin()
    .AllowAnyHeader()
    .AllowAnyMethod()
    .WithExposedHeaders("ETag", "X-Recommend-Key-Rotation")));

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = options.AuthRequestsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
});

builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = options.MaxBlobBytes + 4096);

var app = builder.Build();

// --drop-db：开发用，强制删除数据库。
if (args.Contains("--drop-db"))
{
    await DbBootstrap.DropAsync(options, app.Logger);
    return;
}

// --init-db：创建数据库（PG）并应用迁移后退出，用于首次部署。
if (args.Contains("--init-db"))
{
    await DbBootstrap.InitializeAsync(options, app.Logger);
    return;
}

app.UseExceptionHandler();
if (app.Environment.IsDevelopment()) app.MapOpenApi();
app.UseForwardedHeaders();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", async (YunjiDbContext db) =>
{
    var ok = await db.Database.CanConnectAsync();
    return Results.Json(new { status = ok ? "ok" : "degraded", db = options.Provider, version = "0.2.2" },
        statusCode: ok ? 200 : 503);
});

var v1 = app.MapGroup("/v1");
v1.MapAuthEndpoints();
v1.MapPushEndpoints();
v1.MapOrgEndpoints();
v1.MapOrgRotationEndpoints();
v1.MapActivityEndpoints();
v1.MapCommentEndpoints();
v1.MapPresenceEndpoints();
v1.MapItemEndpoints();
v1.MapItemPolicyEndpoints();
v1.MapBlobEndpoints();
v1.MapEventEndpoints();

if (options.Provider == "sqlite")
{
    var dataSource = new SqliteConnectionStringBuilder(options.ConnectionString).DataSource;
    if (!string.IsNullOrWhiteSpace(dataSource))
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dataSource))!);
}

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<YunjiDbContext>();
    await DbInitializer.InitializeAsync(db, app.Logger);
}

app.Run();

public partial class Program;
