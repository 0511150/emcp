using EasyTierExt.HostCore.Configuration;
using Emcp.Core;
using Emcp.Net;
using McpShare.Model;
using static Emcp.Core.EmcpLang;

namespace Emcp.Tui;

public enum TuiTab
{
    Mcps = 0,
    Network = 1,
    System = 2
}

/// <summary>
/// emcp — A TUI for MCP sharing.
/// Minimal, intuitive controls: Up/Down to select, Left/Right (or Tab) to switch views,
/// Enter to open contextual actions/mounts, 'a' to add, Esc to close, Ctrl+C to exit.
/// </summary>
public sealed class EmcpTui
{
    private readonly EmcpEngine _engine;
    private readonly object _uiLock = new();

    private TuiTab _tab = TuiTab.Mcps;
    private int _selectedIndex;
    private int _scrollOffset;
    private string _statusMessage;
    private bool _statusIsError;
    private bool _running;
    private int _dirty = 1;

    // Modals
    private ModalKind _modal = ModalKind.None;
    private int _modalSelection;
    private string _modalTitle = string.Empty;
    private LocalMcpRow? _mountLocalRow;
    private RemoteServiceView? _mountRemoteRow;
    private bool _toolsExpanded;
    private List<string> _inspectLines = [];
    private int _inspectScroll;

    private List<FormField> _formFields = [];
    private int _formFieldIndex;
    private int _formCursor;
    private string? _editingNetworkId;
    private string? _editingMcpOriginalName;

    private sealed record FormField(
        string Label,
        string Value,
        string Placeholder,
        IReadOnlyList<(string Value, string Label)>? Options = null);

    private enum ModalKind
    {
        None,
        McpActions,
        AddMcp,
        ConnectNetwork,
        ConfirmUninstall,
        Inspect
    }

    private sealed record UnifiedItem(
        bool IsHeader,
        string GroupKey,
        string HeaderTitle,
        string HeaderSub,
        bool HeaderOnline,
        LocalMcpRow? Local,
        RemoteServiceView? Remote);

    private sealed record MenuAction(string Id, string Label, bool Highlight = false, bool Danger = false);

    public EmcpTui(EmcpEngine engine)
    {
        _engine = engine;
        _statusMessage = T("Ready — ↑↓ Select  ←→ Switch view  Enter Actions / Mount  a Add",
            "就绪 — ↑↓ 选择  ←→ 切换页面  Enter 操作 / 挂载  a 添加");
        _engine.StateChanged += () => Interlocked.Exchange(ref _dirty, 1);
    }

    public bool IsRunning => _running;
    public bool RestartRequested { get; private set; }

    public TuiTab CurrentTab
    {
        get { lock (_uiLock) return _tab; }
        set { lock (_uiLock) { _tab = value; _selectedIndex = 0; _scrollOffset = 0; Interlocked.Exchange(ref _dirty, 1); } }
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        ScreenBuffer.EnableVirtualTerminal();
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.InputEncoding = System.Text.Encoding.UTF8;

        _running = true;
        int lastW = 0, lastH = 0;
        ScreenBuffer? prevBuf = null;

        // Alternate screen + hide cursor + disable auto-wrap (DECAWM) to prevent bottom-line scrolling
        Console.Write("\x1b[?1049h\x1b[?25l\x1b[?7l");
        try
        {
            while (_running && !ct.IsCancellationRequested)
            {
                int w = Math.Max(60, SafeWindowWidth());
                int h = Math.Max(16, SafeWindowHeight());
                if (w != lastW || h != lastH)
                {
                    lastW = w;
                    lastH = h;
                    prevBuf = null;
                    Interlocked.Exchange(ref _dirty, 1);
                }

                if (Interlocked.Exchange(ref _dirty, 0) == 1)
                {
                    var buf = RenderFrame(w, h);
                    var ansi = buf.BuildAnsiFrame(prevBuf);
                    if (ansi.Length > 0)
                        Console.Write(ansi);
                    prevBuf = buf;
                }

                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    await HandleKeyAsync(key, ct).ConfigureAwait(false);
                    Interlocked.Exchange(ref _dirty, 1);
                }
                else
                {
                    try { await Task.Delay(50, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        finally
        {
            Console.Write("\x1b[0m\x1b[?7h\x1b[?25h\x1b[?1049l");
        }
    }

    private static int SafeWindowWidth()
    {
        try { return Console.WindowWidth; } catch { return 108; }
    }

    private static int SafeWindowHeight()
    {
        try { return Console.WindowHeight; } catch { return 30; }
    }

    // ---------------- Minimal Key Handling ----------------

    public async Task HandleKeyAsync(ConsoleKeyInfo key, CancellationToken ct = default)
    {
        if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            _running = false;
            return;
        }

        if (_modal != ModalKind.None)
        {
            await HandleModalKeyAsync(key, ct).ConfigureAwait(false);
            return;
        }

        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
                SwitchTab((TuiTab)(((int)_tab + 2) % 3));
                return;
            case ConsoleKey.RightArrow:
            case ConsoleKey.Tab:
                int delta = key.Key == ConsoleKey.Tab && key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1;
                SwitchTab((TuiTab)(((int)_tab + delta + 3) % 3));
                return;
            case ConsoleKey.UpArrow:
                MoveSelection(-1);
                return;
            case ConsoleKey.DownArrow:
                MoveSelection(1);
                return;
            case ConsoleKey.PageUp:
                MoveSelection(-8);
                return;
            case ConsoleKey.PageDown:
                MoveSelection(8);
                return;
            case ConsoleKey.A:
                if (_tab == TuiTab.Mcps) OpenAddMcpModal();
                else if (_tab == TuiTab.Network) OpenConnectNetworkModal();
                return;
            case ConsoleKey.E:
                HandleEditHotkey();
                return;
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                await ExecuteCurrentSelectionAsync(ct).ConfigureAwait(false);
                return;
        }
    }

    private void SwitchTab(TuiTab next)
    {
        _tab = next;
        _selectedIndex = 0;
        _scrollOffset = 0;
        if (next == TuiTab.Mcps) EnsureSelectableMcpRow();
    }

    private void MoveSelection(int delta)
    {
        if (_tab == TuiTab.Mcps)
        {
            var items = BuildUnifiedItems();
            if (items.Count == 0) { _selectedIndex = 0; return; }
            int step = delta >= 0 ? 1 : -1;
            int remaining = Math.Abs(delta);
            int cur = Math.Clamp(_selectedIndex, 0, items.Count - 1);
            for (int r = 0; r < remaining; r++)
            {
                int next = cur + step;
                while (next >= 0 && next < items.Count && items[next].IsHeader) next += step;
                if (next >= 0 && next < items.Count) cur = next;
                else break;
            }
            _selectedIndex = cur;
            EnsureSelectableMcpRow();
            return;
        }

        int count = _tab switch
        {
            TuiTab.Network => BuildNetworkActions().Count,
            TuiTab.System => BuildSystemActions().Count,
            _ => 0
        };
        if (count <= 0) { _selectedIndex = 0; return; }
        _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, count - 1);
    }

    private void EnsureSelectableMcpRow()
    {
        var items = BuildUnifiedItems();
        if (items.Count == 0) { _selectedIndex = 0; return; }
        _selectedIndex = Math.Clamp(_selectedIndex, 0, items.Count - 1);
        if (!items[_selectedIndex].IsHeader) return;
        for (int i = _selectedIndex + 1; i < items.Count; i++)
        {
            if (!items[i].IsHeader) { _selectedIndex = i; return; }
        }
        for (int i = _selectedIndex - 1; i >= 0; i--)
        {
            if (!items[i].IsHeader) { _selectedIndex = i; return; }
        }
    }

    private async Task ExecuteCurrentSelectionAsync(CancellationToken ct)
    {
        if (_tab == TuiTab.Mcps)
        {
            var items = BuildUnifiedItems();
            EnsureSelectableMcpRow();
            var sel = _selectedIndex >= 0 && _selectedIndex < items.Count ? items[_selectedIndex] : null;
            if (sel?.Local is { } loc) OpenMcpActionsModal(local: loc);
            else if (sel?.Remote is { } rem) OpenMcpActionsModal(remote: rem);
            return;
        }

        if (_tab == TuiTab.Network)
        {
            var actions = BuildNetworkActions();
            if (_selectedIndex < 0 || _selectedIndex >= actions.Count) return;
            var act = actions[_selectedIndex];
            if (act.Id == "connect") OpenConnectNetworkModal();
            else if (act.Id.StartsWith("start_net:", StringComparison.Ordinal))
            {
                var netId = act.Id["start_net:".Length..];
                var (ok, msg) = await _engine.StartSavedNetworkAsync(netId, ct).ConfigureAwait(false);
                SetStatus(msg, !ok);
            }
            else if (act.Id.StartsWith("stop_net:", StringComparison.Ordinal))
            {
                var netId = act.Id["stop_net:".Length..];
                await _engine.StopSavedNetworkAsync(netId).ConfigureAwait(false);
                SetStatus(T("Stopped EasyTier network", "已停止 EasyTier 组网"));
            }
            else if (act.Id == "refresh")
            {
                _engine.Network.RefreshSnapshot();
                await _engine.SyncGatewayAsync().ConfigureAwait(false);
                await _engine.RefreshRemotesAsync().ConfigureAwait(false);
                SetStatus(T("Refreshed interfaces and peers", "已刷新虚拟网卡与对端设备"));
            }
            return;
        }

        if (_tab == TuiTab.System)
        {
            var actions = BuildSystemActions();
            if (_selectedIndex < 0 || _selectedIndex >= actions.Count) return;
            var act = actions[_selectedIndex];
            switch (act.Id)
            {
                case "restart":
                    RestartRequested = true;
                    _running = false;
                    SetStatus(T("Restarting emcp...", "正在重启 emcp..."));
                    break;
                case "update":
                    SetStatus(T("Checking for updates...", "正在检查更新..."));
                    var (ok, msg) = await _engine.ApplyAvailableUpdateAsync(ct).ConfigureAwait(false);
                    SetStatus(msg, !ok);
                    break;
                case "cli_mode":
                    var mode = _engine.CycleCliDisplayMode();
                    SetStatus(T($"Show CLI tools in MCP list: {FormatCliMode(mode)}", $"CLI 显示：{FormatCliMode(mode)}"));
                    break;
                case "lang":
                    _engine.SetLanguage(EmcpLang.IsZh ? "en" : "zh");
                    SetStatus(T("Switched language to English", "已切换为简体中文"));
                    break;
                case "uninstall":
                    OpenUninstallModal();
                    break;
            }
        }
    }

    private List<MenuAction> BuildNetworkActions()
    {
        var list = new List<MenuAction>
        {
            new("connect", T("+ Connect EasyTier Network", "+ 连接 EasyTier 组网"), Highlight: true)
        };
        var managed = _engine.Network.GetManagedNetworks();
        var runningIds = managed.Where(m => m.Running).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var saved in _engine.SavedNetworks)
        {
            var peerInfo = string.IsNullOrWhiteSpace(saved.PeerUrl) ? "" : $" ({saved.PeerUrl})";
            if (runningIds.Contains(saved.Id))
                list.Add(new("stop_net:" + saved.Id, T($"■ Stop {saved.DisplayName}{peerInfo}", $"■ 停止 {saved.DisplayName}{peerInfo}")));
            else
                list.Add(new("start_net:" + saved.Id, T($"▶ Connect {saved.DisplayName}{peerInfo}", $"▶ 连接 {saved.DisplayName}{peerInfo}")));
        }
        foreach (var m in managed.Where(m => m.Running && _engine.SavedNetworks.All(s => s.Id != m.Id)))
        {
            list.Add(new("stop_net:" + m.Id, T($"■ Stop {m.Config.DisplayName}", $"■ 停止 {m.Config.DisplayName}")));
        }
        list.Add(new("refresh", T("↻ Refresh Network & Peers", "↻ 刷新网络与对端")));
        return list;
    }

