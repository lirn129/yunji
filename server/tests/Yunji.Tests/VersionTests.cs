using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Yunji.Tests;

public class VersionTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static object Body(string text, int keyVersion = 1) => new
    {
        type = "note",
        deleted = false,
        keyVersion,
        wrappedKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")),
        nonce = Convert.ToBase64String(new byte[12]),
        ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        scope = "org",
    };

    [Fact]
    public async Task Updates_ArchiveVersions_AndDetailRoundTrips()
    {
        var owner = new TestIdentity();
        var http = await owner.LoginAsync(factory);
        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "版本测试" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;

        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{orgId}/items/{itemId}";

        var first = await http.PutJsonAsync(url, Body("version-one-content"), 0);
        using var firstDoc = await first.ReadJsonAsync();
        var rev1 = firstDoc.RootElement.GetProperty("rev").GetInt64();

        var second = await http.PutJsonAsync(url, Body("version-two-content"), rev1);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var secondDoc = await second.ReadJsonAsync();
        var rev2 = secondDoc.RootElement.GetProperty("rev").GetInt64();

        var list = await http.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/versions");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var listDoc = await list.ReadJsonAsync();
        var versions = listDoc.RootElement.EnumerateArray().ToList();
        Assert.NotEmpty(versions);
        // 最新快照记录的是第二次写入前的内容
        var snapshot = versions.First(v => v.GetProperty("rev").GetInt64() == rev1);
        Assert.Equal("note", snapshot.GetProperty("type").GetString());
        Assert.False(snapshot.GetProperty("deleted").GetBoolean());

        var detail = await http.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/versions/{snapshot.GetProperty("id").GetString()}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var detailDoc = await detail.ReadJsonAsync();
        var ciphertext = Convert.FromBase64String(detailDoc.RootElement.GetProperty("ciphertext").GetString()!);
        Assert.Equal("version-one-content", Encoding.UTF8.GetString(ciphertext));

        // 恢复为最新版本：用旧快照作为新写入
        var restore = await http.PutJsonAsync(url, new
        {
            type = "note",
            deleted = false,
            keyVersion = 1,
            wrappedKey = detailDoc.RootElement.GetProperty("wrappedKey").GetString(),
            nonce = detailDoc.RootElement.GetProperty("nonce").GetString(),
            ciphertext = detailDoc.RootElement.GetProperty("ciphertext").GetString(),
            scope = "org",
        }, rev2);
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);

        var current = await http.GetAsync(url);
        using var currentDoc = await current.ReadJsonAsync();
        var currentText = Encoding.UTF8.GetString(Convert.FromBase64String(currentDoc.RootElement.GetProperty("ciphertext").GetString()!));
        Assert.Equal("version-one-content", currentText);
    }

    [Fact]
    public async Task Versions_RequireMembership()
    {
        var owner = new TestIdentity();
        var http = await owner.LoginAsync(factory);
        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "版本权限" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;

        var itemId = Guid.NewGuid().ToString();
        await http.PutJsonAsync($"/v1/orgs/{orgId}/items/{itemId}", Body("secret-content"), 0);

        var stranger = new TestIdentity();
        var strangerHttp = await stranger.LoginAsync(factory);
        var res = await strangerHttp.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/versions");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}
