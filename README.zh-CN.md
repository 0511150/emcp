# emcp

[English](README.md) | 简体中文

> **A TUI for MCP sharing** — 专为 Linux 终端与服务器打造的 MCP 管理与跨设备共享工具。

![emcp 演示](assets/demo.zh-CN.gif)

**emcp** 是一款独立的 Linux 终端软件，让你在一个界面里集中管理本机所有 AI 工具的 MCP 配置，并通过组网在多台 Linux 服务器与电脑之间一键共享 MCP、命令行工具和终端。

同时，emcp **支持与 EasyTier-With-Extension 的 MCP 共享插件互通**——无桌面 Linux 服务器运行 emcp，桌面电脑运行 EasyTier-With-Extension，两端可直接互相发现并挂载工具。

> [!IMPORTANT]
> **仅支持 Linux（`x86_64` / `arm64`）**，不支持 Windows 与 macOS。**emcp** 不与 **EasyTier-With-Extension** 本身冲突，但会与 **MCP 共享（管理）插件（`mcp-share`）**冲突——如已安装该插件，需先卸载后再使用 **emcp**。

---

## 核心功能

- **多端 AI 工具统一管理**
  自动识别并集中管理本机的 **Claude Code、Codex、Antigravity、OpenCode、Kimi Code、MiniMax Code、Grok Build、DeepSeek Harness**，勾选即可完成写入或移除，告别手动改配置文件。
- **跨设备一键共享与挂载**
  在一台设备上配好的 MCP、命令行工具或本机终端，组网内的其他设备可直接发现并挂载使用，无需重复安装环境。
- **热加载，免重启生效**
  为 Claude Code、Codex、Antigravity 等命令行工具提供热加载支持，新挂载的工具在当前对话中即可直接使用，不必中断会话重启。
- **独立软件，也与桌面插件互通**
  单文件运行，无需安装任何依赖或运行环境；同时可与 EasyTier-With-Extension 桌面端的 MCP 共享插件双向互通。
- **交互界面 + 后台常驻 + 自动更新**
  日常使用输入 `emcp` 打开交互界面；服务器可用 `emcp daemon` 后台常驻；启动时自动检查新版本，并支持在界面内或运行 `emcp update` 一键更新。

---

## 一行安装（Linux）

无需安装任何依赖，脚本会先安装 **EasyTier Core**（仅提供最新正式版或最新 Beta 版），再安装单文件 **emcp**：

```bash
curl -fsSL https://raw.githubusercontent.com/0511150/emcp/main/install.sh | sh
```

安装完成后，输入 `emcp` 即可启动。

---

## 常用命令

| 命令 | 说明 |
|---|---|
| `emcp` | 打开交互式终端界面（自动识别中英文，也可用 `--lang zh` / `--lang en` 指定） |
| `emcp daemon` | 无界面后台模式（适合服务器、SSH 或 tmux 常驻） |
| `emcp update` | 检查并自动更新到最新版本 |
| `emcp uninstall` | 卸载 emcp（默认保留用户数据，加 `--purge` 一并清理 `~/.emcp`，不影响现有 EasyTier 服务） |
| `emcp status` | 查看已识别的 AI 工具、本机 MCP 与组网状态 |
| `emcp list` | 列出当前所有本机 MCP |
| `emcp --help` | 查看完整帮助 |

---

## 操作方式

| 按键 | 功能 |
|---|---|
| `↑` `↓` | 上下选择 |
| `←` `→` / `Tab` | 切换页面与左右面板（MCP 列表 / 组网与系统） |
| `Enter` / `Space` | 打开挂载与操作菜单，或执行当前选项 |
| `a` | 添加本机 MCP 或连接 EasyTier 组网 |
| `e` | 编辑选中的组网或配置 |
| `Esc` | 关闭弹窗 |
| `Ctrl+C` | 退出 |
