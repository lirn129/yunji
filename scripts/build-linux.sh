#!/usr/bin/env bash
# Debian / Ubuntu 原生打包脚本
# 前端依赖：见 docs/BUILD.md 的 Linux 部分
set -euo pipefail

cd "$(dirname "$0")/../client"

if ! command -v node >/dev/null; then
  echo "缺少 Node.js 20+" >&2
  exit 1
fi

if ! command -v cargo >/dev/null; then
  echo "缺少 Rust，请先安装：https://rustup.rs" >&2
  exit 1
fi

if ! pkg-config --exists webkit2gtk-4.1; then
  echo "缺少 libwebkit2gtk-4.1-dev，请参考 docs/BUILD.md 安装依赖" >&2
  exit 1
fi

npm ci
npm run tauri build -- --bundles deb

echo
echo "构建完成："
ls -lh src-tauri/target/release/bundle/deb/*.deb
