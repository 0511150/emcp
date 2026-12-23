#!/usr/bin/env sh
set -eu

REPO="0511150/emcp"
EASYTIER_REPO="EasyTier/EasyTier"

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

# 3. Allow EasyTier-With-Extension itself, but block when the MCP Share plugin (mcp-share) is installed or running
mcp_plugin_dir=""
_xdg_cfg="${XDG_CONFIG_HOME:-}"
case "$_xdg_cfg" in
  /*) ;;
  *) _xdg_cfg="${HOME:-}/.config" ;;
esac

for _plugins_root in "${_xdg_cfg}/Easytier_With_Extension/plugins" "/opt/easytier-with-extension/plugins"; do
  [ -d "$_plugins_root" ] || continue
  for _dir in "$_plugins_root"/*; do
    [ -d "$_dir" ] || continue
    _base="$(basename "$_dir")"
    case "$_base" in
      .*) continue ;;
    esac
    if [ "$_base" = "mcp-share" ] || [ -f "$_dir/McpShare.dll" ] \
      || { [ -f "$_dir/manifest.json" ] && grep -qi '"id"[[:space:]]*:[[:space:]]*"mcp-share"' "$_dir/manifest.json"; }; then
      mcp_plugin_dir="$_dir"
      break 2
    fi
  done
done

if [ -n "$mcp_plugin_dir" ]; then
  echo "Error: The MCP Share plugin (mcp-share) is installed in EasyTier-With-Extension (${mcp_plugin_dir})." >&2
  echo "emcp conflicts with the MCP Share plugin. Please uninstall the MCP Share plugin before installing or using emcp." >&2
  exit 1
fi

mcp_plugin_running=0
if [ -d /proc ]; then
  for cmdf in /proc/[0-9]*/cmdline; do
    [ -r "$cmdf" ] || continue
    _pid="$(basename "$(dirname "$cmdf")")"
    [ "$_pid" = "$$" ] && continue
    _cmd="$(tr '\0' ' ' < "$cmdf" 2>/dev/null || true)"
    case "$_cmd" in
      *McpShare.dll*|*/McpShare\ *|*/McpShare|*/plugins/mcp-share/*|McpShare|mcp-share)
        mcp_plugin_running=1
        break
        ;;
    esac
  done
elif command -v pgrep >/dev/null 2>&1; then
  if pgrep -fi 'McpShare\.dll|/plugins/mcp-share/|(^|/)McpShare($|[[:space:]])' >/dev/null 2>&1; then
    mcp_plugin_running=1
  fi
fi

if [ "$mcp_plugin_running" -eq 1 ]; then
  echo "Error: The MCP Share plugin (McpShare) is currently running on this machine." >&2
  echo "emcp conflicts with the MCP Share plugin. Please stop and uninstall the MCP Share plugin before installing or using emcp." >&2
  exit 1
fi

# 4. Detect architecture
RAW_ARCH="$(uname -m)"
case "$RAW_ARCH" in
  x86_64|amd64)
    ARCH="x64"
    ET_ARCH="x86_64"
    ;;
  aarch64|arm64)
    ARCH="arm64"
    ET_ARCH="aarch64"
    ;;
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

# Helper: download URL to file
download_file() {
  _url="$1"
  _out="$2"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL "$_url" -o "$_out"
  elif command -v wget >/dev/null 2>&1; then
    wget -qO "$_out" "$_url"
  else
    echo "Error: curl or wget is required to download binaries." >&2
    return 1
  fi
}

# Helper: fetch URL text to stdout
fetch_text() {
  _url="$1"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL -H "User-Agent: emcp-installer" "$_url"
  elif command -v wget >/dev/null 2>&1; then
    wget -qO- --header="User-Agent: emcp-installer" "$_url"
  else
    echo "Error: curl or wget is required." >&2
    return 1
  fi
}

# Helper: extract zip archive using available tool
extract_zip() {
  _zip="$1"
  _dest="$2"
  mkdir -p "$_dest"
  if command -v unzip >/dev/null 2>&1; then
    unzip -oq "$_zip" -d "$_dest"
  elif command -v python3 >/dev/null 2>&1; then
    python3 -m zipfile -e "$_zip" "$_dest"
  elif command -v bsdtar >/dev/null 2>&1; then
    bsdtar -xf "$_zip" -C "$_dest"
  elif command -v busybox >/dev/null 2>&1; then
    busybox unzip -oq "$_zip" -d "$_dest"
  else
    echo "Error: unzip (or python3/bsdtar) is required to extract EasyTier Core." >&2
    echo "Hint: install unzip (e.g. 'sudo apt-get install -y unzip' on Debian/Ubuntu)." >&2
    return 1
  fi
}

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

# 7. Install EasyTier Core FIRST (only Latest Stable or Latest Beta — no arbitrary version selection)
ET_CHANNEL="${EMCP_EASYTIER_CHANNEL:-}"
if [ -z "$ET_CHANNEL" ]; then
  if [ -r /dev/tty ] && [ -w /dev/tty ]; then
    echo "Select EasyTier Core channel to install (only Latest Stable or Latest Beta):" > /dev/tty
    echo "  1) Latest Stable (default)" > /dev/tty
    echo "  2) Latest Beta (supports UDP FEC)" > /dev/tty
    printf "Choice [1/2, default 1]: " > /dev/tty
    IFS= read -r choice < /dev/tty || choice=""
    case "$choice" in
      ""|1|stable|STABLE) ET_CHANNEL="stable" ;;
      2|beta|BETA) ET_CHANNEL="beta" ;;
      *)
        echo "Error: invalid choice '$choice'. Only Latest Stable (1) or Latest Beta (2) is supported." >&2
        exit 1
        ;;
    esac
  else
    ET_CHANNEL="stable"
  fi
else
  case "$ET_CHANNEL" in
    stable|STABLE) ET_CHANNEL="stable" ;;
    beta|BETA) ET_CHANNEL="beta" ;;
    *)
      echo "Error: EMCP_EASYTIER_CHANNEL must be 'stable' or 'beta' (got: '$ET_CHANNEL'). Arbitrary version selection is not supported." >&2
      exit 1
      ;;
  esac
fi

echo "Resolving EasyTier Core (${ET_CHANNEL}, linux-${ET_ARCH})..."
ET_URL=""
if [ "$ET_CHANNEL" = "stable" ]; then
  ET_JSON="$(fetch_text "https://api.github.com/repos/${EASYTIER_REPO}/releases/latest" 2>/dev/null || true)"
  if [ -n "$ET_JSON" ]; then
    ET_URL="$(printf '%s\n' "$ET_JSON" | grep -oE "https://github\.com/${EASYTIER_REPO}/releases/download/v[^\" ]+/easytier-linux-${ET_ARCH}-v[^\" ]+\.zip" | head -n 1 || true)"
  fi
  if [ -z "$ET_URL" ] && command -v curl >/dev/null 2>&1; then
    LATEST_REDIRECT="$(curl -fsSLI -o /dev/null -w '%{url_effective}' "https://github.com/${EASYTIER_REPO}/releases/latest" 2>/dev/null || true)"
    LATEST_TAG="${LATEST_REDIRECT##*/}"
    case "$LATEST_TAG" in
      v*) ET_URL="https://github.com/${EASYTIER_REPO}/releases/download/${LATEST_TAG}/easytier-linux-${ET_ARCH}-${LATEST_TAG}.zip" ;;
    esac
  fi
