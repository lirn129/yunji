using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class RotationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Ctx(string OrgId, HttpClient Owner, TestIdentity OwnerId, HttpClient Member, TestIdentity MemberId);

    private async Task<Ctx> SetupAsync()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "轮换测试" });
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

    private static object Body(int keyVersion = 1, string text = "content-0123456789") => new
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
    public async Task OnlyOwner_CanBeginRotation()
    {
        var ctx = await SetupAsync();
        var res = await ctx.Member.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/rotation/begin", new { keyVersion = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Rotation_RequiresKeyringForEveryMember_ThenBumpsVersion()
    {
        var ctx = await SetupAsync();
        var itemId = Guid.NewGuid().ToString();
        var url = $"/v1/orgs/{ctx.OrgId}/items/{itemId}";
        var created = await ctx.Owner.PutJsonAsync(url, Body(), 0);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var doc = await created.ReadJsonAsync();
        var rev = doc.RootElement.GetProperty("rev").GetInt64();

        var begin = await ctx.Owner.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/rotation/begin", new { keyVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, begin.StatusCode);
        using var beginDoc = await begin.ReadJsonAsync();
        Assert.Equal(2, beginDoc.RootElement.GetProperty("keyVersion").GetInt32());

        // 轮换期间旧密钥写入被拒绝，新密钥写入允许
        var stale = await ctx.Owner.PutJsonAsync(url, Body(1, "stale-0123456789"), rev);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var resealed = await ctx.Owner.PutJsonAsync(url, Body(2, "fresh-0123456789"), rev);
        Assert.Equal(HttpStatusCode.OK, resealed.StatusCode);

        // 没有给全员分发新密钥前不能完成
        var early = await ctx.Owner.PostAsync($"/v1/orgs/{ctx.OrgId}/rotation/complete", null);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);

        var entries = new[]
        {
            new { accountId = ctx.OwnerId.AccountId, wrapped = Convert.ToBase64String(new byte[60]) },
            new { accountId = ctx.MemberId.AccountId, wrapped = Convert.ToBase64String(new byte[60]) },
        };
        var put = await ctx.Owner.PutAsJsonAsync($"/v1/orgs/{ctx.OrgId}/rotation/keyring", new { entries });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var complete = await ctx.Owner.PostAsync($"/v1/orgs/{ctx.OrgId}/rotation/complete", null);
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        using var completeDoc = await complete.ReadJsonAsync();
        Assert.Equal(2, completeDoc.RootElement.GetProperty("keyVersion").GetInt32());

        var detail = await ctx.Owner.GetAsync($"/v1/orgs/{ctx.OrgId}");
        using var detailDoc = await detail.ReadJsonAsync();
        Assert.Equal(2, detailDoc.RootElement.GetProperty("keyVersion").GetInt32());
        Assert.False(detailDoc.RootElement.GetProperty("rotationInProgress").GetBoolean());

        // 完成后旧密钥写入被拒绝
        var after = await ctx.Owner.PutJsonAsync(url, Body(1, "old-0123456789"), rev + 1);
        Assert.Equal(HttpStatusCode.Conflict, after.StatusCode);

        // 成员使用新密钥版本可以正常写入
        var ok = await ctx.Owner.PutJsonAsync(url, Body(2, "okay-0123456789ab"), rev + 1);
        var okBody = await ok.Content.ReadAsStringAsync();
        Assert.True(ok.StatusCode == HttpStatusCode.OK, $"{ok.StatusCode}: {okBody}");
        using var freshDoc = await ok.ReadJsonAsync();
        var rev2 = freshDoc.RootElement.GetProperty("rev").GetInt64();
        var memberWrite = await ctx.Member.PutJsonAsync(url, Body(2, "member-0123456789"), rev2);
        Assert.Equal(HttpStatusCode.OK, memberWrite.StatusCode);
    }

    [Fact]
    public async Task OwnerTransfer_MovesOwnershipAndRoles()
    {
        var ctx = await SetupAsync();

        var memberTry = await ctx.Member.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/transfer-owner",
            new { accountId = ctx.MemberId.AccountId });
        Assert.Equal(HttpStatusCode.Forbidden, memberTry.StatusCode);

        var transfer = await ctx.Owner.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/transfer-owner",
            new { accountId = ctx.MemberId.AccountId });
        Assert.Equal(HttpStatusCode.OK, transfer.StatusCode);

        var oldDetail = await ctx.Owner.GetAsync($"/v1/orgs/{ctx.OrgId}");
        using var oldDoc = await oldDetail.ReadJsonAsync();
        Assert.Equal("admin", oldDoc.RootElement.GetProperty("role").GetString());

        var newDetail = await ctx.Member.GetAsync($"/v1/orgs/{ctx.OrgId}");
        using var newDoc = await newDetail.ReadJsonAsync();
        Assert.Equal("owner", newDoc.RootElement.GetProperty("role").GetString());

        // 原创建者已不能删除组织
        var del = await ctx.Owner.DeleteAsync($"/v1/orgs/{ctx.OrgId}", 0);
        Assert.Equal(HttpStatusCode.Forbidden, del.StatusCode);

        var self = await ctx.Member.PostAsJsonAsync($"/v1/orgs/{ctx.OrgId}/transfer-owner",
            new { accountId = ctx.MemberId.AccountId });
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);
    }

    [Fact]
    public async Task RemovedMember_LosesKeyring()
    {
        var ctx = await SetupAsync();
        var wrapped = Convert.ToBase64String(new byte[60]);
        var put = await ctx.Member.PutAsJsonAsync($"/v1/me/keyring/{ctx.OrgId}", new { wrapped });
        var putBody = await put.Content.ReadAsStringAsync();
        Assert.True(put.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created, $"{put.StatusCode}: {putBody}");

        var removed = await ctx.Owner.DeleteAsync($"/v1/orgs/{ctx.OrgId}/members/{ctx.MemberId.AccountId}", 0);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);

        var ring = await ctx.Member.GetAsync("/v1/me/keyring");
        using var ringDoc = await ring.ReadJsonAsync();
        Assert.Empty(ringDoc.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task MemberWithoutEncKey_BlocksRotation()
    {
        var owner = new TestIdentity();
        var ownerHttp = await owner.LoginAsync(factory);
        var create = await ownerHttp.PostAsJsonAsync("/v1/orgs", new { name = "缺公钥" });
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

        // 旧客户端：登录时不带 encPublicKey
        var legacy = new TestIdentity();
        var legacyHttp = factory.Anonymous();
        var challenge = await legacyHttp.PostAsJsonAsync("/v1/auth/challenge", new { accountId = legacy.AccountId });
        using var challengeDoc = await challenge.ReadJsonAsync();
        var challengeId = challengeDoc.RootElement.GetProperty("challengeId").GetString()!;
        var nonce = Convert.FromBase64String(challengeDoc.RootElement.GetProperty("nonce").GetString()!);
        var signature = CryptoTests.Sign(legacy.Keys.SignSeed, Yunji.Core.Crypto.Signatures.AuthMessage(challengeId, nonce));
        var verify = await legacyHttp.PostAsJsonAsync("/v1/auth/verify", new
        {
            challengeId,
            signature = Convert.ToBase64String(signature),
            deviceId = legacy.DeviceId,
            deviceName = "legacy",
            platform = "macos",
            publicKey = Convert.ToBase64String(legacy.Keys.SignPublicKey),
        });
        Assert.True(verify.IsSuccessStatusCode);
        using var verified = await verify.ReadJsonAsync();
        legacyHttp.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", verified.RootElement.GetProperty("accessToken").GetString());
        await legacyHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/join", new { secret = Base58.Encode(secret) });

        var begin = await ownerHttp.PostAsJsonAsync($"/v1/orgs/{orgId}/rotation/begin", new { keyVersion = 1 });
        Assert.Equal(HttpStatusCode.Conflict, begin.StatusCode);
    }
}
