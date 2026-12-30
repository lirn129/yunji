namespace Yunji.Core.Entities;

public class Account
{
    /// <summary>account_id = Base58(Ed25519 public key)，44 字符。</summary>
    public string Id { get; set; } = string.Empty;
    public byte[] SignPk { get; set; } = [];
    /// <summary>X25519 公钥，用于把轮换后的组织密钥密封给该账号。</summary>
    public byte[]? EncPk { get; set; }
    /// <summary>身份已轮换或停用的时间；停用后不能再登录。</summary>
    public DateTime? DisabledAt { get; set; }
    public string? DisplayName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastSeenAt { get; set; }

    public ICollection<Device> Devices { get; set; } = [];
}

/// <summary>移动端推送订阅：记录设备推送 token，供 FCM/APNs/UnifiedPush 投递使用。</summary>
public class PushSubscription
{
    public string AccountId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string Provider { get; set; } = "fcm";
    public string Platform { get; set; } = "unknown";
    public string Token { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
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
    /// <summary>谁能在组织内新建条目：everyone | admins</summary>
    public string CreatePolicy { get; set; } = "everyone";
    /// <summary>密钥轮换进行中：期间只接受目标版本密钥的写入。</summary>
    public bool RotationInProgress { get; set; }
    public DateTime? RotationStartedAt { get; set; }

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
    /// <summary>org | private（私有条目默认仅创建者可写）</summary>
    public string Scope { get; set; } = "org";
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

public static class PrincipalTypes
{
    public const string Everyone = "everyone";
    public const string User = "user";
}

/// <summary>条目级权限：动作位由服务端强制，客户端无法绕过。</summary>
public class ItemAclRule
{
    public string OrgId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string PrincipalType { get; set; } = PrincipalTypes.Everyone;
    public string PrincipalId { get; set; } = string.Empty;
    public bool CanRead { get; set; } = true;
    public bool CanEdit { get; set; }
    public bool CanDelete { get; set; }
    public bool CanAdd { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = string.Empty;
}

/// <summary>字段级修改审计，密文由客户端生成，服务端不可读。</summary>
public class ItemAudit
{
    public string Id { get; set; } = string.Empty;
    public string OrgId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string ActorId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public byte[] Ciphertext { get; set; } = [];
    /// <summary>条目内单调序号（1 起），配合 prev_hash 形成不可静默删改的链。</summary>
    public long Seq { get; set; }
    public string PrevHash { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
}

/// <summary>条目的历史快照（密文原样保存），用于回滚。</summary>
public class ItemVersion
{
    public string Id { get; set; } = string.Empty;
    public string OrgId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public long Rev { get; set; }
    public string Type { get; set; } = "note";
    public string Scope { get; set; } = "org";
    public bool Deleted { get; set; }
    public int KeyVersion { get; set; } = 1;
    public byte[] WrappedKey { get; set; } = [];
    public byte[] Nonce { get; set; } = [];
    public byte[] Ciphertext { get; set; } = [];
    public int Size { get; set; }
    public string ActorId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}


/// <summary>条目评论：正文由客户端用组织密钥加密，服务端只存密文与作者。</summary>
public class ItemComment
{
    public string Id { get; set; } = string.Empty;
    public string OrgId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public byte[] Ciphertext { get; set; } = [];
}
