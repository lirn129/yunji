using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class OrgAndSyncTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record OrgContext(string OrgId, HttpClient OwnerHttp, TestIdentity Owner, TestIdentity Member, HttpClient MemberHttp);

    private async Task<OrgContext> CreateOrgWithMemberAsync()
    {
        var owner = new TestIdentity { DeviceName = "owner-mac", Platform = "macos" };
        var ownerHttp = await owner.LoginAsync(factory);

        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "家庭" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;

        var secret = RandomNumberGenerator.GetBytes(16);
        var invite = await ownerHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new
        {
            inviteId = Guid.NewGuid().ToString(),
            secretHash = Convert.ToBase64String(SHA256.HashData(secret)),
            expiresInHours = 72,
            maxUses = 1,
            label = "给老婆",
        });
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);

        var member = new TestIdentity { DeviceName = "pixel-9", Platform = "android" };
        var memberHttp = await member.LoginAsync(factory);
        var join = await memberHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/join", new { secret = Base58.Encode(secret) });
        Assert.Equal(HttpStatusCode.Created, join.StatusCode);

        return new OrgContext(orgId, ownerHttp, owner, member, memberHttp);
    }

    [Fact]
    public async Task Invite_IsSingleUse()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "单次邀请" });
        using var created = await create.ReadJsonAsync();
        var orgId = created.RootElement.GetProperty("id").GetString()!;

        var secret = RandomNumberGenerator.GetBytes(16);
        await ownerHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new
        {
            inviteId = Guid.NewGuid().ToString(),
            secretHash = Convert.ToBase64String(SHA256.HashData(secret)),
            maxUses = 1,
            expiresInHours = 1,
        });

        var first = new TestIdentity();
        var firstHttp = await first.LoginAsync(factory);
        var ok = await firstHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/join", new { secret = Base58.Encode(secret) });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);

        var second = new TestIdentity();
        var secondHttp = await second.LoginAsync(factory);
        var fail = await secondHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/join", new { secret = Base58.Encode(secret) });
        Assert.Equal(HttpStatusCode.Conflict, fail.StatusCode);
    }

    [Fact]
    public async Task OrgDetail_ListsBothMembers()
    {
        var ctx = await CreateOrgWithMemberAsync();

        var detail = await ctx.MemberHttp.GetAsync($"/v1/orgs/{ctx.OrgId}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);

        using var doc = await detail.ReadJsonAsync();
        Assert.Equal("member", doc.RootElement.GetProperty("role").GetString());

        var members = doc.RootElement.GetProperty("members").EnumerateArray().ToList();
        Assert.Equal(2, members.Count);
        Assert.Contains(members, m => m.GetProperty("accountId").GetString() == ctx.Owner.AccountId
                                      && m.GetProperty("role").GetString() == "owner");
        Assert.Contains(members, m => m.GetProperty("accountId").GetString() == ctx.Member.AccountId);
    }

    [Fact]
    public async Task NonMember_CannotReadChanges()
    {
        var ctx = await CreateOrgWithMemberAsync();
        var stranger = new TestIdentity();
        var strangerHttp = await stranger.LoginAsync(factory);

        var changes = await strangerHttp.GetAsync($"/v1/orgs/{ctx.OrgId}/changes?cursor=0");
        Assert.Equal(HttpStatusCode.Forbidden, changes.StatusCode);
    }

    [Fact]
    public async Task Item_Lifecycle_PutPullConflictDelete()
    {
        var ctx = await CreateOrgWithMemberAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";

        // 新建
        var create = await ctx.OwnerHttp.PutJsonAsync(url, HttpExtensions.BlobBody("v1-0123456789abc"), 0);
        Assert.True(create.IsSuccessStatusCode, await create.Content.ReadAsStringAsync());
        using var created = await create.ReadJsonAsync();
        var rev1 = created.RootElement.GetProperty("rev").GetInt64();
        Assert.True(rev1 > 0);

        // 成员拉取
        var pull = await ctx.MemberHttp.GetAsync($"/v1/orgs/{ctx.OrgId}/changes?cursor=0");
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        using var pulled = await pull.ReadJsonAsync();
        var items = pulled.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(items);
        Assert.Equal(itemId, items[0].GetProperty("itemId").GetString());
        Assert.Equal("note", items[0].GetProperty("type").GetString());
        Assert.Equal("v1-0123456789abc", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(items[0].GetProperty("ciphertext").GetString()!)));
        Assert.Equal(rev1, pulled.RootElement.GetProperty("nextCursor").GetInt64());

        // 过期 rev 冲突
        var conflict = await ctx.OwnerHttp.PutJsonAsync(url, HttpExtensions.BlobBody("v2-stale-0123456789"), 0);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var conflictDoc = await conflict.ReadJsonAsync();
        Assert.Equal(rev1, conflictDoc.RootElement.GetProperty("error").GetProperty("details").GetProperty("currentRev").GetInt64());

        // 正确 rev 更新
        var update = await ctx.OwnerHttp.PutJsonAsync(url, HttpExtensions.BlobBody("v2-0123456789abc"), rev1);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        using var updated = await update.ReadJsonAsync();
        var rev2 = updated.RootElement.GetProperty("rev").GetInt64();
        Assert.True(rev2 > rev1);

        // 增量拉取（下一设备视角）
        var incremental = await ctx.MemberHttp.GetAsync($"/v1/orgs/{ctx.OrgId}/changes?cursor={rev1}");
        using var incDoc = await incremental.ReadJsonAsync();
        var incItems = incDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(incItems);
        Assert.Equal(rev2, incItems[0].GetProperty("rev").GetInt64());

        // 删除写墓碑
        var delete = await ctx.OwnerHttp.DeleteAsync(url, rev2);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        using var deleted = await delete.ReadJsonAsync();
        var rev3 = deleted.RootElement.GetProperty("rev").GetInt64();

        var afterDelete = await ctx.MemberHttp.GetAsync($"/v1/orgs/{ctx.OrgId}/changes?cursor={rev2}");
        using var delDoc = await afterDelete.ReadJsonAsync();
        var delItems = delDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(delItems);
        Assert.True(delItems[0].GetProperty("deleted").GetBoolean());
        Assert.Equal(rev3, delItems[0].GetProperty("rev").GetInt64());
    }

    [Fact]
    public async Task Put_IsIdempotent_WithIdempotencyKey()
    {
        var ctx = await CreateOrgWithMemberAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        var key = Guid.NewGuid().ToString();

        var first = await ctx.OwnerHttp.PutJsonAsync(url, HttpExtensions.BlobBody("once-0123456789abc"), 0, key);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstDoc = await first.ReadJsonAsync();
        var rev = firstDoc.RootElement.GetProperty("rev").GetInt64();

        var replay = await ctx.OwnerHttp.PutJsonAsync(url, HttpExtensions.BlobBody("different"), 0, key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        using var replayDoc = await replay.ReadJsonAsync();
        Assert.Equal(rev, replayDoc.RootElement.GetProperty("rev").GetInt64());

        var pull = await ctx.OwnerHttp.GetAsync($"/v1/orgs/{ctx.OrgId}/changes?cursor=0");
        using var doc = await pull.ReadJsonAsync();
        var only = doc.RootElement.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("once-0123456789abc", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(only.GetProperty("ciphertext").GetString()!)));
    }

    [Fact]
    public async Task Batch_ReportsPerItemResult()
    {
        var ctx = await CreateOrgWithMemberAsync();

        var response = await ctx.OwnerHttp.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/items/batch", new
        {
            ops = new object[]
            {
                new { itemId = Guid.NewGuid().ToString(), ifMatch = 0, type = "note", deleted = false, keyVersion = 1,
                      wrappedKey = Convert.ToBase64String(new byte[60]), nonce = Convert.ToBase64String(new byte[12]),
                      ciphertext = Convert.ToBase64String("aaaaaaaaaaaaaaaaaaaa"u8.ToArray()) },
                new { itemId = Guid.NewGuid().ToString(), ifMatch = 5, type = "todo", deleted = false, keyVersion = 1,
                      wrappedKey = Convert.ToBase64String(new byte[60]), nonce = Convert.ToBase64String(new byte[12]),
                      ciphertext = Convert.ToBase64String("bbbbbbbbbbbbbbbbbbbb"u8.ToArray()) },
            },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await response.ReadJsonAsync();
        var results = doc.RootElement.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(2, results.Count);
        Assert.True(results[0].GetProperty("ok").GetBoolean());
        Assert.False(results[1].GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task RemoveMember_ThenAccessDenied()
    {
        var ctx = await CreateOrgWithMemberAsync();

        var remove = await ctx.OwnerHttp.DeleteAsync($"/v1/orgs/{ctx.OrgId}/members/{ctx.Member.AccountId}");
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        Assert.Equal("true", remove.Headers.GetValues("X-Recommend-Key-Rotation").Single());

        var changes = await ctx.MemberHttp.GetAsync($"/v1/orgs/{ctx.OrgId}/changes?cursor=0");
        Assert.Equal(HttpStatusCode.Forbidden, changes.StatusCode);
    }
}
