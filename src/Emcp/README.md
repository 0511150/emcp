# emcp — A TUI for MCP sharing

**emcp** 是一个独立的跨平台终端（TUI / CLI）MCP 共享工具，支持在无桌面环境的服务器、SSH 会话与日常终端中统一管理、热加载并跨设备共享 MCP / CLI / Shell；同时与 **EasyTier-With-Extension** 的 `mcp-share` 插件 100% 协议互通（统一端口 65000 `PortGateway` + `host.discovery` + `CatalogProtocol v2` + 服务端口段 65001–65535）。

## 特性

- **独立软件 + 插件互通**：无需启动 EasyTier-With-Extension 桌面客户端即可独立运行（支持直接拉起 `easytier-core`、自动发现已有 EasyTier/TUN 虚拟网卡，或手动添加对端 IP）；同时也完全兼容桌面版 `EasyTier-With-Extension` 的 `mcp-share` 插件，可双向发现并互相挂载 MCP、命令行工具与 Full Shell Access。
- **针对 CLI 环境的 MCP 热加载网关（`use-unlisted-tools-here`）**：
  - **Claude Code CLI**（`~/.claude.json` + `~/.claude/settings.json` + 项目级 `.mcp.json` 识别）：桌面版 `McpShare` 仅写配置文件；`emcp` 为 Claude Code CLI 新增了本地回环热加载网关（`compatTools: true`：`search_unlisted_tools` / `describe_unlisted_tool` / `call_unlisted_tool` + `notifications/tools/list_changed` + 双写原生配置 + 水位线自动清理），解决 Claude Code CLI 启动时缓存工具列表、未重启无法看到新挂载 MCP 的痛点。
  - **Codex CLI / App**（`~/.codex/config.toml`）：终端下的 Codex CLI 通常没有桌面版的 `app-server-control.sock`，因此通过 `use-unlisted-tools-here`（`compatTools: true` + `notifications/tools/list_changed`）实现免重启热加载；若检测到桌面控制 Socket 仍会自动触发 `config/mcpServer/reload`。
  - **Antigravity CLI**（`~/.gemini/config/mcp_config.json` / `agy mcp add`）：原生支持 `notifications/tools/list_changed` 懒加载刷新，自动双写并在会话切换后清理临时后端。
  - **更多 CLI 客户端**：Gemini CLI（`~/.gemini/settings.json`，自动写入 `trust: true`）、OpenCode、Kimi Code、MiniMax Code、Grok Build、DeepSeek Harness。
- **键盘优先的 TUI 与无头守护模式**：
  - `emcp` — 打开交互式 TUI（5 个标签页：Local MCPs / Remote Peers / Hot-Reload / Network / Logs & Config）
  - `emcp daemon` — 无头守护模式（适合 Linux 服务器 / SSH / tmux / systemd）
  - `emcp status [--json]` / `emcp list [--json]` — 快速查看状态与 MCP 列表
  - `emcp test-gateways` — 对本机三端热加载网关执行真实 MCP JSON-RPC `initialize` + `tools/list` 自检
  - `emcp --stdio-bridge <url> [--header "K: V"]` — 供仅支持 stdio 的客户端连接 HTTP MCP

## 快捷键

| 按键 | 功能 |
|---|---|
| `1`–`5` / `Tab` | 切换标签页（Local / Remote / Hot-Reload / Network / Logs） |
| `↑` `↓` / `j` `k` | 上下选择 |
| `Enter` / `Space` | 打开挂载弹窗（勾选/取消 AI CLI，支持热加载） |
| `a` | 添加本机 MCP（Local 页）或添加直连对端 IP（Remote/Network 页） |
| `p` / `i` | 探测 MCP 工具与延迟 / 查看工具详情 |
| `g` / `t` / `x` | 注册热加载网关 / 执行 JSON-RPC 自检 / 触发 Codex 控制 Socket 重载 |
| `n` / `s` / `t` | 启动独立 EasyTier 组网 / 停止组网 / 切换网络信任状态 |
| `r` | 刷新配置、节点与目录 |
| `?` / `q` | 帮助 / 退出 |