else
  ET_JSON="$(fetch_text "https://api.github.com/repos/${EASYTIER_REPO}/releases?per_page=20" 2>/dev/null || true)"
  if [ -n "$ET_JSON" ]; then
    ET_URL="$(printf '%s\n' "$ET_JSON" | awk -v arch="$ET_ARCH" -v repo="$EASYTIER_REPO" '
      /"tag_name"[[:space:]]*:/ {
        tag=$0
        sub(/^.*"tag_name"[[:space:]]*:[[:space:]]*"/, "", tag)
        sub(/".*$/, "", tag)
        pre=0
      }
      /"prerelease"[[:space:]]*:[[:space:]]*true/ { pre=1 }
      /"browser_download_url"[[:space:]]*:/ {
        if (pre == 1 && tag ~ /^v[0-9]/) {
          url=$0
          sub(/^.*"browser_download_url"[[:space:]]*:[[:space:]]*"/, "", url)
          sub(/".*$/, "", url)
          if (index(url, "easytier-linux-" arch "-") > 0 && url ~ /\.zip$/) {
            print url
            exit
          }
        }
      }
    ' || true)"
  fi
fi

if [ -z "$ET_URL" ]; then
  echo "Error: failed to resolve EasyTier Core (${ET_CHANNEL}) download URL for linux-${ET_ARCH}." >&2
  echo "Check network connectivity and ensure CA certificates (ca-certificates) are installed." >&2
  exit 1
fi

ET_ZIP="${TMP_DIR}/easytier.zip"
ET_STAGE="${TMP_DIR}/easytier"
echo "Downloading EasyTier Core from ${ET_URL}..."
if ! download_file "$ET_URL" "$ET_ZIP" || [ ! -s "$ET_ZIP" ]; then
  echo "Error: failed to download EasyTier Core from ${ET_URL}." >&2
  echo "Check network connectivity and ensure CA certificates (ca-certificates) are installed." >&2
  exit 1
fi

extract_zip "$ET_ZIP" "$ET_STAGE"
ET_CORE_BIN="$(find "$ET_STAGE" -type f -name 'easytier-core' | head -n 1 || true)"
ET_CLI_BIN="$(find "$ET_STAGE" -type f -name 'easytier-cli' | head -n 1 || true)"

if [ -z "$ET_CORE_BIN" ] || [ ! -s "$ET_CORE_BIN" ]; then
  echo "Error: easytier-core was not found in the downloaded archive." >&2
  exit 1
fi

chmod +x "$ET_CORE_BIN"
if ! ET_VER="$("$ET_CORE_BIN" --version 2>&1)"; then
  echo "Error: downloaded easytier-core failed startup check:" >&2
  echo "$ET_VER" >&2
  exit 1
fi

mv -f "$ET_CORE_BIN" "${INSTALL_DIR}/easytier-core"
if [ -n "$ET_CLI_BIN" ] && [ -s "$ET_CLI_BIN" ]; then
  chmod +x "$ET_CLI_BIN"
  mv -f "$ET_CLI_BIN" "${INSTALL_DIR}/easytier-cli"
fi
echo "Installed EasyTier Core (${ET_CHANNEL}) -> ${INSTALL_DIR}/easytier-core (${ET_VER})"

# Grant CAP_NET_ADMIN/CAP_NET_RAW to easytier-core so non-root users can create TUN without sudo
SETCAP_BIN=""
for p in /usr/sbin/setcap /sbin/setcap /usr/bin/setcap /bin/setcap; do
  if [ -x "$p" ]; then SETCAP_BIN="$p"; break; fi
done
if [ -n "$SETCAP_BIN" ]; then
  if [ "$(id -u)" -eq 0 ]; then
    "$SETCAP_BIN" cap_net_admin,cap_net_raw+ep "${INSTALL_DIR}/easytier-core" 2>/dev/null || true
  elif command -v sudo >/dev/null 2>&1 && sudo -n "$SETCAP_BIN" cap_net_admin,cap_net_raw+ep "${INSTALL_DIR}/easytier-core" 2>/dev/null; then
    echo "Granted CAP_NET_ADMIN capability to ${INSTALL_DIR}/easytier-core"
  else
    echo "Note: to connect EasyTier networks without sudo, run once:"
    echo "  sudo ${SETCAP_BIN} cap_net_admin,cap_net_raw+ep ${INSTALL_DIR}/easytier-core"
  fi
fi

# 8. Download and verify emcp
TMP_BIN="${TMP_DIR}/emcp"
URL="https://github.com/${REPO}/releases/latest/download/emcp-linux-${ARCH}"

echo "Downloading emcp (linux-${ARCH})..."
if ! download_file "$URL" "$TMP_BIN" || [ ! -s "$TMP_BIN" ]; then
  echo "Error: failed to download emcp from ${URL}." >&2
  echo "Check network connectivity and ensure CA certificates (ca-certificates) are installed." >&2
  exit 1
fi

chmod +x "$TMP_BIN"

# 9. Verify staged emcp binary starts cleanly BEFORE moving it into place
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

# 10. Atomically install verified emcp binary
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
