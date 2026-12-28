using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class CommentTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Ctx(string OrgId, HttpClient Owner, TestIdentity OwnerId, HttpClient Member, TestIdentity MemberId);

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

    private async Task<Ctx> SetupAsync()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "评论测试" });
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
    public async Task Comments_RoundTrip_AndAuthorCanDelete()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        await ctx.Owner.PutJsonAsync($"/v1/orgs/{ctx.OrgId}/items/{itemId}", Body(), 0);

        var commentId = Guid.NewGuid().ToString();
        var text = Convert.ToBase64String(Encoding.UTF8.GetBytes("这个待办我来处理"));
        var posted = await ctx.Member.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/items/{itemId}/comments",
            new { id = commentId, ciphertext = text });
        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);

        var list = await ctx.Owner.GetAsync($"/v1/orgs/{ctx.OrgId}/items/{itemId}/comments");
        using var listDoc = await list.ReadJsonAsync();
        var rows = listDoc.RootElement.EnumerateArray().ToList();
        Assert.Single(rows);
        Assert.Equal(ctx.MemberId.AccountId, rows[0].GetProperty("authorId").GetString());
        Assert.Equal(text, rows[0].GetProperty("ciphertext").GetString());

        // 自己删自己的评论
        var deleted = await ctx.Member.DeleteAsync(
            $"/v1/orgs/{ctx.OrgId}/items/{itemId}/comments/{commentId}", 0);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var after = await ctx.Owner.GetAsync($"/v1/orgs/{ctx.OrgId}/items/{itemId}/comments");
        using var afterDoc = await after.ReadJsonAsync();
        var afterRows = afterDoc.RootElement.EnumerateArray().ToList();
        Assert.Single(afterRows);
        Assert.True(afterRows[0].GetProperty("deleted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, afterRows[0].GetProperty("ciphertext").ValueKind);

        // 普通成员不能删管理员的评论
        var ownerCommentId = Guid.NewGuid().ToString();
        await ctx.Owner.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/items/{itemId}/comments", new
        {
            id = ownerCommentId,
            ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("创建者发言-0123456789")),
        });
        var denied = await ctx.Member.DeleteAsync(
            $"/v1/orgs/{ctx.OrgId}/items/{itemId}/comments/{ownerCommentId}", 0);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Comments_ShowUpInActivityFeed()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        await ctx.Owner.PutJsonAsync($"/v1/orgs/{ctx.OrgId}/items/{itemId}", Body(), 0);
        await ctx.Owner.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/items/{itemId}/comments", new
        {
            id = Guid.NewGuid().ToString(),
            ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("上线前确认一下")),
        });

        var activity = await ctx.Member.GetAsync("/v1/activity");
        using var doc = await activity.ReadJsonAsync();
        var rows = doc.RootElement.EnumerateArray().ToList();
        Assert.Contains(rows, r => r.GetProperty("kind").GetString() == "comment"
            && r.GetProperty("itemId").GetString() == itemId);
    }
}
