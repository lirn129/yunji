using System.Text;
using Yunji.Core.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

namespace Yunji.Tests;

public class CryptoTests
{
    [Fact]
    public void Base58_MatchesKnownVector()
    {
        var data = Encoding.UTF8.GetBytes("Hello World!");
        Assert.Equal("2NEpo7TZRRrLZSi2U", Base58.Encode(data));
        Assert.Equal(data, Base58.Decode("2NEpo7TZRRrLZSi2U"));
    }

    [Fact]
    public void Base58_HandlesLeadingZeros()
    {
        byte[] data = [0, 0, 0, 1, 2, 3];
        var encoded = Base58.Encode(data);
        Assert.StartsWith("111", encoded);
        Assert.Equal(data, Base58.Decode(encoded));
    }

    [Fact]
    public void Base58_RejectsIllegalChars()
    {
        Assert.Throws<FormatException>(() => Base58.Decode("0OIl"));
    }

    [Fact]
    public void Crc32_MatchesKnownVector()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Identity_RoundTrips()
    {
        var seed = Identity.GenerateSeed();
        var text = Identity.Encode(seed);

        Assert.StartsWith("yunji1", text);
        Assert.Equal(seed, Identity.Decode(text));
        Assert.Equal(seed, Identity.Decode(Identity.Format(seed)));
    }

    [Fact]
    public void Identity_RejectsTamperedString()
    {
        var seed = Identity.GenerateSeed();
        var text = Identity.Encode(seed);
        var chars = text.ToCharArray();
        // 改动载荷中一个字符
        chars[^2] = chars[^2] == '2' ? '3' : '2';
        var tampered = new string(chars);

        Assert.Throws<FormatException>(() => Identity.Decode(tampered));
    }

    [Fact]
    public void Identity_RejectsBadPrefix()
    {
        Assert.Throws<FormatException>(() => Identity.Decode("yunji2abcdef"));
    }

    [Fact]
    public void Derive_ProducesDistinctDomainSeparatedKeys()
    {
        var keys = Identity.Derive(Identity.GenerateSeed());

        Assert.Equal(32, keys.SignSeed.Length);
        Assert.Equal(32, keys.SignPublicKey.Length);
        Assert.Equal(32, keys.EncSecret.Length);
        Assert.Equal(32, keys.EncPublicKey.Length);
        Assert.Equal(32, keys.VaultKey.Length);
        Assert.NotEqual(keys.SignSeed, keys.EncSecret);
        Assert.NotEqual(keys.SignSeed, keys.VaultKey);
        Assert.NotEqual(keys.SignPublicKey, keys.EncPublicKey);
    }

    [Fact]
    public void Derive_IsDeterministic()
    {
        var seed = Identity.GenerateSeed();
        var a = Identity.Derive(seed);
        var b = Identity.Derive(seed);

        Assert.Equal(a.SignPublicKey, b.SignPublicKey);
        Assert.Equal(a.EncPublicKey, b.EncPublicKey);
        Assert.Equal(a.VaultKey, b.VaultKey);
    }

    [Fact]
    public void AccountId_IsBase58OfPublicKey()
    {
        var keys = Identity.Derive(Identity.GenerateSeed());
        var id = keys.AccountId;

        Assert.InRange(id.Length, 43, 44);
        Assert.Equal(keys.SignPublicKey, Identity.DecodeAccountId(id));
    }

    [Fact]
    public void Signature_VerifiesAndRejectsTampering()
    {
        var keys = Identity.Derive(Identity.GenerateSeed());
        var message = Encoding.UTF8.GetBytes("hello yunji");
        var signature = Sign(keys.SignSeed, message);

        Assert.True(Signatures.Verify(keys.SignPublicKey, message, signature));
        Assert.False(Signatures.Verify(keys.SignPublicKey, Encoding.UTF8.GetBytes("hello YUNJI"), signature));

        var broken = signature.ToArray();
        broken[10] ^= 0xFF;
        Assert.False(Signatures.Verify(keys.SignPublicKey, message, broken));
    }

    [Fact]
    public void AuthMessage_FormatIsStable()
    {
        var nonce = new byte[32];
        var text = Encoding.UTF8.GetString(Signatures.AuthMessage("ch-1", nonce));
        Assert.Equal("yunji-auth-v1\nch-1\n" + Convert.ToBase64String(nonce), text);
    }

    internal static byte[] Sign(byte[] signSeed, byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(signSeed, 0));
        signer.BlockUpdate(message);
        return signer.GenerateSignature();
    }
}
