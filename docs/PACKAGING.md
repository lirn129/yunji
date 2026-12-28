# 打包与分发

## 已产出的安装包

### v0.3.1（云记）

| 平台 | 产物 | 大小 | 说明 |
|---|---|---|---|
| Windows x64 | `Yunji_0.3.1_x64-setup.exe` | 5.8 MB | cargo-xwin 交叉编译 + NSIS（含 WebView2 引导） |
| Debian/Ubuntu amd64 | `Yunji_0.3.1_amd64.deb` | 9.5 MB | 在 Debian 12 上原生构建 |

> 本版本安装包已上传到 Gitea Release `v0.3.1`（`lirn/yunji`）。
> Windows 安装包由 `makensis` 在 Linux 上通过 `cargo-xwin` 交叉打包；Linux 包在 Debian 12 本机构建。

### 历史版本（v0.2.5，Knot 品牌）

| 平台 | 产物 | 大小 | 说明 |
|---|---|---|---|
| macOS（通用） | `Yunji_0.2.5_universal.dmg` | 15.7 MB | arm64 + x86_64，ad-hoc 签名 |
| Windows x64 | `Yunji_0.2.5_x64-setup.exe` | 8.8 MB | cargo-xwin 交叉编译 + NSIS（含 WebView2 引导） |
| Debian/Ubuntu amd64 | `Yunji_0.2.5_amd64.deb` | 9.4 MB | 在 Ubuntu 22.04 上原生构建 |
| Android arm64 | `Yunji_0.2.5_arm64.apk` | 26 MB | 已用自建 keystore 签名（versionCode 2005） |

## macOS

```bash
cd client
npm install
npm run tauri build -- --target universal-apple-darwin --bundles app,dmg
```

- 产物目录：`src-tauri/target/universal-apple-darwin/release/bundle/`
- 只打本机架构可省略 `--target`
- 当前为 **ad-hoc 签名**（`Signature=adhoc`）。拷贝到其他 Mac 首次打开会被 Gatekeeper 拦截：
  - 右键 → 打开，或
  - `xattr -dr com.apple.quarantine /Applications/Yunji.app`
- 正式分发需要 Apple Developer ID：
  ```bash
  codesign --deep --force --options runtime --sign "Developer ID Application: <名字> (<TEAMID>)" Yunji.app
  xcrun notarytool submit Yunji_0.2.5_universal.dmg --apple-id ... --team-id ... --password ... --wait
  xcrun stapler staple Yunji_0.2.5_universal.dmg
  ```

## Windows

### 交叉打包（macOS 上产出 NSIS）

```bash
# 需要 LLVM（clang-cl / lld-link / llvm-lib）、cargo-xwin、makensis
export PATH="$HOME/.local/opt/llvm/bin:$HOME/.cargo/bin:$HOME/.local/bin:$PATH"
ln -sf "$HOME/.local/opt/llvm/bin/llvm-ar" "$HOME/.local/bin/llvm-lib"

cd client
npm run tauri build -- --target x86_64-pc-windows-msvc --runner cargo-xwin --bundles nsis
```

注意：
- 构建出的 `yunji.exe` 带 `com.apple.provenance` 扩展属性，直接交给 `makensis` 会 `std::bad_alloc`；
  先 `cp` 到临时目录或 `xattr -c`。
- Tauri 自带图标是 PNG 压缩帧的 ICO，部分自建 NSIS 会崩溃；用 32bpp BMP 帧的 ICO 更稳。
- 已提交的 `scripts/build-windows.ps1` 仍适用于 Windows 原生打包。

### Windows 实机（可选）

在 Windows 实机（需 Rust MSVC + VS Build Tools + WebView2 + Node 20+）：

```powershell
cd client
npm install
npm run tauri build
```

产物：`src-tauri/target/release/bundle/msi/*.msi` 与 `nsis/*.exe`。
可选签名：`signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /f cert.pfx 安装包`。

## Linux（Debian/Ubuntu）

