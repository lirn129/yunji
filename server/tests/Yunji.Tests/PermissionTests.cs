using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class PermissionTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Ctx(string OrgId, HttpClient Owner, TestIdentity OwnerId, HttpClient Member, TestIdentity MemberId);

    private async Task<Ctx> SetupAsync()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "权限测试" });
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

    private static object LockedBody(string text = "locked-0123456789") => new
    {
        type = "note",
        deleted = false,
        keyVersion = 1,
        wrappedKey = Convert.ToBase64String(BuildLockedWrap()),
        nonce = Convert.ToBase64String(new byte[12]),
        ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        scope = "org",
    };

    private static byte[] BuildLockedWrap()
    {
        var wrap = new byte[77];
        wrap[0] = 0x02;
        Random.Shared.NextBytes(wrap.AsSpan(1));
        return wrap;
    }

    private static object Body(string text = "content-0123456789") => new
    {
        type = "note",
        deleted = false,
        keyVersion = 1,
        wrappedKey = Convert.ToBase64String(new byte[60]),
        nonce = Convert.ToBase64String(new byte[12]),
        ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        scope = "org",
    };

    [Fact]
    public async Task Member_CanEdit_ButNotDelete_OthersItem()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";

        var created = await ctx.Owner.PutJsonAsync(url, Body(), 0);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var doc = await created.ReadJsonAsync();
        var rev = doc.RootElement.GetProperty("rev").GetInt64();

        // 默认：成员可编辑
        var edit = await ctx.Member.PutJsonAsync(url, Body("member-edit-0123456789"), rev);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);

        // 默认：成员不能删除（非创建者）
        var delete = await ctx.Member.DeleteAsync(url, rev + 1);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);

        // 创建者可以删除
        var ownerDelete = await ctx.Owner.DeleteAsync(url, rev + 1);
        Assert.Equal(HttpStatusCode.OK, ownerDelete.StatusCode);
    }

    [Fact]
    public async Task Acl_CanRestrictEditToSpecificUser()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        var created = await ctx.Owner.PutJsonAsync(url, Body(), 0);
        using var doc = await created.ReadJsonAsync();
        var rev = doc.RootElement.GetProperty("rev").GetInt64();

        // 只允许创建者与管理員编辑：给 everyone 全 false
        var acl = await ctx.Owner.PutAsJsonAsync($"{url}/acl", new
        {
            rules = new[]
            {
                new { principalType = "everyone", principalId = "", canEdit = false, canDelete = false, canAdd = false },
            },
        });
        Assert.Equal(HttpStatusCode.OK, acl.StatusCode);

        var denied = await ctx.Member.PutJsonAsync(url, Body("blocked-0123456789"), rev);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // 创建者不受影响
        var allowed = await ctx.Owner.PutJsonAsync(url, Body("owner-0123456789"), rev);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Acl_GrantsNamedMemberDelete()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        var created = await ctx.Owner.PutJsonAsync(url, Body(), 0);
        using var doc = await created.ReadJsonAsync();
        var rev = doc.RootElement.GetProperty("rev").GetInt64();

        var acl = await ctx.Owner.PutAsJsonAsync($"{url}/acl", new
        {
            rules = new[]
            {
                new { principalType = "user", principalId = ctx.MemberId.AccountId, canEdit = true, canDelete = true, canAdd = true },
            },
        });
        Assert.Equal(HttpStatusCode.OK, acl.StatusCode);

        var delete = await ctx.Member.DeleteAsync(url, rev);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
    }

    [Fact]
    public async Task Acl_ReadRestriction_HidesItemFromMember()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        await ctx.Owner.PutJsonAsync(url, Body(), 0);

        var deny = await ctx.Owner.PutAsJsonAsync($"{url}/acl", new
        {
            rules = new[]
            {
                new { principalType = "everyone", principalId = "", canRead = false, canEdit = false, canDelete = false, canAdd = false },
            },
        });
        Assert.Equal(HttpStatusCode.OK, deny.StatusCode);

        var hiddenItem = await ctx.Member.GetAsync(url);
        Assert.Equal(HttpStatusCode.Forbidden, hiddenItem.StatusCode);
        var hiddenChanges = await ctx.Member.GetAsync($"/v1/orgs/{ctx.OrgId}/changes?cursor=0");
        using (var doc = await hiddenChanges.ReadJsonAsync())
            Assert.DoesNotContain(doc.RootElement.GetProperty("items").EnumerateArray(),
                i => i.GetProperty("itemId").GetString() == itemId);
        var hiddenAudit = await ctx.Member.GetAsync($"{url}/audit");
        Assert.Equal(HttpStatusCode.Forbidden, hiddenAudit.StatusCode);
        var hiddenComments = await ctx.Member.GetAsync($"{url}/comments");
        Assert.Equal(HttpStatusCode.Forbidden, hiddenComments.StatusCode);

        var allow = await ctx.Owner.PutAsJsonAsync($"{url}/acl", new
        {
            rules = new[]
            {
                new { principalType = "everyone", principalId = "", canRead = true, canEdit = true, canDelete = false, canAdd = true },
            },
        });
        Assert.Equal(HttpStatusCode.OK, allow.StatusCode);
        var visible = await ctx.Member.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
    }

    [Fact]
    public async Task Acl_RejectsNonMemberPrincipal()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        await ctx.Owner.PutJsonAsync(url, Body(), 0);

        var acl = await ctx.Owner.PutAsJsonAsync($"{url}/acl", new
        {
            rules = new[]
            {
                new { principalType = "user", principalId = "not-a-member", canEdit = true, canDelete = false, canAdd = false },
            },
        });
        Assert.Equal(HttpStatusCode.BadRequest, acl.StatusCode);
    }

    [Fact]
    public async Task NonCreator_CannotEditAcl()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        await ctx.Owner.PutJsonAsync(url, Body(), 0);

        var acl = await ctx.Member.PutAsJsonAsync($"{url}/acl", new { rules = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Forbidden, acl.StatusCode);
    }

    [Fact]
    public async Task CreatePolicy_AdminsOnly_BlocksMembers()
    {
        var ctx = await SetupAsync();
        var patch = await ctx.Owner.PatchAsJsonAsync($"/v1/orgs/{ctx.OrgId}", new { createPolicy = "admins" });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        var memberCreate = await ctx.Member.PutJsonAsync($"/v1/orgs/{ctx.OrgId}/items/{Guid.NewGuid()}", Body(), 0);
        Assert.Equal(HttpStatusCode.Forbidden, memberCreate.StatusCode);

        var ownerCreate = await ctx.Owner.PutJsonAsync($"/v1/orgs/{ctx.OrgId}/items/{Guid.NewGuid()}", Body(), 0);
        Assert.Equal(HttpStatusCode.OK, ownerCreate.StatusCode);
    }

    [Fact]
    public async Task Audit_RoundTripsOpaqueCiphertext()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        await ctx.Owner.PutJsonAsync(url, Body(), 0);

        var payload = Convert.ToBase64String(RandomNumberGenerator.GetBytes(96));
        var id = Guid.NewGuid().ToString();
        var post = await ctx.Owner.PostAsJsonAsync($"{url}/audit", new { id, ciphertext = payload });
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);

        // 幂等：同 id 再传不新增
        var again = await ctx.Owner.PostAsJsonAsync($"{url}/audit", new { id, ciphertext = payload });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        var list = await ctx.Member.GetAsync($"{url}/audit?take=10");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var doc = await list.ReadJsonAsync();
        var rows = doc.RootElement.EnumerateArray().ToList();
        Assert.Single(rows);
        Assert.Equal(payload, rows[0].GetProperty("ciphertext").GetString());
        Assert.Equal(ctx.OwnerId.AccountId, rows[0].GetProperty("actorId").GetString());
    }

    [Fact]
    public async Task PasswordLockedItem_IgnoresAclEditGrant()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";

        var created = await ctx.Owner.PutJsonAsync(url, LockedBody(), 0);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var doc = await created.ReadJsonAsync();
        var rev = doc.RootElement.GetProperty("rev").GetInt64();

        var acl = await ctx.Owner.PutAsJsonAsync($"{url}/acl", new
        {
            rules = new[]
            {
                new { principalType = "user", principalId = ctx.MemberId.AccountId, canEdit = true, canDelete = true, canAdd = true },
            },
        });
        Assert.Equal(HttpStatusCode.OK, acl.StatusCode);

        var edit = await ctx.Member.PutJsonAsync(url, LockedBody("hijack-0123456789"), rev);
        Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);

        var delete = await ctx.Member.DeleteAsync(url, rev);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);

        var ownerEdit = await ctx.Owner.PutJsonAsync(url, LockedBody("owner-0123456789"), rev);
        Assert.Equal(HttpStatusCode.OK, ownerEdit.StatusCode);
    }

    [Fact]
    public async Task PrivateItem_CannotBeEditedByOthers()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        var body = new
        {
            type = "note",
            deleted = false,
            keyVersion = 1,
            wrappedKey = Convert.ToBase64String(new byte[60]),
            nonce = Convert.ToBase64String(new byte[12]),
            ciphertext = Convert.ToBase64String(Encoding.UTF8.GetBytes("private-0123456789")),
            scope = "private",
        };
        var created = await ctx.Owner.PutJsonAsync(url, body, 0);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var attempt = await ctx.Member.PutJsonAsync(url, Body("hijack-0123456789"), 1);
        Assert.Equal(HttpStatusCode.Forbidden, attempt.StatusCode);
    }
}