    private List<MenuAction> BuildSystemActions()
    {
        var installedVer = _engine.InstalledUpdateVersion;
        var upd = _engine.AvailableUpdate;
        MenuAction updateOrRestart = installedVer is not null
            ? new("restart", T($"↻ Restart · v{Program.AppVersion} -> v{installedVer}", $"↻ 重启生效 · v{Program.AppVersion} -> v{installedVer}"), Highlight: true)
            : upd is not null
                ? new("update", T($"↑ Update · v{Program.AppVersion} -> v{upd.LatestVersion}", $"↑ 立即更新 · v{Program.AppVersion} -> v{upd.LatestVersion}"), Highlight: true)
                : new("update", T($"↻ Check for Updates · v{Program.AppVersion}", $"↻ 检查更新 · v{Program.AppVersion}"));

        return
        [
            updateOrRestart,
            new("cli_mode", T($"Show CLI Tools: {FormatCliMode(_engine.CliDisplayMode)}", $"CLI 显示：{FormatCliMode(_engine.CliDisplayMode)}")),
            new("lang", T("Language: English", "界面语言：简体中文")),
            new("uninstall", T("× Uninstall emcp...", "× 卸载 emcp..."), Danger: true)
        ];
    }

    // ---------------- Modals ----------------

    private static string FormatServiceDisplayName(string rawName, bool isShell) =>
        isShell ? "Full Shell Access" : rawName;

    private void OpenMcpActionsModal(LocalMcpRow? local = null, RemoteServiceView? remote = null)
    {
        _mountLocalRow = local;
        _mountRemoteRow = remote;
        _toolsExpanded = false;
        _modalTitle = local is not null
            ? T($"Mount & Actions — {FormatServiceDisplayName(local.Name, local.Kind == ServiceKind.Shell)}", $"挂载与操作 — {FormatServiceDisplayName(local.Name, local.Kind == ServiceKind.Shell)}")
            : T($"Mount & Actions — {FormatServiceDisplayName(remote?.Service.Name ?? "", remote?.Service.Kind == "shell")}", $"挂载与操作 — {FormatServiceDisplayName(remote?.Service.Name ?? "", remote?.Service.Kind == "shell")}");
        _modalSelection = 0;
        _modal = ModalKind.McpActions;
    }

    private List<(string Name, string? Description)> GetCurrentModalTools()
    {
        if (_mountLocalRow is { } loc)
        {
            if (loc.Probe is { Ok: true } p)
                return p.Tools.Select(t => (t.Name, t.Description)).ToList();
            return [];
        }
        if (_mountRemoteRow is { Service.Tools: { Count: > 0 } rtools })
            return rtools.Select(t => (t.Name, t.Description)).ToList();
        return [];
    }

