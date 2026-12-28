using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using System.Net.Http.Json;
using System.Text.Json;
using Yunji.Core.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

// 手工冒烟脚本：用固定种子模拟一台客户端，走真实 HTTP 流程。
// 用法:
//   dotnet run -- <seedHex> <server> create-org <name>
//   dotnet run -- <seedHex> <server> changes <orgId>
//   dotnet run -- <seedHex> <server> whoami

var seedInput = args[0];
var server = args[1];
var command = args[2];

var seed = seedInput.StartsWith("yunji1", StringComparison.Ordinal)
    ? Identity.Decode(seedInput)
    : Convert.FromHexString(seedInput);
var keys = Identity.Derive(seed);
var identity = Identity.Encode(seed);
Console.WriteLine($"identity = {identity}");
Console.WriteLine($"account  = {keys.AccountId}");

using var http = new HttpClient { BaseAddress = new Uri(server) };

var challenge = await http.PostAsJsonAsync("/v1/auth/challenge", new { accountId = keys.AccountId });
challenge.EnsureSuccessStatusCode();
using var challengeDoc = JsonDocument.Parse(await challenge.Content.ReadAsStringAsync());
var challengeId = challengeDoc.RootElement.GetProperty("challengeId").GetString()!;
var nonceB64 = challengeDoc.RootElement.GetProperty("nonce").GetString()!;
var nonce = Convert.FromBase64String(nonceB64);

var signer = new Ed25519Signer();
signer.Init(true, new Ed25519PrivateKeyParameters(keys.SignSeed, 0));
signer.BlockUpdate(Signatures.AuthMessage(challengeId, nonce));
var signature = signer.GenerateSignature();

var verify = await http.PostAsJsonAsync("/v1/auth/verify", new
{
    challengeId,
    signature = Convert.ToBase64String(signature),
    deviceId = Guid.NewGuid().ToString(),
    deviceName = "smoke-cli",
    platform = "cli",
    publicKey = Convert.ToBase64String(keys.SignPublicKey),
});
if (!verify.IsSuccessStatusCode)
{
    Console.Error.WriteLine($"登录失败 {verify.StatusCode}: {await verify.Content.ReadAsStringAsync()}");
    return 1;
}

using var verifyDoc = JsonDocument.Parse(await verify.Content.ReadAsStringAsync());
var token = verifyDoc.RootElement.GetProperty("accessToken").GetString()!;
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

switch (command)
{
    case "whoami":
    {
        var me = await http.GetAsync("/v1/me");
        Console.WriteLine(await me.Content.ReadAsStringAsync());
        break;
    }
    case "create-org":
    {
        var name = args.Length > 3 ? args[3] : "测试组织";
        var res = await http.PostAsJsonAsync("/v1/orgs", new { name });
        var body = await res.Content.ReadAsStringAsync();
        Console.WriteLine($"status = {(int)res.StatusCode}");
        Console.WriteLine(body);
        break;
    }
    case "changes":
    {
        var orgId = args[3];
        var res = await http.GetAsync($"/v1/orgs/{orgId}/changes?cursor=0&limit=50");
        var body = await res.Content.ReadAsStringAsync();
        Console.WriteLine($"status = {(int)res.StatusCode}");
        using var doc = JsonDocument.Parse(body);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            Console.WriteLine($"item {item.GetProperty("itemId")} rev={item.GetProperty("rev")} " +
                              $"type={item.GetProperty("type")} size={item.GetProperty("size")} " +
                              $"cipher={item.GetProperty("ciphertext").GetString()?[..24]}...");
        }
        Console.WriteLine($"nextCursor = {doc.RootElement.GetProperty("nextCursor")}");
        break;
    }
    case "put-item":
    {
        // 模拟「另一台设备」按 CRYPTO.md 的格式加密并写入一条笔记
        var orgId = args[3];
        var omk = Convert.FromBase64String(args[4]);
        var title = args.Length > 5 ? args[5] : "来自另一台设备";
        var itemId = Guid.NewGuid().ToString();

        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            title,
            body = "这条记录由 smoke-cli 加密写入，用来验证实时同步。",
            tags = Array.Empty<string>(),
        });

        var aad = Encoding.UTF8.GetBytes($"{itemId}|note");
        var wrapKey = Hkdf(omk, "yunji/org/wrap/v1");
        var itemKey = RandomNumberGenerator.GetBytes(32);
        var wrapped = AesGcmSeal(wrapKey, itemKey, aad);
        var sealedBlob = AesGcmSeal(itemKey, payload, aad);

        var request = new HttpRequestMessage(HttpMethod.Put, $"/v1/orgs/{orgId}/items/{itemId}")
        {
            Content = JsonContent.Create(new
            {
                type = "note",
                deleted = false,
                keyVersion = 1,
                wrappedKey = Convert.ToBase64String(wrapped),
                nonce = Convert.ToBase64String(sealedBlob[..12]),
                ciphertext = Convert.ToBase64String(sealedBlob[12..]),
            }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", "0");

        var response = await http.SendAsync(request);
        Console.WriteLine($"status = {(int)response.StatusCode}");
        Console.WriteLine(await response.Content.ReadAsStringAsync());
        break;
    }
    case "keyring":
    {
        var res = await http.GetAsync("/v1/me/keyring");
        Console.WriteLine(await res.Content.ReadAsStringAsync());
        break;
    }
    default:
        Console.Error.WriteLine($"未知命令: {command}");
        return 1;
}

return 0;


static byte[] Hkdf(byte[] ikm, string info)
{
    var generator = new HkdfBytesGenerator(new Sha256Digest());
    generator.Init(new HkdfParameters(ikm, null, Encoding.UTF8.GetBytes(info)));
    var output = new byte[32];
    generator.GenerateBytes(output, 0, output.Length);
    return output;
}

static byte[] AesGcmSeal(byte[] key, byte[] plaintext, byte[] aad)
{
    var nonce = RandomNumberGenerator.GetBytes(12);
    var cipher = new GcmBlockCipher(new AesEngine());
    cipher.Init(true, new AeadParameters(new KeyParameter(key), 128, nonce, aad));
    var output = new byte[cipher.GetOutputSize(plaintext.Length)];
    var written = cipher.ProcessBytes(plaintext, 0, plaintext.Length, output, 0);
    cipher.DoFinal(output, written);

    var result = new byte[12 + output.Length];
    nonce.CopyTo(result, 0);
    output.CopyTo(result, 12);
    return result;
}
