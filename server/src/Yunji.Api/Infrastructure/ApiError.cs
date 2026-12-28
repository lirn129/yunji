using System.Security.Claims;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Infrastructure;

public static class ApiError
{
    public static IResult Create(int status, string code, string message, object? details = null)
        => Results.Json(new { error = new { code, message, details } }, statusCode: status);

    public static IResult BadRequest(string message, object? details = null)
        => Create(400, "invalid_request", message, details);

    public static IResult Unauthorized(string message = "未登录或令牌已过期")
        => Create(401, "unauthorized", message);

    public static IResult Forbidden(string message = "无权访问")
        => Create(403, "forbidden", message);

    public static IResult NotFound(string message = "资源不存在")
        => Create(404, "not_found", message);

    public static IResult Conflict(string message, object? details = null)
        => Create(409, "conflict", message, details);
}

public static class ClaimsExtensions
{
    public static string AccountId(this ClaimsPrincipal user)
        => user.FindFirstValue("sub") ?? throw new InvalidOperationException("缺少 sub 声明");

    public static string DeviceId(this ClaimsPrincipal user)
        => user.FindFirstValue("dev") ?? string.Empty;
}

public static class MembershipExtensions
{
    public static Task<OrgMember?> FindMembershipAsync(this YunjiDbContext db, string orgId, string accountId)
        => db.OrgMembers.FirstOrDefaultAsync(m => m.OrgId == orgId && m.AccountId == accountId && m.RemovedAt == null);

    /// <summary>返回成员；非成员返回 null。</summary>
    public static async Task<OrgMember?> RequireMemberAsync(this YunjiDbContext db, string orgId, string accountId)
        => await db.FindMembershipAsync(orgId, accountId);

    public static async Task<Organization?> RequireOrgAsync(this YunjiDbContext db, string orgId)
        => await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId && o.DeletedAt == null);
}
