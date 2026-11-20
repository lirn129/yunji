using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Knot.Core.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

// 手工冒烟脚本：用固定种子模拟一台客户端，走真实 HTTP 流程。
// 用法:
//   dotnet run -- <seedHex> <server> create-org <name>
//   dotnet run -- <seedHex> <server> changes <orgId>
//   dotnet run -- <seedHex> <server> whoami

var seedHex = args[0];
var server = args[1];
var command = args[2];

var seed = Convert.FromHexString(seedHex);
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
