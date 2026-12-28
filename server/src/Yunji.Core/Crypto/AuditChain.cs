using System.Security.Cryptography;
using System.Text;

namespace Yunji.Core.Crypto;

/// <summary>
/// 审计链哈希：把条目内审计记录串成 prev_hash → hash 的链。
/// 客户端可离线重算，从而发现服务端静默删除或改写历史。
/// </summary>
public static class AuditChain
{
    public const string Version = "yunji-audit-v1";

    public static string Canonical(
        string orgId, string itemId, long seq, string prevHash, string id,
        string actorId, string deviceId, long createdAtMs, string ciphertextB64)
        => $"{Version}\n{orgId}\n{itemId}\n{seq}\n{prevHash}\n{id}\n{actorId}\n{deviceId}\n{createdAtMs}\n{ciphertextB64}";

    public static string Compute(
        string orgId, string itemId, long seq, string prevHash, string id,
        string actorId, string deviceId, DateTime createdAt, byte[] ciphertext)
    {
        var ms = new DateTimeOffset(DateTime.SpecifyKind(createdAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var canonical = Canonical(orgId, itemId, seq, prevHash, id, actorId, deviceId, ms,
            Convert.ToBase64String(ciphertext));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
