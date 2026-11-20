# 密码学设计（Knot v1）

> 所有算法均为标准原语，Rust(`knot-crypto`) 与 .NET 侧共享同一套测试向量。
> 前缀约定：所有 HKDF 均为 HKDF-SHA256，`salt = 空`，`info` 为 UTF-8 常量。

## 1. 根种子与身份串

```
seed            = 32 bytes  (CSPRNG)
identity_string = "knot1" + Base58( 0x01 || seed || CRC32(seed) )
```

- Base58 = Bitcoin 字母表（去除 0 O I l）
- 总长约 55 字符；`0x01` 为版本字节，便于未来升级（0x02 引入 Argon2 包裹）
- 身份串 **既是登录凭据也是恢复码**：任何设备输入即重建全部密钥
- UI 建议分 5 组展示（`knot1 xxxx xxxx ...`），复制时去掉空格

**派生（域分离，避免签名密钥被复用为加密密钥）**

```
prk       = HKDF-Extract(salt="", ikm=seed)
sign_seed = HKDF-Expand(prk, "knot/sign/ed25519/v1", 32)   -> Ed25519 种子
enc_seed  = HKDF-Expand(prk, "knot/enc/x25519/v1",  32)   -> X25519 私钥（内部 clamp）
vault_key = HKDF-Expand(prk, "knot/vault/v1",       32)   -> 本地库主密钥
personal  = HKDF-Expand(prk, "knot/personal/v1",    32)   -> 「仅自己可见」条目与归档密钥

sign_pk   = Ed25519-PublicKey(sign_seed)          (32B)
enc_pk    = X25519-PublicKey(enc_seed)            (32B)
```

- **账号 ID**：`base58(sign_pk)`（44 字符，自证明，服务端主键）
- **设备密钥**：每设备额外生成一对 Ed25519，登记到服务端用于「设备撤销」；MVP 用根身份签名设备证书 `cert = Sign(sign_seed, device_pk || device_name || issued_at)`

## 2. 组织密钥

```
OMK      = 32 bytes random        组织主密钥，永不离开客户端明文内存
keyver   = uint32                 密钥版本，轮换时 +1
subkey(tag) = HKDF-Expand(OMK, "knot/org/" + tag + "/v1", 32)
```

- `subkey("wrap")` → 包裹条目密钥
- `subkey("blob")` → 附件加密

## 3. 邀请串（直通模式）

```
invite_string = "kni1." + Base58(org_id(16)) + "." + Base58(secret(16)) + "." + Base58(blob)
blob = AES-256-GCM(
         key   = HKDF-Expand(secret, "knot/invite/v1", 32),
         nonce = 12B random,
         aad   = org_id,
         pt    = org_id(16) || OMK(32) || keyver(4) || expires_at(8) || invite_id(16)
       )  -> nonce || ct || tag
```

- 服务端只存 `invite_id` 与 `SHA-256(secret)`、有效期、使用次数、是否撤销
- 兑换：`POST /v1/orgs/{orgId}/join`，携带 `secret` 明文（TLS 内），服务端比对哈希后建成员关系
- **安全属性**：持有串即获得组织读权限。撤销邀请可阻止后续加入，但已泄露的 OMK 无法收回 → 轮换密钥（M6）
- 服务端**无法**从串中推出 OMK，因为 blob 的密钥来自 secret，而 secret 不入库（仅哈希）

## 4. 条目加密

**可见范围**

- `scope = org`：用 OMK 派生的 wrap key 包裹，组织成员均可解
- `scope = private`：用 `personal` 密钥（同样经 `knot/org/wrap/v1` 派生）包裹，
  其他成员即使拿到密文也无法解开；同步仍走服务端，便于自己多设备
- 解密时先试组织密钥，失败再试个人密钥；两者都失败说明无权查看


```
item_key     = 32 bytes random（每条目独立）
wrapped_key  = AES-256-GCM(subkey("wrap"), aad = item_id, pt = item_key)
payload      = AES-256-GCM(item_key,
                 nonce = 12B random,
                 aad   = item_id || '|' || type,
                 pt    = JSON{ title, body, todos[], tags[], meta })
```

- 存储：`wrapped_key(12+32+16=60B)`、`nonce(12B)`、`ciphertext`
- AAD 绑定 `item_id` 与 `type`：防止条目间密文互换、类型混淆
- `rev` 由服务端分配，加密时无法预知，因此不进入 AAD；回滚防护由客户端 `cursor` + 冲突检测负责
- 条目密钥 `item_key` 每条独立：即使 OMK 泄露，已知明文攻击面也被局限在单条
- 标题也加密；列表排序只用服务端 `updated_at` 与本地明文缓存

**密码锁定（wrapped_key v2）**

```
KEK        = Argon2id(password, salt(16), m=64MiB, t=3, p=1)
wrapped_key = 0x02 || salt(16) || AES-256-GCM(KEK, aad=item_id, pt=item_key)
本地 payload = "p2:" + b64(AES-256-GCM(item_key, aad="knot-locked:"+item_id, pt=JSON))
拉取缓存     = "r2:" + b64(nonce) + ":" + b64(ciphertext)   // 远端密文，解锁前不解
```

