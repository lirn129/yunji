# 权限、密码与审计（设计规格）

> 目标：条目级（笔记/待办）权限、内容密码、字段级修改历史。
> 关键约束：服务端看不到明文，但仍要能**强制执行写权限**。

## 1. 权限模型

### 作用对象
单个条目（note / todo），例如「家庭账本」只有 A、B 能改，其他成员只能看。

### 动作
| 动作 | 含义 | 由谁强制 |
|---|---|---|
| read | 能否解密查看 | 客户端密钥（第二期：按成员封装） |
| edit | 能否提交新版本 / 待办打勾 | **服务端**（ACL 校验，防绕过） |
| delete | 能否删除（墓碑） | **服务端** |
| create | 能否在组织内新建条目 | 服务端（组织级策略） |
| add | 能否往别人的待办清单里加项 | 等价于 edit（同一份密文） |

### 主体
- `everyone`：组织全体成员
- `user:<accountId>`：点名成员
- 创建者/管理员始终保留管理权（可改 ACL）

### 存储（服务端可见的元数据）
```sql
item_acl(
  org_id, item_id,
  principal_type,   -- everyone | user
  principal_id,     -- everyone 时为空
  can_read, can_edit, can_delete,
  updated_at, updated_by
)
```
无记录 = 继承组织默认：所有成员可读、可编辑；创建者与管理员可删。

### 强制点
`PUT /items/{id}`、`DELETE /items/{id}`、`batch` 三个入口统一校验；无权限返回 `403 forbidden`。
客户端离线编辑后同步被拒 → 本地标记只读并提示「权限不足，修改未上传」。

## 1.5 编辑锁（软锁）

- 目的：防止误触/误输入，不是安全控制
- 存储：`payload.editingLocked`（随内容同步，所有客户端一致）
- 行为：锁定后输入框只读，但**可以选中与复制**；
  只有产生修改的动作（输入、粘贴、勾选、加项、删除、改标签/置顶/可见性）才弹确认；
  确认后本次编辑临时解锁，离开条目自动恢复锁定；「取消锁定」永久关闭
- 服务端不感知，也不强制；真正阻止他人修改的是 ACL 与条目密码

## 2. 密码

### 语义（待定，见问题 2）
**硬密码（推荐）**：`Argon2id(password, salt) → KEK`，用 KEK 包裹条目密钥。
- 服务端有密文但无密码，无法解密
- 忘记密码 = 该条目永久不可恢复（需在 UI 明确警告）
- 与他人共享时，密码需另渠道告知

**软门禁**：密码只挡 UI，不改变密钥；组织成员仍可用 OMK 解密。
- 忘记可恢复，但无法防住拿到数据的人

### 存储
沿用 `wrapped_key` 字段（服务端不可解释）：
```
v1（默认）：nonce(12) || AES-GCM(OMK 子密钥, item_key)
v2（密码）：0x02 || salt(16) || nonce(12) || AES-GCM(KEK, item_key)
```
客户端看到 `0x02` 就弹密码框；密码只缓存在内存（本次会话）。

## 3. 审计（谁改了哪里）

### 记录时机
仅在**同步推送前**对比「上次已同步的明文」与「当前明文」，生成一条审计；避免每次敲键盘都记。

### 差异粒度
```jsonc
{
  "title":   { "before": "周报", "after": "周报（第 3 周）" },
  "body":    { "changed": true, "beforeLen": 120, "afterLen": 180,
               "excerpt": { "before": "…旧片段…", "after": "…新片段…" } },
  "todos":   [ { "op": "add", "text": "买牛奶" },
               { "op": "done", "text": "倒垃圾" },
               { "op": "remove", "text": "旧项" } ],
  "tags":    { "added": ["工作"], "removed": [] },
  "pinned":  { "before": false, "after": true },
  "scope":   { "before": "org", "after": "private" }
}
```

### 存储与可见性
```sql
item_audit(
  id, org_id, item_id,
  actor_id, device_id, created_at,
  ciphertext          -- 加密后的 diff（含 actor 显示名）
)
```
- 加密密钥 = 条目所属范围的根密钥（OMK / personal）
- 服务端只见「谁、何时、改了多大的包」
- UI：「历史」侧栏，倒序展示，按操作者聚合

## 4. 服务端改动清单

1. 新表 `item_acl`、`item_audit`；`orgs` 增加 `create_policy`
2. ACL 端点
   - `GET /v1/orgs/{orgId}/items/{itemId}/acl`
   - `PUT /v1/orgs/{orgId}/items/{itemId}/acl`
3. 审计端点
   - `POST /v1/orgs/{orgId}/items/{itemId}/audit`
   - `GET /v1/orgs/{orgId}/items/{itemId}/audit?cursor=`
4. 条目写入/删除时校验 ACL
5. 组织设置：`create_policy`（everyone / admins）

## 5. 客户端改动清单

1. 编辑器「权限」面板：范围（所有人 / 指定成员）× 动作（查看/编辑/删除）
2. 「历史」面板：时间线 + 字段 diff 展示
3. 「设置密码 / 解锁」对话框；锁图标
4. 同步时：计算 diff → 加密 → 上传；403 → 本地只读并提示
5. 成员选择器复用现有成员列表

## 6. 已确认的决策

| 问题 | 决策 |
|---|---|
| 读取限制 | 本期不做「看不到」，只强制编辑/删除/加项（另有「仅自己可见」） |
| 密码 | **硬加密**：Argon2id 派生密钥包裹条目密钥，忘记即无法恢复 |
| 审计可见 | 全组织成员可见（私有条目的审计同样仅自己可见） |
| 「新增」 | 两个层级分开：组织级新建策略 + 条目级「加项」权限 |

## 7. 实现状态

**已完成**

- `item_acl` / `item_audit` 表与迁移
- 服务端强制：PUT / DELETE / batch 校验 ACL；私有条目默认仅创建者可写
- 组织级 `createPolicy`：`everyone` / `admins`
- ACL 端点：`GET/PUT /items/{id}/acl`
- 审计端点：`POST/GET /items/{id}/audit`（幂等、密文、按时间倒序）
- 客户端：权限面板、修改历史面板、字段级 diff、审计随同步上传
- 测试：服务端 45 项（新增权限/审计 8 项）

**密码（硬加密）— 已完成**

- `Argon2id(m=64MiB, t=3, p=1, 密码, salt) → KEK`
- `wrapped_key v2 = 0x02 || salt(16) || AES-GCM(KEK, item_key, aad=item_id)`
- 本地锁定条目的 `payload`/`base_payload` 改为 `p2:` 前缀，用 `item_key` 加密；
  拉取到的锁定条目先缓存为 `r2:`（远端密文），解锁后转为 `p2:`
- 解锁后的 `item_key` 只存在于 Rust 进程内存（`Mutex<HashMap>`），退出/切换身份即清空
- 同步：锁定条目只有在本会话解锁过才推送；未解锁条目不参与搜索/提醒
- 忘记密码 = 永久无法恢复；UI 在设置时二次警告
- 改密码复用同一 `item_key`，只重新包裹（不重加密内容）
- 取消密码：解密后回到组织密钥加密（`v1`），并标记待同步

**仍待完成**

- 读取级权限（按成员封装密钥，实现「看不到」）
- 权限变更的审计（谁改了 ACL）
- 锁定条目的标题在列表中显示为「已锁定条目」（避免泄密，但也牺牲可读性）
