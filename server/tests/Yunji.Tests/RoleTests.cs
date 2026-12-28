using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class RoleTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(string OrgId, HttpClient Owner, TestIdentity OwnerId, HttpClient Member, TestIdentity MemberId)> SetupAsync()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "角色测试" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;

        var secret = RandomNumberGenerator.GetBytes(16);
        await ownerHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new
        {
            inviteId = Guid.NewGuid().ToString(),
            secretHash = Convert.ToBase64String(SHA256.HashData(secret)),
            expiresInHours = 1,
            maxUses = 1,
        });

        var member = new TestIdentity();
        var memberHttp = await member.LoginAsync(factory);
        await memberHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/join", new { secret = Base58.Encode(secret) });

        return (orgId, ownerHttp, owner, memberHttp, member);
    }

    private static async Task<string> RoleOfAsync(HttpClient http, string orgId, string accountId)
    {
        var detail = await http.GetAsync($"/v1/orgs/{orgId}");
        using var doc = await detail.ReadJsonAsync();
        return doc.RootElement.GetProperty("members").EnumerateArray()
            .First(m => m.GetProperty("accountId").GetString() == accountId)
            .GetProperty("role").GetString()!;
    }

    [Fact]
    public async Task Owner_CanPromoteMemberToAdmin()
    {
        var (orgId, ownerHttp, _, memberHttp, memberId) = await SetupAsync();

        var promote = await ownerHttp.PatchAsJsonAsync($"/v1/orgs/{orgId}/members/{memberId.AccountId}",
            new { role = "admin" });
        Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        Assert.Equal("admin", await RoleOfAsync(memberHttp, orgId, memberId.AccountId));

        // 升为管理员后可以创建邀请
        var invite = await memberHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new
        {
            inviteId = Guid.NewGuid().ToString(),
            secretHash = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            expiresInHours = 1,
            maxUses = 1,
        });
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
    }

    [Fact]
    public async Task Member_CannotPromoteOthers()
    {
        var (orgId, ownerHttp, ownerId, memberHttp, _) = await SetupAsync();

        var attempt = await memberHttp.PatchAsJsonAsync($"/v1/orgs/{orgId}/members/{ownerId.AccountId}",
            new { role = "member" });
        Assert.Equal(HttpStatusCode.Forbidden, attempt.StatusCode);

        var invite = await memberHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new
        {
            inviteId = Guid.NewGuid().ToString(),
            secretHash = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            expiresInHours = 1,
            maxUses = 1,
        });
        Assert.Equal(HttpStatusCode.Forbidden, invite.StatusCode);
    }

    [Fact]
    public async Task Admin_CannotRemoveAnotherAdmin_ButOwnerCan()
    {
        var (orgId, ownerHttp, _, memberHttp, memberId) = await SetupAsync();

        // 再拉一个人进来，并提升为管理员
        var secret = RandomNumberGenerator.GetBytes(16);
        await ownerHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new
        {
            inviteId = Guid.NewGuid().ToString(),
            secretHash = Convert.ToBase64String(SHA256.HashData(secret)),
            expiresInHours = 1,
            maxUses = 1,
        });
        var second = new TestIdentity();
        var secondHttp = await second.LoginAsync(factory);
        await secondHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/join", new { secret = Base58.Encode(secret) });

        var promoteFirst = await ownerHttp.PatchAsJsonAsync($"/v1/orgs/{orgId}/members/{memberId.AccountId}", new { role = "admin" });
        Assert.Equal(HttpStatusCode.OK, promoteFirst.StatusCode);
        var promoteSecond = await ownerHttp.PatchAsJsonAsync($"/v1/orgs/{orgId}/members/{second.AccountId}", new { role = "admin" });
        Assert.Equal(HttpStatusCode.OK, promoteSecond.StatusCode);

        var byAdmin = await memberHttp.DeleteAsync($"/v1/orgs/{orgId}/members/{second.AccountId}");
        Assert.Equal(HttpStatusCode.Forbidden, byAdmin.StatusCode);

        var byOwner = await ownerHttp.DeleteAsync($"/v1/orgs/{orgId}/members/{second.AccountId}");
        Assert.Equal(HttpStatusCode.NoContent, byOwner.StatusCode);
    }

    [Fact]
    public async Task CannotChangeOwnerRole()
    {
        var (orgId, ownerHttp, ownerId, _, _) = await SetupAsync();
        var change = await ownerHttp.PatchAsJsonAsync($"/v1/orgs/{orgId}/members/{ownerId.AccountId}",
            new { role = "member" });
        Assert.Equal(HttpStatusCode.BadRequest, change.StatusCode);
    }

    [Fact]
    public async Task RejectsInvalidRole()
    {
        var (orgId, ownerHttp, _, _, memberId) = await SetupAsync();
        var change = await ownerHttp.PatchAsJsonAsync($"/v1/orgs/{orgId}/members/{memberId.AccountId}",
            new { role = "owner" });
        Assert.Equal(HttpStatusCode.BadRequest, change.StatusCode);
    }
}
