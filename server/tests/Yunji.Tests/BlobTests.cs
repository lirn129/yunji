using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Yunji.Tests;

public class BlobTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(HttpClient Http, string OrgId)> OwnerAsync()
    {
        var owner = new TestIdentity();
        var http = await owner.LoginAsync(factory);
        var create = await http.PostAsJsonAsync("/v1/orgs", new { name = "附件测试" });
        using var doc = await create.ReadJsonAsync();
        return (http, doc.RootElement.GetProperty("id").GetString()!);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient http, string orgId, string blobId, byte[] data)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/orgs/{orgId}/blobs")
        {
            Content = new ByteArrayContent(data),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("X-Blob-Id", blobId);
        return await http.SendAsync(request);
    }

    [Fact]
    public async Task Blob_UploadDownloadDelete()
    {
        var (http, orgId) = await OwnerAsync();
        var blobId = Guid.NewGuid().ToString();
        var ciphertext = new byte[256];
        Random.Shared.NextBytes(ciphertext);

        var upload = await UploadAsync(http, orgId, blobId, ciphertext);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        using var uploaded = await upload.ReadJsonAsync();
        Assert.Equal(ciphertext.Length, uploaded.RootElement.GetProperty("size").GetInt32());

        var download = await http.GetAsync($"/v1/orgs/{orgId}/blobs/{blobId}");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(ciphertext, await download.Content.ReadAsByteArrayAsync());

        var delete = await http.DeleteAsync($"/v1/orgs/{orgId}/blobs/{blobId}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var gone = await http.GetAsync($"/v1/orgs/{orgId}/blobs/{blobId}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Blob_IsIdempotent_ForSameId()
    {
        var (http, orgId) = await OwnerAsync();
        var blobId = Guid.NewGuid().ToString();
        var data = new byte[64];
        Random.Shared.NextBytes(data);

        var first = await UploadAsync(http, orgId, blobId, data);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // 重传同一 ID：服务端返回已有记录，不重复写盘
        var second = await UploadAsync(http, orgId, blobId, data);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    [Fact]
    public async Task Blob_EnforcesOrgQuota_AndReportsStorage()
    {
        var (http, orgId) = await OwnerAsync();
        var first = new byte[150_000];
        Random.Shared.NextBytes(first);
        var upload1 = await UploadAsync(http, orgId, Guid.NewGuid().ToString(), first);
        Assert.Equal(HttpStatusCode.Created, upload1.StatusCode);

        var usage = await http.GetAsync($"/v1/orgs/{orgId}/storage");
        Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
        using (var usageDoc = await usage.ReadJsonAsync())
        {
            Assert.Equal(150_000, usageDoc.RootElement.GetProperty("used").GetInt64());
            Assert.Equal(200_000, usageDoc.RootElement.GetProperty("quota").GetInt64());
            Assert.Equal(1, usageDoc.RootElement.GetProperty("blobCount").GetInt32());
        }

        var second = new byte[150_000];
        Random.Shared.NextBytes(second);
        var upload2 = await UploadAsync(http, orgId, Guid.NewGuid().ToString(), second);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, upload2.StatusCode);
        var body = await upload2.Content.ReadAsStringAsync();
        Assert.Contains("quota_exceeded", body);
    }

    [Fact]
    public async Task Blob_Prune_DeletesConfirmedOrphansOnly()
    {
        var (http, orgId) = await OwnerAsync();
        var keepId = Guid.NewGuid().ToString();
        var orphanId = Guid.NewGuid().ToString();
        var keepUpload = await UploadAsync(http, orgId, keepId, new byte[64]);
        var orphanUpload = await UploadAsync(http, orgId, orphanId, new byte[32]);
        Assert.Equal(HttpStatusCode.Created, keepUpload.StatusCode);
        Assert.Equal(HttpStatusCode.Created, orphanUpload.StatusCode);

        // 让两个 blob 都超过宽限期
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Yunji.Data.YunjiDbContext>();
            var old = DateTime.UtcNow.AddDays(-10);
            await db.Blobs.Where(b => b.OrgId == orgId)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.CreatedAt, old));
        }

        // 非成员 / 普通成员不能清理
        var stranger = new TestIdentity();
        var strangerHttp = await stranger.LoginAsync(factory);
        var forbidden = await strangerHttp.PostAsJsonAsync(
            $"/v1/orgs/{orgId}/blobs/prune", new { keep = new[] { keepId }, graceDays = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var prune = await http.PostAsJsonAsync(
            $"/v1/orgs/{orgId}/blobs/prune", new { keep = new[] { keepId }, graceDays = 1 });
        Assert.Equal(HttpStatusCode.OK, prune.StatusCode);
        using var doc = await prune.ReadJsonAsync();
        Assert.Equal(1, doc.RootElement.GetProperty("deleted").GetInt32());
        Assert.Equal(32, doc.RootElement.GetProperty("freedBytes").GetInt64());

        var kept = await http.GetAsync($"/v1/orgs/{orgId}/blobs/{keepId}");
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        var gone = await http.GetAsync($"/v1/orgs/{orgId}/blobs/{orphanId}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Blob_RequiresMembership()
    {
        var (_, orgId) = await OwnerAsync();
        var stranger = new TestIdentity();
        var strangerHttp = await stranger.LoginAsync(factory);

        var blobId = Guid.NewGuid().ToString();
        var upload = await UploadAsync(strangerHttp, orgId, blobId, new byte[32]);
        Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);

        var download = await strangerHttp.GetAsync($"/v1/orgs/{orgId}/blobs/{blobId}");
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
    }

    [Fact]
    public async Task Blob_RejectsMissingOrInvalidId()
    {
        var (http, orgId) = await OwnerAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/orgs/{orgId}/blobs")
        {
            Content = new ByteArrayContent(new byte[16]),
        };
        var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var bad = await UploadAsync(http, orgId, "not-a-uuid", new byte[16]);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}
