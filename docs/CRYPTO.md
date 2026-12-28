# 密码学设计（Yunji v1）

> 所有算法均为标准原语，Rust(`yunji-crypto`) 与 .NET 侧共享同一套测试向量。
> 前缀约定：所有 HKDF 均为 HKDF-SHA256，`salt = 空`，`info` 为 UTF-8 常量。

## 1. 根种子与身份串

```
seed            = 32 bytes  (CSPRNG)
identity_string = "yunji1" + Base58( 0x01 || seed || CRC32(seed) )
```

- Base58 = Bitcoin 字母表（去除 0 O I l）
- 总长约 55 字符；`0x01` 为版本字节，便于未来升级（0x02 引入 Argon2 包裹）
- 身份串 **既是登录凭据也是恢复码**：任何设备输入即重建全部密钥
- UI 建议分 5 组展示（`yunji1 xxxx xxxx ...`），复制时去掉空格

**派生（域分离，避免签名密钥被复用为加密密钥）**

```
prk       = HKDF-Extract(salt="", ikm=seed)
sign_seed = HKDF-Expand(prk, "yunji/sign/ed25519/v1", 32)   -> Ed25519 种子
enc_seed  = HKDF-Expand(prk, "yunji/enc/x25519/v1",  32)   -> X25519 私钥（内部 clamp）
vault_key = HKDF-Expand(prk, "yunji/vault/v1",       32)   -> 本地库主密钥
personal  = HKDF-Expand(prk, "yunji/personal/v1",    32)   -> 「仅自己可见」条目与归档密钥

sign_pk   = Ed25519-PublicKey(sign_seed)          (32B)
enc_pk    = X25519-PublicKey(enc_seed)            (32B)
```

- **账号 ID**：`base58(sign_pk)`（44 字符，自证明，服务端主键）
- **设备密钥**：每设备额外生成一对 Ed25519，登记到服务端用于「设备撤销」；MVP 用根身份签名设备证书 `cert = Sign(sign_seed, device_pk || device_name || issued_at)`

## 2. 组织密钥

```
OMK      = 32 bytes random        组织主密钥，永不离开客户端明文内存
keyver   = uint32                 密钥版本，轮换时 +1
subkey(tag) = HKDF-Expand(OMK, "yunji/org/" + tag + "/v1", 32)
```

- `subkey("wrap")` → 包裹条目密钥
- `subkey("blob")` → 附件加密

## 3. 邀请串（直通模式）

```
invite_string = "yji1." + Base58(org_id(16)) + "." + Base58(secret(16)) + "." + Base58(blob)
blob = AES-256-GCM(
         key   = HKDF-Expand(secret, "yunji/invite/v1", 32),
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
- `scope = private`：用 `personal` 密钥（同样经 `yunji/org/wrap/v1` 派生）包裹，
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
本地 payload = "p2:" + b64(AES-256-GCM(item_key, aad="yunji-locked:"+item_id, pt=JSON))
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
audit_ciphertext = AES-256-GCM(HKDF(root, "yunji/audit/v1"), aad = item_id)
root = OMK（组织条目）| personal（私有条目）
```

- 服务端只存密文 + 操作者 + 设备 + 时间
- 字段级 diff 由客户端在推送前计算（对比 `base_payload`）
- 私有条目的审计同样用 personal 加密，其他成员不可读

### 审计链（防静默删改）

每条审计记录带条目内序号 `seq`、前一条哈希 `prev_hash` 与本条哈希 `hash`：

```
canonical = "yunji-audit-v1\n{org_id}\n{item_id}\n{seq}\n{prev_hash}\n{id}\n{actor_id}\n{device_id}\n{created_at_ms}\n{ciphertext_b64}"
hash = lowercase_hex(SHA-256(canonical))
```

- 客户端加载历史时逐条重算哈希并检查 `seq` 连续、`prev_hash` 衔接
- 同时在本机记住最新链头（`seq:hash`）：服务端若删除尾部、替换某条记录，会与本地链头不一致
- 服务端仍可整体回滚整条链（需要客户端从未见过新记录），但任何被客户端看过的删改都会被发现
- 升级前的旧记录 `seq=0`，不参与链校验；链从第一条新记录重新开始

## 6.1 评论

```
comment_ciphertext = AES-256-GCM(HKDF(root, "yunji/comment/v1"), aad = item_id)
root = OMK（组织条目）| personal（私有条目）
```

- 与审计使用不同子密钥，互不复用
- 服务端只存密文、作者、设备与时间；删除评论会清空密文只留占位
- 动态流会把评论与审计一起返回，客户端按 `kind` 选择 `open_comment` / `open_audit`

## 7. 可移植组织备份（.yunjiorg）

```
文件 = "YUNJIORG1\n" + base64(blob)
blob = 0x01 || salt(16) || AES-256-GCM(Argon2id(备份密码, salt), aad="yunji-backup")
pt   = JSON{ org, items[], attachments[] }
```

- 与身份无关：任何人拿到文件 + 密码即可恢复成一个新组织（当前账号成为创建者）
- 恢复时生成全新的 OMK，并重新封装普通条目与附件
- 密码锁定条目：原样搬运 `wrapped_key/nonce/ciphertext`（item_id 不变，AAD 仍匹配），
  恢复后仍需**原来的条目密码**；其附件因无法读取清单而不纳入备份
