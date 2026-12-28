using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Yunji.Tests;

public class ActivityTests(ApiFactory factory) : IClassFixture<ApiFactory>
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
    public async Task Activity_AggregatesOnlyMyOrgs()
    {
        var me = new TestIdentity();
        var http = await me.LoginAsync(factory);
        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "动态组织" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;
        var itemId = Guid.NewGuid().ToString();
        await http.PutJsonAsync($"/v1/orgs/{orgId}/items/{itemId}", Body(), 0);
        await http.PostAsJsonAsync($"/v1/orgs/{orgId}/items/{itemId}/audit", new
        {
            id = Guid.NewGuid().ToString(),
            ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("audit-0123456789")),
        });

        var activity = await http.GetAsync("/v1/activity");
        Assert.Equal(HttpStatusCode.OK, activity.StatusCode);
        using var doc = await activity.ReadJsonAsync();
        var rows = doc.RootElement.EnumerateArray().ToList();
        Assert.Single(rows);
        Assert.Equal(orgId, rows[0].GetProperty("orgId").GetString());
        Assert.Equal(itemId, rows[0].GetProperty("itemId").GetString());
        Assert.Equal("audit", rows[0].GetProperty("kind").GetString());
        Assert.Equal(me.AccountId, rows[0].GetProperty("actorId").GetString());

        // 无关身份看不到
        var other = new TestIdentity();
        var otherHttp = await other.LoginAsync(factory);
        var otherActivity = await otherHttp.GetAsync("/v1/activity");
        using var otherDoc = await otherActivity.ReadJsonAsync();
        Assert.Empty(otherDoc.RootElement.EnumerateArray());
    }
}
