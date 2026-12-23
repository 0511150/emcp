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

    private IReadOnlyList<GatewayTestResult>? _lastGatewayTests;

    // Modals
    private ModalKind _modal = ModalKind.None;
    private int _modalSelection;
    private string _modalTitle = string.Empty;
    private LocalMcpRow? _mountLocalRow;
    private RemoteServiceView? _mountRemoteRow;
    private List<string> _inspectLines = [];
    private int _inspectScroll;

    private List<FormField> _formFields = [];
    private int _formFieldIndex;
    private int _formCursor;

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
            else if (act.Id.StartsWith("trust:", StringComparison.Ordinal))
            {
                var netId = act.Id["trust:".Length..];
                bool trusted = _engine.Network.ToggleNetworkTrust(netId);
                await _engine.SyncGatewayAsync().ConfigureAwait(false);
                SetStatus(T($"Trust updated: {(trusted ? "TRUSTED" : "UNTRUSTED")}", $"信任状态已更新：{(trusted ? "已信任" : "未信任")}"));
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
                case "register_gw":
                    SetStatus(T("Registering hot-reload gateways...", "正在注册热加载网关..."));
                    int n = await _engine.EnsureInstalledGatewaysRegisteredAsync().ConfigureAwait(false);
                    SetStatus(T($"Registered hot-reload for {n} tool(s)", $"已为 {n} 个 AI 工具注册热加载"));
                    break;
                case "test_gw":
                    SetStatus(T("Testing hot-reload gateways...", "正在自检热加载网关..."));
                    _lastGatewayTests = await _engine.TestHotReloadGatewaysAsync(ct).ConfigureAwait(false);
                    int passed = _lastGatewayTests.Count(r => r.Ok);
                    SetStatus(T($"Self-test complete: {passed}/{_lastGatewayTests.Count} passed", $"自检完成：{passed}/{_lastGatewayTests.Count} 正常"));
                    break;
                case "cli_mode":
                    var mode = _engine.CycleCliDisplayMode();
                    SetStatus(T($"Show CLI tools in MCP list: {FormatCliMode(mode)}", $"命令行工具显示：{FormatCliMode(mode)}"));
                    break;
                case "admin_shell":
                    bool on = _engine.ToggleShellAdmin();
                    SetStatus(T($"Admin Shell: {(on ? "ON" : "OFF")}", $"管理员终端：{(on ? "开启" : "关闭")}"));
                    break;
                case "lang":
                    EmcpLang.SetLanguage(EmcpLang.IsZh ? "en" : "zh");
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
                list.Add(new("stop_net:" + saved.Id, T($"■ Stop {saved.Name}{peerInfo}", $"■ 停止 {saved.Name}{peerInfo}")));
            else
                list.Add(new("start_net:" + saved.Id, T($"▶ Connect {saved.Name}{peerInfo}", $"▶ 连接 {saved.Name}{peerInfo}")));
        }
        foreach (var m in managed.Where(m => m.Running && _engine.SavedNetworks.All(s => s.Id != m.Id)))
        {
            list.Add(new("stop_net:" + m.Id, T($"■ Stop {m.Config.Name}", $"■ 停止 {m.Config.Name}")));
        }
        list.Add(new("refresh", T("↻ Refresh Network & Peers", "↻ 刷新网络与对端")));

        foreach (var n in _engine.Network.GetNetworksSnapshot())
        {
            var trust = n.Trusted ? T("TRUSTED", "已信任") : T("UNTRUSTED", "未信任");
            list.Add(new("trust:" + n.NetworkId, $"{n.DisplayName} ({n.Ipv4}) [{trust}]"));
        }
        return list;
    }

    private List<MenuAction> BuildSystemActions()
    {
        var installedVer = _engine.InstalledUpdateVersion;
        var upd = _engine.AvailableUpdate;
        MenuAction updateOrRestart = installedVer is not null
            ? new("restart", T($"↻ Restart emcp (v{installedVer})", $"↻ 重启 emcp（v{installedVer}）"), Highlight: true)
            : upd is not null
                ? new("update", T($"↑ Install Update v{upd.LatestVersion} (current v{Program.AppVersion})", $"↑ 立即更新至 v{upd.LatestVersion}（当前 v{Program.AppVersion}）"), Highlight: true)
                : new("update", T($"↻ Check for Updates (v{Program.AppVersion})", $"↻ 检查更新（当前 v{Program.AppVersion}）"));

        return
        [
            updateOrRestart,
            new("register_gw", T("+ Register Hot-Reload Gateways", "+ 为已安装 AI 工具注册热加载")),
            new("test_gw", T("✓ Run Hot-Reload Self-Test", "✓ 运行热加载自检")),
            new("cli_mode", T($"Show CLI Tools: {FormatCliMode(_engine.CliDisplayMode)}", $"命令行工具显示：{FormatCliMode(_engine.CliDisplayMode)}")),
            new("admin_shell", T($"Admin Shell: {(_engine.ShellAdmin ? "ON" : "OFF")}", $"管理员终端：{(_engine.ShellAdmin ? "开启" : "关闭")}")),
            new("lang", T("Language: English", "界面语言：简体中文")),
            new("uninstall", T("× Uninstall emcp...", "× 卸载 emcp..."), Danger: true)
        ];
    }

    // ---------------- Modals ----------------

    private void OpenMcpActionsModal(LocalMcpRow? local = null, RemoteServiceView? remote = null)
    {
        _mountLocalRow = local;
        _mountRemoteRow = remote;
        _modalTitle = local is not null
            ? T($"Mount & Actions — {local.Name}", $"挂载与操作 — {local.Name}")
            : T($"Mount & Actions — {remote?.Service.Name}", $"挂载与操作 — {remote?.Service.Name}");
        _modalSelection = 0;
        _modal = ModalKind.McpActions;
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

        if (_mountLocalRow is { Kind: ServiceKind.Http or ServiceKind.Stdio })
            rows.Add(("act", "probe", T("↻ Probe Tools Now", "↻ 立即检测工具"), false, false));

        rows.Add(("act", "inspect", T("≡ View Full Tool List", "≡ 查看完整工具列表"), false, false));
        rows.Add(("act", "refresh", T("↻ Refresh All MCPs & Peers", "↻ 刷新全部 MCP 与对端"), false, false));

        if (_mountLocalRow is { Auto: false })
            rows.Add(("act", "delete", T("× Delete This Local MCP", "× 删除此本机 MCP"), false, false));

        return rows;
    }

    private void OpenAddMcpModal()
    {
        _modalTitle = T("Add Local MCP Server", "添加本机 MCP 服务");
        _formFields =
        [
            new(T("Name", "名称"), "", T("e.g. my-mcp", "例如 my-mcp")),
            new(T("URL or Command", "地址或命令"), "", T("http://127.0.0.1:8080/mcp  or  npx -y ...", "http://127.0.0.1:8080/mcp 或 npx -y ..."))
        ];
        _formFieldIndex = 0;
        _formCursor = _formFields[0].Value.Length;
        _modal = ModalKind.AddMcp;
    }

    private void OpenConnectNetworkModal()
    {
        _modalTitle = T("Connect EasyTier Network", "连接 EasyTier 组网");
        _formFields =
        [
            new(T("Network Name", "网络名称"), "", T("e.g. my-mcp-net", "例如 my-mcp-net")),
            new(T("Network Secret", "网络密钥"), "", T("shared secret", "共享密钥")),
            new(
                T("Peer Protocol", "Peer 协议"),
                PeerAddresses.Tcp,
                "",
                PeerAddresses.Choices.Select(c => (c.Scheme, c.Label)).ToList()),
            new(T("Peer Address", "Peer 地址"), "", T("e.g. public.easytier.top", "例如 public.easytier.top")),
            new(T("Static IPv4 (optional)", "静态 IPv4（可选）"), "", T("leave blank for DHCP", "留空自动分配")),
            new(
                T("TCP Proxy Protocol", "代理协议"),
                EmcpNetworkConfig.ProtocolDefault,
                "",
                [
                    (EmcpNetworkConfig.ProtocolDefault, T("Default (Native)", "默认（原生）")),
                    (EmcpNetworkConfig.ProtocolKcp, "KCP"),
                    (EmcpNetworkConfig.ProtocolQuic, "QUIC")
                ]),
            new(
                T("FEC (UDP Error Correction)", "前向纠错（FEC）"),
                "off",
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
                            case "probe":
                                if (_mountLocalRow is not null)
                                {
                                    SetStatus(T($"Probing {_mountLocalRow.Name}...", $"正在检测 {_mountLocalRow.Name}..."));
                                    _ = _engine.ProbeRowAsync(_mountLocalRow);
                                }
                                _modal = ModalKind.None;
                                break;
                            case "inspect":
                                OpenInspectModal();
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
            var (ok, msg) = _engine.AddLocalMcp(name, def);
            SetStatus(ok ? T($"Added '{name}'", $"已添加「{name}」") : msg, !ok);
            if (ok) _modal = ModalKind.None;
        }
        else if (_modal == ModalKind.ConnectNetwork)
        {
            var cfg = new EmcpNetworkConfig
            {
                Name = _formFields[0].Value.Trim(),
                Secret = _formFields[1].Value.Trim(),
                PeerProtocol = _formFields[2].Value.Trim(),
                PeerUrl = _formFields[3].Value.Trim(),
                StaticIpv4 = string.IsNullOrWhiteSpace(_formFields[4].Value) ? null : _formFields[4].Value.Trim(),
                ProxyProtocol = EmcpNetworkConfig.NormalizeProxyProtocol(_formFields[5].Value),
                Fec = string.Equals(_formFields[6].Value, "on", StringComparison.OrdinalIgnoreCase),
                Trusted = true,
                AutoStart = true
            };
            var (ok, msg) = await _engine.SaveAndStartNetworkAsync(cfg, ct).ConfigureAwait(false);
            SetStatus(msg, !ok);
            if (ok) _modal = ModalKind.None;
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
        var nets = _engine.Network.GetNetworksSnapshot();
        var localIp = nets.Where(n => n.Running && !string.IsNullOrEmpty(n.Ipv4))
            .Select(n => EasyTierExt.PluginKit.HostNetworks.StripPrefix(n.Ipv4) ?? n.Ipv4)
            .FirstOrDefault() ?? T("local", "本机");

        var localRows = _engine.GetLocalRows();
        list.Add(new UnifiedItem(true, "local", T("This Device", "本机"),
            T($"{localIp} · {localRows.Count} service(s)", $"{localIp} · {localRows.Count} 项服务"), true, null, null));
        foreach (var r in localRows)
            list.Add(new UnifiedItem(false, "local", "", "", true, r, null));

        foreach (var d in _engine.GetRemoteDevices())
        {
            var sub = d.Error is not null
                ? $"{d.Ip} · {d.Error}"
                : T($"{d.Ip} · {d.Os} · {d.Services.Count} service(s)", $"{d.Ip} · {d.Os} · {d.Services.Count} 项服务");
            list.Add(new UnifiedItem(true, d.Id, d.Name, sub, d.Online, null, null));
            foreach (var s in d.Services)
                list.Add(new UnifiedItem(false, d.Id, "", "", d.Online, null, s));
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
        var nets = _engine.Network.GetNetworksSnapshot();
        var ips = nets.Where(n => n.Running && !string.IsNullOrEmpty(n.Ipv4))
            .Select(n => EasyTierExt.PluginKit.HostNetworks.StripPrefix(n.Ipv4) ?? n.Ipv4)
            .ToList();
        var ipText = ips.Count > 0 ? string.Join(", ", ips) : T("local", "本机");
        var gwBadge = _engine.Network.GatewayListening
            ? T("● Mesh Ready", "● 组网就绪")
            : T("○ Local", "○ 仅本机");
        var peerCount = _engine.GetRemoteDevices().Count(d => d.Online);
        var upd = _engine.AvailableUpdate is { } u ? T($"  │  ↑ v{u.LatestVersion}", $"  │  ↑ 新版本 v{u.LatestVersion}") : "";

        buf.WriteText(1, 0, T("emcp — A TUI for MCP sharing", "emcp — MCP 共享终端工具"), CellStyle.HeaderBar, buf.Width - 2);
        var right = T($" {gwBadge}  │  {ipText}  │  Peers: {peerCount}{upd} ", $" {gwBadge}  │  {ipText}  │  在线设备：{peerCount}{upd} ");
        int rx = Math.Max(30, buf.Width - ScreenBuffer.DisplayWidth(right) - 1);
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
        var selectedItem = _selectedIndex >= 0 && _selectedIndex < items.Count ? items[_selectedIndex] : null;

        int leftW = Math.Max(42, (int)(buf.Width * 0.60));
        int rightW = buf.Width - leftW;
        int rightX = leftW;

        int totalServices = items.Count(i => !i.IsHeader);
        buf.DrawBox(0, y, leftW, h, CellStyle.Cyan, CellStyle.Default,
            T($"MCP Services ({totalServices})", $"MCP 服务（{totalServices}）"));

        int innerW = leftW - 2;
        int listY = y + 1;
        int visible = Math.Max(1, h - 2);
        AdjustScroll(items.Count, visible);

        for (int i = 0; i < visible && _scrollOffset + i < items.Count; i++)
        {
            int idx = _scrollOffset + i;
            var item = items[idx];
            int rowY = listY + i;

            if (item.IsHeader)
            {
                var dot = item.HeaderOnline ? "●" : "○";
                var style = item.GroupKey == "local" ? CellStyle.BoldCyan : item.HeaderOnline ? CellStyle.BoldGreen : CellStyle.Dim;
                var head = $"{dot} {item.HeaderTitle} ";
                buf.WriteText(2, rowY, head, style, innerW - 2);
                int subX = 2 + ScreenBuffer.DisplayWidth(head);
                if (subX < leftW - 3)
                    buf.WriteText(subX, rowY, $"({item.HeaderSub})", CellStyle.Dim, leftW - subX - 2);
                continue;
            }

            bool sel = idx == _selectedIndex;
            if (sel) buf.FillRect(1, rowY, innerW, 1, CellStyle.SelectedRow);

            string badge;
            CellStyle badgeStyle;
            string name;
            string meta;
            IReadOnlySet<string> mounted;

            if (item.Local is { } loc)
            {
                (badge, badgeStyle) = loc.Kind switch
                {
                    ServiceKind.Http => ("H", CellStyle.Cyan),
                    ServiceKind.Stdio => ("S", CellStyle.Green),
                    ServiceKind.Shell => ("$", CellStyle.Yellow),
                    _ => ("C", CellStyle.Magenta)
                };
                name = loc.IsProjectLocal ? loc.Name + "*" : loc.Name;
                meta = loc.Kind is ServiceKind.Shell or ServiceKind.Cli ? ""
                    : loc.Probing ? "..."
                    : loc.Probe is { Ok: true } p ? $"{p.Tools.Count}t"
                    : loc.Probe is { Ok: false } ? T("err", "异常")
                    : "";
                mounted = loc.MountedApps;
            }
            else
            {
                var rem = item.Remote!;
                (badge, badgeStyle) = rem.Service.Kind switch
                {
                    "http" => ("H", CellStyle.Cyan),
                    "stdio" => ("S", CellStyle.Green),
                    "shell" => ("$", CellStyle.Yellow),
                    _ => ("C", CellStyle.Magenta)
                };
                name = rem.Service.Name;
                meta = rem.Service.ToolCount is { } tc ? $"{tc}t" : "";
                mounted = rem.MountedApps;
            }

            var cursor = sel ? "▸" : " ";
            var rowStyle = sel ? CellStyle.SelectedRow : CellStyle.Default;
            buf.WriteText(2, rowY, cursor, rowStyle, 1);
            buf.WriteText(4, rowY, badge, sel ? CellStyle.SelectedRow : badgeStyle, 1);

            int nameColW = Math.Max(14, innerW - 34);
            buf.WriteText(6, rowY, ScreenBuffer.Truncate(name, nameColW), rowStyle, nameColW);
            if (!string.IsNullOrEmpty(meta))
                buf.WriteText(6 + nameColW + 1, rowY, $"{meta,4}", sel ? CellStyle.SelectedRow : CellStyle.Dim, 6);

            var appPills = FormatCompactApps(mounted);
            int pillsX = 6 + nameColW + 8;
            if (pillsX < leftW - 2)
                buf.WriteText(pillsX, rowY, ScreenBuffer.Truncate(appPills, leftW - pillsX - 2), sel ? CellStyle.SelectedRow : CellStyle.Green, leftW - pillsX - 2);
        }

        DrawMcpInspector(buf, rightX, y, rightW, h, selectedItem);
    }

    private void DrawMcpInspector(ScreenBuffer buf, int x, int y, int w, int h, UnifiedItem? item)
    {
        buf.DrawBox(x, y, w, h, CellStyle.Dim, CellStyle.Default, T("Inspector", "详情"));
        int ix = x + 2;
        int iw = w - 4;
        int row = y + 1;
        int maxY = y + h - 1;

        if (item is null || item.IsHeader)
        {
            buf.WriteText(ix, row + 1, T("Select an MCP service to inspect.", "请选择一项 MCP 查看详情。"), CellStyle.Dim, iw);
            return;
        }

        if (item.Local is { } loc)
        {
            buf.WriteText(ix, row++, ScreenBuffer.Truncate(loc.Name, iw), CellStyle.BoldCyan, iw);
            buf.WriteText(ix, row++, T($"Source   This Device ({loc.Kind})", $"来源：本机（{FormatKind(loc.Kind)}）"), CellStyle.Dim, iw);
            buf.WriteText(ix, row++, T($"Port     {(loc.Port > 0 ? loc.Port.ToString() : "-")}  {(loc.Running ? "● shared" : "○ local")}",
                $"端口：{(loc.Port > 0 ? loc.Port.ToString() : "-")}  {(loc.Running ? "● 已共享" : "○ 仅本机")}"),
                loc.Running ? CellStyle.Green : CellStyle.Dim, iw);
            buf.WriteText(ix, row++, T("Target   ", "目标：") + ScreenBuffer.Truncate(loc.Definition.Summary(), Math.Max(8, iw - 9)), CellStyle.Default, iw);
            row++;

            DrawInspectorMounts(buf, ix, ref row, maxY - 5, iw, loc.MountedApps);

            if (row < maxY - 1)
            {
                row++;
                if (loc.Probe is { Ok: true } p)
                {
                    buf.WriteText(ix, row++, T($"Tools ({p.Tools.Count} · {p.LatencyMs}ms)", $"工具（{p.Tools.Count} 个 · {p.LatencyMs}ms）"), CellStyle.Bold, iw);
                    foreach (var t in p.Tools)
                    {
                        if (row >= maxY) break;
                        buf.WriteText(ix, row++, $" • {t.Name}", CellStyle.Dim, iw);
                    }
                }
                else if (loc.Probe is { Ok: false } err)
                {
                    buf.WriteText(ix, row++, T("Probe Error", "检测失败"), CellStyle.BoldRed, iw);
                    if (row < maxY) buf.WriteText(ix, row++, ScreenBuffer.Truncate(err.Error, iw), CellStyle.Red, iw);
                }
            }
        }
        else if (item.Remote is { } rem)
        {
            buf.WriteText(ix, row++, ScreenBuffer.Truncate(rem.Service.Name, iw), CellStyle.BoldGreen, iw);
            buf.WriteText(ix, row++, T($"Device   {rem.DeviceName} ({rem.DeviceIp})", $"设备：{rem.DeviceName} ({rem.DeviceIp})"), CellStyle.Dim, iw);
            buf.WriteText(ix, row++, T($"Endpoint :{rem.Service.Port}{rem.Service.Path}", $"地址：:{rem.Service.Port}{rem.Service.Path}"), CellStyle.Default, iw);
            buf.WriteText(ix, row++, T($"Status   {(rem.Service.Running ? "● Ready" : "○ Offline")}",
                $"状态：{(rem.Service.Running ? "● 就绪" : "○ 离线")}"),
                rem.Service.Running ? CellStyle.Green : CellStyle.Yellow, iw);
            row++;

            DrawInspectorMounts(buf, ix, ref row, maxY - 5, iw, rem.MountedApps);

            if (row < maxY - 1)
            {
                row++;
                var count = rem.Service.Tools?.Count ?? rem.Service.ToolCount ?? 0;
                buf.WriteText(ix, row++, T($"Tools ({count})", $"工具（{count} 个）"), CellStyle.Bold, iw);
                if (rem.Service.Tools is { Count: > 0 })
                {
                    foreach (var t in rem.Service.Tools)
                    {
                        if (row >= maxY) break;
                        buf.WriteText(ix, row++, $" • {t.Name}", CellStyle.Dim, iw);
                    }
                }
            }
        }
    }

    private void DrawInspectorMounts(ScreenBuffer buf, int ix, ref int row, int stopY, int iw, IReadOnlySet<string> mounted)
    {
        if (row >= stopY) return;
        buf.WriteText(ix, row++, T("AI Tools (Enter to mount)", "已挂载 AI 工具（Enter 管理）"), CellStyle.Bold, iw);
        var apps = _engine.GetAppSummaries()
            .OrderByDescending(a => a.Installed)
            .ThenByDescending(a => mounted.Contains(a.Id))
            .ToList();
        foreach (var a in apps)
        {
            if (row >= stopY) break;
            if (!a.Installed && !mounted.Contains(a.Id)) continue;
            bool on = mounted.Contains(a.Id);
            var chk = on ? "[x]" : "[ ]";
            var hot = a.HasHotReloadGateway ? T(" [hot]", " [热加载]") : "";
            buf.WriteText(ix, row++, $" {chk} {a.Name}{hot}", on ? CellStyle.Green : CellStyle.Dim, iw);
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
        var nets = _engine.Network.GetNetworksSnapshot();
        if (nets.Count > 0)
        {
            var summary = string.Join(", ", nets.Select(n => $"{n.Ipv4} ({n.DisplayName})"));
            buf.WriteText(2, row++, T("Virtual Net  ● ", "虚拟网络  ● ") + summary, CellStyle.Green, lw);
        }
        else
        {
            buf.WriteText(2, row++, T("Virtual Net  ○ Not connected", "虚拟网络  ○ 未连接"), CellStyle.Dim, lw);
        }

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
            var style = sel ? CellStyle.SelectedRow : a.Danger ? CellStyle.BoldRed : a.Highlight ? CellStyle.BoldYellow : CellStyle.Default;
            buf.WriteText(2, row++, $" {(sel ? "▸" : " ")} {a.Label}", style, lw);
        }

        // Right pane: Hot-Reload Gateway Status + Activity Log
        int gwH = Math.Min(7, Math.Max(5, h / 3));
        var gws = _engine.GetGatewayInfos();
        buf.DrawBox(leftW, y, rightW, gwH, CellStyle.Dim, CellStyle.Default, T("Hot-Reload Status", "热加载状态"));
        int rx = leftW + 2;
        int rw = rightW - 4;
        int grow = y + 1;
        foreach (var g in gws)
        {
            if (grow >= y + gwH - 1) break;
            var dot = g.Listening ? "●" : "○";
            var testBadge = _lastGatewayTests?.FirstOrDefault(t => t.AppId == g.AppId) is { } tr
                ? (tr.Ok ? $" ✓ {tr.LatencyMs}ms" : T(" ✗ fail", " ✗ 失败"))
                : "";
            buf.WriteText(rx, grow++, $"{dot} {g.AppName,-16} {(g.Listening ? $":{g.Port}" : T("idle", "未启动")),-8} {T($"backends:{g.HostedBackends}", $"后端:{g.HostedBackends}")}{testBadge}",
                g.Listening ? CellStyle.Green : CellStyle.Dim, rw);
        }

        int logY = y + gwH;
        int logH = h - gwH;
        var logs = _engine.GetLogs();
        buf.DrawBox(leftW, logY, rightW, logH, CellStyle.Dim, CellStyle.Default, T("Activity Log", "运行日志"));
        int lrow = logY + 1;
        int visibleLogs = Math.Max(1, logH - 2);
        int start = Math.Max(0, logs.Count - visibleLogs);
        for (int i = start; i < logs.Count && lrow < logY + logH - 1; i++)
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
            " ↑↓ Select   ←→ Switch View   Enter Open / Mount   a Add   Ctrl+C Exit",
            " ↑↓ 选择   ←→ 切换页面   Enter 操作 / 挂载   a 添加   Ctrl+C 退出");
        buf.WriteText(0, keysY, keys, CellStyle.FooterBar, buf.Width);
    }

    private void DrawModal(ScreenBuffer buf)
    {
        int mw = Math.Min(buf.Width - 4, 72);
        int desiredH = _modal is ModalKind.AddMcp or ModalKind.ConnectNetwork
            ? Math.Max(14, _formFields.Count * 2 + 5)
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
                    var prefix = e.Kind == "app" ? (e.Checked ? "[x] " : "[ ] ") : "    ";
                    var style = sel ? CellStyle.ModalSelected : e.Checked ? CellStyle.BoldGreen : e.Kind == "act" ? CellStyle.Cyan : CellStyle.ModalBg;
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
                for (int i = 0; i < _formFields.Count; i++)
                {
                    int fy = my + 3 + i * 2;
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