    private List<(string Kind, string Id, string Label, bool Checked, bool Highlight)> BuildMcpActionEntries()
    {
        var rows = new List<(string, string, string, bool, bool)>();
        var apps = _engine.GetAppSummaries();
        var mounted = _mountLocalRow?.MountedApps ?? _mountRemoteRow?.MountedApps ?? new HashSet<string>();

        foreach (var a in apps)
        {
            bool on = mounted.Contains(a.Id);
            if (!a.Installed && !on) continue;
            var tag = a.HasHotReloadGateway ? T("[hot-reload]", "[热加载]") : T("[config]", "[配置文件]");
            rows.Add(("app", a.Id, $"{a.Name,-18}  {tag}", on, on));
        }

        if (_mountLocalRow is { Kind: ServiceKind.Shell })
            rows.Add(("act", "shell_admin", T($"Admin rights: {(_engine.ShellAdmin ? "ON" : "OFF")}", $"管理员权限：{(_engine.ShellAdmin ? "开启" : "关闭")}"), _engine.ShellAdmin, _engine.ShellAdmin));

        if (_mountLocalRow is { Kind: ServiceKind.Http or ServiceKind.Stdio })
            rows.Add(("act", "probe", T("↻ Probe Tools Now", "↻ 立即检测工具"), false, false));

        rows.Add(("act", "refresh", T("↻ Refresh All MCPs & Peers", "↻ 刷新全部 MCP 与对端"), false, false));

        if (_mountLocalRow is { Auto: false })
            rows.Add(("act", "delete", T("× Delete This Local MCP", "× 删除此本机 MCP"), false, false));

        // 始终放在所有可操作项的最下面：点击原地展开/收起工具列表
        var tools = GetCurrentModalTools();
        int toolCount = tools.Count > 0 ? tools.Count : (_mountRemoteRow?.Service.ToolCount ?? 0);
        var arrow = _toolsExpanded ? "▾" : "▸";
        var toggleLabel = _toolsExpanded
            ? T($"{arrow} Hide Tools ({toolCount})", $"{arrow} 收起工具列表（{toolCount}）")
            : T($"{arrow} Show Tools ({toolCount})", $"{arrow} 展开工具列表（{toolCount}）");
        rows.Add(("act", "toggle_tools", toggleLabel, false, false));

        if (_toolsExpanded)
        {
            if (tools.Count == 0)
            {
                rows.Add(("tool", "tool_empty", T("  (No tool schema available yet)", "  （暂无工具列表）"), false, false));
            }
            else
            {
                for (int i = 0; i < tools.Count; i++)
                {
                    var (tName, tDesc) = tools[i];
                    var text = string.IsNullOrWhiteSpace(tDesc) ? $"  • {tName}" : $"  • {tName} — {tDesc}";
                    rows.Add(("tool", $"tool:{i}", text, false, false));
                }
            }
        }

        return rows;
    }

    private void OpenAddMcpModal(LocalMcpRow? existing = null)
    {
        _editingMcpOriginalName = existing?.Name;
        _modalTitle = existing is not null
            ? T($"Edit Local MCP — {existing.Name}", $"编辑本机 MCP — {existing.Name}")
            : T("Add Local MCP Server", "添加本机 MCP 服务");
        var targetVal = existing is null
            ? ""
            : existing.Definition.IsRemote
                ? existing.Definition.Url ?? ""
                : string.Join(" ", new[] { existing.Definition.Command ?? "" }.Concat(existing.Definition.Args ?? [])).Trim();
        _formFields =
        [
            new(T("Name", "名称"), existing?.Name ?? "", T("e.g. my-mcp", "例如 my-mcp")),
            new(T("URL or Command", "地址或命令"), targetVal, T("http://127.0.0.1:8080/mcp  or  npx -y ...", "http://127.0.0.1:8080/mcp 或 npx -y ..."))
        ];
        _formFieldIndex = 0;
        _formCursor = _formFields[0].Value.Length;
        _modal = ModalKind.AddMcp;
    }

    private void OpenConnectNetworkModal(EmcpNetworkConfig? existing = null)
    {
        _editingNetworkId = existing?.Id;
        _modalTitle = existing is not null
            ? T($"Edit EasyTier Network — {existing.DisplayName}", $"编辑 EasyTier 组网 — {existing.DisplayName}")
            : T("Connect EasyTier Network", "连接 EasyTier 组网");
        _formFields =
        [
            new(T("Config Name", "配置名称"), existing?.ConfigName ?? "", T("e.g. Home Lab", "例如 家庭内网")),
            new(T("Network Name", "网络名称"), existing?.Name ?? "", T("e.g. my-mcp-net", "例如 my-mcp-net")),
            new(T("Network Secret", "网络密钥"), existing?.Secret ?? "", T("shared secret", "共享密钥")),
            new(T("Hostname (optional)", "节点名（可选）"), existing?.Hostname ?? "", Environment.MachineName),
            new(
                T("Peer Protocol", "Peer 协议"),
                string.IsNullOrWhiteSpace(existing?.PeerProtocol) ? PeerAddresses.Tcp : existing.PeerProtocol,
                "",
                PeerAddresses.Choices.Select(c => (c.Scheme, c.Label)).ToList()),
            new(T("Peer Address", "Peer 地址"), existing?.PeerUrl ?? "", T("e.g. public.easytier.top", "例如 public.easytier.top")),
            new(T("Static IPv4 (optional)", "静态 IPv4（可选）"), existing?.StaticIpv4 ?? "", T("leave blank for DHCP", "留空自动分配")),
            new(
                T("TCP Proxy Protocol", "代理协议"),
                EmcpNetworkConfig.NormalizeProxyProtocol(existing?.ProxyProtocol),
                "",
                [
                    (EmcpNetworkConfig.ProtocolDefault, T("Default (Native)", "默认（原生）")),
                    (EmcpNetworkConfig.ProtocolKcp, "KCP"),
                    (EmcpNetworkConfig.ProtocolQuic, "QUIC")
                ]),
            new(
                T("FEC (UDP Error Correction)", "前向纠错（FEC）"),
                existing?.Fec == true ? "on" : "off",
                "",
                [
                    ("off", T("Off", "关闭")),
                    ("on", T("On (EasyTier 2.7.1+)", "开启（需 EasyTier 2.7.1+）"))
                ])
        ];
        _formFieldIndex = 0;
        _formCursor = _formFields[0].Value.Length;
        _modal = ModalKind.ConnectNetwork;
    }

    private void HandleEditHotkey()
    {
        if (_tab == TuiTab.Network)
        {
            var actions = BuildNetworkActions();
            if (_selectedIndex < 0 || _selectedIndex >= actions.Count) return;
            var act = actions[_selectedIndex];
            string? netId = act.Id.StartsWith("start_net:", StringComparison.Ordinal)
                ? act.Id["start_net:".Length..]
                : act.Id.StartsWith("stop_net:", StringComparison.Ordinal)
                    ? act.Id["stop_net:".Length..]
                    : null;
            if (netId is null) return;
            var saved = _engine.SavedNetworks.FirstOrDefault(n => string.Equals(n.Id, netId, StringComparison.Ordinal));
            if (saved is not null) OpenConnectNetworkModal(saved);
            return;
        }

        if (_tab == TuiTab.Mcps)
        {
            var items = BuildUnifiedItems();
            EnsureSelectableMcpRow();
            var sel = _selectedIndex >= 0 && _selectedIndex < items.Count ? items[_selectedIndex] : null;
            if (sel?.Local is { Auto: false } loc) OpenAddMcpModal(loc);
            return;
        }
    }

    private void OpenUninstallModal()
    {
        _modalTitle = T("Uninstall emcp", "卸载 emcp");
        _modalSelection = 0; // Default to Cancel so accidental Enter never uninstalls
        _modal = ModalKind.ConfirmUninstall;
    }

    private List<(string Id, string Label)> BuildUninstallChoices() =>
    [
        ("cancel", T("Cancel (keep emcp)", "取消（保留 emcp）")),
        ("bin_only", T("Uninstall emcp binary only (keep user config & data)", "仅卸载 emcp 程序（保留用户配置与数据）")),
        ("purge", T("Uninstall emcp and remove user data (~/.emcp)", "卸载 emcp 并删除用户数据（~/.emcp）"))
    ];

