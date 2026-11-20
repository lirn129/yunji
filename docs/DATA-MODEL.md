# 数据模型

## 设计约束

- 同一套模型跑 PostgreSQL 与 SQLite → 只用两库都支持的类型
- `uuid` 存 `TEXT(36)`（PG 用 `uuid` 也可，但为了迁移一致统一用 `text`）
- 二进制一律 `BLOB`（PG `bytea`，EF Core `byte[]` 自动映射）
- 时间统一 `timestamptz`/`TEXT ISO-8601`，由 EF Core 转换器处理
- 迁移：EF Core Migrations，PG 与 SQLite 各生成一套

## 表

```sql
-- 账号（无邮箱/密码）
accounts(
  id            text pk,              -- base58(sign_pk)，44 字符
  sign_pk       blob not null,        -- 32B Ed25519
  display_name  text null,
  created_at    timestamptz not null,
  last_seen_at  timestamptz not null
)

-- 登录挑战（5 分钟 TTL，用后即焚）
auth_challenges(
  id          text pk,
  account_id  text not null,
  nonce       blob not null,          -- 32B
  expires_at  timestamptz not null,
  used        bool not null default false
)

-- 刷新令牌（可撤销）
refresh_tokens(
  id          text pk,
  account_id  text not null,
  device_id   text not null,
  token_hash  blob not null,          -- SHA-256(token)
  expires_at  timestamptz not null,
  revoked     bool not null default false,
  created_at  timestamptz not null
)

-- 设备
devices(
  id          text pk,
  account_id  text not null,
  name        text not null,
  platform    text not null,          -- macos|windows|linux|android|ios
  last_seen_at timestamptz not null,
  revoked     bool not null default false
)

-- 组织
orgs(
  id            text pk,
  name          text not null,
  owner_id      text not null,
  key_version   int  not null default 1,
  rev_counter   bigint not null default 0,   -- 组织内单调 rev 分配器
  created_at    timestamptz not null,
  deleted_at    timestamptz null
)

-- 成员
org_members(
  org_id      text not null,
  account_id  text not null,
  role        text not null,          -- owner|admin|member
  key_version int  not null default 1,
  joined_at   timestamptz not null,
  removed_at  timestamptz null,
  pk (org_id, account_id)
)

-- 邀请（服务端只见 secret 哈希）
org_invites(
  id            text pk,
  org_id        text not null,
  secret_hash   blob not null,        -- 32B
  label         text null,
  max_uses      int  not null default 1,
  uses          int  not null default 0,
  expires_at    timestamptz not null,
  revoked       bool not null default false,
  created_by    text not null,
  created_at    timestamptz not null
)

-- 条目（密文；服务端不可读）
items(
  org_id        text not null,
  item_id       text not null,
  rev           bigint not null,
  type          text not null,        -- note|todo
  deleted       bool not null default false,
  key_version   int  not null default 1,
  wrapped_key   blob not null,        -- 60B
  nonce         blob not null,        -- 12B
  ciphertext    blob not null,
  size          int  not null,
  device_id     text not null,
  created_by    text not null,
  updated_by    text not null,
  created_at    timestamptz not null,
  updated_at    timestamptz not null,
  pk (org_id, item_id)
)
create index ix_items_org_rev on items(org_id, rev);
create index ix_items_org_updated on items(org_id, updated_at desc);

-- 幂等去重（7 天）
idempotency_keys(
  key         text pk,               -- Idempotency-Key
  account_id  text not null,
  response    blob not null,
  created_at  timestamptz not null
)

-- 附件元数据（内容在对象存储/磁盘）
blobs(
  org_id      text not null,
  blob_id     text not null,
  size        bigint not null,
  sha256      blob not null,
  created_by  text not null,
  created_at  timestamptz not null,
  pk (org_id, blob_id)
)
```

## 索引与约束

- `auth_challenges(expires_at)` + 定时清理
- `refresh_tokens(account_id, revoked)`
- `items(org_id, rev)` 唯一，作为同步游标
- `org_invites(org_id, revoked)`
- 外键在 PG 上启用；SQLite 打开 `PRAGMA foreign_keys=ON`

## rev 分配（并发安全）

PG：
```sql
UPDATE orgs SET rev_counter = rev_counter + 1
WHERE id = @org AND rev_counter >= @expectedRev
RETURNING rev_counter;
```
无返回行 → 409。SQLite 依赖单写者 + `BEGIN IMMEDIATE` 事务，逻辑一致。

## 客户端本地库（SQLCipher）

```sql
local_meta(key text pk, value blob)          -- account_id, cursor[orgId], omk[keyver]
local_orgs(org_id text pk, name text, role text, omk blob, key_version int, cursor bigint)
local_items(item_id text pk, org_id text, type text, rev bigint, dirty int,
            payload blob,                  -- 明文 JSON（整库加密，故可存明文）
            deleted int, updated_at text, server_updated_at text)
outbox(op_id text pk, org_id text, item_id text, base_rev bigint, body blob, created_at text, retries int)
conflicts(item_id text pk, org_id text, local_payload blob, remote_payload blob, created_at text)
```

## 数据保留

| 数据 | 保留 |
|---|---|
| tombstone | 30 天 |
| 软删组织 | 30 天 |
| 幂等记录 | 7 天 |
| 附件孤儿（无条目引用） | 30 天 |
| 挑战 nonce | 过期即删 |
