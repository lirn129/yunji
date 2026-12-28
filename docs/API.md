# HTTP API 规范（v1）

- Base URL：`https://<host>/v1`
- 内容类型：`application/json; charset=utf-8`（附件走 `application/octet-stream`）
- 鉴权：除 `/v1/auth/*`、`/healthz` 外均需 `Authorization: Bearer <jwt>`
- 时间：ISO-8601 UTC；ID：UUIDv7（16 字节，接口用标准 UUID 字符串）
- 二进制字段统一 Base64（便于跨语言与 SQLite/PG 兼容）
- 错误统一体：

```json
{ "error": { "code": "conflict", "message": "rev mismatch", "details": { "currentRev": 42 } } }
```

| code | HTTP | 含义 |
|---|---|---|
| `invalid_request` | 400 | 参数校验失败 |
| `unauthorized` | 401 | 令牌缺失/过期 |
| `forbidden` | 403 | 非组织成员或角色不足 |
| `not_found` | 404 | 资源不存在 |
| `conflict` | 409 | rev 冲突 / 邀请已用尽 |
| `rate_limited` | 429 | 限流 |

## 1. 身份与鉴权

### POST /auth/challenge

```json
{ "accountId": "base58(pubkey)" }
```
→ `201 { "challengeId": "uuid", "nonce": "base64(32B)", "expiresAt": "..." }`

首次登录时若账号不存在，服务端**自动创建**（displayName 可空）。

### POST /auth/verify

```json
{ "challengeId": "uuid", "deviceId": "uuid", "deviceName": "MacBook",
  "platform": "macos", "signature": "base64(64B)", "publicKey": "base64(32B)" }
```
签名原文：`"yunji-auth-v1\n" + challengeId + "\n" + base64(nonce)`

→ `200 { "accessToken": "...", "refreshToken": "...", "expiresIn": 86400,
        "account": { "id": "...", "displayName": null } }`

### POST /auth/refresh
`{ "refreshToken": "..." }` → 同上（轮换 refreshToken）

### POST /auth/logout
`{ "refreshToken": "..." }` → `204`

### GET /me
→ `{ "id", "displayName", "createdAt", "devices": [...] }`

### PATCH /me
`{ "displayName": "狸猫" }` → `200`

### DELETE /me/devices/{deviceId}
撤销设备（其 refreshToken 全部失效）→ `204`

## 2. 组织

### POST /orgs
```json
{ "name": "家庭", "omkProof": "base64(32B)" }   // omkProof = HMAC-SHA256(OMK, "yunji-org-name") 仅用于校验串完整性
```
→ `201 { "id", "name", "role": "owner", "memberCount": 1, "createdAt" }`
> 组织名明文（非敏感），便于邀请前展示；如需隐藏可改用 `nameEnc`（M6）。

### GET /orgs
→ `[{ id, name, role, memberCount, keyVersion, createdAt, lastActivityAt }]`

### GET /orgs/{orgId}
→ `{ id, name, role, keyVersion, members: [{ accountId, displayName, role, joinedAt, deviceCount }] }`

### PATCH /orgs/{orgId}      （owner/admin）
`{ "name": "...", "createPolicy": "everyone|admins" }` → `200`
- `name` 需要管理员；`createPolicy` 仅创建者可改

### DELETE /orgs/{orgId}     （owner）
→ `204`（软删，30 天后清理）

### PATCH /orgs/{orgId}/members/{accountId}   （owner）
```json
{ "role": "admin" }   // admin | member
```
→ `200 { accountId, role }`
- 只有创建者能调整角色；不能修改创建者；不能修改自己
- 管理员可创建邀请、移除普通成员；**只有创建者能移除管理员**

### DELETE /orgs/{orgId}/members/{accountId}   （owner/admin）
→ `204`。被移除者的密钥环与成员关系同时删除；响应头 `X-Recommend-Key-Rotation: true` 提示创建者轮换密钥

### POST /orgs/{orgId}/rotation/begin      （owner）
`{ "keyVersion": 1 }` → `200 { keyVersion: 2, fromKeyVersion: 1, startedAt }`
- 校验所有成员都已上传 `enc_pk`，否则 `409` 并列出缺失账号
- 轮换期间：该组织的条目写入/删除只接受 `keyVersion = 目标版本`，其余返回 `409 rotation_in_progress`

### PUT /orgs/{orgId}/rotation/keyring     （owner，轮换期间）
```json
{ "entries": [{ "accountId": "<base58>", "wrapped": "base64(selfbox)" }] }
```
→ `200 { count, keyVersion }`。只能给当前成员分发；信封内容是 OMK 历史数组。

### POST /orgs/{orgId}/rotation/complete   （owner）
→ `200 { keyVersion }`；若有成员未收到信封则 `409` 并列出账号。

