using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class AuditChainTests(ApiFactory factory) : IClassFixture<ApiFactory>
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
    public async Task AuditEntries_FormVerifiableHashChain()
    {
        var me = new TestIdentity();
        var http = await me.LoginAsync(factory);
        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "审计链" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;

        var itemId = Guid.NewGuid().ToString();
        await http.PutJsonAsync($"/v1/orgs/{orgId}/items/{itemId}", Body(), 0);

        for (var i = 0; i < 3; i += 1)
        {
            var text = Convert.ToBase64String(Encoding.UTF8.GetBytes($"audit-{i}-0123456789"));
            var res = await http.PostAsJsonAsync($"/v1/orgs/{orgId}/items/{itemId}/audit", new
            {
                id = Guid.NewGuid().ToString(),
                ciphertext = text,
            });
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }

        var list = await http.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/audit");
        using var listDoc = await list.ReadJsonAsync();
        var rows = listDoc.RootElement.EnumerateArray()
            .OrderBy(r => r.GetProperty("seq").GetInt64())
            .ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(new long[] { 1, 2, 3 }, rows.Select(r => r.GetProperty("seq").GetInt64()));

        string prev = string.Empty;
        foreach (var row in rows)
        {
            var canonical = AuditChain.Canonical(
                orgId,
                itemId,
                row.GetProperty("seq").GetInt64(),
                prev,
                row.GetProperty("id").GetString()!,
                row.GetProperty("actorId").GetString()!,
                row.GetProperty("deviceId").GetString()!,
                row.GetProperty("createdAtMs").GetInt64(),
                row.GetProperty("ciphertext").GetString()!);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
            Assert.Equal(hash, row.GetProperty("hash").GetString());
            Assert.Equal(prev, row.GetProperty("prevHash").GetString());
            prev = hash;
        }
    }

    [Fact]
    public async Task AuditPost_IsIdempotentById()
    {
        var me = new TestIdentity();
        var http = await me.LoginAsync(factory);
        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "审计幂等" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;

        var itemId = Guid.NewGuid().ToString();
        await http.PutJsonAsync($"/v1/orgs/{orgId}/items/{itemId}", Body(), 0);

        var id = Guid.NewGuid().ToString();
        var payload = new { id, ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("dup-0123456789")) };
        var first = await http.PostAsJsonAsync($"/v1/orgs/{orgId}/items/{itemId}/audit", payload);
        var second = await http.PostAsJsonAsync($"/v1/orgs/{orgId}/items/{itemId}/audit", payload);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var list = await http.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/audit");
        using var listDoc = await list.ReadJsonAsync();
        Assert.Single(listDoc.RootElement.EnumerateArray());
    }
}
