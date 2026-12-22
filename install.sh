#!/usr/bin/env sh
set -eu

REPO="0511150/emcp"

# 1. Linux only
OS="$(uname -s)"
if [ "$OS" != "Linux" ]; then
  echo "Error: emcp only supports Linux (detected: $OS)." >&2
  echo "On Windows or macOS, please use the built-in MCP Share plugin in EasyTier-With-Extension Desktop." >&2
  exit 1
fi

# 2. Block installation when EasyTier-With-Extension Desktop is running or installed
if command -v pgrep >/dev/null 2>&1; then
  if pgrep -fi 'EasyTierClient|easytier-with-extension' >/dev/null 2>&1; then
    echo "Error: EasyTier-With-Extension Desktop is running on this machine. Installing emcp is not allowed." >&2
    echo "Please use the built-in MCP Share plugin inside EasyTier-With-Extension Desktop instead." >&2
    exit 1
  fi
fi

if [ -d "/opt/easytier-with-extension" ] \
  || [ -f "/usr/share/applications/easytier-with-extension.desktop" ] \
  || [ -f "${HOME}/.local/share/applications/easytier-with-extension.desktop" ]; then
  echo "Error: EasyTier-With-Extension Desktop is installed on this machine. Installing emcp is not allowed." >&2
  echo "Please use the built-in MCP Share plugin inside EasyTier-With-Extension Desktop instead." >&2
  exit 1
fi

# 3. Detect architecture
RAW_ARCH="$(uname -m)"
case "$RAW_ARCH" in
  x86_64|amd64) ARCH="x64" ;;
  aarch64|arm64) ARCH="arm64" ;;
  *)
    echo "Error: unsupported architecture '$RAW_ARCH' (supported: x86_64, arm64)." >&2
    exit 1
    ;;
esac

# 4. Choose install directory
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
  echo "Error: curl or wget is required to download emcp." >&2
  exit 1
fi

chmod +x "$TMP_FILE"
mv "$TMP_FILE" "${INSTALL_DIR}/emcp"

echo "Installed emcp -> ${INSTALL_DIR}/emcp"
case ":${PATH}:" in
  *":${INSTALL_DIR}:"*) ;;
  *)
    echo "Add ${INSTALL_DIR} to your PATH to run 'emcp' directly:"
    echo "  export PATH=\"${INSTALL_DIR}:\$PATH\""
    ;;
esac
"${INSTALL_DIR}/emcp" --version
