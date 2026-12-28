using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yunji.Core.Crypto;

// 生成跨语言测试向量：C#（服务端）与 Rust（客户端）必须得到完全相同的输出。
var seed = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
var keys = Identity.Derive(seed);
var identity = Identity.Encode(seed);

var challengeId = "3f2a9c1e5b7d4a8e9c0b1d2e3f4a5b6c";
var nonce = Enumerable.Range(0, 32).Select(i => (byte)(0xA0 + i)).ToArray();
var authMessage = Signatures.AuthMessage(challengeId, nonce);
var signature = Sign(keys.SignSeed, authMessage);

var inviteSecret = Enumerable.Range(0, 16).Select(i => (byte)(0x10 + i)).ToArray();
var secretHash = SHA256.HashData(inviteSecret);

var vectors = new
{
    seedHex = Convert.ToHexString(seed).ToLowerInvariant(),
    identity,
    accountId = keys.AccountId,
    signPublicKey = Convert.ToBase64String(keys.SignPublicKey),
    encPublicKey = Convert.ToBase64String(keys.EncPublicKey),
    vaultKey = Convert.ToBase64String(keys.VaultKey),
    challengeId,
    nonce = Convert.ToBase64String(nonce),
    authMessage = Encoding.UTF8.GetString(authMessage),
    authSignature = Convert.ToBase64String(signature),
    inviteSecretHex = Convert.ToHexString(inviteSecret).ToLowerInvariant(),
    inviteSecretB58 = Base58.Encode(inviteSecret),
    secretHash = Convert.ToBase64String(secretHash),
};

Console.WriteLine(JsonSerializer.Serialize(vectors, new JsonSerializerOptions { WriteIndented = true }));

static byte[] Sign(byte[] seed, byte[] message)
{
    var signer = new Org.BouncyCastle.Crypto.Signers.Ed25519Signer();
    signer.Init(true, new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(seed, 0));
    signer.BlockUpdate(message);
    return signer.GenerateSignature();
}
