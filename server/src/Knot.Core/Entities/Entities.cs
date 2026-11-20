namespace Knot.Core.Entities;

public class Account
{
    /// <summary>account_id = Base58(Ed25519 public key)，44 字符。</summary>
    public string Id { get; set; } = string.Empty;
    public byte[] SignPk { get; set; } = [];
    public string? DisplayName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastSeenAt { get; set; }

    public ICollection<Device> Devices { get; set; } = [];
}

public class AuthChallenge
{
    public string Id { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public byte[] Nonce { get; set; } = [];
    public DateTime ExpiresAt { get; set; }
    public bool Used { get; set; }
}

public class RefreshToken
{
    public string Id { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public byte[] TokenHash { get; set; } = [];
    public DateTime ExpiresAt { get; set; }
    public bool Revoked { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class Device
{
    public string Id { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public DateTime LastSeenAt { get; set; }
    public bool Revoked { get; set; }
}

public class Organization
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public int KeyVersion { get; set; } = 1;
    public long RevCounter { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }

    public ICollection<OrgMember> Members { get; set; } = [];
}

public static class OrgRoles
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Member = "member";

    public static bool CanManage(string role) => role is Owner or Admin;
}

public class OrgMember
{
    public string OrgId { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string Role { get; set; } = OrgRoles.Member;
    public int KeyVersion { get; set; } = 1;
    public DateTime JoinedAt { get; set; }
    public DateTime? RemovedAt { get; set; }
}

public class OrgInvite
{
    public string Id { get; set; } = string.Empty;
    public string OrgId { get; set; } = string.Empty;
    public byte[] SecretHash { get; set; } = [];
    public string? Label { get; set; }
    public int MaxUses { get; set; } = 1;
    public int Uses { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Revoked { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public class Item
{
    public string OrgId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public long Rev { get; set; }
    public string Type { get; set; } = "note";
    public bool Deleted { get; set; }
    public int KeyVersion { get; set; } = 1;
    public byte[] WrappedKey { get; set; } = [];
    public byte[] Nonce { get; set; } = [];
    public byte[] Ciphertext { get; set; } = [];
    public int Size { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string CreatedBy { get; set; } = string.Empty;
    public string UpdatedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class IdempotencyKey
{
    public string Key { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public byte[] Response { get; set; } = [];
    public DateTime CreatedAt { get; set; }
}

public class BlobRecord
{
    public string OrgId { get; set; } = string.Empty;
    public string BlobId { get; set; } = string.Empty;
    public long Size { get; set; }
    public byte[] Sha256 { get; set; } = [];
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 账号级密钥环：OMK 用「身份派生的 X25519 公钥」封装后托管。
/// 服务端只保存盲数据，任何设备只要持有身份串即可解开。
/// </summary>
public class AccountKeyring
{
    public string AccountId { get; set; } = string.Empty;
    public string OrgId { get; set; } = string.Empty;
    public byte[] Wrapped { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