### POST /orgs/{orgId}/rotation/cancel     （owner）
→ `200 { keyVersion }`，放弃本次轮换（仅在尚未重封内容前安全）。

### POST /me/rotate-identity               （当前身份）
```json
{ "newAccountId": "<base58>", "newSignPublicKey": "base64(32B)",
  "newEncPublicKey": "base64(32B)", "proof": "base64(Ed25519)" }
```
- `proof` 对 `"yunji-identity-v1\n{old}\n{new}"` 签名，证明持有新身份
- 迁移成员关系（含所有权）、条目级授权；删除旧密钥环、撤销旧刷新令牌与设备；旧账号停用
- 旧身份之后的登录返回 `403`；旧 access token 虽未过期，但已无组织成员关系

### 条目历史版本
- `GET /orgs/{orgId}/items/{itemId}/versions?take=30` → 快照列表（rev / 时间 / 操作者）
- `GET /orgs/{orgId}/items/{itemId}/versions/{versionId}` → 含密文，可用于恢复
- 快照保留 90 天；恢复 = 把旧密文作为新版本写入（服务端同样归档与审计）

### 审计链字段
`GET /orgs/{orgId}/items/{itemId}/audit` 每条记录新增 `seq`、`prevHash`、`hash`、`createdAtMs`；
旧记录 `seq=0`。客户端应重算 `hash` 并与本机链头比对。

## 3. 邀请

### POST /orgs/{orgId}/invites        （owner/admin）
```json
{ "inviteId": "uuid（客户端生成，需嵌入密文）",
  "secretHash": "base64(32B SHA-256)",
  "expiresInHours": 72, "maxUses": 1, "label": "给老婆" }
```
→ `201 { inviteId, label, maxUses, uses, expiresAt, revoked }`

> 流程：客户端本地生成 `secret(16B)` 与 `blob`（内含 OMK）→ 只把 `secretHash/inviteId/策略` 上传 → 展示给用户的完整串 `yji1.<orgB58>.<secretB58>.<blobB58>` 由客户端拼装。服务端永远拿不到 secret 明文，更拿不到 OMK。

### GET /orgs/{orgId}/invites
→ `[{ inviteId, label, expiresAt, maxUses, uses, revoked, createdAt }]`

### DELETE /orgs/{orgId}/invites/{inviteId}
→ `204`

### POST /orgs/{orgId}/join
```json
{ "secret": "base58(16B)", "deviceId": "uuid", "deviceName": "...", "platform": "android" }
```
→ `201 { "orgId", "name", "role": "member", "keyVersion": 1 }`
错误：`conflict/invite_exhausted`、`not_found/invite_expired`

## 4. 条目（密文）

### GET /orgs/{orgId}/changes?cursor=0&limit=200
→
```json
{ "items": [ { "itemId": "...", "rev": 43, "type": "note",
               "deleted": false, "updatedAt": "...", "deviceId": "...",
               "wrappedKey": "base64", "nonce": "base64", "ciphertext": "base64",
               "size": 512, "keyVersion": 1 } ],
  "nextCursor": 43, "hasMore": false }
```
`cursor` 为上次最大 rev；服务端按 rev 升序返回。

### PUT /orgs/{orgId}/items/{itemId}
头：`If-Match: <rev>`（新建用 `0`），`Idempotency-Key: <uuid>`
```json
{ "type": "note", "deleted": false, "wrappedKey": "base64",
  "nonce": "base64", "ciphertext": "base64", "keyVersion": 1 }
```
→ `200 { "itemId", "rev": 44, "updatedAt" }`
→ `409 { "error": { "code": "conflict", "details": { "currentRev": 41, "item": {...} } } }`

### GET /orgs/{orgId}/items/{itemId}
→ 单条（含当前 rev，用于冲突合并）

### DELETE /orgs/{orgId}/items/{itemId}
头 `If-Match` → 写 tombstone，`200 { "rev" }`

### POST /orgs/{orgId}/items/batch
`{ "ops": [ { "itemId", "ifMatch", "type", "deleted", "wrappedKey", "nonce", "ciphertext", "keyVersion" } ] }`
→ `{ "results": [ { "itemId", "ok": true, "rev": 45 } | { "itemId", "ok": false, "conflict": {...} } ] }`

## 5. 附件

### POST /orgs/{orgId}/blobs
头：`X-Blob-Id: uuid`、`Idempotency-Key`
Body：密文二进制（客户端 AES-256-GCM(`subkey("blob")`)，服务端不解析）
→ `201 { "blobId", "size", "sha256": "base64" }`

### GET /orgs/{orgId}/blobs/{blobId}
→ 二进制；`ETag` 为 sha256

### DELETE /orgs/{orgId}/blobs/{blobId}
→ `204`（条目删除 30 天后由清理任务调用）

