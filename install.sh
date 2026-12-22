#!/usr/bin/env sh
set -eu

REPO="0511150/emcp"

# 1. 仅支持 Linux
OS="$(uname -s)"
if [ "$OS" != "Linux" ]; then
  echo "Error: emcp 仅支持 Linux（当前系统：$OS）。" >&2
  echo "Windows / macOS 请直接使用 EasyTier-With-Extension 桌面端的 MCP 共享插件。" >&2
  exit 1
fi

# 2. 禁止在运行或已安装 EasyTier-With-Extension 桌面端的设备上安装
if command -v pgrep >/dev/null 2>&1; then
  if pgrep -fi 'EasyTierClient|easytier-with-extension' >/dev/null 2>&1; then
    echo "Error: 检测到本机正在运行 EasyTier-With-Extension 桌面端，禁止安装 emcp。" >&2
    echo "请直接使用桌面端内置的 MCP 共享插件。" >&2
    exit 1
  fi
fi

if [ -d "/opt/easytier-with-extension" ] \
  || [ -f "/usr/share/applications/easytier-with-extension.desktop" ] \
  || [ -f "${HOME}/.local/share/applications/easytier-with-extension.desktop" ]; then
  echo "Error: 检测到本机已安装 EasyTier-With-Extension 桌面端，禁止安装 emcp。" >&2
  echo "请直接使用桌面端内置的 MCP 共享插件。" >&2
  exit 1
fi

# 3. 识别架构
RAW_ARCH="$(uname -m)"
case "$RAW_ARCH" in
  x86_64|amd64) ARCH="x64" ;;
  aarch64|arm64) ARCH="arm64" ;;
  *)
    echo "Error: 不支持的架构：$RAW_ARCH（目前支持 x86_64 与 arm64）。" >&2
    exit 1
    ;;
esac

# 4. 选择安装目录
if [ "$(id -u)" -eq 0 ]; then
  INSTALL_DIR="/usr/local/bin"
else
  INSTALL_DIR="${EMCP_INSTALL_DIR:-${HOME}/.local/bin}"
fi
mkdir -p "$INSTALL_DIR"

URL="https://github.com/${REPO}/releases/latest/download/emcp-linux-${ARCH}"
TMP_FILE="$(mktemp)"
trap 'rm -f "$TMP_FILE"' EXIT

echo "Downloading emcp (linux-${ARCH})..."
if command -v curl >/dev/null 2>&1; then
  curl -fsSL "$URL" -o "$TMP_FILE"
elif command -v wget >/dev/null 2>&1; then
  wget -qO "$TMP_FILE" "$URL"
else
  echo "Error: 需要 curl 或 wget 来下载 emcp。" >&2
  exit 1
fi

chmod +x "$TMP_FILE"
mv "$TMP_FILE" "${INSTALL_DIR}/emcp"

echo "Installed emcp -> ${INSTALL_DIR}/emcp"
case ":${PATH}:" in
  *":${INSTALL_DIR}:"*) ;;
  *)
    echo "提示：请将 ${INSTALL_DIR} 加入 PATH，例如："
    echo "  export PATH=\"${INSTALL_DIR}:\$PATH\""
    ;;
esac
"${INSTALL_DIR}/emcp" --version
