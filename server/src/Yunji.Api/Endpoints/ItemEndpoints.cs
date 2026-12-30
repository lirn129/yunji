using System.Text.Json;
using Yunji.Api.Infrastructure;
using Yunji.Api.Services;
using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Endpoints;

public static class ItemEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public record PutItemRequest(string? Type, bool Deleted, int? KeyVersion, string? WrappedKey, string? Nonce, string? Ciphertext, string? Scope);
    public record BatchOp(string? ItemId, long IfMatch, string? Type, bool Deleted, int? KeyVersion, string? WrappedKey, string? Nonce, string? Ciphertext, string? Scope);
    public record BatchRequest(List<BatchOp>? Ops);

    private readonly record struct UpsertOutcome(IResult Result, Item? Item, bool Ok, long Rev);

    public static RouteGroupBuilder MapItemEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/orgs/{orgId}/changes", ChangesAsync).RequireAuthorization();
        group.MapGet("/orgs/{orgId}/items/{itemId}", GetAsync).RequireAuthorization();
        group.MapPut("/orgs/{orgId}/items/{itemId}", PutAsync).RequireAuthorization();
        group.MapDelete("/orgs/{orgId}/items/{itemId}", DeleteAsync).RequireAuthorization();
        group.MapPost("/orgs/{orgId}/items/batch", BatchAsync).RequireAuthorization();
        return group;
    }

    private static object ToDto(Item i) => new
    {
        itemId = i.ItemId,
        rev = i.Rev,
        type = i.Type,
        deleted = i.Deleted,
        scope = i.Scope,
        keyVersion = i.KeyVersion,
        wrappedKey = Convert.ToBase64String(i.WrappedKey),
        nonce = Convert.ToBase64String(i.Nonce),
        ciphertext = Convert.ToBase64String(i.Ciphertext),
        size = i.Size,
        deviceId = i.DeviceId,
        createdBy = i.CreatedBy,
        updatedBy = i.UpdatedBy,
        createdAt = i.CreatedAt,
        updatedAt = i.UpdatedAt,
    };

    private static bool TryB64(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(value)) return false;
        var buffer = new byte[value.Length];
        if (!Convert.TryFromBase64String(value, buffer, out var written)) return false;
        bytes = buffer[..written];
        return true;
    }

    private static long ParseIfMatch(string? header, out bool ok)
    {
        ok = false;
        if (string.IsNullOrWhiteSpace(header)) return -1;
        var raw = header.Trim().Trim('"');
        if (raw == "*") { ok = true; return -2; }
        if (long.TryParse(raw, out var rev) && rev >= 0) { ok = true; return rev; }
        return -1;
    }

    private static IResult ConflictResult(Item current)
        => ApiError.Conflict("rev 冲突，请合并后重试",
            new { currentRev = current.Rev, itemId = current.ItemId, item = ToDto(current) });

    /// <summary>请求体校验：Base64 / 长度 / 类型。</summary>
    private static IResult? ValidateBody(string? type, string? wrappedKeyB64, string? nonceB64, string? ciphertextB64,
        out string kind, out byte[] wrappedKey, out byte[] nonce, out byte[] ciphertext)
    {
        kind = string.IsNullOrWhiteSpace(type) ? "note" : type.Trim().ToLowerInvariant();
        wrappedKey = nonce = ciphertext = [];

        if (!TryB64(wrappedKeyB64, out wrappedKey) || wrappedKey.Length < 32)
            return ApiError.BadRequest("wrappedKey 必须是 Base64（≥32 字节）");
        if (!TryB64(nonceB64, out nonce) || nonce.Length != 12)
            return ApiError.BadRequest("nonce 必须是 Base64（12 字节）");
        if (!TryB64(ciphertextB64, out ciphertext) || ciphertext.Length < 16)
            return ApiError.BadRequest("ciphertext 必须是 Base64（≥16 字节）");
        if (kind is not ("note" or "todo"))
            return ApiError.BadRequest("type 必须是 note 或 todo");
        if (ciphertext.Length > 1024 * 1024)
            return ApiError.BadRequest("条目超过 1 MiB 限制");
        return null;
    }

    private static async Task<UpsertOutcome> UpsertAsync(
        string orgId, string itemId, long ifMatch, PutItemRequest req,
        YunjiDbContext db, ChangeHub hub, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var me = await db.FindMembershipAsync(orgId, accountId);
        if (me is null) return new(ApiError.Forbidden("不是该组织成员"), null, false, 0);

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return new(ApiError.NotFound("组织不存在"), null, false, 0);
        var keyVersion = req.KeyVersion ?? 1;
        if (org.RotationInProgress)
        {
            // 轮换期间只接受目标版本：成员必须等新密钥下发后再写，避免旧密钥内容残留
            if (keyVersion != org.KeyVersion + 1)
                return new(ApiError.Create(409, "rotation_in_progress", "组织正在轮换密钥，请稍后重试",
                    new { keyVersion = org.KeyVersion }), null, false, 0);
        }
        else if (keyVersion != org.KeyVersion)
        {
            // 轮换完成后，旧版本密钥的写入一律拒绝，强制客户端重新取回密钥
            return new(ApiError.Create(409, "key_version_outdated", "组织密钥已更新，请重新同步后再保存",
                new { keyVersion = org.KeyVersion }), null, false, 0);
        }

        if (!Guid.TryParse(itemId, out _)) return new(ApiError.BadRequest("itemId 必须是 UUID"), null, false, 0);

        var invalid = ValidateBody(req.Type, req.WrappedKey, req.Nonce, req.Ciphertext,
            out var kind, out var wrappedKey, out var nonce, out var ciphertext);
        if (invalid is not null) return new(invalid, null, false, 0);

        var scope = string.IsNullOrWhiteSpace(req.Scope) ? "org" : req.Scope.Trim().ToLowerInvariant();
        if (scope is not ("org" or "private"))
            return new(ApiError.BadRequest("scope 只能是 org 或 private"), null, false, 0);

        var existing = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
        if (existing is not null && existing.Rev != ifMatch && ifMatch != -2)
            return new(ConflictResult(existing), existing, false, existing.Rev);
        if (existing is null && ifMatch != 0 && ifMatch != -2)
            return new(ApiError.Conflict("条目不存在，新建请使用 If-Match: 0", new { currentRev = 0 }), null, false, 0);

        if (existing is null)
        {
            if (!Services.ItemPermissions.CanCreate(org, me.Role))
                return new(ApiError.Forbidden("该组织仅管理员可新建内容"), null, false, 0);
        }
        else if (!await Services.ItemPermissions.CanAsync(db, orgId, itemId, accountId, me.Role, Services.ItemPermissions.Edit))
        {
            return new(ApiError.Forbidden("没有修改该条目的权限"), existing, false, existing.Rev);
        }

        var rev = await RevAllocator.AllocateAsync(db, orgId, ct);
        if (rev is null) return new(ApiError.NotFound("组织不存在"), null, false, 0);

        var now = DateTime.UtcNow;
        if (existing is null)
        {
            existing = new Item { OrgId = orgId, ItemId = itemId, CreatedBy = accountId, CreatedAt = now };
            db.Items.Add(existing);
        }

        existing.Rev = rev.Value;
        existing.Type = kind;
        existing.Scope = scope;
        existing.Deleted = req.Deleted;
        existing.KeyVersion = req.KeyVersion ?? 1;
        existing.WrappedKey = wrappedKey;
        existing.Nonce = nonce;
        existing.Ciphertext = ciphertext;
        existing.Size = ciphertext.Length;
        existing.DeviceId = ctx.User.DeviceId();
        existing.UpdatedBy = accountId;
        existing.UpdatedAt = now;
        ArchiveVersion(db, existing);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (e is DbUpdateConcurrencyException or DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var current = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
            return current is null
                ? new(ApiError.Conflict("并发写入冲突", new { currentRev = 0 }), null, false, 0)
                : new(ConflictResult(current), current, false, current.Rev);
        }

        hub.Publish(new ChangeEvent(orgId, rev.Value, itemId, req.Deleted, existing.DeviceId));
        return new(Results.Json(new { itemId, rev = rev.Value, updatedAt = now }, options: Json), existing, true, rev.Value);
    }

    /// <summary>每次写入都留一份密文快照，供历史回滚。</summary>
    private static void ArchiveVersion(YunjiDbContext db, Item item)
    {
        db.ItemVersions.Add(new ItemVersion
        {
            Id = Guid.NewGuid().ToString("N"),
            OrgId = item.OrgId,
            ItemId = item.ItemId,
            Rev = item.Rev,
            Type = item.Type,
            Scope = item.Scope,
            Deleted = item.Deleted,
            KeyVersion = item.KeyVersion,
            WrappedKey = item.WrappedKey,
            Nonce = item.Nonce,
            Ciphertext = item.Ciphertext,
            Size = item.Size,
            ActorId = item.UpdatedBy,
            DeviceId = item.DeviceId,
            CreatedAt = item.UpdatedAt,
        });
    }

    private static async Task<IResult> ChangesAsync(string orgId, long? cursor, int? limit, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var accountId = ctx.User.AccountId();
        var me = await db.FindMembershipAsync(orgId, accountId);
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var from = Math.Max(0, cursor ?? 0);
        var take = Math.Clamp(limit ?? 200, 1, 500);
        var rows = await db.Items
            .Where(i => i.OrgId == orgId && i.Rev > from)
            .OrderBy(i => i.Rev)
            .Take(take + 1)
            .ToListAsync(ct);

        var hasMore = rows.Count > take;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = rows.Count == 0 ? from : rows[^1].Rev;

        // 读取级权限过滤：游标仍按原始 rev 推进，未授权条目不会泄露密文
        IEnumerable<Item> visible = rows;
        if (!OrgRoles.CanManage(me.Role))
        {
            var itemIds = rows.Select(i => i.ItemId).ToList();
            var rules = await db.ItemAcls
                .Where(r => r.OrgId == orgId && itemIds.Contains(r.ItemId))
                .ToListAsync(ct);
            var grouped = rules.GroupBy(r => r.ItemId).ToDictionary(g => g.Key, g => g.ToList());
            visible = rows.Where(i => Services.ItemPermissions.CanRead(
                i, accountId, me.Role, grouped.TryGetValue(i.ItemId, out var list) ? list : []));
        }

        return Results.Json(new
        {
            items = visible.Select(ToDto),
            nextCursor,
            hasMore,
        }, options: Json);
    }

    private static async Task<IResult> GetAsync(string orgId, string itemId, YunjiDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var item = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
        if (item is null) return ApiError.NotFound("条目不存在");
        if (!await Services.ItemPermissions.CanReadAsync(db, orgId, itemId, ctx.User.AccountId(), me.Role))
            return ApiError.Forbidden("没有查看该条目的权限");
        return Results.Json(ToDto(item), options: Json);
    }

    private static async Task<IResult> PutAsync(string orgId, string itemId, PutItemRequest req, YunjiDbContext db, ChangeHub hub, HttpContext ctx, CancellationToken ct)
    {
        var ifMatch = ParseIfMatch(ctx.Request.Headers.IfMatch.ToString(), out var ok);
        if (!ok) return ApiError.BadRequest("缺少或非法的 If-Match 头（新建使用 If-Match: 0）");

        var idemKey = ctx.Request.Headers["Idempotency-Key"].ToString();
        if (!string.IsNullOrWhiteSpace(idemKey))
        {
            var cached = await db.IdempotencyKeys.FirstOrDefaultAsync(k => k.Key == idemKey && k.AccountId == ctx.User.AccountId(), ct);
            if (cached is not null)
                return Results.Bytes(cached.Response, "application/json");
        }

        var outcome = await UpsertAsync(orgId, itemId, ifMatch, req, db, hub, ctx, ct);

        if (outcome.Ok && !string.IsNullOrWhiteSpace(idemKey))
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { itemId, rev = outcome.Rev }, Json);
            db.IdempotencyKeys.Add(new IdempotencyKey
            {
                Key = idemKey,
                AccountId = ctx.User.AccountId(),
                Response = payload,
                CreatedAt = DateTime.UtcNow,
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { /* 并发同 key：以先落库者为准，忽略 */ }
        }

        return outcome.Result;
    }

    private static async Task<IResult> DeleteAsync(string orgId, string itemId, YunjiDbContext db, ChangeHub hub, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");

        var ifMatch = ParseIfMatch(ctx.Request.Headers.IfMatch.ToString(), out var ok);
        if (!ok) return ApiError.BadRequest("缺少或非法的 If-Match 头");

        var org = await db.RequireOrgAsync(orgId);
        if (org is null) return ApiError.NotFound("组织不存在");
        if (org.RotationInProgress)
            return ApiError.Create(409, "rotation_in_progress", "组织正在轮换密钥，请稍后重试",
                new { keyVersion = org.KeyVersion });

        var existing = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
        if (existing is null) return ApiError.NotFound("条目不存在");
        if (!await Services.ItemPermissions.CanAsync(db, orgId, itemId, ctx.User.AccountId(), me.Role, Services.ItemPermissions.Delete))
            return ApiError.Forbidden("没有删除该条目的权限");
        if (existing.Rev != ifMatch) return ConflictResult(existing);
        if (existing.Deleted)
            return Results.Json(new { itemId, rev = existing.Rev, updatedAt = existing.UpdatedAt, deleted = true }, options: Json);

        var rev = await RevAllocator.AllocateAsync(db, orgId, ct);
        if (rev is null) return ApiError.NotFound("组织不存在");

        existing.Rev = rev.Value;
        existing.Deleted = true;
        existing.DeviceId = ctx.User.DeviceId();
        existing.UpdatedBy = ctx.User.AccountId();
        existing.UpdatedAt = DateTime.UtcNow;
        ArchiveVersion(db, existing);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await db.Items.FirstAsync(i => i.OrgId == orgId && i.ItemId == itemId, ct);
            return ConflictResult(current);
        }

        hub.Publish(new ChangeEvent(orgId, rev.Value, itemId, true, existing.DeviceId));
        return Results.Json(new { itemId, rev = rev.Value, updatedAt = existing.UpdatedAt, deleted = true }, options: Json);
    }

    private static async Task<IResult> BatchAsync(string orgId, BatchRequest req, YunjiDbContext db, ChangeHub hub, HttpContext ctx, CancellationToken ct)
    {
        var me = await db.FindMembershipAsync(orgId, ctx.User.AccountId());
        if (me is null) return ApiError.Forbidden("不是该组织成员");
        if (req.Ops is null || req.Ops.Count == 0) return ApiError.BadRequest("ops 不能为空");
        if (req.Ops.Count > 200) return ApiError.BadRequest("单批最多 200 条");

        var results = new List<object>(req.Ops.Count);
        foreach (var op in req.Ops)
        {
            if (string.IsNullOrWhiteSpace(op.ItemId))
            {
                results.Add(new { itemId = op.ItemId, ok = false, error = "itemId 不能为空" });
                continue;
            }

            var outcome = await UpsertAsync(orgId, op.ItemId, op.IfMatch,
                new PutItemRequest(op.Type, op.Deleted, op.KeyVersion, op.WrappedKey, op.Nonce, op.Ciphertext, op.Scope),
                db, hub, ctx, ct);
            results.Add(outcome.Ok
                ? new { itemId = op.ItemId, ok = true, rev = outcome.Rev }
                : new { itemId = op.ItemId, ok = false, currentRev = outcome.Item?.Rev ?? 0 });
            db.ChangeTracker.Clear();
        }
        return Results.Json(new { results }, options: Json);
    }
}
