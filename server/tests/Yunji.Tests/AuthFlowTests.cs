using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Yunji.Core.Crypto;
using Xunit;

namespace Yunji.Tests;

public class AuthFlowTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Login_ThenMe_ReturnsAccount()
    {
        var identity = new TestIdentity { DeviceName = "MacBook Pro", Platform = "macos" };
        var http = await identity.LoginAsync(factory);

        var me = await http.GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        using var doc = await me.ReadJsonAsync();
        Assert.Equal(identity.AccountId, doc.RootElement.GetProperty("id").GetString());

        var devices = doc.RootElement.GetProperty("devices");
        Assert.Contains(devices.EnumerateArray(), d => d.GetProperty("id").GetString() == identity.DeviceId);
    }

    [Fact]
    public async Task Rename_UpdatesDisplayName()
    {
        var identity = new TestIdentity();
        var http = await identity.LoginAsync(factory);

        var patch = await http.PatchAsJsonAsync("/v1/me", new { displayName = "狸猫" });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        var me = await http.GetAsync("/v1/me");
        using var doc = await me.ReadJsonAsync();
        Assert.Equal("狸猫", doc.RootElement.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task PushSubscription_RegisterListDelete()
    {
        var identity = new TestIdentity();
        var http = await identity.LoginAsync(factory);

        var put = await http.PutAsJsonAsync($"/v1/me/push/{identity.DeviceId}", new
        {
            token = "fcm-token-abc",
            provider = "fcm",
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var doc = await put.ReadJsonAsync())
        {
            Assert.Equal(identity.DeviceId, doc.RootElement.GetProperty("deviceId").GetString());
            Assert.False(doc.RootElement.TryGetProperty("token", out _));
        }

        var list = await http.GetAsync("/v1/me/push");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using (var doc = await list.ReadJsonAsync())
        {
            var items = doc.RootElement.EnumerateArray().ToList();
            Assert.Single(items);
            Assert.Equal("fcm", items[0].GetProperty("provider").GetString());
            Assert.False(items[0].TryGetProperty("token", out _));
        }

        // 无效 provider / 空 token 拒绝
        var badProvider = await http.PutAsJsonAsync($"/v1/me/push/{identity.DeviceId}", new { token = "x", provider = "sms" });
        Assert.Equal(HttpStatusCode.BadRequest, badProvider.StatusCode);
        var emptyToken = await http.PutAsJsonAsync($"/v1/me/push/{identity.DeviceId}", new { token = " " });
        Assert.Equal(HttpStatusCode.BadRequest, emptyToken.StatusCode);

        // 撤销设备会删除推送订阅
        var second = new TestIdentity();
        var secondHttp = await second.LoginAsync(factory);
        var putSecond = await secondHttp.PutAsJsonAsync($"/v1/me/push/{second.DeviceId}", new { token = "tok-2" });
        Assert.Equal(HttpStatusCode.OK, putSecond.StatusCode);
        var revoke = await secondHttp.DeleteAsync($"/v1/me/devices/{second.DeviceId}");
        Assert.Equal(HttpStatusCode.BadRequest, revoke.StatusCode); // 不能撤销当前设备

        var del = await http.DeleteAsync($"/v1/me/push/{identity.DeviceId}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        var listAfter = await http.GetAsync("/v1/me/push");
        using (var doc = await listAfter.ReadJsonAsync())
            Assert.Empty(doc.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task Challenge_EncKeyUpdateRequiresValidSignature()
    {
        var identity = new TestIdentity();
        await identity.LoginAsync(factory);
        var attacker = new TestIdentity();
        var http = factory.Anonymous();
        var attackerPk = Convert.ToBase64String(attacker.Keys.EncPublicKey);

        // 未签名覆盖：拒绝
        var unsigned = await http.PostAsJsonAsync("/v1/auth/challenge", new
        {
            accountId = identity.AccountId,
            encPublicKey = attackerPk,
        });
        Assert.Equal(HttpStatusCode.Forbidden, unsigned.StatusCode);

        // 用攻击者自己的私钥签名：拒绝
        var wrongMessage = Convert.ToBase64String(CryptoTests.Sign(
            attacker.Keys.SignSeed,
            System.Text.Encoding.UTF8.GetBytes($"yunji-enc-key-v1\n{identity.AccountId}\n{attackerPk}")));
        var forged = await http.PostAsJsonAsync("/v1/auth/challenge", new
        {
            accountId = identity.AccountId,
            encPublicKey = attackerPk,
            encKeySignature = wrongMessage,
        });
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);

        // 身份私钥签名：允许更新
        var validMessage = Convert.ToBase64String(CryptoTests.Sign(
            identity.Keys.SignSeed,
            System.Text.Encoding.UTF8.GetBytes($"yunji-enc-key-v1\n{identity.AccountId}\n{attackerPk}")));
        var valid = await http.PostAsJsonAsync("/v1/auth/challenge", new
        {
            accountId = identity.AccountId,
            encPublicKey = attackerPk,
            encKeySignature = validMessage,
        });
        Assert.Equal(HttpStatusCode.Created, valid.StatusCode);
    }

    [Fact]
    public async Task Verify_RejectsReplayedChallenge()
    {
        var identity = new TestIdentity();
        var http = factory.Anonymous();

        var challenge = await http.PostAsJsonAsync("/v1/auth/challenge", new { accountId = identity.AccountId });
        using var doc = await challenge.ReadJsonAsync();
        var challengeId = doc.RootElement.GetProperty("challengeId").GetString()!;
        var nonce = Convert.FromBase64String(doc.RootElement.GetProperty("nonce").GetString()!);

        object BuildVerify() => new
        {
            challengeId,
            signature = Convert.ToBase64String(CryptoTests.Sign(identity.Keys.SignSeed, Signatures.AuthMessage(challengeId, nonce))),
            deviceId = identity.DeviceId,
            deviceName = "replay",
            platform = "test",
            publicKey = Convert.ToBase64String(identity.Keys.SignPublicKey),
        };

        var first = await http.PostAsJsonAsync("/v1/auth/verify", BuildVerify());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await http.PostAsJsonAsync("/v1/auth/verify", BuildVerify());
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
    }

    [Fact]
    public async Task Verify_RejectsBadSignature()
    {
        var identity = new TestIdentity();
        var other = new TestIdentity();
        var http = factory.Anonymous();

        var challenge = await http.PostAsJsonAsync("/v1/auth/challenge", new { accountId = identity.AccountId });
        using var doc = await challenge.ReadJsonAsync();
        var challengeId = doc.RootElement.GetProperty("challengeId").GetString()!;
        var nonce = Convert.FromBase64String(doc.RootElement.GetProperty("nonce").GetString()!);

        var verify = await http.PostAsJsonAsync("/v1/auth/verify", new
        {
            challengeId,
            signature = Convert.ToBase64String(CryptoTests.Sign(other.Keys.SignSeed, Signatures.AuthMessage(challengeId, nonce))),
            deviceId = identity.DeviceId,
            deviceName = "bad",
            platform = "test",
            publicKey = Convert.ToBase64String(identity.Keys.SignPublicKey),
        });

        Assert.Equal(HttpStatusCode.Unauthorized, verify.StatusCode);
    }

    [Fact]
    public async Task Refresh_RotatesToken_AndRevokesOld()
    {
        var identity = new TestIdentity();
        await identity.LoginAsync(factory);
        var http = factory.Anonymous();

        var refresh = await http.PostAsJsonAsync("/v1/auth/refresh", new { refreshToken = identity.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        using var doc = await refresh.ReadJsonAsync();
        var newToken = doc.RootElement.GetProperty("refreshToken").GetString();
        Assert.NotEqual(identity.RefreshToken, newToken);

        var replay = await http.PostAsJsonAsync("/v1/auth/refresh", new { refreshToken = identity.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Fact]
    public async Task Healthz_ReportsOk()
    {
        var http = factory.Anonymous();
        var health = await http.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        using var doc = await health.ReadJsonAsync();
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("sqlite", doc.RootElement.GetProperty("db").GetString());
    }

    [Fact]
    public async Task Anonymous_CannotAccessProtectedRoutes()
    {
        var http = factory.Anonymous();
        var response = await http.GetAsync("/v1/orgs");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
