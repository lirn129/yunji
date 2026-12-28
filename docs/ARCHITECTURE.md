# 云记— 跨端多用户加密记事 / 待办平台

> 一行身份串即账号，一个邀请串即入组，服务端零知识。

## 1. 目标与非目标

**目标**

- 记事 + 待办（Todo），组织（Org）内多人协作
- 无注册：一串 Base58 身份串 = 账号 + 恢复码
- 邀请串直通入组，任何人在线与否都不影响
- 端到端加密：服务端只见密文、组织结构、设备与时间戳
- 离线优先：本地加密库 + 增量同步 + 冲突副本
- 平台：macOS / Windows / Linux(Debian/Ubuntu) / Android / iOS

**非目标（MVP 明确不做）**

- 服务端全文搜索（密文不可搜，改用本地索引）
- 实时协同编辑（光标级 CRDT）→ 二期用 Yjs
- 密码找回 / 邮箱验证（身份串丢失即数据不可恢复，需用户自备份）
- 端到端加密的「成员强制移除」→ 只能轮换组织密钥 + 重新分发

## 2. 总体架构

```
┌────────────────────────── 客户端（Tauri 2） ──────────────────────────┐
│  Vue 3 + TS + Pinia + Router  (UI / 状态 / 路由)                       │
│        │ invoke                                                       │
│  Rust Core（共享桌面/移动）                                            │
│   crypto  : Ed25519 / X25519 / HKDF / AES-256-GCM / Argon2id          │
│   vault   : SQLite（SQLCipher 或应用层加密）+ 系统钥匙串存本地主密钥     │
│   sync    : HTTP(fetch) + WebSocket 增量同步 / 冲突处理 / 重试队列       │
└───────────────────────────────┬───────────────────────────────────────┘
                                │ TLS (Bearer JWT)
┌───────────────────────────────▼───────────────────────────────────────┐
│ 服务端  .NET 10 + ASP.NET Core Minimal API                            │
│   Auth(挑战-签名→JWT) │ Orgs / Invites / Members │ Items(密文) │ WS  │
│   EF Core: Npgsql(主) / Sqlite(可选单机档)                             │
│   Blob 存储：本地目录 / S3 兼容（附件密文）                             │
└───────────────────────────────────────────────────────────────────────┘
                                │
                        PostgreSQL 16（80 服务器）
```

**信任边界**

| 数据 | 服务端可见 | 说明 |
|---|---|---|
| 公钥、账号 ID | ✅ | 身份标识，公开可验证 |
| 组织 ID / 成员关系 / 角色 | ✅ | 路由与权限所需 |
| 邀请串 secret | ❌（仅存 SHA-256） | 持有即能力（bearer capability） |
| 组织密钥 OMK | ❌ | 只在客户端内存中解包 |
| 笔记标题/正文、待办项 | ❌ | AES-256-GCM 密文 |
| 附件内容 | ❌ | 客户端加密后上传 |

## 3. 关键技术决策

| 决策 | 选择 | 理由 |
|---|---|---|
| 桌面/移动壳 | Tauri 2 | 一套 Rust 核心覆盖 5 平台，安装包小 |
| 前端 | Vue 3 + `<script setup>` + Pinia | 团队熟悉、生态成熟 |
| 加解密位置 | Rust（`yunji-crypto`） | 桌面移动同一实现，避免 JS 侧密钥泄漏到 DevTools |
| 本地库 | SQLite + SQLCipher | 离线优先；密钥存 OS Keychain/Keystore |
| 服务端 | .NET 10 LTS Minimal API | 长支持、性能好、部署到 80 服务器简单 |
| 主库 | PostgreSQL | 多用户并发、备份、迁移 |
| 备选库 | SQLite | 单人/小团队自托管，EF Core 换 provider |
| 鉴权 | Ed25519 挑战签名 → JWT | 无密码、无注册 |
| 令牌 | Access 24h + Refresh 30d | 移动端后台唤醒免频繁弹窗 |
| 同步 | 拉取 `rev > cursor` + 条件写 `If-Match` | 简单、可验证、易排错 |
| 冲突 | 服务端 409 回传现值 → 客户端 base/local/remote 三方合并 | 字段与待办项自动合并，真冲突才生成「冲突副本」 |
| 实时 | SignalR WebSocket 推送 org 内 rev 变化 | 轻量，失败自动降级为轮询 |

