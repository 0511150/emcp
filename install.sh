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

# 2. Check glibc compatibility (musl/Alpine is not supported by glibc binaries)
if (command -v ldd >/dev/null 2>&1 && ldd --version 2>&1 | grep -qi musl) \
  || [ -e /lib/ld-musl-x86_64.so.1 ] || [ -e /lib/ld-musl-aarch64.so.1 ]; then
  echo "Error: musl-based Linux (e.g. Alpine) is not supported by the prebuilt glibc binary." >&2
  echo "Please use a glibc-based Linux distribution (Debian, Ubuntu, Fedora, RHEL, Arch, etc.)." >&2
  exit 1
fi

# 3. Block installation when EasyTier-With-Extension Desktop is running or installed
desktop_running=0
if command -v pgrep >/dev/null 2>&1; then
  if pgrep -fi 'EasyTierClient|easytier-with-extension' >/dev/null 2>&1; then
    desktop_running=1
  fi
elif [ -d /proc ]; then
  for comm in /proc/[0-9]*/comm; do
    [ -r "$comm" ] || continue
    case "$(cat "$comm" 2>/dev/null || true)" in
      *EasyTierClient*|*easytier-with-extension*)
        desktop_running=1
        break
        ;;
    esac
  done
fi

if [ "$desktop_running" -eq 1 ]; then
  echo "Error: EasyTier-With-Extension Desktop is running on this machine. Installing emcp is not allowed." >&2
  echo "Please use the built-in MCP Share plugin inside EasyTier-With-Extension Desktop instead." >&2
  exit 1
fi

if [ -d "/opt/easytier-with-extension" ] \
  || [ -f "/usr/share/applications/easytier-with-extension.desktop" ] \
  || { [ -n "${HOME:-}" ] && [ -f "${HOME}/.local/share/applications/easytier-with-extension.desktop" ]; }; then
  echo "Error: EasyTier-With-Extension Desktop is installed on this machine. Installing emcp is not allowed." >&2
  echo "Please use the built-in MCP Share plugin inside EasyTier-With-Extension Desktop instead." >&2
  exit 1
fi

# 4. Detect architecture
RAW_ARCH="$(uname -m)"
case "$RAW_ARCH" in
  x86_64|amd64) ARCH="x64" ;;
  aarch64|arm64) ARCH="arm64" ;;
  *)
    echo "Error: unsupported architecture '$RAW_ARCH' (supported: x86_64, arm64)." >&2
    exit 1
    ;;
esac

# 5. Choose install directory
if [ "$(id -u)" -eq 0 ]; then
  INSTALL_DIR="${EMCP_INSTALL_DIR:-/usr/local/bin}"
else
  if [ -z "${EMCP_INSTALL_DIR:-}" ] && [ -z "${HOME:-}" ]; then
    echo "Error: HOME is not set. Please set HOME or EMCP_INSTALL_DIR." >&2
    exit 1
  fi
  INSTALL_DIR="${EMCP_INSTALL_DIR:-${HOME}/.local/bin}"
fi
mkdir -p "$INSTALL_DIR"

# 6. Stage inside INSTALL_DIR so verification happens before install and mv is atomic
TMP_DIR=""
cleanup() {
  if [ -n "$TMP_DIR" ] && [ -d "$TMP_DIR" ]; then
    rm -rf "$TMP_DIR"
  fi
}
trap cleanup EXIT
trap 'cleanup; exit 129' HUP
trap 'cleanup; exit 130' INT
trap 'cleanup; exit 143' TERM

if command -v mktemp >/dev/null 2>&1; then
  TMP_DIR="$(mktemp -d "${INSTALL_DIR}/.emcp-install.XXXXXX")"
else
  TMP_DIR="${INSTALL_DIR}/.emcp-install.$$"
  mkdir -p "$TMP_DIR"
fi
TMP_BIN="${TMP_DIR}/emcp"

URL="https://github.com/${REPO}/releases/latest/download/emcp-linux-${ARCH}"

echo "Downloading emcp (linux-${ARCH})..."
download_ok=0
if command -v curl >/dev/null 2>&1; then
  if curl -fsSL "$URL" -o "$TMP_BIN"; then
    download_ok=1
  fi
elif command -v wget >/dev/null 2>&1; then
  if wget -qO "$TMP_BIN" "$URL"; then
    download_ok=1
  fi
else
  echo "Error: curl or wget is required to download emcp." >&2
  exit 1
fi

if [ "$download_ok" -ne 1 ] || [ ! -s "$TMP_BIN" ]; then
  echo "Error: failed to download emcp from ${URL}." >&2
  echo "Check network connectivity and ensure CA certificates (ca-certificates) are installed." >&2
  exit 1
fi

chmod +x "$TMP_BIN"

# 7. Verify staged binary starts cleanly BEFORE moving it into place
if [ -n "${DOTNET_BUNDLE_EXTRACT_BASE_DIR:-}" ]; then
  EXTRACT_DIR="$DOTNET_BUNDLE_EXTRACT_BASE_DIR"
else
  EXTRACT_DIR="${TMP_DIR}/.extract"
  mkdir -p "$EXTRACT_DIR"
fi

if ! VER_OUT="$(DOTNET_BUNDLE_EXTRACT_BASE_DIR="$EXTRACT_DIR" "$TMP_BIN" --version 2>&1)"; then
  echo "Error: downloaded emcp binary failed startup check (nothing was installed to ${INSTALL_DIR}/emcp):" >&2
  echo "$VER_OUT" >&2
  case "$VER_OUT" in
    *libstdc++*|*libgcc_s*)
      echo "Hint: install the C++ runtime library (e.g. 'sudo apt-get install -y libstdc++6' on Debian/Ubuntu)." >&2
      ;;
    *ICU*|*libicu*)
      echo "Hint: this release binary requires ICU; upgrade to the latest release built with InvariantGlobalization or install libicu." >&2
      ;;
    *DOTNET_BUNDLE_EXTRACT_BASE_DIR*|*extract*|*"Permission denied"*|*noexec*)
      echo "Hint: ensure ${INSTALL_DIR} is writable and executable, or set DOTNET_BUNDLE_EXTRACT_BASE_DIR to a writable executable directory." >&2
      ;;
  esac
  exit 1
fi

# 8. Atomically install verified binary
mv -f "$TMP_BIN" "${INSTALL_DIR}/emcp"

echo "Installed emcp -> ${INSTALL_DIR}/emcp"
echo "$VER_OUT"
case ":${PATH:-}:" in
  *":${INSTALL_DIR}:"*) ;;
  *)
    echo "Add ${INSTALL_DIR} to your PATH to run 'emcp' directly:"
    echo "  export PATH=\"${INSTALL_DIR}:\$PATH\""
    ;;
esac
