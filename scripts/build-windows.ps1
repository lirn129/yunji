<#
    Windows 原生打包脚本
    前置：Node 20+、Rust (MSVC toolchain)、Visual Studio Build Tools（C++ 桌面开发）、WebView2
    用法：powershell -ExecutionPolicy Bypass -File scripts\build-windows.ps1
#>
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
Set-Location (Join-Path $root "client")

function Require-Command($name, $hint) {
    if (-not (Get-Command $name -ErrorAction SilentlyContinue)) {
        throw "缺少 $name。$hint"
    }
}

Require-Command "node" "请安装 Node.js 20 或更高版本：https://nodejs.org"
Require-Command "cargo" "请安装 Rust（MSVC 工具链）：https://rustup.rs，并安装 Visual Studio Build Tools 的 C++ 桌面开发"

Write-Host "==> 安装前端依赖" -ForegroundColor Cyan
npm ci

Write-Host "==> 构建 Windows 安装包（MSI / NSIS）" -ForegroundColor Cyan
npm run tauri build

$bundle = Join-Path $root "client\src-tauri\target\release\bundle"
Write-Host ""
Write-Host "构建完成，产物位于：" -ForegroundColor Green
Write-Host "  $bundle\msi\*.msi"
Write-Host "  $bundle\nsis\*.exe"
