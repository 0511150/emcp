# emcp - A TUI for MCP sharing

[English](README.md) | 简体中文

![emcp 演示](assets/demo.zh-CN.gif)

**emcp** 是一款独立的 Linux 终端软件，让你在一个界面里集中管理本机所有 AI 工具的 MCP 配置，并通过组网在多台 Linux 服务器与电脑之间一键共享 MCP、命令行工具和终端。

同时，**emcp 支持与 EasyTier-With-Extension 的 MCP 共享插件互通**——无桌面 Linux 服务器运行 emcp，桌面电脑运行 EasyTier-With-Extension，两端可直接互相发现并挂载工具。

> [!IMPORTANT]
> **仅支持 Linux（`x86_64` / `arm64`）**。**emcp** 不与 **EasyTier-With-Extension** 本身冲突，但会与其中的 **MCP 管理插件**冲突——如已安装，需先卸载 MCP 管理插件后再使用 **emcp**。

---

## 核心功能

- **多端 AI 工具统一管理**
  自动识别并集中管理本机的 **Claude Code、Codex、Antigravity、OpenCode、Kimi Code、MiniMax Code、Grok Build、DeepSeek Harness**，勾选即可完成写入或移除，告别手动改配置文件。
- **自研架构热加载**
  通过自研架构为 **Codex、Claude Code、Kimi Code、Grok Build** 添加了 MCP 热加载功能，新挂载的工具在当前对话中即可直接使用，无需重启会话。
- **跨设备一键共享与挂载**
  在一台设备上配好的 MCP、命令行工具或本机终端，组网内的其他设备可直接发现并挂载使用，无需重复安装环境。
- **独立软件，也与桌面插件互通**
  单文件运行，无需安装额外运行环境；同时可与 EasyTier-With-Extension 桌面端的 MCP 共享插件双向互通。
- **交互界面 + 后台常驻 + 自动更新**
  输入 `emcp` 打开交互界面，`emcp daemon` 后台常驻运行，支持在界面内或通过 `emcp update` 一键更新。

---

## 安装（Linux）

```bash
curl -fsSL https://raw.githubusercontent.com/0511150/emcp/main/install.sh | sh
```

然后运行以下命令启动：

```bash
emcp
```

---

## 常用命令

| 命令 | 说明 |
|---|---|
| `emcp` | 打开交互式终端界面 |
| `emcp daemon` | 后台常驻运行 |
| `emcp update` | 检查并更新到最新版本 |
| `emcp uninstall` | 卸载 emcp，可选是否删除用户数据 |
| `emcp status` | 查看已识别的 AI 工具、本机 MCP 与组网状态 |
| `emcp list` | 列出当前所有本机 MCP |
| `emcp --help` | 查看帮助 |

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
