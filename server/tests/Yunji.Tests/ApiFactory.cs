using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Yunji.Core.Crypto;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Yunji.Tests;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string JwtSecret = "dGVzdC1zZWNyZXQtZm9yLWtub3QtdGVzdHMtMDEyMzQ1Njc4OQ==";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yunji-tests", Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(_root);
        builder.UseEnvironment("Testing");
        builder.UseSetting("Yunji:Provider", "sqlite");
        builder.UseSetting("Yunji:ConnectionString", $"Data Source={Path.Combine(_root, "yunji.db")}");
        builder.UseSetting("Yunji:BlobRoot", Path.Combine(_root, "blobs"));
        builder.UseSetting("Yunji:JwtSecret", JwtSecret);
        builder.UseSetting("Yunji:AuthRequestsPerMinute", "10000");
        builder.UseSetting("Yunji:OrgQuotaBytes", "200000");
    }

    public HttpClient Anonymous() => CreateClient();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}

public sealed class TestIdentity
{
    public IdentityKeys Keys { get; } = Identity.Derive(Identity.GenerateSeed());
    public string AccountId => Keys.AccountId;
    public string DeviceId { get; } = Guid.NewGuid().ToString();
    public string DeviceName { get; set; } = "test-device";
    public string Platform { get; set; } = "macos";
    public string AccessToken { get; private set; } = string.Empty;
    public string RefreshToken { get; private set; } = string.Empty;

    public async Task<HttpClient> LoginAsync(ApiFactory factory)
    {
        var http = factory.Anonymous();
        http.DefaultRequestHeaders.Authorization = null;

        var encPublicKey = Convert.ToBase64String(Keys.EncPublicKey);
        var encMessage = System.Text.Encoding.UTF8.GetBytes($"yunji-enc-key-v1\n{AccountId}\n{encPublicKey}");
        var challengeResponse = await http.PostAsJsonAsync("/v1/auth/challenge", new
        {
            accountId = AccountId,
            encPublicKey,
            encKeySignature = Convert.ToBase64String(CryptoTests.Sign(Keys.SignSeed, encMessage)),
        });
        challengeResponse.EnsureSuccessStatusCode();
        using var challenge = JsonDocument.Parse(await challengeResponse.Content.ReadAsStringAsync());
        var challengeId = challenge.RootElement.GetProperty("challengeId").GetString()!;
        var nonce = Convert.FromBase64String(challenge.RootElement.GetProperty("nonce").GetString()!);

        var signature = CryptoTests.Sign(Keys.SignSeed, Signatures.AuthMessage(challengeId, nonce));
        var verify = await http.PostAsJsonAsync("/v1/auth/verify", new
        {
            challengeId,
            signature = Convert.ToBase64String(signature),
            deviceId = DeviceId,
            deviceName = DeviceName,
            platform = Platform,
            publicKey = Convert.ToBase64String(Keys.SignPublicKey),
        });
        var body = await verify.Content.ReadAsStringAsync();
        if (!verify.IsSuccessStatusCode) throw new InvalidOperationException($"登录失败 {(int)verify.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        AccessToken = doc.RootElement.GetProperty("accessToken").GetString()!;
        RefreshToken = doc.RootElement.GetProperty("refreshToken").GetString()!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        return http;
    }
}

public static class HttpExtensions
{
    public static async Task<JsonDocument> ReadJsonAsync(this HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    public static async Task<HttpResponseMessage> PutJsonAsync(this HttpClient http, string url, object body, long ifMatch, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch.ToString());
        if (idempotencyKey is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        return await http.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> DeleteAsync(this HttpClient http, string url, long ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, url);
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch.ToString());
        return await http.SendAsync(request);
    }

    public static object BlobBody(string plaintext = "hello-yunji-0123456789") => new
    {
        type = "note",
        deleted = false,
        keyVersion = 1,
        wrappedKey = Convert.ToBase64String(new byte[60]),
        nonce = Convert.ToBase64String(new byte[12]),
        ciphertext = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext)),
    };
}
