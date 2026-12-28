# 构建说明

## 前置：Rust 与 Node

```bash
curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh
node -v   # 需要 20+
```

## macOS

```bash
cd client
npm install
npm run tauri build          # 产物在 src-tauri/target/release/bundle/{dmg,macos}
```

需要 Xcode Command Line Tools：`xcode-select --install`。

## Windows

在 Windows 机器上：

1. 安装 [Rust](https://rustup.rs)（MSVC toolchain）与 **Visual Studio Build Tools**（C++ 桌面开发）
2. 安装 Node 20+
3. WebView2 运行时（Win11 自带）

```powershell
cd client
npm install
npm run tauri build          # 产物：*.msi / *.exe（NSIS）
```

若安装包缺少图标，运行 `npm run tauri icon path/to/icon.png` 重新生成。

## Linux（Debian / Ubuntu）

```bash
sudo apt install libwebkit2gtk-4.1-dev build-essential curl wget file \
  libxdo-dev libssl-dev libayatana-appindicator3-dev librsvg2-dev

cd client && npm install && npm run tauri build
# 产物：.deb / .rpm / .AppImage
```

交叉构建可在容器里做，避免污染宿主机：

```bash
docker run --rm -v "$PWD":/w -w /w rust:1.83-bookworm bash -c "
  apt-get update && apt-get install -y libwebkit2gtk-4.1-dev libgtk-3-dev nodejs npm \
  libayatana-appindicator3-dev librsvg2-dev patchelf &&
  cd client && npm ci && npm run tauri build"
```

## Android

> 本机已验证：JDK 21（Temurin）、SDK 平台 36/37、Build-Tools 36、NDK 27.2.12479018、
> Rust 四个 android target 均已就绪。若 `gradle` 下载超时，可把已有的
> `~/.gradle/wrapper/dists/gradle-9.6.1-bin/*/gradle-9.6.1` 复制到 wrapper 计算出的新目录并补 `.ok` 文件。


```bash
# 1) JDK 17
#    macOS: brew install openjdk@17（或下载 tar 解压到 ~/.local）
# 2) Android command line tools
#    下载 commandlinetools-mac-*.zip 解压到 ~/android-sdk/cmdline-tools/latest
export ANDROID_HOME=~/android-sdk
export PATH=$ANDROID_HOME/cmdline-tools/latest/bin:$PATH
sdkmanager "platform-tools" "platforms;android-34" "build-tools;34.0.0" \
           "ndk;26.1.10909125"
export NDK_HOME=$ANDROID_HOME/ndk/26.1.10909125

# 3) Rust 目标
rustup target add aarch64-linux-android armv7-linux-androideabi i686-linux-android x86_64-linux-android

# 4) 初始化 + 构建
cd client
npm run tauri android init
npm run tauri android build --apk
# 产物：src-tauri/gen/android/app/build/outputs/apk/
```

**真机连接局域网 HTTP 服务端**：Android 9+ 默认禁止明文流量。开发期在
`src-tauri/gen/android/app/src/main/AndroidManifest.xml` 的 `<application>` 上加
`android:usesCleartextTraffic="true"`；生产环境请走 HTTPS。

Tauri 还需要设置 `Yunji__` 服务端地址：App 内「设置 → 服务端地址」填
`http://<局域网IP>:5099`。

## iOS

需要 **完整 Xcode**（App Store 安装）与 Apple Developer 账号（真机/上架）：

```bash
cd client
npm run tauri ios init
npm run tauri ios build           # 或 ios dev 直连模拟器
```

在 Xcode 中配置 Team、Bundle ID（`cc.limy.yunji`）与签名，然后 Archive。

## 服务端发布

```bash
dotnet publish server/src/Yunji.Api -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o build/linux-x64
```

详见 [infra/README.md](../infra/README.md)。
