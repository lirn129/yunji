using Yunji.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Data;

public class YunjiDbContext(DbContextOptions<YunjiDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<AuthChallenge> AuthChallenges => Set<AuthChallenge>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Organization> Orgs => Set<Organization>();
    public DbSet<OrgMember> OrgMembers => Set<OrgMember>();
    public DbSet<OrgInvite> OrgInvites => Set<OrgInvite>();
    public DbSet<Item> Items => Set<Item>();
    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();
    public DbSet<BlobRecord> Blobs => Set<BlobRecord>();
    public DbSet<AccountKeyring> AccountKeyrings => Set<AccountKeyring>();
    public DbSet<ItemAclRule> ItemAcls => Set<ItemAclRule>();
    public DbSet<ItemAudit> ItemAudits => Set<ItemAudit>();
    public DbSet<ItemVersion> ItemVersions => Set<ItemVersion>();
    public DbSet<ItemComment> ItemComments => Set<ItemComment>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Account>(e =>
        {
            e.ToTable("accounts");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.SignPk).HasColumnName("sign_pk").IsRequired();
            e.Property(x => x.EncPk).HasColumnName("enc_pk");
            e.Property(x => x.DisabledAt).HasColumnName("disabled_at");
            e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
        });

        b.Entity<PushSubscription>(e =>
        {
            e.ToTable("push_subscriptions");
            e.HasKey(x => new { x.AccountId, x.DeviceId });
            e.Property(x => x.AccountId).HasColumnName("account_id").HasMaxLength(64);
            e.Property(x => x.DeviceId).HasColumnName("device_id").HasMaxLength(64);
            e.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(16);
            e.Property(x => x.Platform).HasColumnName("platform").HasMaxLength(16);
            e.Property(x => x.Token).HasColumnName("token").HasMaxLength(4096).IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => x.DeviceId);
        });

        b.Entity<AuthChallenge>(e =>
        {
            e.ToTable("auth_challenges");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.AccountId).HasColumnName("account_id").HasMaxLength(64);
            e.Property(x => x.Nonce).HasColumnName("nonce").IsRequired();
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.Used).HasColumnName("used");
            e.HasIndex(x => x.ExpiresAt);
        });

        b.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.AccountId).HasColumnName("account_id").HasMaxLength(64);
            e.Property(x => x.DeviceId).HasColumnName("device_id").HasMaxLength(64);
            e.Property(x => x.TokenHash).HasColumnName("token_hash").IsRequired();
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.Revoked).HasColumnName("revoked");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.AccountId, x.Revoked });
            e.HasIndex(x => x.DeviceId);
        });

        b.Entity<Device>(e =>
        {
            e.ToTable("devices");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.AccountId).HasColumnName("account_id").HasMaxLength(64);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(64);
            e.Property(x => x.Platform).HasColumnName("platform").HasMaxLength(16);
            e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
            e.Property(x => x.Revoked).HasColumnName("revoked");
            e.HasIndex(x => x.AccountId);
        });

        b.Entity<Organization>(e =>
        {
            e.ToTable("orgs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(64);
            e.Property(x => x.OwnerId).HasColumnName("owner_id").HasMaxLength(64);
            e.Property(x => x.KeyVersion).HasColumnName("key_version");
            e.Property(x => x.RevCounter).HasColumnName("rev_counter");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            e.Property(x => x.CreatePolicy).HasColumnName("create_policy").HasMaxLength(16).HasDefaultValue("everyone");
            e.Property(x => x.RotationInProgress).HasColumnName("rotation_in_progress").HasDefaultValue(false);
            e.Property(x => x.RotationStartedAt).HasColumnName("rotation_started_at");
        });

        b.Entity<OrgMember>(e =>
        {
            e.ToTable("org_members");
            e.HasKey(x => new { x.OrgId, x.AccountId });
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.AccountId).HasColumnName("account_id").HasMaxLength(64);
            e.Property(x => x.Role).HasColumnName("role").HasMaxLength(16);
            e.Property(x => x.KeyVersion).HasColumnName("key_version");
            e.Property(x => x.JoinedAt).HasColumnName("joined_at");
            e.Property(x => x.RemovedAt).HasColumnName("removed_at");
            e.HasIndex(x => x.AccountId);
        });

        b.Entity<OrgInvite>(e =>
        {
            e.ToTable("org_invites");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.SecretHash).HasColumnName("secret_hash").IsRequired();
            e.Property(x => x.Label).HasColumnName("label").HasMaxLength(64);
            e.Property(x => x.MaxUses).HasColumnName("max_uses");
            e.Property(x => x.Uses).HasColumnName("uses");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.Revoked).HasColumnName("revoked");
            e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.OrgId, x.SecretHash });
        });

        b.Entity<Item>(e =>
        {
            e.ToTable("items");
            e.HasKey(x => new { x.OrgId, x.ItemId });
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.ItemId).HasColumnName("item_id").HasMaxLength(64);
            e.Property(x => x.Rev).HasColumnName("rev").IsConcurrencyToken();
            e.Property(x => x.Type).HasColumnName("type").HasMaxLength(16);
            e.Property(x => x.Scope).HasColumnName("scope").HasMaxLength(16).HasDefaultValue("org");
            e.Property(x => x.Deleted).HasColumnName("deleted");
            e.Property(x => x.KeyVersion).HasColumnName("key_version");
            e.Property(x => x.WrappedKey).HasColumnName("wrapped_key").IsRequired();
            e.Property(x => x.Nonce).HasColumnName("nonce").IsRequired();
            e.Property(x => x.Ciphertext).HasColumnName("ciphertext").IsRequired();
            e.Property(x => x.Size).HasColumnName("size");
            e.Property(x => x.DeviceId).HasColumnName("device_id").HasMaxLength(64);
            e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(64);
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => new { x.OrgId, x.Rev }).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.UpdatedAt });
        });

        b.Entity<IdempotencyKey>(e =>
        {
            e.ToTable("idempotency_keys");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasColumnName("key").HasMaxLength(64);
            e.Property(x => x.AccountId).HasColumnName("account_id").HasMaxLength(64);
            e.Property(x => x.Response).HasColumnName("response").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<BlobRecord>(e =>
        {
            e.ToTable("blobs");
            e.HasKey(x => new { x.OrgId, x.BlobId });
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.BlobId).HasColumnName("blob_id").HasMaxLength(64);
            e.Property(x => x.Size).HasColumnName("size");
            e.Property(x => x.Sha256).HasColumnName("sha256").IsRequired();
            e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<ItemAclRule>(e =>
        {
            e.ToTable("item_acl");
            e.HasKey(x => new { x.OrgId, x.ItemId, x.PrincipalType, x.PrincipalId });
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.ItemId).HasColumnName("item_id").HasMaxLength(64);
            e.Property(x => x.PrincipalType).HasColumnName("principal_type").HasMaxLength(16);
            e.Property(x => x.PrincipalId).HasColumnName("principal_id").HasMaxLength(64);
            e.Property(x => x.CanRead).HasColumnName("can_read").HasDefaultValue(true);
            e.Property(x => x.CanEdit).HasColumnName("can_edit");
            e.Property(x => x.CanDelete).HasColumnName("can_delete");
            e.Property(x => x.CanAdd).HasColumnName("can_add");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(64);
        });

        b.Entity<ItemAudit>(e =>
        {
            e.ToTable("item_audit");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.ItemId).HasColumnName("item_id").HasMaxLength(64);
            e.Property(x => x.ActorId).HasColumnName("actor_id").HasMaxLength(64);
            e.Property(x => x.DeviceId).HasColumnName("device_id").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.Ciphertext).HasColumnName("ciphertext").IsRequired();
            e.Property(x => x.Seq).HasColumnName("seq").HasDefaultValue(0L);
            e.Property(x => x.PrevHash).HasColumnName("prev_hash").HasMaxLength(64).HasDefaultValue(string.Empty);
            e.Property(x => x.Hash).HasColumnName("hash").HasMaxLength(64).HasDefaultValue(string.Empty);
            e.HasIndex(x => new { x.OrgId, x.ItemId, x.CreatedAt });
        });

        b.Entity<ItemVersion>(e =>
        {
            e.ToTable("item_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.ItemId).HasColumnName("item_id").HasMaxLength(64);
            e.Property(x => x.Rev).HasColumnName("rev");
            e.Property(x => x.Type).HasColumnName("type").HasMaxLength(16);
            e.Property(x => x.Scope).HasColumnName("scope").HasMaxLength(16);
            e.Property(x => x.Deleted).HasColumnName("deleted");
            e.Property(x => x.KeyVersion).HasColumnName("key_version");
            e.Property(x => x.WrappedKey).HasColumnName("wrapped_key").IsRequired();
            e.Property(x => x.Nonce).HasColumnName("nonce").IsRequired();
            e.Property(x => x.Ciphertext).HasColumnName("ciphertext").IsRequired();
            e.Property(x => x.Size).HasColumnName("size");
            e.Property(x => x.ActorId).HasColumnName("actor_id").HasMaxLength(64);
            e.Property(x => x.DeviceId).HasColumnName("device_id").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.OrgId, x.ItemId, x.Rev });
            e.HasIndex(x => x.CreatedAt);
        });

        b.Entity<ItemComment>(e =>
        {
            e.ToTable("item_comments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.ItemId).HasColumnName("item_id").HasMaxLength(64);
            e.Property(x => x.AuthorId).HasColumnName("author_id").HasMaxLength(64);
            e.Property(x => x.DeviceId).HasColumnName("device_id").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            e.Property(x => x.Ciphertext).HasColumnName("ciphertext").IsRequired();
            e.HasIndex(x => new { x.OrgId, x.ItemId, x.CreatedAt });
        });

        b.Entity<AccountKeyring>(e =>
        {
            e.ToTable("account_keyring");
            e.HasKey(x => new { x.AccountId, x.OrgId });
            e.Property(x => x.AccountId).HasColumnName("account_id").HasMaxLength(64);
            e.Property(x => x.OrgId).HasColumnName("org_id").HasMaxLength(64);
            e.Property(x => x.Wrapped).HasColumnName("wrapped").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        if (Database.IsNpgsql())
        {
            foreach (var entityType in b.Model.GetEntityTypes())
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                    property.SetColumnType("timestamp with time zone");
            }
        }
    }
}
