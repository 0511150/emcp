#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
INSTALL_DIR="${EMCP_INSTALL_DIR:-$HOME/.emcp/bin}"
LINK_DIR="${EMCP_LINK_DIR:-$HOME/.local/bin}"

mkdir -p "$INSTALL_DIR" "$LINK_DIR"
dotnet publish "$REPO_ROOT/src/Emcp/Emcp.csproj" -c Release -o "$INSTALL_DIR"
ln -sf "$INSTALL_DIR/emcp" "$LINK_DIR/emcp"

echo "Installed emcp -> $LINK_DIR/emcp"
"$LINK_DIR/emcp" --version
