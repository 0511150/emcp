# emcp

English | [简体中文](README.zh-CN.md)

> **A TUI for MCP sharing** — Manage, hot-reload, and share MCP servers across Linux terminals and servers.

![emcp demo](assets/demo.gif)

**emcp** is a standalone Linux terminal application (TUI) that brings all your local AI tool MCP configurations into one clean screen, and lets you share MCP servers, command-line tools, and shell access across your machines over EasyTier.

It also **interoperates with the MCP Share plugin in EasyTier-With-Extension** — run **emcp** on headless Linux servers and EasyTier-With-Extension on your Windows, macOS, or Linux desktop, and mount tools in both directions seamlessly.

> [!IMPORTANT]
> **Linux only (`x86_64` / `arm64`).** Windows and macOS are not supported. **emcp** can coexist with **EasyTier-With-Extension**, but it conflicts with the **MCP Share** plugin (`mcp-share`) — if the MCP Share plugin is installed, you must uninstall it first before using **emcp**.

---

## Features

- **Unified AI Tool Management**
  Automatically detects and manages **Claude Code, Codex, Antigravity, OpenCode, Kimi Code, MiniMax Code, Grok Build, and DeepSeek Harness** from one place — toggle mounts with a keypress instead of hand-editing config files.
- **Cross-Device MCP & Shell Sharing**
  Share MCP servers, CLI tools, or shell access configured on one machine so other trusted devices on your network can discover and mount them directly.
- **Hot-Reload Without Restarting**
  Built-in hot-reload support for Claude Code, Codex, and Antigravity lets you use newly mounted tools in your active session immediately.
- **Standalone & Desktop-Interoperable**
  Ships as a single self-contained binary with zero runtime dependencies, while staying fully compatible with EasyTier-With-Extension's MCP Share plugin.
- **Interactive TUI + Headless Daemon + Auto-Update**
  Run `emcp` for the interactive terminal interface, `emcp daemon` for servers and SSH sessions, and `emcp update` (or update directly inside the TUI) to stay on the latest release automatically.

---

## Install (Linux)

Single-file binary, no runtime or build tools required (automatically installs **EasyTier Core** — Latest Stable or Latest Beta — followed by **emcp**):

```bash
curl -fsSL https://raw.githubusercontent.com/0511150/emcp/main/install.sh | sh
```

Then launch it with:

```bash
emcp
```

---

## Commands

| Command | Description |
|---|---|
| `emcp` | Open the interactive TUI (auto-detects EN / ZH; use `--lang en` or `--lang zh` to override) |
| `emcp daemon` | Run in headless background mode (for servers / SSH / tmux) |
| `emcp update` | Check and install the latest release |
| `emcp uninstall` | Uninstall emcp (keeps user data by default; add `--purge` to remove `~/.emcp`; never touches EasyTier) |
| `emcp status` | Show detected AI tools, local MCPs, and network status |
| `emcp list` | List all local MCP servers |
| `emcp --help` | Show full usage help |

---

## Controls

| Key | Action |
|---|---|
| `↑` `↓` | Move selection |
| `←` `→` / `Tab` | Switch views & panes (`MCPs` / `Network & System`) |
| `Enter` / `Space` | Open action / mount menu, or run selected action |
| `a` | Add a local MCP server or connect an EasyTier network |
| `e` | Edit selected network or config |
| `Esc` | Close popup |
| `Ctrl+C` | Exit |
