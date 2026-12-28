using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Yunji.Tests;

public class KeyringTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Keyring_RoundTripsOpaqueBlob()
    {
        var owner = new TestIdentity();
        var http = await owner.LoginAsync(factory);

        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "密钥环" });
        using var orgDoc = await create.ReadJsonAsync();
        var orgId = orgDoc.RootElement.GetProperty("id").GetString()!;

        // 客户端会用身份公钥封装 OMK；服务端只做搬运，不解析内容
        var blob = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32 + 12 + 32 + 16));
        var put = await http.PutAsJsonAsync($"/v1/me/keyring/{orgId}", new { wrapped = blob });
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);

        var get = await http.GetAsync("/v1/me/keyring");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = await get.ReadJsonAsync();
        var entry = doc.RootElement.EnumerateArray().Single(e => e.GetProperty("orgId").GetString() == orgId);
        Assert.Equal(blob, entry.GetProperty("wrapped").GetString());
    }

    [Fact]
    public async Task Keyring_RejectsNonMember()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "私有组织" });
        using var orgDoc = await create.ReadJsonAsync();
        var orgId = orgDoc.RootElement.GetProperty("id").GetString()!;

        var stranger = new TestIdentity();
        var strangerHttp = await stranger.LoginAsync(factory);
        var put = await strangerHttp.PutAsJsonAsync($"/v1/me/keyring/{orgId}",
            new { wrapped = Convert.ToBase64String(new byte[60]) });

        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
    }
}