- 服务端只看到 `0x02` 开头的盲数据，无法区分密码
- `item_key` 只在解锁后的进程内存中存在；重启必须重新输入
- 改密码只重包裹 `item_key`（`0x02||salt'||AEAD(KEK', item_key)`），内容不动
- 取消密码：解密后用 vault key 重新封装为 `v1:`

**类型**

```jsonc
// note
{ "title": "...", "body": "markdown", "tags": ["..."], "pinned": false }
// todo
{ "title": "...", "items": [{ "id": "uuid", "text": "...", "done": false, "due": "2026-11-20" }],
  "repeat": null, "remindAt": null }
```

## 5. 本地库

- SQLite 加密：`PRAGMA key` 使用 `vault_key`（SQLCipher 构建）
- 当前实现（M2）：`items.payload` 落盘前以 `v1:` 前缀 + AES-256-GCM(vault_key) 密封，读取时在 Rust 内解密；旧明文行自动兼容
- 待办：整库 SQLCipher + 盲索引（M6），届时 `vault_key` 作为 `PRAGMA key`
- 本地索引只能对密文做 token 哈希（盲索引），不落明文关键词
- 屏蔽截图/剪贴板自动同步由 UI 层处理

## 6. 审计记录

```
audit_ciphertext = AES-256-GCM(HKDF(root, "knot/audit/v1"), aad = item_id)
root = OMK（组织条目）| personal（私有条目）
```

- 服务端只存密文 + 操作者 + 设备 + 时间
- 字段级 diff 由客户端在推送前计算（对比 `base_payload`）
- 私有条目的审计同样用 personal 加密，其他成员不可读

## 7. 可移植组织备份（.knotorg）

```
文件 = "KNOTORG1\n" + base64(blob)
blob = 0x01 || salt(16) || AES-256-GCM(Argon2id(备份密码, salt), aad="knot-backup")
pt   = JSON{ org, items[], attachments[] }
```

- 与身份无关：任何人拿到文件 + 密码即可恢复成一个新组织（当前账号成为创建者）
- 恢复时生成全新的 OMK，并重新封装普通条目与附件
- 密码锁定条目：原样搬运 `wrapped_key/nonce/ciphertext`（item_id 不变，AAD 仍匹配），
  恢复后仍需**原来的条目密码**；其附件因无法读取清单而不纳入备份
- 备份密码忘记 = 文件作废；条目密码忘记 = 该条目作废
- 恢复不保留：原始作者、创建/修改时间、条目权限规则、修改历史、成员关系；
  恢复后所有内容归属恢复者，新组织按默认权限（成员可读可改、创建者/管理员可删）

## 8. 归档格式（.knotbak）

```
文件内容 = "KNOTBAK1\n" + JSON{ orgId, sealed } + "\n"
sealed   = AES-256-GCM(HKDF(personal, "knot/archive/v1"), aad = orgId,
                        pt = JSON{ org, items[], attachments[] })
```

- 用个人密钥加密：只有持有同一身份串的设备能打开
- 导入时创建新组织、用新 OMK 重新封装附件，避免与现有条目冲突
- 明文导出（Markdown）不经过此格式，直接写入用户选择的目录

## 9. 组织密钥的自托管（账号密钥环）

```
selfbox = eph_pk(32) || nonce(12) || AES-256-GCM(
              key = HKDF(DH(eph_sk, enc_pk), "knot/selfbox/v1"),
              aad = org_id, pt = OMK(32))
```

- 客户端把 `selfbox` 上传到 `PUT /v1/me/keyring/{orgId}`，服务端只存字节
- 新设备用同一身份串登录 → 拉取 → 用 `enc_secret` 解开 → 恢复全部组织
- 服务端始终无法解开（DH 的私钥部分永远在客户端）

## 10. 令牌

```
JWT HS256(server_secret)  claims: { sub: <account_id>, dev: <device_id>, org: null, iat, exp, iss:"knot" }
access  24h
refresh 30d（绑定 device_id，可撤销）
```

## 11. 测试向量

已落盘为 `docs/test-vectors.json`（由 `server/tools/Knot.Vectors` 生成），Rust 侧 `crypto::tests::parity_with_server_vectors` 断言逐字节一致。覆盖：

1. `seed = 00..1f` → identity_string、sign_pk、enc_pk、account_id
2. HKDF 各 info 输出
3. 邀请串往返（生成 → 解析 → OMK 一致），篡改任意字节必须失败
4. 条目加解密往返 + AAD 改动必须失败
5. Base58 编解码边界（前导零、空、非法字符）
6. CRC32 校验位错误必须拒绝

## 12. 已知限制（须在 UI 与文档中明示）

- 身份串泄露 = 账号完全失守，且无法通过服务端找回
- 组织成员被移除后，若不轮换 OMK，其历史数据仍可解密
- 无元数据保护：服务端可见「谁在何时改了哪条记录」的时序与大小
- 附件大小与条目数量对服务端可见