## 4. 同步模型

每条记录在组织内单调递增 `rev`（bigint，服务端分配）。客户端保存 `cursor = max(rev)`。

```
pull(cursor) -> [ {item_id, rev, deleted, updated_at, device_id, blob...} ]
push(item)   -> If-Match: <本地 rev>  →  200 {rev'} | 409 {current}
```

- 新建：`If-Match: 0`
- 删除：写 tombstone（`deleted=1`），保留 30 天后由清理任务物理删除
- 冲突：409 时客户端拉取远端密文解密，用上次同步基线 `base_payload`、本地内容、远端内容做三方合并
  - 标题 / 正文 / 待办文字按行 diff3 合并，不同段落互不影响
  - 标签按集合合并，待办项按 `id` 对齐逐项合并；只有一方改动的字段直接采用改动方
  - 自动合并成功后以远端 `rev` 为新基线重新推送；同一字段两边改成不同内容才生成冲突副本 `原名称（冲突副本）`
- 删除并发：远端删除而本地仍有未推送修改时，先把本地内容另存为冲突副本，避免静默丢失
- 幂等：`op_id`(uuid) 随推送上行，服务端记录 7 天去重表

## 5. 目录结构

```
docs/                 架构 / 密码学 / API / 数据模型
server/
  src/Yunji.Api/       Minimal API 端点
  src/Yunji.Core/      领域模型与接口
  src/Yunji.Data/      EF Core DbContext / 迁移
  tests/Yunji.Tests/   xUnit（含密码学跨实现测试向量）
client/
  src/                Vue 应用
  src-tauri/          Rust core（crypto / vault / sync）
  android/            Tauri 生成后纳入
infra/                docker-compose、systemd、nginx、备份脚本
.github/workflows/    三平台 + Android 构建流水线
```

## 6. 构建矩阵与现状

| 平台 | 方式 | 环境要求 | 状态 |
|---|---|---|---|
| macOS (.app/.dmg) | 本机 `tauri build` | Rust + CLT | 本机可做 |
| Windows (.msi/.exe) | Windows 实机 | Rust + VS Build Tools + WiX/NSIS | 用户有实机 |
| Linux (.deb/.AppImage) | 80 服务器容器 | Docker + SDK | 待部署 |
| Android (.apk/.aab) | 本机或 80 服务器 | JDK 17 + Android SDK/NDK | 待装 |
| iOS | 需 macOS + Xcode + 开发者账号 | 环境未具备 | 代码就绪，暂不出包 |
| 服务端 | 80 服务器 systemd / Docker | .NET 10 runtime 或容器 | 可做 |

## 7. 里程碑

| 阶段 | 内容 | 验收 |
|---|---|---|
| M0 | 仓库 + 架构/密码学/API 文档 + 工具链 | 文档评审通过 |
| M1 | 服务端：身份、组织、邀请、密文条目 CRUD + 测试 | `dotnet test` 全绿，curl 跑通全流程 |
| M2 | 客户端壳：Tauri + Vue，本地加密库，身份生成/恢复 | 桌面端离线可写笔记 |
| M3 | 同步闭环：增量拉取/推送/冲突副本 + 邀请入组 + 密钥环恢复 | 两台设备互见数据（已完成） |
| M4 | 待办 + 成员/邀请管理 + 设置 + 附件加密 + 搜索 + SSE + 到期提醒 + 跨组织待办 | 已完成 |
| M4.5 | 回收站/撤销删除、Markdown 预览、标签筛选、重复待办、提醒中心 | 已完成 |
| M4.6 | 图片预览、导入导出、私有条目、角色管理、移动端打磨、虚拟列表 | 已完成 |
| M4.7 | 权限/审计/密码、可移植组织备份 | 已完成 |
| M5 | Android 打包 + Windows 打包 + 部署 80 服务器 | 三端装包可用 |
| M6 | iOS 构建、附件加密、密钥轮换、备份恢复 | 上线候选 |