- 备份密码忘记 = 文件作废；条目密码忘记 = 该条目作废
- 恢复不保留：原始作者、创建/修改时间、条目权限规则、修改历史、成员关系；
  恢复后所有内容归属恢复者，新组织按默认权限（成员可读可改、创建者/管理员可删）

## 8. 归档格式（.yunjibak）

```
文件内容 = "YUNJIBAK1\n" + JSON{ orgId, sealed } + "\n"
sealed   = AES-256-GCM(HKDF(personal, "yunji/archive/v1"), aad = orgId,
                        pt = JSON{ org, items[], attachments[] })
```

- 用个人密钥加密：只有持有同一身份串的设备能打开
- 导入时创建新组织、用新 OMK 重新封装附件，避免与现有条目冲突
- 明文导出（Markdown）不经过此格式，直接写入用户选择的目录

## 9. 组织密钥的自托管（账号密钥环）

```
selfbox = eph_pk(32) || nonce(12) || AES-256-GCM(
              key = HKDF(DH(eph_sk, enc_pk), "yunji/selfbox/v1"),
              aad = org_id, pt = OMK(32))
```

- 客户端把 `selfbox` 上传到 `PUT /v1/me/keyring/{orgId}`，服务端只存字节
- 新设备用同一身份串登录 → 拉取 → 用 `enc_secret` 解开 → 恢复全部组织
- 服务端始终无法解开（DH 的私钥部分永远在客户端）

## 10. 密钥轮换与身份轮换

### 组织密钥轮换（移除成员后必做）

```
新 OMK = random(32)
条目：open_item(旧 OMK, ciphertext) → seal_item(新 OMK, payload)
附件：open_blob(旧 OMK, blob) → seal_blob(新 OMK, 新 blob_id) → 改写 payload.attachments[].id
信封：JSON 数组 [旧 OMK…, 新 OMK] → seal_to(成员 enc_pk, aad = org_id)
```

1. `POST /orgs/{orgId}/rotation/begin`：组织进入轮换态，版本目标 = 当前 +1
2. 轮换期间服务端拒绝其它版本密钥的写入与删除，避免旧密钥内容残留
3. 创建者重新封装所有条目与附件，再把「OMK 历史数组」逐一密封给当前成员的 X25519 公钥
4. `PUT /orgs/{orgId}/rotation/keyring` 托管信封；`POST /rotation/complete` 校验全员到手后提升 `key_version`
5. 成员下次同步发现 `keyVersion` 变大 → 取回自己的信封 → 解开得到新 OMK 与历史，重置游标重拉

- 被移除成员的密钥环行会立即删除；它保留的旧 OMK 只能解开**轮换前**的密文
- 条目密码锁定的条目与 OMK 无关（由密码派生），无需重新封装
- 私有条目用个人密钥，轮换不影响
- 中断后重试：新 OMK 暂存在发起设备的本地库里，再次点击会继续

### 身份轮换（身份串泄露应急）

```
message = "yunji-identity-v1\n{old_account_id}\n{new_account_id}"
proof   = Ed25519_sign(new_identity_seed, message)
```

1. 客户端生成新身份（不落盘），用新私钥签名证明持有
2. `POST /me/rotate-identity`：创建新账号，迁移组织成员关系、组织所有权、条目级授权；
   删除旧账号的密钥环、撤销其刷新令牌与设备，并把旧账号标记为停用
3. 旧身份：不能再登录；即使旧 access token 未过期，也已不是任何组织成员
4. 新身份登录后，对每个自己拥有的组织执行一次密钥轮换，旧身份从此解不开新内容

## 11. 令牌

```
JWT HS256(server_secret)  claims: { sub: <account_id>, dev: <device_id>, org: null, iat, exp, iss:"yunji" }
access  24h
refresh 30d（绑定 device_id，可撤销）
```

## 12. 测试向量

已落盘为 `docs/test-vectors.json`（由 `server/tools/Yunji.Vectors` 生成），Rust 侧 `crypto::tests::parity_with_server_vectors` 断言逐字节一致。覆盖：

1. `seed = 00..1f` → identity_string、sign_pk、enc_pk、account_id
2. HKDF 各 info 输出
3. 邀请串往返（生成 → 解析 → OMK 一致），篡改任意字节必须失败
4. 条目加解密往返 + AAD 改动必须失败
5. Base58 编解码边界（前导零、空、非法字符）
6. CRC32 校验位错误必须拒绝

## 13. 已知限制（须在 UI 与文档中明示）

- 身份串泄露后可用「轮换身份」止损，但会话中途被截获的内容无法追回
- 组织成员被移除后必须轮换 OMK；轮换前它已下载的旧密文无法追回
- 审计链只能发现删改，不能阻止服务端整体丢弃最近记录（从未被客户端见过的部分）
- 在线状态只在服务端内存中保存，单实例有效，45 秒过期
- 多账号的本地数据按账号分库，但共用同一台设备的系统通知与托盘
- 无元数据保护：服务端可见「谁在何时改了哪条记录」的时序与大小
- 附件大小与条目数量对服务端可见
