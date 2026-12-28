using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Yunji.Core.Crypto;

public static class Signatures
{
    /// <summary>校验 Ed25519 签名。失败返回 false，不抛异常。</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64) return false;
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey.ToArray(), 0));
            verifier.BlockUpdate(message);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>登录签名原文，客户端与服务端必须完全一致。</summary>
    public static byte[] AuthMessage(string challengeId, ReadOnlySpan<byte> nonce)
        => System.Text.Encoding.UTF8.GetBytes($"yunji-auth-v1\n{challengeId}\n{Convert.ToBase64String(nonce)}");
}
