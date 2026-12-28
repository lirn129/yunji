using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class PresenceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Ctx(string OrgId, HttpClient Owner, TestIdentity OwnerId, HttpClient Member, TestIdentity MemberId);

    private async Task<Ctx> SetupAsync()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "在线测试" });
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

        return new Ctx(orgId, ownerHttp, owner, memberHttp, member);
    }

    [Fact]
    public async Task Presence_ShowsOtherMemberEditingItem()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();

        var touch = await ctx.Member.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/presence", new { itemId });
        Assert.Equal(HttpStatusCode.OK, touch.StatusCode);

        var list = await ctx.Owner.GetAsync($"/v1/orgs/{ctx.OrgId}/presence");
        using var doc = await list.ReadJsonAsync();
        var rows = doc.RootElement.EnumerateArray().ToList();
        Assert.Contains(rows, r => r.GetProperty("accountId").GetString() == ctx.MemberId.AccountId
            && r.GetProperty("itemId").GetString() == itemId);

        // 离开条目
        await ctx.Member.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/presence", new { itemId = (string?)null });
        var after = await ctx.Owner.GetAsync($"/v1/orgs/{ctx.OrgId}/presence");
        using var afterDoc = await after.ReadJsonAsync();
        var afterRows = afterDoc.RootElement.EnumerateArray().ToList();
        Assert.Contains(afterRows, r => r.GetProperty("accountId").GetString() == ctx.MemberId.AccountId
            && r.GetProperty("itemId").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Presence_RequiresMembership()
    {
        var ctx = await SetupAsync();
        var stranger = new TestIdentity();
        var strangerHttp = await stranger.LoginAsync(factory);
        var res = await strangerHttp.GetAsync($"/v1/orgs/{ctx.OrgId}/presence");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}
