# Knot 结记

跨端、多用户、端到端加密的**记事 + 待办**平台。

- 没有注册、没有邮箱、没有密码：一串 `knot1...` 身份串既是账号也是恢复码
- 组织内多人协作，邀请串直通入组，无需对方在线
- 笔记/待办在客户端加密，服务端只见密文
- 离线优先，多设备增量同步（SSE 实时推送 + 60 秒兜底轮询），冲突自动保留副本
- 附件端到端加密上传（OMK 子密钥 + AAD 绑定 blob_id）
- 本地全文搜索（标题 / 正文 / 待办项）
- 到期提醒：系统通知 + 「我的待办」跨组织聚合（逾期/今天/以后/无日期）
- 重复待办：每天 / 工作日 / 每周 / 每月，勾选完成自动顺延
- 提醒中心：提醒历史、稍后 10 分钟/1 小时（会改写该待办的到期时间）
- 个人昵称：账号级，组织成员与修改历史中显示；成员列表按「角色 → 昵称拼音」排序
- 组织管理：改名、成员移除、邀请撤销、退出/删除组织、设备撤销
- 快捷键：⌘/Ctrl+N 新建笔记、⌘/Ctrl+Shift+N 新建待办、⌘/Ctrl+K 搜索、⌘/Ctrl+1/2/3 切换视图
- 邀请二维码与分享文案，支持下载 PNG / 打印邀请卡
- 列表宽度可拖拽（吸附常用宽度、双击复位、键盘微调）
- 冲突合并：自动生成副本并可左右对比后采纳
- 批量操作：多选后置顶/取消置顶/锁定/解锁/删除
- 首次使用引导（创建组织 → 邀请 → 第一条笔记）
- 回收站：删除先进回收站，8 秒内可撤销，支持恢复与彻底删除
- Markdown 默认渲染（marked + DOMPurify 消毒，外链用系统浏览器打开），右上角小入口切换源码
- 标签：笔记打标签、按标签筛选、列表内展示
- 图片附件缩略图 + 灯箱预览（解密后内存渲染，不落明文）
- 导出：明文 Markdown 包（二次确认）或加密归档 `.knotbak`，支持归档导入为新组织
- 组织备份：`.knotorg` 用独立密码加密，任意账号可恢复为新组织（跨用户迁移）
- 条目可见范围：组织可见 / 仅自己可见（个人密钥加密，其他成员无法解密）
- 条目权限：所有人 / 指定成员 × 修改·删除·加项，服务端强制；组织级「谁可新建」
- 条目密码：Argon2id 硬加密，本机落盘也不含明文；忘记密码不可恢复
- 编辑锁：一键设为只读；**仍可自由选中、复制**，只有输入/粘贴/改结构时才弹确认；临时解锁离开后自动恢复
- 修改历史：字段级 diff（标题/正文/标签/附件/待办项），全组织可见、服务端不可读
- 角色管理：创建者可提升/降级管理员；管理员不能移除管理员
- 性能：待办索引按条增量维护（编辑只重算该条），列表超过 120 条自动启用虚拟滚动
- 一套 Tauri 2 + Vue 3 代码覆盖 macOS / Windows / Linux / Android / iOS
- 服务端 .NET 10 + PostgreSQL（可选 SQLite 单机档）

## 仓库结构

```
docs/            架构、密码学、API、数据模型、构建说明
server/
  src/Knot.Core/ 领域实体 + 身份/签名原语（BouncyCastle）
  src/Knot.Data/ EF Core（Npgsql / Sqlite，含迁移）
  src/Knot.Api/  Minimal API + JWT + SSE + 限流
  tests/         xUnit：密码学、鉴权、组织、同步、冲突、密钥环、附件（32 项）
  tools/         测试向量生成器、冒烟 CLI
client/
  src/           Vue 3 + TS + Pinia 界面与同步引擎
  src-tauri/     Rust 核心：Ed25519/X25519/HKDF/AES-GCM、SQLite、HTTP
infra/           systemd / nginx / 部署与备份脚本
.github/         三平台 + Android CI
```

## 快速开始

### 1. 服务端（本机 SQLite）

```bash
cd server/src/Knot.Api
dotnet run                     # 默认 sqlite，监听 5099
```

### 2. 服务端（PostgreSQL）

```bash
export ASPNETCORE_ENVIRONMENT=Development   # 读取 appsettings.Development.json
dotnet run -- --init-db          # 建库 + 迁移，只需一次
dotnet run
```

连接串与 JWT 密钥通过环境变量覆盖，例如：

```bash
Knot__ConnectionString="Host=127.0.0.1;Database=knot;Username=knot;Password=***"
Knot__JwtSecret="base64(32 bytes)"
```

### 3. 客户端

```bash
cd client
npm install
npm run tauri dev                # 桌面
npm run tauri build              # 出安装包
```

默认连接 `http://127.0.0.1:5099`，可在「设置」里改成局域网/公网地址。

