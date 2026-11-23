# 打包与分发

## 已产出的安装包

| 平台 | 产物 | 大小 | 说明 |
|---|---|---|---|
| macOS（通用） | `build/release/Knot_0.2.3_universal.dmg` | 15.7 MB | arm64 + x86_64，ad-hoc 签名 |
| Windows x64 | `build/release/Knot_0.2.3_x64-setup.exe` | 8.8 MB | cargo-xwin 交叉编译 + NSIS（含 WebView2 引导） |
| Debian/Ubuntu amd64 | `build/release/Knot_0.2.3_amd64.deb` | 9.4 MB | 在 Ubuntu 22.04 上原生构建 |
| Android arm64 | `build/release/Knot_0.2.3_arm64.apk` | 26 MB | 已用自建 keystore 签名（versionCode 2003） |

> Windows 安装包由 `makensis` 在 macOS 上交叉打包；Linux 包在 Ubuntu 22.04 上构建。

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
  - `xattr -dr com.apple.quarantine /Applications/Knot.app`
- 正式分发需要 Apple Developer ID：
  ```bash
  codesign --deep --force --options runtime --sign "Developer ID Application: <名字> (<TEAMID>)" Knot.app
  xcrun notarytool submit Knot_0.2.3_universal.dmg --apple-id ... --team-id ... --password ... --wait
  xcrun stapler staple Knot_0.2.3_universal.dmg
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
- 构建出的 `knot.exe` 带 `com.apple.provenance` 扩展属性，直接交给 `makensis` 会 `std::bad_alloc`；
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

签名配置（已就绪，勿提交）：

- keystore：`client/src-tauri/gen/android/knot-release.keystore`
- 密码与别名：`client/src-tauri/gen/android/key.properties`
- 密码备份：`client/src-tauri/gen/android/.keystore-password`
- **务必备份 keystore 与密码**；丢失后无法覆盖安装/更新已发布应用

安装与联调：

```bash
adb install -r app-universal-release.apk
adb reverse tcp:5099 tcp:5099      # 模拟器访问本机服务端（重启模拟器后需重跑）
adb shell am start -n cc.limy.knot/cc.limy.knot.MainActivity
```

- debug 包名为 `cc.limy.knot.debug`，可与 release 共存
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
