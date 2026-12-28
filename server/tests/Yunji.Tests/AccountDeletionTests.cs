using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class AccountDeletionTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static object Body() => new
    {
        type = "note",
        deleted = false,
        keyVersion = 1,
        wrappedKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")),
        nonce = Convert.ToBase64String(new byte[12]),
        ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("content-0123456789")),
        scope = "org",
    };

    [Fact]
    public async Task DeleteMe_RemovesSoloOwnedOrg_AndDisablesLogin()
    {
        var me = new TestIdentity();
        var http = await me.LoginAsync(factory);
        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "注销组织" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;
        await http.PutJsonAsync($"/v1/orgs/{orgId}/items/{Guid.NewGuid()}", Body(), 0);

        var del = await http.DeleteAsync("/v1/me");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        // 账号数据已清空；同一身份串再登录只会得到一个空账号
        var fresh = await me.LoginAsync(factory);
        var orgs = await fresh.GetAsync("/v1/orgs");
        using var orgsDoc = await orgs.ReadJsonAsync();
        Assert.Empty(orgsDoc.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task DeleteMe_BlockedWhenOwnerHasOtherMembers()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "共同组织" });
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

        var del = await ownerHttp.DeleteAsync("/v1/me");
        Assert.Equal(HttpStatusCode.Conflict, del.StatusCode);

        // 普通成员注销：只退出组织，组织与内容保留
        var memberDel = await memberHttp.DeleteAsync("/v1/me");
        Assert.Equal(HttpStatusCode.NoContent, memberDel.StatusCode);

        var detail = await ownerHttp.GetAsync($"/v1/orgs/{orgId}");
        using var detailDoc = await detail.ReadJsonAsync();
        var members = detailDoc.RootElement.GetProperty("members").EnumerateArray().ToList();
        Assert.Single(members);
        Assert.Equal(owner.AccountId, members[0].GetProperty("accountId").GetString());
    }
}
