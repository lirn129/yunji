using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Yunji.Core.Crypto;

public sealed record IdentityKeys(
    byte[] SignSeed,
    byte[] SignPublicKey,
    byte[] EncSecret,
    byte[] EncPublicKey,
    byte[] VaultKey)
{
    /// <summary>账号 ID = Base58(Ed25519 公钥)，44 字符，自证明。</summary>
    public string AccountId => Identity.EncodeAccountId(SignPublicKey);
}

/// <summary>
/// 身份串：yunji1 + Base58(0x01 || seed(32) || CRC32(seed)(4))
/// 所有子密钥由 seed 经 HKDF 域分离派生，见 docs/CRYPTO.md。
/// </summary>
public static class Identity
{
    public const string Prefix = "yunji1";
    public const byte Version = 0x01;
    public const int SeedLength = 32;
    private const int ChecksumLength = 4;

    public static byte[] GenerateSeed() => RandomNumberGenerator.GetBytes(SeedLength);

    public static IdentityKeys Derive(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedLength)
            throw new ArgumentException("seed 必须为 32 字节", nameof(seed));

        var signSeed = Hkdf(seed, "yunji/sign/ed25519/v1");
        var encSecret = Hkdf(seed, "yunji/enc/x25519/v1");
        var vaultKey = Hkdf(seed, "yunji/vault/v1");

        var signPk = new Ed25519PrivateKeyParameters(signSeed, 0).GeneratePublicKey().GetEncoded();
        var encPk = new X25519PrivateKeyParameters(encSecret, 0).GeneratePublicKey().GetEncoded();

        return new IdentityKeys(signSeed, signPk, encSecret, encPk, vaultKey);
    }

    public static string Encode(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedLength)
            throw new ArgumentException("seed 必须为 32 字节", nameof(seed));

        var payload = new byte[1 + SeedLength + ChecksumLength];
        payload[0] = Version;
        seed.CopyTo(payload.AsSpan(1));
        Crc32.ComputeBytes(seed).CopyTo(payload.AsSpan(1 + SeedLength));
        return Prefix + Base58.Encode(payload);
    }

    public static byte[] Decode(string identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var normalized = Normalize(identity);
        if (!normalized.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("身份串必须以 yunji1 开头");

        var payload = Base58.Decode(normalized[Prefix.Length..]);
        if (payload.Length != 1 + SeedLength + ChecksumLength)
            throw new FormatException("身份串长度不正确");
        if (payload[0] != Version)
            throw new FormatException($"不支持的身份串版本: {payload[0]}");

        var seed = payload.AsSpan(1, SeedLength);
        var expected = Crc32.ComputeBytes(seed);
        var actual = payload.AsSpan(1 + SeedLength, ChecksumLength);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new FormatException("身份串校验失败（可能抄写有误）");

        return seed.ToArray();
    }

    /// <summary>去掉空格、连字符与大小写前缀噪音。</summary>
    public static string Normalize(string identity)
    {
        var sb = new StringBuilder(identity.Length);
        foreach (var c in identity)
        {
            if (char.IsWhiteSpace(c) || c == '-' || c == '\u2013' || c == '\u2014') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string EncodeAccountId(ReadOnlySpan<byte> signPublicKey)
    {
        if (signPublicKey.Length != 32)
            throw new ArgumentException("公钥必须为 32 字节", nameof(signPublicKey));
        return Base58.Encode(signPublicKey);
    }

    public static byte[] DecodeAccountId(string accountId)
    {
        var bytes = Base58.Decode(accountId);
        if (bytes.Length != 32)
            throw new FormatException("账号 ID 不是合法的 32 字节公钥");
        return bytes;
    }

    /// <summary>展示用分组：yunji1 xxxx xxxx ...</summary>
    public static string Format(ReadOnlySpan<byte> seed)
    {
        var raw = Encode(seed);
        var body = raw[Prefix.Length..];
        var sb = new StringBuilder(raw);
        for (var i = 4; i < body.Length; i += 4)
            sb.Insert(Prefix.Length + i, ' ');
        return sb.ToString();
    }

    private static byte[] Hkdf(ReadOnlySpan<byte> ikm, string info)
    {
        var generator = new HkdfBytesGenerator(new Org.BouncyCastle.Crypto.Digests.Sha256Digest());
        generator.Init(new HkdfParameters(ikm.ToArray(), null, Encoding.UTF8.GetBytes(info)));
        var output = new byte[32];
        generator.GenerateBytes(output, 0, output.Length);
        return output;
    }
}