## 6. 条目权限与审计

### GET /orgs/{orgId}/items/{itemId}/acl
→
```json
{ "itemId": "...", "createdBy": "...", "canManage": true,
  "defaults": { "canEdit": true, "canDelete": false, "canAdd": true },
  "rules": [ { "principalType": "everyone|user", "principalId": "",
               "canEdit": true, "canDelete": false, "canAdd": true } ] }
```

### PUT /orgs/{orgId}/items/{itemId}/acl     （创建者 / 管理员）
```json
{ "rules": [ { "principalType": "user", "principalId": "账号ID",
               "canEdit": true, "canDelete": false, "canAdd": true } ] }
```
- 规则替换式保存；`user` 优先于 `everyone`；无规则 = 组织默认
- 想表达「只有创建者/管理员」：写一条 `everyone` 且三个动作全 false

### GET /orgs/{orgId}/items/{itemId}/audit?take=50&before=ISO
→ `[{ id, actorId, deviceId, createdAt, ciphertext }]`（密文由客户端解密）

### POST /orgs/{orgId}/items/{itemId}/audit
```json
{ "id": "uuid（幂等键，可选）", "ciphertext": "base64" }
```
→ `201 { id, createdAt }`；同 id 重复提交返回 `200`

### 服务端强制规则
- 创建者、组织管理员：始终可编辑/删除
- 私有条目（`scope=private`）：默认仅创建者可写
- 有 ACL：按命中规则；无 ACL：成员可编辑/加项，不可删除
- 新建条目：受组织 `createPolicy` 限制

## 7. 账号密钥环（换设备恢复组织）

### GET /me/keyring
→ `[{ "orgId": "...", "wrapped": "base64", "updatedAt": "..." }]`

### PUT /me/keyring/{orgId}
```json
{ "wrapped": "base64(eph_pk32 || nonce12 || ct)" }
```
→ `201 { orgId, updatedAt }`；非组织成员 → 403

> `wrapped` 是客户端用**自己身份公钥**做的 X25519 密封盒，服务端不解析。

## 8. 实时

### GET /v1/events?orgId=...&since=<rev>
Server-Sent Events，事件：
```
event: change
data: {"orgId":"...","rev":46,"itemId":"...","deleted":false,"deviceId":"..."}
```
MVP 用 SSE（比 SignalR 依赖少，移动端省电）；断线重连后走 `/changes?cursor=` 补齐。

### GET /healthz
→ `{ "status": "ok", "db": "postgres", "version": "0.2.0" }`

## 9. 限流与配额（默认值，可配置）

| 端点 | 限制 |
|---|---|
| `/auth/challenge` | 10 次/分钟/IP |
| `/auth/verify` | 20 次/分钟/IP |
| 写入 | 120 次/分钟/账号 |
| 单条密文 | ≤ 1 MiB |
| 单附件 | ≤ 100 MiB |


## 评论 / 动态 / 在线 / 账号

### GET /orgs/{orgId}/items/{itemId}/comments
→ `[{ id, authorId, deviceId, createdAt, deleted, ciphertext|null }]`（倒序，默认 100 条）

### POST /orgs/{orgId}/items/{itemId}/comments
```json
{ "id": "uuid", "ciphertext": "base64" }
```
→ `201`；评论正文由客户端用 `HKDF(root, "yunji/comment/v1")` 加密，AAD = item_id。

### DELETE /orgs/{orgId}/items/{itemId}/comments/{commentId}
→ `204`。作者可删自己的评论，管理员/创建者可删任意；软删除后 `ciphertext` 置空。

### GET /v1/activity?take=50&before=<iso>
跨组织聚合审计与评论，按时间倒序（最多 100 条）：
`[{ kind: "audit|comment", orgId, orgName, itemId, id, actorId, deviceId, createdAt, createdAtMs, ciphertext }]`

### GET /orgs/{orgId}/presence
→ `[{ accountId, deviceId, itemId|null, updatedAt }]`，45 秒无心跳自动过期。

### POST /orgs/{orgId}/presence
```json
{ "itemId": "uuid|null" }
```
上报心跳（建议 15 秒），返回组织内当前在线列表。

### POST /orgs/{orgId}/transfer-owner
```json
{ "accountId": "<base58>" }
```
→ `200 { ownerId, myRole: "admin", targetRole: "owner" }`。仅创建者可操作，目标须为现有成员。

### DELETE /v1/me
注销并删除账号数据：
- 仍是多人组织创建者 → `409` 并列出组织，必须先转让或删除
- 只有自己的组织会被整体删除（条目、附件、审计、版本、评论、邀请）
- 其他组织：退出并删除密钥环与个人授权；评论保留占位
- 服务端明确不阻止同一身份串重新注册（account_id 自证明），但数据已清空
