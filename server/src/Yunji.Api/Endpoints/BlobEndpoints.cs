using System.Security.Cryptography;
using Yunji.Api.Infrastructure;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

public static class BlobEndpoints
{
    public static RouteGroupBuilder MapBlobEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/orgs/{orgId}/blobs", UploadAsync).RequireAuthorization();
        group.MapMethods("/orgs/{orgId}/blobs/{blobId}", ["HEAD"], HeadAsync).RequireAuthorization();
        group.MapGet("/orgs/{orgId}/blobs/{blobId}", DownloadAsync).RequireAuthorization();
        group.MapDelete("/orgs/{orgId}/blobs/{blobId}", DeleteAsync).RequireAuthorization();
        return group;
    }

    private static string SafePath(string root, string orgId, string blobId)
    {
        var org = orgId.Replace("-", string.Empty);
        var blob = blobId.Replace("-", string.Empty);
        if (org.Length != 32 || blob.Length != 32 || !org.All(Uri.IsHexDigit) || !blob.All(Uri.IsHexDigit))
            throw new FormatException("非法 ID");
        return Path.Combine(root, org, blob + ".bin");
    }

    private static async Task<IResult> UploadAsync(string orgId, YunjiOptions options, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var blobId = ctx.Request.Headers["X-Blob-Id"].ToString();
        if (!Guid.TryParse(blobId, out _)) return ApiError.BadRequest("X-Blob-Id 必须是 UUID");

        string path;
        try { path = SafePath(options.BlobRoot, orgId, blobId); }
        catch (FormatException) { return ApiError.BadRequest("非法 ID"); }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";

        long total = 0;
        byte[] digest;
        try
        {
            await using var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            while ((read = await ctx.Request.Body.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > options.MaxBlobBytes)
                {
                    await fs.DisposeAsync();
                    File.Delete(temp);
                    return ApiError.Create(413, "payload_too_large", $"附件超过 {options.MaxBlobBytes / 1024 / 1024} MiB 限制");
                }
                sha.AppendData(buffer, 0, read);
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            digest = sha.GetHashAndReset();
        }
        catch (OperationCanceledException)
        {
            File.Delete(temp);
            throw;
        }

        if (total == 0)
        {
            File.Delete(temp);
            return ApiError.BadRequest("附件内容为空");
        }

        var existing = await db.Blobs.FirstOrDefaultAsync(b => b.OrgId == orgId && b.BlobId == blobId, ct);
        if (existing is not null)
        {
            File.Delete(temp);
            return Results.Json(new { blobId, size = existing.Size, sha256 = Convert.ToBase64String(existing.Sha256) });
        }

        File.Move(temp, path, overwrite: true);
        db.Blobs.Add(new BlobRecord
        {
            OrgId = orgId,
            BlobId = blobId,
            Size = total,
            Sha256 = digest,
            CreatedBy = ctx.User.AccountId(),
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);

        return Results.Json(new { blobId, size = total, sha256 = Convert.ToBase64String(digest) }, statusCode: 201);
    }

    private static async Task<IResult> HeadAsync(string orgId, string blobId, YunjiOptions options, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var record = await db.Blobs.FirstOrDefaultAsync(b => b.OrgId == orgId && b.BlobId == blobId, ct);
        if (record is null) return ApiError.NotFound("附件不存在");

        ctx.Response.Headers.ETag = $"\"{Convert.ToHexString(record.Sha256).ToLowerInvariant()}\"";
        ctx.Response.Headers["X-Blob-Size"] = record.Size.ToString();
        return Results.Ok();
    }

    private static async Task<IResult> DownloadAsync(string orgId, string blobId, YunjiOptions options, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var record = await db.Blobs.FirstOrDefaultAsync(b => b.OrgId == orgId && b.BlobId == blobId, ct);
        if (record is null) return ApiError.NotFound("附件不存在");

        string path;
        try { path = SafePath(options.BlobRoot, orgId, blobId); }
        catch (FormatException) { return ApiError.BadRequest("非法 ID"); }
        if (!File.Exists(path)) return ApiError.NotFound("附件内容缺失");

        ctx.Response.Headers.ETag = $"\"{Convert.ToHexString(record.Sha256).ToLowerInvariant()}\"";
        return Results.File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true),
            "application/octet-stream", enableRangeProcessing: true);
    }

    private static async Task<IResult> DeleteAsync(string orgId, string blobId, YunjiOptions options, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var record = await db.Blobs.FirstOrDefaultAsync(b => b.OrgId == orgId && b.BlobId == blobId, ct);
        if (record is null) return ApiError.NotFound("附件不存在");
        if (record.CreatedBy != ctx.User.AccountId() && !OrgRoles.CanManage(me.Role))
            return ApiError.Forbidden("只有上传者或管理员可删除");

        db.Blobs.Remove(record);
        await db.SaveChangesAsync(ct);
        try
        {
            var path = SafePath(options.BlobRoot, orgId, blobId);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (FormatException) { }
        catch (IOException) { /* 文件被占用，交给清理任务 */ }

        return Results.NoContent();
    }
}
