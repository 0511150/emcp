# emcp

English | [简体中文](README.zh-CN.md)

> **A TUI for MCP sharing** — Manage, hot-reload, and share MCP servers across Linux terminals and servers.

![emcp demo](assets/demo.gif)

**emcp** is a standalone Linux terminal application (TUI) that brings all your local AI tool MCP configurations into one clean screen, and lets you share MCP servers, command-line tools, and shell access across your machines over EasyTier.

It also **interoperates with the MCP Share plugin in EasyTier-With-Extension** — run **emcp** on headless Linux servers and EasyTier-With-Extension on your Windows, macOS, or Linux desktop, and mount tools in both directions seamlessly.

> [!IMPORTANT]
> **Linux only (`x86_64` / `arm64`).** Windows and macOS are not supported, and installing **emcp** on machines running the **EasyTier-With-Extension** desktop client is not allowed. On desktop machines, use the built-in MCP Share plugin inside EasyTier-With-Extension instead.

---

## Features

- **Unified AI Tool Management**
  Automatically detects and manages **Claude Code, Codex, Antigravity, Gemini CLI, OpenCode, Kimi Code, MiniMax Code, Grok Build, and DeepSeek Harness** from one place — toggle mounts with a keypress instead of hand-editing config files.
- **Cross-Device MCP & Shell Sharing**
  Share MCP servers, CLI tools, or shell access configured on one machine so other trusted devices on your network can discover and mount them directly.
- **Hot-Reload Without Restarting**
  Built-in hot-reload support for Claude Code, Codex, and Antigravity lets you use newly mounted tools in your active session immediately.
- **Standalone & Desktop-Interoperable**
  Ships as a single self-contained binary with zero runtime dependencies, while staying fully compatible with EasyTier-With-Extension's MCP Share plugin.
- **Interactive TUI + Headless Daemon**
  Run `emcp` for the interactive terminal interface, or `emcp daemon` to keep sharing in the background on servers and SSH sessions.

---

## Install (Linux)

Single-file binary, no runtime or build tools required:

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
| `emcp status` | Show detected AI tools, local MCPs, and network status |
| `emcp list` | List all local MCP servers |
| `emcp --help` | Show full usage help |

---

## Keybindings

| Key | Action |
|---|---|
| `1`–`3` / `Tab` | Switch views (MCPs / Network / System) |
| `↑` `↓` / `j` `k` | Navigate items |
| `←` `→` / `f` | Filter MCPs by device |
| `Enter` / `Space` | Mount or unmount for selected AI tools |
| `a` | Add a local MCP server or a direct peer IP |
| `p` / `i` | Probe MCP status / Inspect tool list |
| `n` / `s` | Connect or stop an EasyTier network |
| `r` | Refresh lists and peers |
| `?` / `q` | Help / Quit |