    private void OpenInspectModal()
    {
        _inspectScroll = 0;
        var lines = new List<string>();
        if (_mountLocalRow is { } row)
        {
            _modalTitle = T($"Tools — {row.Name}", $"工具列表 — {row.Name}");
            lines.Add(T($"Kind     : {row.Kind}", $"类型：{FormatKind(row.Kind)}"));
            lines.Add(T($"Port     : {(row.Port > 0 ? row.Port.ToString() : "-")}", $"端口：{(row.Port > 0 ? row.Port.ToString() : "-")}"));
            lines.Add(T($"Target   : {row.Definition.Summary()}", $"目标：{row.Definition.Summary()}"));
            lines.Add("");
            if (row.Probe is { Ok: true } p)
            {
                lines.Add(T($"Tools ({p.Tools.Count}, {p.LatencyMs}ms):", $"工具列表（共 {p.Tools.Count} 个，耗时 {p.LatencyMs}ms）："));
                foreach (var t in p.Tools)
                {
                    lines.Add($"  • {t.Name}");
                    if (!string.IsNullOrWhiteSpace(t.Description))
                        lines.Add($"      {t.Description.Replace('\n', ' ').Trim()}");
                }
            }
            else if (row.Probe is { Ok: false } err)
                lines.Add(T($"Probe Error: {err.Error}", $"检测失败：{err.Error}"));
            else
                lines.Add(T("Not probed yet.", "尚未检测。"));
        }
        else if (_mountRemoteRow is { } remote)
        {
            _modalTitle = T($"Tools — {remote.Service.Name} @ {remote.DeviceName}", $"工具列表 — {remote.Service.Name} @ {remote.DeviceName}");
            lines.Add(T($"Device   : {remote.DeviceName} ({remote.DeviceIp})", $"设备：{remote.DeviceName} ({remote.DeviceIp})"));
            lines.Add(T($"Endpoint : http://{remote.DeviceIp}:{remote.Service.Port}{remote.Service.Path}", $"地址：http://{remote.DeviceIp}:{remote.Service.Port}{remote.Service.Path}"));
            lines.Add("");
            if (remote.Service.Tools is { Count: > 0 } tools)
            {
                lines.Add(T($"Tools ({tools.Count}):", $"工具列表（共 {tools.Count} 个）："));
                foreach (var t in tools)
                {
                    lines.Add($"  • {t.Name}");
                    if (!string.IsNullOrWhiteSpace(t.Description))
                        lines.Add($"      {t.Description.Replace('\n', ' ').Trim()}");
                }
            }
        }
        _inspectLines = lines;
        _modal = ModalKind.Inspect;
    }

