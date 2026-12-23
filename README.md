# emcp - A TUI for MCP sharing

English | [简体中文](README.zh-CN.md)

![emcp demo](assets/demo.gif)

**emcp** is a standalone Linux terminal application (TUI) that brings all your local AI tool MCP configurations into one clean screen, and lets you share MCP servers, command-line tools, and shell access across your machines over EasyTier.

It also **interoperates with the MCP Share plugin in EasyTier-With-Extension** — run **emcp** on Linux servers and EasyTier-With-Extension on your desktop to discover and mount tools in both directions.

> [!IMPORTANT]
> **Linux only (`x86_64` / `arm64`).** **emcp** can coexist with **EasyTier-With-Extension**, but conflicts with its **MCP Share** plugin — please uninstall the MCP Share plugin before using **emcp**.

---

## Features

- **Unified AI Tool Management**
  Automatically detects and manages **Claude Code, Codex, Antigravity, OpenCode, Kimi Code, MiniMax Code, Grok Build, and DeepSeek Harness** in one place — toggle mounts with a keypress instead of editing config files by hand.
- **Hot-Reload via Custom Architecture**
  Adds MCP hot-reload to **Codex, Claude Code, Kimi Code, and Grok Build** through a custom architecture, so newly mounted tools work immediately in your active session without restarting.
- **Cross-Device MCP & Shell Sharing**
  Share MCP servers, CLI tools, or shell access configured on one machine so other devices on your network can discover and mount them directly.
- **Standalone & Desktop-Interoperable**
  Ships as a single self-contained binary with zero runtime dependencies, while staying compatible with EasyTier-With-Extension's MCP Share plugin.
- **Interactive TUI + Background Daemon + Auto-Update**
  Run `emcp` for the terminal interface, `emcp daemon` for background mode, and `emcp update` to stay on the latest release.

---

## Install (Linux)

```bash
curl -fsSL https://raw.githubusercontent.com/0511150/emcp/main/install.sh | sh
```

Then run the following command to launch:

```bash
emcp
```

---

## Commands

| Command | Description |
|---|---|
| `emcp` | Open the interactive TUI |
| `emcp daemon` | Run in background mode |
| `emcp update` | Check and install updates |
| `emcp uninstall` | Uninstall emcp and choose whether to remove user data |
| `emcp status` | Show detected AI tools, local MCPs, and network status |
| `emcp list` | List all local MCP servers |
| `emcp --help` | Show usage help |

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