```bash
sudo apt install libwebkit2gtk-4.1-dev build-essential libxdo-dev libssl-dev \
  libayatana-appindicator3-dev librsvg2-dev
cd client && npm install
npm run tauri build
```

产物：`src-tauri/target/release/bundle/deb/*.deb`、`rpm/*.rpm`、`appimage/*.AppImage`。
无本地 Linux 时可用 GitHub/Gitea Actions（`.github/workflows/release.yml`）。

## Android

环境（本机已验证）：JDK 21、Android SDK 36/37、Build-Tools 36、NDK 27.2、Rust 四个 android target。

```bash
export ANDROID_HOME="$HOME/Library/Android/sdk"
export NDK_HOME="$ANDROID_HOME/ndk/27.2.12479018"
export JAVA_HOME="$HOME/.local/opt/jdk-21.jdk/Contents/Home"
export PATH="$JAVA_HOME/bin:$HOME/.cargo/bin:$ANDROID_HOME/platform-tools:$PATH"

cd client
npx tauri android init --ci          # 只需一次
npx tauri android build --apk --debug --target aarch64 --ci    # 调试包
npx tauri android build --apk --target aarch64 --ci            # 发布包（已签名）
```

签名配置（统一使用全局 release key，勿提交）：

- keystore：`~/.android-keys/release.keystore`
- 配置：`~/.android-keys/keystore.properties`（alias `limy-release`）
- 使用方式：把 `keystore.properties` 复制为
  `client/src-tauri/gen/android/key.properties` 后直接构建
- 证书 SHA-256：`32:B7:98:C1:60:2B:2C:FA:9F:F2:0E:56:E7:F8:F0:39:34:AD:7F:BC:4E:04:0E:46:22:22:99:60:07:3E:F7:D1`
- 旧项目密钥（`yunji-release.keystore`，CN=Yunji）已停用；从 0.2.4 起换用全局密钥，
  升级时必须先卸载旧版（签名不同无法覆盖安装）
- **务必备份全局 keystore 与密码**；丢失后无法覆盖安装/更新已发布应用

安装与联调：

```bash
adb install -r app-universal-release.apk
adb reverse tcp:5099 tcp:5099      # 模拟器访问本机服务端（重启模拟器后需重跑）
adb shell am start -n cc.limy.yunji/cc.limy.yunji.MainActivity
```

- debug 包名为 `cc.limy.yunji.debug`，可与 release 共存
- 真机联调时把服务端改为 Mac 局域网 IP，并让 API 监听 `0.0.0.0`
- 网络请求由 Rust 发出，不受 Android 明文 HTTP 策略限制；正式环境仍建议 HTTPS
- 需要 Google Play 时加 `--aab` 生成 AAB

## iOS

需要完整 Xcode 与 Apple 开发者账号（当前环境不具备）：

```bash
cd client
npm run tauri ios init
npm run tauri ios build
```

## 版本号

发版前同步修改：

1. `client/package.json` → `version`
2. `client/src-tauri/tauri.conf.json` → `version`
3. `client/src-tauri/Cargo.toml` → `package.version`

Android 的 `versionCode` 由 Tauri 根据版本号生成，必要时在
`gen/android/app/build.gradle.kts` 覆盖。

## CI

`.github/workflows/release.yml` 已配置 macOS / Ubuntu / Windows / Android 四组任务。
在 GitHub（或 Gitea Actions）中补充 Android 签名 Secrets 即可自动产出安装包：

- `ANDROID_KEY_BASE64`（keystore 的 base64）
- `ANDROID_KEY_ALIAS`
- `ANDROID_KEY_PASSWORD`
- `ANDROID_STORE_PASSWORD`

## 打包检查清单

- [ ] 版本号三处一致
- [ ] 图标已更新（`npx tauri icon <1024.png>`）
- [ ] 后端地址可在设置中修改，且默认值适合目标网络
- [ ] Android：release 包签名验证 `apksigner verify --print-certs`
- [ ] macOS：`codesign -dv` 确认签名，必要时公证
- [ ] 首次启动流程（创建身份 / 恢复身份）可用
- [ ] 升级覆盖安装不丢本地数据库