## 测试

```bash
dotnet test Knot.slnx                              # 32 项服务端测试
cd client/src-tauri && cargo test --lib            # 6 项密码学/存储测试
cd client && npm run build                         # 前端类型检查 + 构建
```

`cargo test` 中的 `parity_with_server_vectors` 会用 `docs/test-vectors.json`
校验 Rust 与 C# 的身份串、公钥、签名逐字节一致 —— 这是 E2E 加密的底线。

## 安全模型（摘要）

| 项目 | 设计 |
|---|---|
| 身份 | seed(32B) → HKDF 派生 Ed25519 / X25519 / vault 三把密钥 |
| 存储串 | `knot1 + Base58(0x01‖seed‖CRC32)`，约 55 字符 |
| 登录 | 挑战-签名换 JWT，服务端只存公钥 |
| 条目 | 每条独立 AES-256-GCM 密钥，OMK 派生 wrap key 包裹，AAD 绑定 item_id+type |
| 邀请 | `kni1.org.secret.blob`，blob 内含 OMK，服务端只存 secret 的 SHA-256 |
| 换设备 | OMK 用身份公钥做 X25519 密封盒托管到服务端，服务端不可解 |
| 附件 | AES-256-GCM(subkey(OMK,"blob"))，AAD=blob_id，服务端只存密文 |
| 密钥轮换 | 移除成员后由创建者一键轮换：新 OMK 重封条目/附件，信封密封给现有成员；被移除者无法读取之后的内容 |
| 身份轮换 | 身份串泄露时可换新身份：迁移成员关系/所有权/授权，旧身份立即停用并退出所有组织 |
| 密码条目 | 锁定条目默认只允许创建者/管理员写入，即使 ACL 授予编辑权也不能覆盖密文 |
| 版本回滚 | 每次写入留密文快照（90 天），可预览并恢复任意历史版本 |
| 审计链 | 审计记录带 `seq/prev_hash/hash`，客户端重算并记住链头，可发现服务端删改历史 |
| Markdown | 渲染后经 DOMPurify 消毒，禁止内联脚本与危险属性 |
| 私有条目 | 用 `personal` 密钥封装，服务端与同组织成员都不可解 |
| 归档 | 个人密钥 + AAD=orgId 的 AES-GCM，换身份串无法打开 |
| 本地库 | payload 落盘前 AES-256-GCM(vault_key)；后续升级 SQLCipher |
| 网络 | 所有请求由 Rust(reqwest) 发起，令牌不暴露给页面脚本 |

详见 [docs/CRYPTO.md](docs/CRYPTO.md) 与 [docs/PACKAGING.md](docs/PACKAGING.md)。

## 平台状态

| 平台 | 状态 |
|---|---|
| macOS | ✅ 已产出通用安装包（arm64 + x86_64，ad-hoc 签名） |
| Linux (deb/AppImage) | 🟡 代码与 CI 就绪，需在 Linux/CI 出包 |
| Windows | 🟡 代码与 CI 就绪，需在 Windows 实机 `npm run tauri build` |
| Android | ✅ 已产出签名 release APK（19MB），模拟器验证通过 |
| iOS | 🔴 需完整 Xcode + Apple 开发者账号 |

## 已知限制

- 身份串泄露后可在设置里「轮换身份」止损；但泄露期间被看到的内容无法追回
- 移除成员后应在成员面板轮换组织密钥；轮换前它已下载的旧密文无法追回
- 审计链只能发现服务端删改已被客户端看过的记录，不能阻止整链回滚
- 服务端可见元数据：谁在何时改了哪条、密文大小
- 搜索目前是客户端内存过滤，M6 做盲索引（密文可搜）
- 空白笔记会直接进入源码模式，非空笔记默认渲染
- 提醒依赖系统通知权限；开发模式（未打包）的 macOS 应用可能收不到通知，打包后正常
- SSE 断线期间的空窗由 60 秒轮询补齐；水平扩展时需把进程内广播换成 Redis/NATS
- 附件孤儿文件（条目删除后）暂由清理任务 30 天后处理，尚未自动化
- 「彻底删除」只清本机副本，服务端墓碑 30 天后由清理任务回收
- 重复待办目前只支持固定间隔，不支持「每月最后一个周五」这类规则
- 虚拟滚动只作用于条目列表（按组织），跨组织待办视图未虚拟化
- 移动端样式已适配安全区/触控目标，但尚未在 Android 真机验证
- 编辑锁是**防误改的软锁**（客户端行为），不是安全边界；真正的写保护靠权限与条目密码
- 忘记条目密码 = 该条目永久无法恢复（硬加密的必然结果）
- 跨账号恢复不会带上成员、原始作者、创建时间、权限规则与修改历史；所有内容归恢复者，权限回到默认
- 密码锁定条目保留原密码；其附件不随备份（无法读取附件清单）
- 密码锁定条目的标题在列表显示为「已锁定条目」，避免未解锁时泄露标题