    private async Task HandleModalKeyAsync(ConsoleKeyInfo key, CancellationToken ct)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _modal = ModalKind.None;
            return;
        }

        switch (_modal)
        {
            case ModalKind.Inspect:
                if (key.Key == ConsoleKey.UpArrow) _inspectScroll = Math.Max(0, _inspectScroll - 1);
                else if (key.Key == ConsoleKey.DownArrow) _inspectScroll = Math.Min(Math.Max(0, _inspectLines.Count - 1), _inspectScroll + 1);
                else if (key.Key == ConsoleKey.Spacebar) _inspectScroll = Math.Min(Math.Max(0, _inspectLines.Count - 1), _inspectScroll + 8);
                else if (key.Key == ConsoleKey.Enter) _modal = ModalKind.None;
                return;

            case ModalKind.McpActions:
                var entries = BuildMcpActionEntries();
                if (key.Key == ConsoleKey.UpArrow) _modalSelection = Math.Max(0, _modalSelection - 1);
                else if (key.Key == ConsoleKey.DownArrow) _modalSelection = Math.Min(entries.Count - 1, _modalSelection + 1);
                else if (key.Key is ConsoleKey.Enter or ConsoleKey.Spacebar && _modalSelection < entries.Count)
                {
                    var item = entries[_modalSelection];
                    if (item.Kind == "app")
                    {
                        var app = _engine.GetAppSummaries().First(a => a.Id == item.Id);
                        if (_mountLocalRow is not null)
                        {
                            var fresh = _engine.GetLocalRows().FirstOrDefault(r => r.ServiceId == _mountLocalRow.ServiceId) ?? _mountLocalRow;
                            bool wasMounted = fresh.MountedApps.Contains(app.Id);
                            var (ok, msg) = _engine.ToggleLocalMount(fresh, app.Id);
                            _mountLocalRow = _engine.GetLocalRows().FirstOrDefault(r => r.ServiceId == fresh.ServiceId) ?? fresh;
                            SetStatus(ok
                                ? (wasMounted
                                    ? T($"Unmounted '{fresh.Name}' from {app.Name}", $"已从 {app.Name} 卸载「{fresh.Name}」")
                                    : T($"Mounted '{fresh.Name}' to {app.Name}", $"已挂载「{fresh.Name}」到 {app.Name}（热加载已生效）"))
                                : msg, !ok);
                        }
                        else if (_mountRemoteRow is not null)
                        {
                            var fresh = _engine.GetRemoteDevices().SelectMany(d => d.Services)
                                .FirstOrDefault(s => s.DeviceId == _mountRemoteRow.DeviceId && s.Service.Id == _mountRemoteRow.Service.Id) ?? _mountRemoteRow;
                            bool wasMounted = fresh.MountedApps.Contains(app.Id);
                            var (ok, msg) = _engine.ToggleRemoteMount(fresh, app.Id);
                            _mountRemoteRow = _engine.GetRemoteDevices().SelectMany(d => d.Services)
                                .FirstOrDefault(s => s.DeviceId == fresh.DeviceId && s.Service.Id == fresh.Service.Id) ?? fresh;
                            SetStatus(ok
                                ? (wasMounted
                                    ? T($"Unmounted '{fresh.EntryName}' from {app.Name}", $"已从 {app.Name} 卸载「{fresh.EntryName}」")
                                    : T($"Mounted '{fresh.EntryName}' to {app.Name}", $"已挂载「{fresh.EntryName}」到 {app.Name}（热加载已生效）"))
                                : msg, !ok);
                        }
                    }
                    else
                    {
                        switch (item.Id)
                        {
                            case "shell_admin":
                                bool adminOn = await _engine.ToggleShellAdminAsync().ConfigureAwait(false);
                                SetStatus(T($"Full Shell Access admin rights: {(adminOn ? "ON" : "OFF")}", $"本机 Full Shell Access 管理员权限：{(adminOn ? "开启" : "关闭")}"));
                                break;
                            case "probe":
                                if (_mountLocalRow is not null)
                                {
                                    SetStatus(T($"Probing {_mountLocalRow.Name}...", $"正在检测 {_mountLocalRow.Name}..."));
                                    _ = _engine.ProbeRowAsync(_mountLocalRow);
                                }
                                _modal = ModalKind.None;
                                break;
                            case "toggle_tools":
                                _toolsExpanded = !_toolsExpanded;
                                break;
                            case "inspect":
                                _toolsExpanded = !_toolsExpanded;
                                break;
                            case "refresh":
                                _engine.ReloadAllApps();
                                _engine.ProbeMissing();
                                await _engine.SyncGatewayAsync().ConfigureAwait(false);
                                await _engine.RefreshRemotesAsync().ConfigureAwait(false);
                                SetStatus(T("Refreshed all MCPs and peers", "已刷新全部 MCP 与对端"));
                                _modal = ModalKind.None;
                                break;
                            case "delete":
                                if (_mountLocalRow is not null)
                                {
                                    var (ok, msg) = _engine.DeleteLocalMcp(_mountLocalRow.Name);
                                    SetStatus(ok ? T($"Deleted '{_mountLocalRow.Name}'", $"已删除「{_mountLocalRow.Name}」") : msg, !ok);
                                }
                                _modal = ModalKind.None;
                                break;
                        }
                    }
                }
                return;

            case ModalKind.ConfirmUninstall:
                var uChoices = BuildUninstallChoices();
                if (key.Key == ConsoleKey.UpArrow) _modalSelection = Math.Max(0, _modalSelection - 1);
                else if (key.Key == ConsoleKey.DownArrow) _modalSelection = Math.Min(uChoices.Count - 1, _modalSelection + 1);
                else if (key.Key is ConsoleKey.Enter or ConsoleKey.Spacebar && _modalSelection < uChoices.Count)
                {
                    var choice = uChoices[_modalSelection].Id;
                    if (choice == "cancel")
                    {
                        _modal = ModalKind.None;
                        SetStatus(T("Uninstall cancelled", "已取消卸载"));
                    }
                    else
                    {
                        bool purge = choice == "purge";
                        var res = EmcpUninstaller.Uninstall(
                            EmcpUninstaller.ResolveExecutablePath(),
                            _engine.DataDirectory,
                            purge);
                        _modal = ModalKind.None;
                        SetStatus(res.Message, !res.Ok);
                        if (res.Ok) _running = false;
                    }
                }
                return;

            case ModalKind.AddMcp:
            case ModalKind.ConnectNetwork:
                await HandleFormModalKeyAsync(key, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleFormModalKeyAsync(ConsoleKeyInfo key, CancellationToken ct)
    {
        var cur = _formFields[_formFieldIndex];
        _formCursor = Math.Clamp(_formCursor, 0, cur.Value.Length);
        switch (key.Key)
        {
            case ConsoleKey.Tab:
            case ConsoleKey.DownArrow:
                _formFieldIndex = (_formFieldIndex + 1) % _formFields.Count;
                _formCursor = _formFields[_formFieldIndex].Value.Length;
                return;
            case ConsoleKey.UpArrow:
                _formFieldIndex = (_formFieldIndex - 1 + _formFields.Count) % _formFields.Count;
                _formCursor = _formFields[_formFieldIndex].Value.Length;
                return;
            case ConsoleKey.LeftArrow:
                if (cur.Options is { Count: > 0 } optsLeft)
                {
                    int idx = FindOptionIndex(optsLeft, cur.Value);
                    int next = (idx - 1 + optsLeft.Count) % optsLeft.Count;
                    _formFields[_formFieldIndex] = cur with { Value = optsLeft[next].Value };
                }
                else if (_formCursor > 0)
                {
                    _formCursor--;
                }
                return;
            case ConsoleKey.RightArrow:
                if (cur.Options is { Count: > 0 } optsRight)
                {
                    int idx = FindOptionIndex(optsRight, cur.Value);
                    int next = (idx + 1) % optsRight.Count;
                    _formFields[_formFieldIndex] = cur with { Value = optsRight[next].Value };
                }
                else if (_formCursor < cur.Value.Length)
                {
                    _formCursor++;
                }
                return;
            case ConsoleKey.Home:
                if (cur.Options is null) _formCursor = 0;
                return;
            case ConsoleKey.End:
                if (cur.Options is null) _formCursor = cur.Value.Length;
                return;
            case ConsoleKey.Spacebar when cur.Options is { Count: > 0 }:
                {
                    int idx = FindOptionIndex(cur.Options, cur.Value);
                    int next = (idx + 1) % cur.Options.Count;
                    _formFields[_formFieldIndex] = cur with { Value = cur.Options[next].Value };
                    return;
                }
            case ConsoleKey.Backspace:
                if (cur.Options is null && _formCursor > 0)
                {
                    _formFields[_formFieldIndex] = cur with { Value = cur.Value.Remove(_formCursor - 1, 1) };
                    _formCursor--;
                }
                return;
            case ConsoleKey.Delete:
                if (cur.Options is null && _formCursor < cur.Value.Length)
                {
                    _formFields[_formFieldIndex] = cur with { Value = cur.Value.Remove(_formCursor, 1) };
                }
                return;
            case ConsoleKey.Enter:
                await SubmitFormModalAsync(ct).ConfigureAwait(false);
                return;
            default:
                if (cur.Options is null && !char.IsControl(key.KeyChar))
                {
                    _formFields[_formFieldIndex] = cur with { Value = cur.Value.Insert(_formCursor, key.KeyChar.ToString()) };
                    _formCursor++;
                }
                return;
        }
    }

    private static int FindOptionIndex(IReadOnlyList<(string Value, string Label)> options, string value)
    {
        for (int i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i].Value, value, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return 0;
    }

    private async Task SubmitFormModalAsync(CancellationToken ct)
    {
        if (_modal == ModalKind.AddMcp)
        {
            var name = _formFields[0].Value.Trim();
            var target = _formFields[1].Value.Trim();
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(target))
            {
                SetStatus(T("Name and URL/Command are required", "名称与地址/命令不能为空"), isError: true);
                return;
            }
            McpDefinition def = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? McpDefinition.ForUrl(target)
                : McpDefinition.ForCommand(SplitCommandLine(target)[0], SplitCommandLine(target).Skip(1));
            if (!string.IsNullOrEmpty(_editingMcpOriginalName) && !string.Equals(_editingMcpOriginalName, name, StringComparison.Ordinal))
                _engine.DeleteLocalMcp(_editingMcpOriginalName);
            var (ok, msg) = _engine.AddLocalMcp(name, def);
            SetStatus(ok ? T($"Saved '{name}'", $"已保存「{name}」") : msg, !ok);
            if (ok) { _editingMcpOriginalName = null; _modal = ModalKind.None; }
        }
        else if (_modal == ModalKind.ConnectNetwork)
        {
            var cfg = new EmcpNetworkConfig
            {
                Id = _editingNetworkId ?? string.Empty,
                ConfigName = _formFields[0].Value.Trim(),
                Name = _formFields[1].Value.Trim(),
                Secret = _formFields[2].Value.Trim(),
                Hostname = _formFields[3].Value.Trim(),
                PeerProtocol = _formFields[4].Value.Trim(),
                PeerUrl = _formFields[5].Value.Trim(),
                StaticIpv4 = string.IsNullOrWhiteSpace(_formFields[6].Value) ? null : _formFields[6].Value.Trim(),
                ProxyProtocol = EmcpNetworkConfig.NormalizeProxyProtocol(_formFields[7].Value),
                Fec = string.Equals(_formFields[8].Value, "on", StringComparison.OrdinalIgnoreCase),
                Trusted = true,
                AutoStart = true
            };
            if (!string.IsNullOrEmpty(_editingNetworkId))
                await _engine.Network.StopManagedNetworkAsync(_editingNetworkId).ConfigureAwait(false);
            var (ok, msg) = await _engine.SaveAndStartNetworkAsync(cfg, ct).ConfigureAwait(false);
            SetStatus(msg, !ok);
            if (ok) { _editingNetworkId = null; _modal = ModalKind.None; }
        }
    }

    private static List<string> SplitCommandLine(string input)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inQuotes = false;
        foreach (var ch in input)
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
            }
            else cur.Append(ch);
        }
        if (cur.Length > 0) list.Add(cur.ToString());
        return list.Count > 0 ? list : [input];
    }

    private void SetStatus(string message, bool isError = false)
    {
        _statusMessage = message;
        _statusIsError = isError;
        Interlocked.Exchange(ref _dirty, 1);
    }

    // ---------------- Unified Local + Remote data ----------------

    private List<UnifiedItem> BuildUnifiedItems()
    {
        var list = new List<UnifiedItem>();
        foreach (var r in _engine.GetLocalRows())
            list.Add(new UnifiedItem(false, "local", _engine.DeviceName, "", true, r, null));

        foreach (var d in _engine.GetRemoteDevices())
        {
            foreach (var s in d.Services)
                list.Add(new UnifiedItem(false, d.Id, d.Name, d.Ip, d.Online, null, s));
        }
        return list;
    }

    // ---------------- Frame Rendering ----------------

    public ScreenBuffer RenderFrame(int width, int height)
    {
        var buf = new ScreenBuffer(width, height);
        DrawHeader(buf);
        DrawNavBar(buf);

        int bodyY = 2;
        int bodyH = Math.Max(6, height - 4);
        switch (_tab)
        {
            case TuiTab.Mcps:
                DrawMcpsSplitView(buf, bodyY, bodyH);
                break;
            case TuiTab.Network:
                DrawNetworkSplitView(buf, bodyY, bodyH);
                break;
            case TuiTab.System:
                DrawSystemSplitView(buf, bodyY, bodyH);
                break;
        }

        DrawFooter(buf);
        if (_modal != ModalKind.None) DrawModal(buf);
        return buf;
    }

    private void DrawHeader(ScreenBuffer buf)
    {
        buf.FillRect(0, 0, buf.Width, 1, CellStyle.HeaderBar);
        var baseTitle = T("emcp — A TUI for MCP sharing", "emcp — MCP 共享终端工具");
        int x = 1;
        x += buf.WriteText(x, 0, baseTitle + " · ", CellStyle.HeaderBar, buf.Width - x);
        var nextVer = _engine.InstalledUpdateVersion ?? _engine.AvailableUpdate?.LatestVersion;
        if (nextVer is not null)
        {
            x += buf.WriteText(x, 0, $"v{Program.AppVersion}", CellStyle.HeaderStrike, buf.Width - x);
            x += buf.WriteText(x, 0, " -> ", CellStyle.HeaderBar, buf.Width - x);
            x += buf.WriteText(x, 0, $"v{nextVer}", CellStyle.HeaderNewVer, buf.Width - x);
        }
        else
        {
            x += buf.WriteText(x, 0, $"v{Program.AppVersion}", CellStyle.HeaderBar, buf.Width - x);
        }

        var nets = _engine.Network.GetNetworksSnapshot();
        var ips = nets.Where(n => n.Running && !string.IsNullOrEmpty(n.Ipv4))
            .Select(n => EasyTierExt.PluginKit.HostNetworks.StripPrefix(n.Ipv4) ?? n.Ipv4)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var ipText = ips.Count > 0 ? $"IP: {string.Join(", ", ips)}" : "IP: -";
        var right = $" {ipText} ";
        int minX = x + 2;
        int rx = Math.Max(minX, buf.Width - ScreenBuffer.DisplayWidth(right) - 1);
        if (rx < buf.Width)
            buf.WriteText(rx, 0, right, CellStyle.HeaderBar, buf.Width - rx);
    }

    private void DrawNavBar(ScreenBuffer buf)
    {
        buf.FillRect(0, 1, buf.Width, 1, CellStyle.Dim);
        var tabs = new[]
        {
            (TuiTab.Mcps, T("  MCPs  ", "  MCP 列表  ")),
            (TuiTab.Network, T("  Network  ", "  组网  ")),
            (TuiTab.System, T("  System  ", "  系统  "))
        };
        int x = 1;
        foreach (var (t, label) in tabs)
        {
            var style = t == _tab ? CellStyle.TabActive : CellStyle.TabInactive;
            x += buf.WriteText(x, 1, label, style, buf.Width - x) + 1;
        }
    }

    private void DrawMcpsSplitView(ScreenBuffer buf, int y, int h)
    {
        var items = BuildUnifiedItems();
        EnsureSelectableMcpRow();

        var nets = _engine.Network.GetNetworksSnapshot();
        var localIp = nets.Where(n => n.Running && !string.IsNullOrEmpty(n.Ipv4))
            .Select(n => EasyTierExt.PluginKit.HostNetworks.StripPrefix(n.Ipv4) ?? n.Ipv4)
            .FirstOrDefault() ?? "127.0.0.1";

        // Assign distinct colors per device (local = Green, remotes = Cyan / Yellow / Magenta)
        CellStyle[] remotePalette = [CellStyle.Cyan, CellStyle.Yellow, CellStyle.Magenta, CellStyle.BoldCyan];
        var deviceColors = new Dictionary<string, CellStyle>(StringComparer.Ordinal) { ["local"] = CellStyle.Green };
        var deviceOrder = new List<(string Key, string Name)>();
        if (items.Any(i => i.GroupKey == "local"))
            deviceOrder.Add(("local", _engine.DeviceName));
        int paletteIdx = 0;
        foreach (var d in _engine.GetRemoteDevices())
        {
            if (d.Services.Count == 0) continue;
            if (!deviceColors.ContainsKey(d.Id))
            {
                deviceColors[d.Id] = remotePalette[paletteIdx++ % remotePalette.Length];
                deviceOrder.Add((d.Id, d.Name));
            }
        }

        buf.DrawBox(0, y, buf.Width, h, CellStyle.Cyan, CellStyle.Default);

        int innerW = buf.Width - 2;
        int appsW = Math.Clamp(innerW / 5, 12, 24);
        int addrW = 21;
        int nameAreaW = Math.Max(24, innerW - addrW - appsW - 4);
        int addrX = 2 + nameAreaW + 1;
        int appsX = addrX + addrW + 1;

        // Table header row: "Service Name · N  ● Device1  ● Device2" | "Address" | "Apps"
        int headerY = y + 1;
        int hx = 2;
        var titleText = T($"Service Name · {items.Count}", $"服务名称 · {items.Count}");
        hx += buf.WriteText(hx, headerY, titleText, CellStyle.Dim, nameAreaW) + 2;
        foreach (var (dk, dn) in deviceOrder)
        {
            if (hx >= addrX - 4) break;
            var pill = $"● {dn}";
            hx += buf.WriteText(hx, headerY, pill, deviceColors[dk], addrX - hx - 2) + 2;
        }
        buf.WriteText(addrX, headerY, T("Address", "地址"), CellStyle.Dim, addrW);
        buf.WriteText(appsX, headerY, T("Apps", "已挂载"), CellStyle.Dim, appsW);

        int listY = y + 2;
        int visible = Math.Max(1, h - 3);
        AdjustScroll(items.Count, visible);

        for (int i = 0; i < visible && _scrollOffset + i < items.Count; i++)
        {
            int idx = _scrollOffset + i;
            var item = items[idx];
            int rowY = listY + i;

            bool sel = idx == _selectedIndex;
            if (sel) buf.FillRect(1, rowY, innerW, 1, CellStyle.SelectedRow);

            var devStyle = deviceColors.TryGetValue(item.GroupKey, out var dc) ? dc : CellStyle.Cyan;
            var rowStyle = sel ? CellStyle.SelectedRow : CellStyle.Default;
            var boldRowStyle = sel ? CellStyle.SelectedRow : CellStyle.Bold;
            var dimRowStyle = sel ? CellStyle.SelectedRow : CellStyle.Dim;

            string svcName;
            string devName = item.HeaderTitle;
            string detail;
            string address;
            IReadOnlySet<string> mounted;

            if (item.Local is { } loc)
            {
                svcName = loc.Kind == ServiceKind.Shell
                    ? "Full Shell Access"
                    : (loc.IsProjectLocal ? loc.Name + "*" : loc.Name);
                detail = loc.Kind == ServiceKind.Shell
                    ? T($"shell · {(_engine.ShellAdmin ? "Admin" : "User")}", $"shell · {(_engine.ShellAdmin ? "管理员" : "普通用户")}")
                    : loc.Probing ? T("probing...", "检测中...")
                    : loc.Probe is { Ok: true } p ? T($"{p.Tools.Count} tools", $"{p.Tools.Count} 个工具")
                    : loc.Probe is { Ok: false } ? T("error", "异常")
                    : FormatKind(loc.Kind);
                address = loc.Port > 0 ? $"{localIp}:{loc.Port}" : "-";
                mounted = loc.MountedApps;
            }
            else
            {
                var rem = item.Remote!;
                bool isRemoteShell = rem.Service.Kind == "shell";
                svcName = isRemoteShell ? "Full Shell Access" : rem.Service.Name;
                detail = isRemoteShell
                    ? T($"shell · {(rem.Service.Admin == true ? "Admin" : "User")}", $"shell · {(rem.Service.Admin == true ? "管理员" : "普通用户")}")
                    : rem.Service.ToolCount is { } tc ? T($"{tc} tools", $"{tc} 个工具")
                    : rem.Service.Kind;
                address = rem.Service.Port > 0 ? $"{rem.DeviceIp}:{rem.Service.Port}" : "-";
                mounted = rem.MountedApps;
            }

            int cx = 2;
            cx += buf.WriteText(cx, rowY, sel ? "▸ " : "  ", rowStyle, 2);
            cx += buf.WriteText(cx, rowY, "● ", sel ? CellStyle.SelectedRow : devStyle, 2);
            int maxLeft = addrX - 2;
            cx += buf.WriteText(cx, rowY, ScreenBuffer.Truncate(svcName, Math.Max(8, maxLeft - cx)), boldRowStyle, Math.Max(0, maxLeft - cx));
            if (cx + 2 < maxLeft)
            {
                cx += buf.WriteText(cx, rowY, "  ", rowStyle, 2);
                cx += buf.WriteText(cx, rowY, ScreenBuffer.Truncate(devName, Math.Max(4, maxLeft - cx)), sel ? CellStyle.SelectedRow : devStyle, Math.Max(0, maxLeft - cx));
            }
            if (!string.IsNullOrEmpty(detail) && cx + 3 < maxLeft)
            {
                buf.WriteText(cx, rowY, ScreenBuffer.Truncate($" · {detail}", maxLeft - cx), dimRowStyle, maxLeft - cx);
            }

            buf.WriteText(addrX, rowY, ScreenBuffer.Truncate(address, addrW), dimRowStyle, addrW);
            var appPills = FormatCompactApps(mounted);
            if (!string.IsNullOrEmpty(appPills))
                buf.WriteText(appsX, rowY, ScreenBuffer.Truncate(appPills, appsW), sel ? CellStyle.SelectedRow : CellStyle.Green, appsW);
        }
    }

    private static string FormatCompactApps(IReadOnlySet<string> appIds)
    {
        if (appIds.Count == 0) return "";
        return string.Join(" ", appIds.OrderBy(x => x, StringComparer.Ordinal).Select(id => id switch
        {
            "claude" => "Claude",
            "codex" => "Codex",
            "antigravity" => "Agy",
            "opencode" => "OpenCode",
            "kimi" => "Kimi",
            "minimax" => "MiniMax",
            "grok" => "Grok",
            "dsh" => "DSH",
            _ => id
        }));
    }

    private void DrawNetworkSplitView(ScreenBuffer buf, int y, int h)
    {
        int leftW = Math.Max(42, buf.Width / 2);
        int rightW = buf.Width - leftW;

        var actions = BuildNetworkActions();
        var remotes = _engine.GetRemoteDevices();

        buf.DrawBox(0, y, leftW, h, CellStyle.Cyan, CellStyle.Default, T("Network Actions", "组网操作"));
        int row = y + 1;
        int lw = leftW - 4;

        for (int i = 0; i < actions.Count && row < y + h - 1; i++)
        {
            bool sel = i == _selectedIndex;
            if (sel) buf.FillRect(1, row, leftW - 2, 1, CellStyle.SelectedRow);
            var a = actions[i];
            var style = sel ? CellStyle.SelectedRow : a.Highlight ? CellStyle.BoldCyan : CellStyle.Default;
            buf.WriteText(2, row++, $" {(sel ? "▸" : " ")} {a.Label}", style, lw);
        }

        buf.DrawBox(leftW, y, rightW, h, CellStyle.Dim, CellStyle.Default, T($"Discovered Peers ({remotes.Count})", $"已发现设备（{remotes.Count}）"));
        int rx = leftW + 2;
        int rw = rightW - 4;
        int rrow = y + 1;
        if (remotes.Count == 0)
        {
            buf.WriteText(rx, rrow++, T("Waiting for peers on trusted networks...", "正在等待信任网络中的其他设备..."), CellStyle.Dim, rw);
        }
        else
        {
            foreach (var d in remotes)
            {
                if (rrow >= y + h - 1) break;
                var dot = d.Online ? "●" : "○";
                buf.WriteText(rx, rrow++, T($"{dot} {d.Name,-18} {d.Ip,-15} {d.Services.Count} svc",
                    $"{dot} {d.Name,-18} {d.Ip,-15} {d.Services.Count} 项"), d.Online ? CellStyle.Green : CellStyle.Dim, rw);
            }
        }
    }

    private void DrawSystemSplitView(ScreenBuffer buf, int y, int h)
    {
        int leftW = Math.Max(44, (int)(buf.Width * 0.48));
        int rightW = buf.Width - leftW;

        var actions = BuildSystemActions();
        buf.DrawBox(0, y, leftW, h, CellStyle.Cyan, CellStyle.Default, T("System & Updates", "系统与更新"));
        int row = y + 1;
        int lw = leftW - 4;

        for (int i = 0; i < actions.Count && row < y + h - 1; i++)
        {
            bool sel = i == _selectedIndex;
            if (sel) buf.FillRect(1, row, leftW - 2, 1, CellStyle.SelectedRow);
            var a = actions[i];
            var nextVer = a.Id is "update" or "restart" ? (_engine.InstalledUpdateVersion ?? _engine.AvailableUpdate?.LatestVersion) : null;
            if (nextVer is not null && !sel)
            {
                var prefix = a.Id == "restart"
                    ? T("   ↻ Restart · ", "   ↻ 重启生效 · ")
                    : T("   ↑ Update · ", "   ↑ 立即更新 · ");
                int cx = 2;
                cx += buf.WriteText(cx, row, prefix, CellStyle.Default, lw);
                cx += buf.WriteText(cx, row, $"v{Program.AppVersion}", CellStyle.StrikeDim, Math.Max(0, 2 + lw - cx));
                cx += buf.WriteText(cx, row, " -> ", CellStyle.Dim, Math.Max(0, 2 + lw - cx));
                buf.WriteText(cx, row, $"v{nextVer}", CellStyle.UnderlineCyan, Math.Max(0, 2 + lw - cx));
                row++;
            }
            else
            {
                var style = sel ? CellStyle.SelectedRow : a.Danger ? CellStyle.BoldRed : a.Highlight ? CellStyle.BoldYellow : CellStyle.Default;
                buf.WriteText(2, row++, $" {(sel ? "▸" : " ")} {a.Label}", style, lw);
            }
        }

        // Right pane: full-height Activity Log
        int rx = leftW + 2;
        int rw = rightW - 4;
        var logs = _engine.GetLogs();
        buf.DrawBox(leftW, y, rightW, h, CellStyle.Dim, CellStyle.Default, T("Activity Log", "运行日志"));
        int lrow = y + 1;
        int visibleLogs = Math.Max(1, h - 2);
        int start = Math.Max(0, logs.Count - visibleLogs);
        for (int i = start; i < logs.Count && lrow < y + h - 1; i++)
        {
            var e = logs[i];
            var style = e.Level switch
            {
                "ERR" => CellStyle.Red,
                "WARN" => CellStyle.Yellow,
                "MOUNT" or "GW" or "TEST" => CellStyle.Green,
                _ => CellStyle.Dim
            };
            buf.WriteText(rx, lrow++, $"{e.Timestamp:HH:mm:ss} {e.Message}", style, rw);
        }
    }

    private void DrawFooter(ScreenBuffer buf)
    {
        int statusY = buf.Height - 2;
        int keysY = buf.Height - 1;
        buf.FillRect(0, statusY, buf.Width, 1, CellStyle.Default);
        buf.WriteText(1, statusY, _statusMessage, _statusIsError ? CellStyle.BoldRed : CellStyle.Green, buf.Width - 2);

        buf.FillRect(0, keysY, buf.Width, 1, CellStyle.FooterBar);
        var keys = T(
            " ↑↓ Select   ←→ Switch View   Enter Open / Mount   a Add   e Edit   Ctrl+C Exit",
            " ↑↓ 选择   ←→ 切换页面   Enter 操作 / 挂载   a 添加   e 编辑   Ctrl+C 退出");
        buf.WriteText(0, keysY, keys, CellStyle.FooterBar, buf.Width);
    }

    private void DrawModal(ScreenBuffer buf)
    {
        int mw = Math.Min(buf.Width - 4, 72);
        int desiredH = _modal is ModalKind.AddMcp or ModalKind.ConnectNetwork
            ? Math.Max(8, _formFields.Count * 2 + 5)
            : 18;
        int mh = Math.Min(buf.Height - 2, desiredH);
        int mx = (buf.Width - mw) / 2;
        int my = (buf.Height - mh) / 2;

        buf.DrawBox(mx, my, mw, mh, CellStyle.ModalBorder, CellStyle.ModalBg, _modalTitle);
        int innerW = mw - 4;

        switch (_modal)
        {
            case ModalKind.McpActions:
                var entries = BuildMcpActionEntries();
                buf.WriteText(mx + 2, my + 1, T("↑↓ Select   Enter Toggle / Run   Esc Close", "↑↓ 选择   Enter 勾选 / 执行   Esc 关闭"), CellStyle.Dim, innerW);
                int maxVis = mh - 4;
                int offset = Math.Max(0, _modalSelection - maxVis + 1);
                for (int i = 0; i < maxVis && offset + i < entries.Count; i++)
                {
                    int idx = offset + i;
                    var e = entries[idx];
                    bool sel = idx == _modalSelection;
                    if (sel) buf.FillRect(mx + 1, my + 3 + i, mw - 2, 1, CellStyle.ModalSelected);
                    var prefix = e.Kind == "app" ? (e.Checked ? "[x] " : "[ ] ") : e.Kind == "tool" ? "  " : "    ";
                    var style = sel ? CellStyle.ModalSelected : e.Checked ? CellStyle.BoldGreen : e.Kind == "act" ? CellStyle.Cyan : e.Kind == "tool" ? CellStyle.Dim : CellStyle.ModalBg;
                    buf.WriteText(mx + 2, my + 3 + i, prefix + e.Label, style, innerW);
                }
                break;

            case ModalKind.ConfirmUninstall:
                var binPath = EmcpUninstaller.ResolveExecutablePath() ?? T("(source run — no installed binary)", "（源码运行模式，无独立可执行文件）");
                buf.WriteText(mx + 2, my + 1, T("Program binary : ", "程序文件：") + binPath, CellStyle.ModalBg, innerW);
                buf.WriteText(mx + 2, my + 2, T("User data      : ", "用户数据：") + _engine.DataDirectory, CellStyle.ModalBg, innerW);
                buf.WriteText(mx + 2, my + 3, T("EasyTier       : Existing EasyTier services will NOT be affected.", "EasyTier 服务：现有 EasyTier 服务与核心不会受影响。"), CellStyle.Green, innerW);
                buf.WriteText(mx + 2, my + 5, T("↑↓ Select   Enter Confirm   Esc Cancel", "↑↓ 选择   Enter 确认   Esc 取消"), CellStyle.Dim, innerW);
                var choices = BuildUninstallChoices();
                for (int i = 0; i < choices.Count && my + 7 + i < my + mh - 1; i++)
                {
                    bool sel = i == _modalSelection;
                    if (sel) buf.FillRect(mx + 1, my + 7 + i, mw - 2, 1, CellStyle.ModalSelected);
                    var style = sel ? CellStyle.ModalSelected : choices[i].Id == "purge" ? CellStyle.BoldRed : CellStyle.ModalBg;
                    buf.WriteText(mx + 2, my + 7 + i, $" {(sel ? "▸" : " ")} {choices[i].Label}", style, innerW);
                }
                break;

            case ModalKind.Inspect:
                for (int i = 0; i < mh - 2 && _inspectScroll + i < _inspectLines.Count; i++)
                    buf.WriteText(mx + 2, my + 1 + i, _inspectLines[_inspectScroll + i], CellStyle.ModalBg, innerW);
                break;

            case ModalKind.AddMcp:
            case ModalKind.ConnectNetwork:
                bool hasOptions = _formFields.Any(f => f.Options is { Count: > 0 });
                var hint = hasOptions
                    ? T("↑↓ Next   ←→/Space Toggle   Enter Submit   Esc Cancel", "↑↓ 切换字段   ←→/Space 切换选项   Enter 提交   Esc 取消")
                    : T("↑↓ Next field   Enter Submit   Esc Cancel", "↑↓ 切换输入框   Enter 提交   Esc 取消");
                buf.WriteText(mx + 2, my + 1, hint, CellStyle.Dim, innerW);
                int maxVisibleFields = Math.Max(1, (mh - 4) / 2);
                int fieldOffset = Math.Clamp(_formFieldIndex - maxVisibleFields + 1, 0, Math.Max(0, _formFields.Count - maxVisibleFields));
                for (int vi = 0; vi < maxVisibleFields && fieldOffset + vi < _formFields.Count; vi++)
                {
                    int i = fieldOffset + vi;
                    int fy = my + 3 + vi * 2;
                    if (fy + 1 >= my + mh - 1) break;
                    var f = _formFields[i];
                    bool active = i == _formFieldIndex;
                    var labelPrefix = active ? "▸ " : "  ";
                    buf.WriteText(mx + 2, fy, labelPrefix + f.Label + ":", active ? CellStyle.BoldCyan : CellStyle.ModalBg, innerW);

                    var boxStyle = active ? CellStyle.ModalSelected : CellStyle.ModalInput;
                    var textStyle = active
                        ? CellStyle.ModalSelected
                        : f.Options is null && string.IsNullOrEmpty(f.Value) ? CellStyle.ModalInputPlaceholder : CellStyle.ModalInput;
                    buf.FillRect(mx + 2, fy + 1, innerW, 1, boxStyle);
                    buf.WriteText(mx + 2, fy + 1, "[", boxStyle, 1);
                    if (innerW >= 2)
                        buf.WriteText(mx + 2 + innerW - 1, fy + 1, "]", boxStyle, 1);

                    int contentW = Math.Max(1, innerW - 4);
                    string display;
                    if (f.Options is { Count: > 0 } opts)
                    {
                        var optLabel = opts[FindOptionIndex(opts, f.Value)].Label;
                        display = $"< {optLabel} >";
                    }
                    else if (string.IsNullOrEmpty(f.Value))
                    {
                        display = active ? "▏" + f.Placeholder : f.Placeholder;
                    }
                    else if (active)
                    {
                        int caret = Math.Clamp(_formCursor, 0, f.Value.Length);
                        display = FormatTextWithCaret(f.Value, caret, contentW);
                    }
                    else
                    {
                        display = f.Value;
                    }
                    buf.WriteText(mx + 4, fy + 1, display, textStyle, contentW);
                }
                break;
        }
    }

    private static string FormatTextWithCaret(string text, int caret, int maxWidth)
    {
        var withCaret = text.Insert(caret, "▏");
        if (ScreenBuffer.DisplayWidth(withCaret) <= maxWidth)
            return withCaret;

        // Scroll left edge so the caret stays visible within maxWidth
        int start = 0;
        while (start < caret && ScreenBuffer.DisplayWidth(withCaret[start..]) > maxWidth)
        {
            start++;
        }
        return withCaret[start..];
    }

    private static string FormatKind(ServiceKind kind) => kind switch
    {
        ServiceKind.Http => "HTTP",
        ServiceKind.Stdio => "Stdio",
        ServiceKind.Shell => T("Shell", "终端"),
        _ => T("CLI", "命令行")
    };

    private static string FormatCliMode(string mode) => mode switch
    {
        CliDisplayModes.All => T("Local & Remote", "全部显示"),
        CliDisplayModes.None => T("Hidden", "全部隐藏"),
        _ => T("Remote Only", "仅远端")
    };

    private void AdjustScroll(int total, int visible)
    {
        if (total <= 0) { _selectedIndex = 0; _scrollOffset = 0; return; }
        _selectedIndex = Math.Clamp(_selectedIndex, 0, total - 1);
        if (_selectedIndex < _scrollOffset) _scrollOffset = _selectedIndex;
        else if (_selectedIndex >= _scrollOffset + visible) _scrollOffset = _selectedIndex - visible + 1;
    }
}
