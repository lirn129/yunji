using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Yunji.Tests;

public class IdentityRotationTests(ApiFactory factory) : IClassFixture<ApiFactory>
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
    public async Task RotateIdentity_MovesOrgsAndDisablesOldIdentity()
    {
        var oldId = new TestIdentity();
        var oldHttp = await oldId.LoginAsync(factory);

        var create = await oldHttp.PostAsJsonAsync("/v1/orgs", new { name = "身份轮换" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;
        var itemId = Guid.NewGuid().ToString();
        await oldHttp.PutJsonAsync($"/v1/orgs/{orgId}/items/{itemId}", Body(), 0);
        var auditId = Guid.NewGuid().ToString();
        var audit = await oldHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/items/{itemId}/audit", new
        {
            id = auditId,
            ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("audit-record-0123456789")),
        });
        audit.EnsureSuccessStatusCode();
        var commentId = Guid.NewGuid().ToString();
        var comment = await oldHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/items/{itemId}/comments", new
        {
            id = commentId,
            ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("comment-body-0123456789")),
        });
        comment.EnsureSuccessStatusCode();

        var next = new TestIdentity();
        var message = $"yunji-identity-v1\n{oldId.AccountId}\n{next.AccountId}";
        var proof = Convert.ToBase64String(CryptoTests.Sign(next.Keys.SignSeed, Encoding.UTF8.GetBytes(message)));

        var rotate = await oldHttp.PostAsJsonAsync("/v1/me/rotate-identity", new
        {
            newAccountId = next.AccountId,
            newSignPublicKey = Convert.ToBase64String(next.Keys.SignPublicKey),
            newEncPublicKey = Convert.ToBase64String(next.Keys.EncPublicKey),
            proof,
        });
        var rotateBody = await rotate.Content.ReadAsStringAsync();
        Assert.True(rotate.StatusCode == HttpStatusCode.OK, $"{(int)rotate.StatusCode}: {rotateBody}");

        // 旧身份不能再登录
        var oldRetry = factory.Anonymous();
        var challenge = await oldRetry.PostAsJsonAsync("/v1/auth/challenge", new { accountId = oldId.AccountId });
        Assert.Equal(HttpStatusCode.Forbidden, challenge.StatusCode);

        // 旧令牌仍能认证，但已不是任何组织的成员
        var oldOrgs = await oldHttp.GetAsync("/v1/orgs");
        using var oldOrgsDoc = await oldOrgs.ReadJsonAsync();
        Assert.Empty(oldOrgsDoc.RootElement.EnumerateArray());
        var oldOrg = await oldHttp.GetAsync($"/v1/orgs/{orgId}");
        Assert.Equal(HttpStatusCode.Forbidden, oldOrg.StatusCode);

        // 新身份接管组织与条目
        var newHttp = await next.LoginAsync(factory);
        var newOrgs = await newHttp.GetAsync("/v1/orgs");
        using var newOrgsDoc = await newOrgs.ReadJsonAsync();
        var list = newOrgsDoc.RootElement.EnumerateArray().ToList();
        Assert.Single(list);
        Assert.Equal(orgId, list[0].GetProperty("id").GetString());
        Assert.Equal("owner", list[0].GetProperty("role").GetString());

        var detail = await newHttp.GetAsync($"/v1/orgs/{orgId}");
        using var detailDoc = await detail.ReadJsonAsync();
        var members = detailDoc.RootElement.GetProperty("members").EnumerateArray().ToList();
        Assert.Single(members);
        Assert.Equal(next.AccountId, members[0].GetProperty("accountId").GetString());

        var item = await newHttp.GetAsync($"/v1/orgs/{orgId}/items/{itemId}");
        Assert.Equal(HttpStatusCode.OK, item.StatusCode);
        using var itemDoc = await item.ReadJsonAsync();
        Assert.Equal(next.AccountId, itemDoc.RootElement.GetProperty("createdBy").GetString());
        Assert.Equal(next.AccountId, itemDoc.RootElement.GetProperty("updatedBy").GetString());

        // 审计、评论、版本快照的作者也随身份迁移，成员仍保留创建者归属
        var audits = await newHttp.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/audit");
        using var auditsDoc = await audits.ReadJsonAsync();
        Assert.Equal(next.AccountId, auditsDoc.RootElement.EnumerateArray().First().GetProperty("actorId").GetString());
        var comments = await newHttp.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/comments");
        using var commentsDoc = await comments.ReadJsonAsync();
        Assert.Equal(next.AccountId, commentsDoc.RootElement.EnumerateArray().First().GetProperty("authorId").GetString());
        var versions = await newHttp.GetAsync($"/v1/orgs/{orgId}/items/{itemId}/versions");
        using var versionsDoc = await versions.ReadJsonAsync();
        Assert.All(versionsDoc.RootElement.EnumerateArray(), v =>
            Assert.Equal(next.AccountId, v.GetProperty("actorId").GetString()));

        // 不能把身份轮换到已存在的账号
        var other = new TestIdentity();
        var otherHttp = await other.LoginAsync(factory);
        var dupMessage = $"yunji-identity-v1\n{next.AccountId}\n{other.AccountId}";
        var dupProof = Convert.ToBase64String(CryptoTests.Sign(other.Keys.SignSeed, Encoding.UTF8.GetBytes(dupMessage)));
        var dup = await newHttp.PostAsJsonAsync("/v1/me/rotate-identity", new
        {
            newAccountId = other.AccountId,
            newSignPublicKey = Convert.ToBase64String(other.Keys.SignPublicKey),
            newEncPublicKey = Convert.ToBase64String(other.Keys.EncPublicKey),
            proof = dupProof,
        });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
    }

    [Fact]
    public async Task RotateIdentity_RejectsBadProof()
    {
        var me = new TestIdentity();
        var http = await me.LoginAsync(factory);
        var other = new TestIdentity();

        var res = await http.PostAsJsonAsync("/v1/me/rotate-identity", new
        {
            newAccountId = other.AccountId,
            newSignPublicKey = Convert.ToBase64String(other.Keys.SignPublicKey),
            newEncPublicKey = Convert.ToBase64String(other.Keys.EncPublicKey),
            proof = Convert.ToBase64String(CryptoTests.Sign(me.Keys.SignSeed, Encoding.UTF8.GetBytes("wrong-message"))),
        });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }
}
