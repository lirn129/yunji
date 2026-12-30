using Yunji.Api;
using Yunji.Api.Services;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Yunji.Tests;

public class CleanupTests
{
    [Fact]
    public async Task RunOnce_PurgesOldSoftDeletedOrgAndTombstoneRelations()
    {
        var root = Path.Combine(Path.GetTempPath(), "yunji-cleanup", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "test.db");
            var options = new DbContextOptionsBuilder<YunjiDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            await using var db = new YunjiDbContext(options);
            await DbInitializer.InitializeAsync(db);

            var old = DateTime.UtcNow.AddDays(-31);
            var orgId = Guid.NewGuid().ToString();
            var blobRoot = Path.Combine(root, "blobs");
            var orgBlobDir = Path.Combine(blobRoot, orgId.Replace("-", string.Empty));
            Directory.CreateDirectory(orgBlobDir);
            await File.WriteAllTextAsync(Path.Combine(orgBlobDir, "abc.bin"), "cipher");

            var itemId = Guid.NewGuid().ToString();
            db.Orgs.Add(new Organization
            {
                Id = orgId,
                Name = "已删除组织",
                OwnerId = "account-1",
                CreatedAt = old,
                DeletedAt = old,
            });
            db.Items.Add(new Item
            {
                OrgId = orgId,
                ItemId = itemId,
                Rev = 1,
                Type = "note",
                Deleted = true,
                CreatedBy = "account-1",
                UpdatedBy = "account-1",
                CreatedAt = old,
                UpdatedAt = old,
            });
            db.ItemAudits.Add(new ItemAudit
            {
                Id = Guid.NewGuid().ToString("N"),
                OrgId = orgId,
                ItemId = itemId,
                ActorId = "account-1",
                CreatedAt = old,
            });
            db.ItemComments.Add(new ItemComment
            {
                Id = Guid.NewGuid().ToString("N"),
                OrgId = orgId,
                ItemId = itemId,
                AuthorId = "account-1",
                CreatedAt = old,
            });
            db.ItemVersions.Add(new ItemVersion
            {
                Id = Guid.NewGuid().ToString("N"),
                OrgId = orgId,
                ItemId = itemId,
                Rev = 1,
                ActorId = "account-1",
                CreatedAt = old,
            });
            db.Blobs.Add(new BlobRecord
            {
                OrgId = orgId,
                BlobId = Guid.NewGuid().ToString(),
                Size = 6,
                CreatedBy = "account-1",
                CreatedAt = old,
            });
            await db.SaveChangesAsync();

            var stats = await CleanupService.RunOnceAsync(
                db, new YunjiOptions { BlobRoot = blobRoot }, DateTime.UtcNow);

            Assert.Equal(1, stats.Orgs);
            Assert.Equal(1, stats.Tombstones);
            Assert.Equal(0, await db.Orgs.CountAsync());
            Assert.Equal(0, await db.Items.CountAsync());
            Assert.Equal(0, await db.ItemAudits.CountAsync());
            Assert.Equal(0, await db.ItemComments.CountAsync());
            Assert.Equal(0, await db.ItemVersions.CountAsync());
            Assert.Equal(0, await db.Blobs.CountAsync());
            Assert.False(Directory.Exists(orgBlobDir));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
