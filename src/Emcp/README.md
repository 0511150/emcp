# emcp

> **A TUI for MCP sharing** — 在终端里统一管理、热加载并跨设备共享你的 MCP 工具。

![emcp demo](../../assets/demo.gif)

**emcp** 是一款独立的跨平台命令行（TUI）软件，让你在一个终端界面里集中管理本机所有 AI 工具的 MCP 配置，并通过组网在多台电脑与服务器之间一键共享 MCP、命令行工具和终端。

同时，emcp **支持与 EasyTier-With-Extension 的 MCP 共享插件互通**——无论是终端对终端，还是无桌面 Linux 服务器与 Windows / macOS 桌面客户端之间，都可以直接发现并互相挂载工具。

---

## 核心功能

- **多端 AI 工具统一管理**
  自动识别并集中管理本机的 **Claude Code、Codex、Antigravity、Gemini CLI、OpenCode、Kimi Code、MiniMax Code、Grok Build、DeepSeek Harness**，勾选即可完成写入或移除，告别手动改配置文件。
- **跨设备一键共享与挂载**
  在一台设备上配好的 MCP、命令行工具或本机 Shell，组网内的其他设备可直接发现并挂载使用，无需重复安装环境。
- **热加载，免重启生效**
  为 Claude Code、Codex、Antigravity 等命令行工具提供热加载支持，新挂载的工具在当前对话中即可直接使用，不必中断会话重启。
- **独立软件，也与桌面插件互通**
  不依赖桌面界面，可在 Windows、macOS、Linux 终端和 SSH 服务器上独立运行；也完全兼容 EasyTier-With-Extension 桌面端的 MCP 共享插件。
- **交互界面 + 后台常驻**
  日常使用输入 `emcp` 打开交互式 TUI；在服务器上可用 `emcp daemon` 后台运行，随时提供共享服务。

---

## 快速安装

需要先安装 [.NET 10 SDK](https://dotnet.microsoft.com/download)。

**Windows (PowerShell)**

```powershell
git clone https://github.com/0511150/emcp.git
cd emcp
.\scripts\install-emcp.ps1
```

**Linux / macOS**

```bash
git clone https://github.com/0511150/emcp.git
cd emcp
bash ./scripts/install-emcp.sh
```

安装完成后，重新打开终端，输入 `emcp` 即可启动。

---

## 常用命令

| 命令 | 说明 |
|---|---|
| `emcp` | 打开交互式 TUI 界面 |
| `emcp daemon` | 无界面后台模式（适合 Linux 服务器 / SSH / tmux 常驻） |
| `emcp status` | 查看已识别的 AI 工具、本机 MCP 与组网状态 |
| `emcp list` | 列出当前所有本机 MCP |
| `emcp --help` | 查看完整帮助 |

---

## 界面快捷键

| 按键 | 功能 |
|---|---|
| `1`–`5` / `Tab` | 切换页面（本机 MCP / 远端设备 / 热加载 / 组网 / 日志与设置） |
| `↑` `↓` / `j` `k` | 上下移动 |
| `Enter` / `Space` | 挂载或取消挂载到指定 AI 工具 |
| `a` | 添加本机 MCP 或添加对端 IP |
| `p` / `i` | 检测 MCP 可用性 / 查看工具列表 |
| `n` / `s` | 连接或断开 EasyTier 组网 |
| `r` | 刷新列表 |
| `?` / `q` | 帮助 / 退出 |
