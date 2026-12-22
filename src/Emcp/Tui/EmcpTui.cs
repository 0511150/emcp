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
/// 3-tab split-pane TUI with full EN/ZH localization:
/// [1] Unified Local + Remote MCP hub with live inspector, [2] Network, [3] System.
/// </summary>
public sealed class EmcpTui
{
    private readonly EmcpEngine _engine;
    private readonly object _uiLock = new();

    private TuiTab _tab = TuiTab.Mcps;
    private int _selectedIndex;
    private int _scrollOffset;
    private string? _deviceFilter;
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

    private List<(string Label, string Value, string Placeholder)> _formFields = [];
    private int _formFieldIndex;

    private enum ModalKind
    {
        None,
        MountApps,
        AddMcp,
        AddPeer,
        ConnectNetwork,
        Inspect,
        Help
    }

    private sealed record UnifiedItem(
        bool IsHeader,
        string GroupKey,
        string HeaderTitle,
        string HeaderSub,
        bool HeaderOnline,
        LocalMcpRow? Local,
        RemoteServiceView? Remote);

    public EmcpTui(EmcpEngine engine)
    {
        _engine = engine;
        _statusMessage = T("Ready — Enter: mount  f: filter device  a: add MCP  ?: help",
            "就绪 — 回车: 挂载  f: 切换设备  a: 添加 MCP  ?: 帮助");
        _engine.StateChanged += () => Interlocked.Exchange(ref _dirty, 1);
    }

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

        Console.Write("\x1b[?1049h\x1b[?25l");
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
                    Interlocked.Exchange(ref _dirty, 1);
                }

                if (Interlocked.Exchange(ref _dirty, 0) == 1)
                {
                    var buf = RenderFrame(w, h);
                    Console.Write(buf.BuildAnsiFrame());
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
            Console.Write("\x1b[0m\x1b[?25h\x1b[?1049l");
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

    // ---------------- Key handling ----------------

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
            case ConsoleKey.Q:
                _running = false;
                return;
            case ConsoleKey.D1:
                SwitchTab(TuiTab.Mcps);
                return;
            case ConsoleKey.D2:
                SwitchTab(TuiTab.Network);
                return;
            case ConsoleKey.D3:
                SwitchTab(TuiTab.System);
                return;
            case ConsoleKey.Tab:
                int delta = key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1;
                SwitchTab((TuiTab)(((int)_tab + delta + 3) % 3));
                return;
            case ConsoleKey.UpArrow:
            case ConsoleKey.K:
                MoveSelection(-1);
                return;
            case ConsoleKey.DownArrow:
            case ConsoleKey.J:
                MoveSelection(1);
                return;
            case ConsoleKey.PageUp:
                MoveSelection(-8);
                return;
            case ConsoleKey.PageDown:
                MoveSelection(8);
                return;
        }

        if (key.KeyChar == '?')
        {
            _modal = ModalKind.Help;
            return;
        }

        switch (_tab)
        {
            case TuiTab.Mcps:
                await HandleMcpsTabKeyAsync(key).ConfigureAwait(false);
                break;
            case TuiTab.Network:
                await HandleNetworkTabKeyAsync(key, ct).ConfigureAwait(false);
                break;
            case TuiTab.System:
                await HandleSystemTabKeyAsync(key, ct).ConfigureAwait(false);
                break;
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
            TuiTab.Network => _engine.Network.GetNetworksSnapshot().Count + _engine.ManualPeers.Count,
            TuiTab.System => _engine.GetGatewayInfos().Count,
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

    private List<(string? Key, string Label)> GetFilterOptions()
    {
        var opts = new List<(string? Key, string Label)>
        {
            (null, T("All", "全部")),
            ("local", T("This Device", "本机"))
        };
        foreach (var d in _engine.GetRemoteDevices())
            opts.Add((d.Id, d.Name));
        return opts;
    }

    private void CycleDeviceFilter(int dir)
    {
        var opts = GetFilterOptions();
        int idx = opts.FindIndex(o => string.Equals(o.Key, _deviceFilter, StringComparison.Ordinal));
        if (idx < 0) idx = 0;
        idx = (idx + dir + opts.Count) % opts.Count;
        _deviceFilter = opts[idx].Key;
        _selectedIndex = 0;
        _scrollOffset = 0;
        EnsureSelectableMcpRow();
        SetStatus(T($"Filter: {opts[idx].Label}", $"筛选设备：{opts[idx].Label}"));
    }

    private async Task HandleMcpsTabKeyAsync(ConsoleKeyInfo key)
    {
        var items = BuildUnifiedItems();
        EnsureSelectableMcpRow();
        var sel = _selectedIndex >= 0 && _selectedIndex < items.Count ? items[_selectedIndex] : null;

        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
            case ConsoleKey.H:
                CycleDeviceFilter(-1);
                break;
            case ConsoleKey.RightArrow:
            case ConsoleKey.L:
            case ConsoleKey.F:
                CycleDeviceFilter(1);
                break;
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                if (sel?.Local is { } loc) OpenMountModal(local: loc);
                else if (sel?.Remote is { } rem) OpenMountModal(remote: rem);
                break;
            case ConsoleKey.A:
                OpenAddMcpModal();
                break;
            case ConsoleKey.D:
                if (sel?.Local is { } delLoc)
                {
                    var (ok, msg) = _engine.DeleteLocalMcp(delLoc.Name);
                    SetStatus(ok ? T($"Deleted '{delLoc.Name}'", $"已删除「{delLoc.Name}」") : T(msg, "仅支持删除手动添加的本机 MCP"), !ok);
                }
                else
                {
                    SetStatus(T("Only manually added local MCPs can be deleted", "仅支持删除手动添加的本机 MCP"), isError: true);
                }
                break;
            case ConsoleKey.P:
                if (sel?.Local is { } probeLoc)
                {
                    SetStatus(T($"Probing {probeLoc.Name}...", $"正在检测 {probeLoc.Name}..."));
                    _ = _engine.ProbeRowAsync(probeLoc);
                }
                break;
            case ConsoleKey.I:
                if (sel?.Local is { } iloc) OpenInspectLocal(iloc);
                else if (sel?.Remote is { } irem) OpenInspectRemote(irem);
                break;
            case ConsoleKey.C:
                var mode = _engine.CycleCliDisplayMode();
                SetStatus(T($"CLI display mode: {mode}", $"命令行工具显示模式：{FormatCliMode(mode)}"));
                break;
            case ConsoleKey.R:
                _engine.ReloadAllApps();
                _engine.ProbeMissing();
                await _engine.SyncGatewayAsync().ConfigureAwait(false);
                await _engine.RefreshRemotesAsync().ConfigureAwait(false);
                SetStatus(T("Refreshed local configs, probes, and remote peers", "已刷新本机配置、工具状态与远端设备"));
                break;
        }
    }

    private async Task HandleNetworkTabKeyAsync(ConsoleKeyInfo key, CancellationToken ct)
    {
        var nets = _engine.Network.GetNetworksSnapshot();
        var manuals = _engine.ManualPeers;

        switch (key.Key)
        {
            case ConsoleKey.N:
                OpenConnectNetworkModal();
                break;
            case ConsoleKey.A:
                OpenAddPeerModal();
                break;
            case ConsoleKey.T:
                if (_selectedIndex >= 0 && _selectedIndex < nets.Count)
                {
                    bool trusted = _engine.Network.ToggleNetworkTrust(nets[_selectedIndex].NetworkId);
                    await _engine.SyncGatewayAsync().ConfigureAwait(false);
                    SetStatus(T($"Network '{nets[_selectedIndex].DisplayName}' trusted = {trusted}",
                        $"网络「{nets[_selectedIndex].DisplayName}」信任状态：{(trusted ? "已信任" : "未信任")}"));
                }
                break;
            case ConsoleKey.D:
                if (_selectedIndex >= nets.Count && _selectedIndex - nets.Count < manuals.Count)
                {
                    var ip = manuals[_selectedIndex - nets.Count];
                    var (ok, _) = _engine.RemoveManualPeer(ip);
                    SetStatus(T($"Removed peer {ip}", $"已移除直连对端 {ip}"), !ok);
                }
                break;
            case ConsoleKey.S:
                var managed = _engine.Network.GetManagedNetworks();
                if (managed.Count > 0)
                {
                    await _engine.Network.StopManagedNetworkAsync(managed[0].Id).ConfigureAwait(false);
                    SetStatus(T($"Stopped EasyTier network '{managed[0].Config.Name}'", $"已停止 EasyTier 组网「{managed[0].Config.Name}」"));
                }
                else
                {
                    SetStatus(T("No managed EasyTier network is currently running", "当前没有运行中的托管组网"), isError: true);
                }
                break;
            case ConsoleKey.R:
                _engine.Network.RefreshSnapshot();
                await _engine.SyncGatewayAsync().ConfigureAwait(false);
                await _engine.RefreshRemotesAsync().ConfigureAwait(false);
                SetStatus(T("Refreshed interfaces and peers", "已刷新虚拟网卡与对端列表"));
                break;
        }
    }

    private async Task HandleSystemTabKeyAsync(ConsoleKeyInfo key, CancellationToken ct)
    {
        switch (key.Key)
        {
            case ConsoleKey.G:
                SetStatus(T("Registering hot-reload gateways...", "正在为已安装的 AI 工具注册热加载..."));
                int n = await _engine.EnsureInstalledGatewaysRegisteredAsync().ConfigureAwait(false);
                SetStatus(T($"Registered hot-reload gateway for {n} tool(s)", $"已为 {n} 个 AI 工具注册热加载"));
                break;
            case ConsoleKey.T:
                SetStatus(T("Running self-test on hot-reload gateways...", "正在检测热加载网关状态..."));
                _lastGatewayTests = await _engine.TestHotReloadGatewaysAsync(ct).ConfigureAwait(false);
                int passed = _lastGatewayTests.Count(r => r.Ok);
                SetStatus(T($"Self-test complete: {passed}/{_lastGatewayTests.Count} passed", $"自检完成：{passed}/{_lastGatewayTests.Count} 正常"));
                break;
            case ConsoleKey.X:
                bool reloaded = await _engine.TriggerCodexControlReloadAsync(ct).ConfigureAwait(false);
                SetStatus(reloaded
                    ? T("Codex reloaded", "已触发 Codex 重载")
                    : T("Codex control socket not found (using local gateway)", "未检测到 Codex 控制通道（使用本地热加载网关）"), !reloaded);
                break;
            case ConsoleKey.C:
                var mode = _engine.CycleCliDisplayMode();
                SetStatus(T($"CLI display mode: {mode}", $"命令行工具显示模式：{FormatCliMode(mode)}"));
                break;
            case ConsoleKey.A:
                bool on = _engine.ToggleShellAdmin();
                SetStatus(T($"Shell Admin mode: {(on ? "ON" : "OFF")}", $"管理员终端模式：{(on ? "开启" : "关闭")}"));
                break;
            case ConsoleKey.L:
                EmcpLang.SetLanguage(EmcpLang.IsZh ? "en" : "zh");
                SetStatus(T("Switched language to English", "已切换界面语言为简体中文"));
                break;
            case ConsoleKey.R:
                _engine.ReloadAllApps();
                SetStatus(T("Reloaded system status", "已刷新系统状态"));
                break;
        }
    }

    // ---------------- Modals ----------------

    private void OpenMountModal(LocalMcpRow? local = null, RemoteServiceView? remote = null)
    {
        _mountLocalRow = local;
        _mountRemoteRow = remote;
        _modalTitle = local is not null
            ? T($"Mount: {local.Name}", $"挂载：{local.Name}")
            : T($"Mount Remote: {remote?.EntryName}", $"挂载远端：{remote?.EntryName}");
        _modalSelection = 0;
        _modal = ModalKind.MountApps;
    }

    private void OpenAddMcpModal()
    {
        _modalTitle = T("Add Local MCP Server", "添加本机 MCP 服务");
        _formFields =
        [
            (T("Name", "名称"), "", T("e.g. my-mcp", "例如 my-mcp")),
            (T("URL or Command", "地址或命令"), "", T("http://127.0.0.1:8080/mcp  or  npx -y ...", "http://127.0.0.1:8080/mcp 或 npx -y ..."))
        ];
        _formFieldIndex = 0;
        _modal = ModalKind.AddMcp;
    }

    private void OpenAddPeerModal()
    {
        _modalTitle = T("Add Direct Peer", "添加直连对端");
        _formFields = [(T("Peer IPv4", "对端 IPv4 地址"), "", T("e.g. 10.10.10.2", "例如 10.10.10.2"))];
        _formFieldIndex = 0;
        _modal = ModalKind.AddPeer;
    }

    private void OpenConnectNetworkModal()
    {
        _modalTitle = T("Connect EasyTier Network", "连接 EasyTier 组网");
        _formFields =
        [
            (T("Network Name", "网络名称"), "", T("e.g. my-mcp-net", "例如 my-mcp-net")),
            (T("Network Secret", "网络密钥"), "", T("shared secret", "共享密钥")),
            (T("Peer Node URL", "公共节点地址"), "tcp://public.easytier.top:11010", "tcp://..."),
            (T("Static IPv4 (optional)", "静态 IPv4（可选）"), "", T("leave blank for DHCP", "留空自动分配"))
        ];
        _formFieldIndex = 0;
        _modal = ModalKind.ConnectNetwork;
    }

    private void OpenInspectLocal(LocalMcpRow row)
    {
        _modalTitle = T($"Tools — {row.Name}", $"工具列表 — {row.Name}");
        _inspectScroll = 0;
        var lines = new List<string>
        {
            T($"Kind     : {row.Kind}", $"类型：{FormatKind(row.Kind)}"),
            T($"Port     : {(row.Port > 0 ? row.Port.ToString() : "-")}", $"端口：{(row.Port > 0 ? row.Port.ToString() : "-")}"),
            T($"Target   : {row.Definition.Summary()}", $"目标：{row.Definition.Summary()}"),
            ""
        };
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
        {
            lines.Add(T($"Probe Error: {err.Error}", $"检测失败：{err.Error}"));
        }
        else
        {
            lines.Add(T("Not probed yet — press 'p' to probe.", "尚未检测，按 p 键立即检测。"));
        }
        _inspectLines = lines;
        _modal = ModalKind.Inspect;
    }

    private void OpenInspectRemote(RemoteServiceView remote)
    {
        _modalTitle = T($"Tools — {remote.Service.Name} @ {remote.DeviceName}", $"工具列表 — {remote.Service.Name} @ {remote.DeviceName}");
        _inspectScroll = 0;
        var lines = new List<string>
        {
            T($"Device   : {remote.DeviceName} ({remote.DeviceIp})", $"设备：{remote.DeviceName} ({remote.DeviceIp})"),
            T($"Endpoint : http://{remote.DeviceIp}:{remote.Service.Port}{remote.Service.Path}", $"地址：http://{remote.DeviceIp}:{remote.Service.Port}{remote.Service.Path}"),
            ""
        };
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
        else
        {
            lines.Add(T($"Reported tools: {remote.Service.ToolCount?.ToString() ?? "unknown"}",
                $"工具数量：{remote.Service.ToolCount?.ToString() ?? "未知"}"));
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
            case ModalKind.Help:
                if (key.Key is ConsoleKey.Enter or ConsoleKey.Spacebar or ConsoleKey.Q || key.KeyChar == '?')
                    _modal = ModalKind.None;
                return;

            case ModalKind.Inspect:
                if (key.Key is ConsoleKey.UpArrow or ConsoleKey.K) _inspectScroll = Math.Max(0, _inspectScroll - 1);
                else if (key.Key is ConsoleKey.DownArrow or ConsoleKey.J) _inspectScroll = Math.Min(Math.Max(0, _inspectLines.Count - 1), _inspectScroll + 1);
                else if (key.Key is ConsoleKey.Enter or ConsoleKey.Q) _modal = ModalKind.None;
                return;

            case ModalKind.MountApps:
                var apps = _engine.GetAppSummaries();
                if (key.Key is ConsoleKey.UpArrow or ConsoleKey.K) _modalSelection = Math.Max(0, _modalSelection - 1);
                else if (key.Key is ConsoleKey.DownArrow or ConsoleKey.J) _modalSelection = Math.Min(apps.Count - 1, _modalSelection + 1);
                else if (key.Key is ConsoleKey.Spacebar or ConsoleKey.Enter && _modalSelection < apps.Count)
                {
                    var app = apps[_modalSelection];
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
                else if (key.Key == ConsoleKey.Q)
                {
                    _modal = ModalKind.None;
                }
                return;

            case ModalKind.AddMcp:
            case ModalKind.AddPeer:
            case ModalKind.ConnectNetwork:
                await HandleFormModalKeyAsync(key, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleFormModalKeyAsync(ConsoleKeyInfo key, CancellationToken ct)
    {
        switch (key.Key)
        {
            case ConsoleKey.Tab:
            case ConsoleKey.DownArrow:
                _formFieldIndex = (_formFieldIndex + 1) % _formFields.Count;
                return;
            case ConsoleKey.UpArrow:
                _formFieldIndex = (_formFieldIndex - 1 + _formFields.Count) % _formFields.Count;
                return;
            case ConsoleKey.Backspace:
                var cur = _formFields[_formFieldIndex];
                if (cur.Value.Length > 0)
                    _formFields[_formFieldIndex] = cur with { Value = cur.Value[..^1] };
                return;
            case ConsoleKey.Enter:
                if (_formFieldIndex < _formFields.Count - 1)
                {
                    _formFieldIndex++;
                    return;
                }
                await SubmitFormModalAsync(ct).ConfigureAwait(false);
                return;
            default:
                if (!char.IsControl(key.KeyChar))
                {
                    var f = _formFields[_formFieldIndex];
                    _formFields[_formFieldIndex] = f with { Value = f.Value + key.KeyChar };
                }
                return;
        }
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
        else if (_modal == ModalKind.AddPeer)
        {
            var ip = _formFields[0].Value.Trim();
            var (ok, msg) = _engine.AddManualPeer(ip);
            SetStatus(ok ? T($"Added peer {ip}", $"已添加直连对端 {ip}") : msg, !ok);
            if (ok) _modal = ModalKind.None;
        }
        else if (_modal == ModalKind.ConnectNetwork)
        {
            var cfg = new EmcpNetworkConfig
            {
                Name = _formFields[0].Value.Trim(),
                Secret = _formFields[1].Value.Trim(),
                PeerUrl = _formFields[2].Value.Trim(),
                StaticIpv4 = string.IsNullOrWhiteSpace(_formFields[3].Value) ? null : _formFields[3].Value.Trim(),
                Trusted = true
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

        if (_deviceFilter is null or "local")
        {
            var localRows = _engine.GetLocalRows();
            list.Add(new UnifiedItem(true, "local", T("This Device", "本机"),
                T($"{localIp} · {localRows.Count} service(s)", $"{localIp} · {localRows.Count} 项服务"), true, null, null));
            foreach (var r in localRows)
                list.Add(new UnifiedItem(false, "local", "", "", true, r, null));
        }

        foreach (var d in _engine.GetRemoteDevices())
        {
            if (_deviceFilter is not null && !string.Equals(_deviceFilter, d.Id, StringComparison.Ordinal)) continue;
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

        buf.WriteText(1, 0, T("emcp — A TUI for MCP sharing", "emcp — MCP 共享终端工具"), CellStyle.HeaderBar, buf.Width - 2);
        var right = T($" {gwBadge}  │  {ipText}  │  Peers: {peerCount} ", $" {gwBadge}  │  {ipText}  │  在线设备：{peerCount} ");
        int rx = Math.Max(30, buf.Width - ScreenBuffer.DisplayWidth(right) - 1);
        buf.WriteText(rx, 0, right, CellStyle.HeaderBar, buf.Width - rx);
    }

    private void DrawNavBar(ScreenBuffer buf)
    {
        buf.FillRect(0, 1, buf.Width, 1, CellStyle.Dim);
        var tabs = new[]
        {
            (TuiTab.Mcps, T(" 1 MCPs ", " 1 MCP 列表 ")),
            (TuiTab.Network, T(" 2 Network ", " 2 组网 ")),
            (TuiTab.System, T(" 3 System ", " 3 系统 "))
        };
        int x = 1;
        foreach (var (t, label) in tabs)
        {
            var style = t == _tab ? CellStyle.TabActive : CellStyle.TabInactive;
            x += buf.WriteText(x, 1, label, style, buf.Width - x) + 1;
        }

        if (_tab == TuiTab.Mcps)
        {
            var opts = GetFilterOptions();
            x += 2;
            x += buf.WriteText(x, 1, T("Filter:", "筛选："), CellStyle.Dim, buf.Width - x) + 1;
            foreach (var (key, label) in opts)
            {
                bool active = string.Equals(key, _deviceFilter, StringComparison.Ordinal);
                var pill = active ? $"[{label}]" : $" {label} ";
                var style = active ? CellStyle.BoldCyan : CellStyle.Dim;
                if (x + ScreenBuffer.DisplayWidth(pill) >= buf.Width - 1) break;
                x += buf.WriteText(x, 1, pill, style, buf.Width - x) + 1;
            }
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
                else if (loc.Kind is ServiceKind.Http or ServiceKind.Stdio)
                {
                    buf.WriteText(ix, row++, T("Press 'p' to probe tools", "按 p 检测可用工具"), CellStyle.Dim, iw);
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
        buf.WriteText(ix, row++, T("AI Tools (Enter to toggle)", "已挂载 AI 工具（回车切换）"), CellStyle.Bold, iw);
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
            var hot = a.HasHotReloadGateway ? " ⚡" : "";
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
            "gemini" => "Gemini",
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
        int leftW = Math.Max(40, buf.Width / 2);
        int rightW = buf.Width - leftW;

        var nets = _engine.Network.GetNetworksSnapshot();
        var manuals = _engine.ManualPeers;
        var managed = _engine.Network.GetManagedNetworks();
        var remotes = _engine.GetRemoteDevices();

        buf.DrawBox(0, y, leftW, h, CellStyle.Cyan, CellStyle.Default, T("EasyTier Mesh", "EasyTier 组网"));
        int row = y + 1;
        int lw = leftW - 4;
        var gw = _engine.Network.GatewayListening
            ? T("● Listening on 65000", "● 已监听 65000 端口")
            : T("○ Idle", "○ 未监听");
        buf.WriteText(2, row++, T("Gateway    ", "统一网关：") + gw, _engine.Network.GatewayListening ? CellStyle.Green : CellStyle.Yellow, lw);
        buf.WriteText(2, row++, T(
            $"Core CLI   core={(_engine.Network.EasyTierCorePath is not null ? "ready" : "missing")} · cli={(_engine.Network.EasyTierCliPath is not null ? "ready" : "missing")}",
            $"核心组件：core {(_engine.Network.EasyTierCorePath is not null ? "已就绪" : "未找到")} · cli {(_engine.Network.EasyTierCliPath is not null ? "已就绪" : "未找到")}"),
            CellStyle.Dim, lw);
        if (managed.Count > 0)
            buf.WriteText(2, row++, T($"Managed    {managed[0].Config.Name} (PID {managed[0].Pid})", $"托管网络：{managed[0].Config.Name} (PID {managed[0].Pid})"), CellStyle.BoldCyan, lw);
        row++;
        buf.WriteText(2, row++, T("Interfaces (t: toggle trust)", "虚拟网卡（t 切换信任）"), CellStyle.Bold, lw);
        int idx = 0;
        if (nets.Count == 0)
        {
            buf.WriteText(2, row++, T(" No virtual interface detected.", " 未检测到虚拟网卡。"), CellStyle.Dim, lw);
            buf.WriteText(2, row++, T(" Press 'n' to connect EasyTier.", " 按 n 连接 EasyTier 组网。"), CellStyle.Dim, lw);
        }
        else
        {
            foreach (var n in nets)
            {
                if (row >= y + h - 1) break;
                bool sel = idx == _selectedIndex;
                if (sel) buf.FillRect(1, row, leftW - 2, 1, CellStyle.SelectedRow);
                var trust = n.Trusted ? T("TRUSTED", "已信任") : T("UNTRUSTED", "未信任");
                buf.WriteText(2, row++, $" {(sel ? "▸" : " ")} {n.DisplayName,-12} {n.Ipv4,-16} [{trust}]", sel ? CellStyle.SelectedRow : n.Trusted ? CellStyle.Green : CellStyle.Yellow, lw);
                idx++;
            }
        }

        buf.DrawBox(leftW, y, rightW, h, CellStyle.Dim, CellStyle.Default, T($"Peers ({remotes.Count})", $"组网设备（{remotes.Count}）"));
        int rx = leftW + 2;
        int rw = rightW - 4;
        int rrow = y + 1;
        buf.WriteText(rx, rrow++, T("Discovered Devices", "已发现设备"), CellStyle.Bold, rw);
        if (remotes.Count == 0)
        {
            buf.WriteText(rx, rrow++, T(" Waiting for peers on trusted networks...", " 正在等待信任网络中的其他设备..."), CellStyle.Dim, rw);
        }
        else
        {
            foreach (var d in remotes)
            {
                if (rrow >= y + h - 5) break;
                var dot = d.Online ? "●" : "○";
                buf.WriteText(rx, rrow++, T($" {dot} {d.Name,-18} {d.Ip,-15} {d.Services.Count} svc",
                    $" {dot} {d.Name,-18} {d.Ip,-15} {d.Services.Count} 项"), d.Online ? CellStyle.Green : CellStyle.Dim, rw);
            }
        }
        rrow++;
        if (rrow < y + h - 2)
        {
            buf.WriteText(rx, rrow++, T("Manual Direct Peers (a: add  d: del)", "手动直连对端（a 添加  d 删除）"), CellStyle.Bold, rw);
            if (manuals.Count == 0 && rrow < y + h - 1)
                buf.WriteText(rx, rrow++, T(" (none)", " （无）"), CellStyle.Dim, rw);
            foreach (var ip in manuals)
            {
                if (rrow >= y + h - 1) break;
                bool sel = idx == _selectedIndex;
                if (sel) buf.FillRect(leftW + 1, rrow, rightW - 2, 1, CellStyle.SelectedRow);
                buf.WriteText(rx, rrow++, $" {(sel ? "▸" : " ")} {ip}", sel ? CellStyle.SelectedRow : CellStyle.Default, rw);
                idx++;
            }
        }
    }

    private void DrawSystemSplitView(ScreenBuffer buf, int y, int h)
    {
        int topH = Math.Min(12, Math.Max(8, h / 2));
        int botY = y + topH;
        int botH = h - topH;

        var gws = _engine.GetGatewayInfos();
        buf.DrawBox(0, y, buf.Width, topH, CellStyle.Cyan, CellStyle.Default,
            T("Hot-Reload Gateways & Settings", "热加载网关与设置"));
        int innerW = buf.Width - 4;
        int row = y + 1;

        for (int i = 0; i < gws.Count && row < y + topH - 2; i++)
        {
            var g = gws[i];
            bool sel = i == _selectedIndex;
            if (sel) buf.FillRect(1, row, buf.Width - 2, 1, CellStyle.SelectedRow);
            var status = g.Listening ? $"● {g.Url}" : T("○ idle", "○ 未启动");
            var reg = g.RegisteredInConfig ? T("registered", "已注册") : T("unregistered", "未注册");
            var testBadge = _lastGatewayTests?.FirstOrDefault(t => t.AppId == g.AppId) is { } tr
                ? (tr.Ok ? $" ✓ {tr.LatencyMs}ms" : T(" ✗ fail", " ✗ 失败"))
                : "";
            var line = T(
                $" {(sel ? "▸" : " ")} {g.AppName,-18} {status,-31} [{reg,-12}] sessions={g.ActiveSessions} backends={g.HostedBackends}{testBadge}",
                $" {(sel ? "▸" : " ")} {g.AppName,-18} {status,-31} [{reg}] 会话:{g.ActiveSessions} 后端:{g.HostedBackends}{testBadge}");
            buf.WriteText(2, row++, line, sel ? CellStyle.SelectedRow : g.Listening ? CellStyle.Green : CellStyle.Dim, innerW);
        }

        row++;
        if (row < y + topH - 1)
        {
            var (pStart, pEnd) = _engine.PortRange;
            buf.WriteText(2, row,
                T($"Settings   Ports: {pStart}-{pEnd}  │  CLI [c]: {_engine.CliDisplayMode}  │  Admin Shell [a]: {(_engine.ShellAdmin ? "ON" : "OFF")}  │  Lang [l]: EN",
                  $"设置：端口段 {pStart}-{pEnd}  │  命令行显示[c]：{FormatCliMode(_engine.CliDisplayMode)}  │  管理员终端[a]：{(_engine.ShellAdmin ? "开" : "关")}  │  语言[l]：中文"),
                CellStyle.BoldCyan, innerW);
        }

        var logs = _engine.GetLogs();
        buf.DrawBox(0, botY, buf.Width, botH, CellStyle.Dim, CellStyle.Default, T("Activity Log", "运行日志"));
        int logRow = botY + 1;
        int visibleLogs = Math.Max(1, botH - 2);
        int start = Math.Max(0, logs.Count - visibleLogs);
        for (int i = start; i < logs.Count && logRow < botY + botH - 1; i++)
        {
            var e = logs[i];
            var style = e.Level switch
            {
                "ERR" => CellStyle.Red,
                "WARN" => CellStyle.Yellow,
                "MOUNT" or "GW" or "TEST" => CellStyle.Green,
                _ => CellStyle.Dim
            };
            buf.WriteText(2, logRow++, $"{e.Timestamp:HH:mm:ss} [{e.Level,-5}] {e.Message}", style, innerW);
        }
    }

    private void DrawFooter(ScreenBuffer buf)
    {
        int statusY = buf.Height - 2;
        int keysY = buf.Height - 1;
        buf.FillRect(0, statusY, buf.Width, 1, CellStyle.Default);
        buf.WriteText(1, statusY, _statusMessage, _statusIsError ? CellStyle.BoldRed : CellStyle.Green, buf.Width - 2);

        buf.FillRect(0, keysY, buf.Width, 1, CellStyle.FooterBar);
        var keys = _tab switch
        {
            TuiTab.Mcps => T(
                " ↑↓:Select  ←→/f:Filter  Enter:Mount  a:Add  d:Del  p:Probe  i:Tools  r:Refresh  1-3:Tabs  ?:Help  q:Quit",
                " ↑↓:选择  ←→/f:筛选设备  回车:挂载  a:添加  d:删除  p:检测  i:工具  r:刷新  1-3:切换页  ?:帮助  q:退出"),
            TuiTab.Network => T(
                " ↑↓:Select  n:Connect EasyTier  s:Stop  t:Trust  a:Add Peer  d:Del Peer  r:Refresh  1-3:Tabs  ?:Help  q:Quit",
                " ↑↓:选择  n:连接组网  s:停止  t:信任  a:添加对端  d:删除对端  r:刷新  1-3:切换页  ?:帮助  q:退出"),
            _ => T(
                " g:Register Gateways  t:Self-Test  x:Codex Reload  c:CLI Mode  a:Admin Shell  l:Lang  1-3:Tabs  ?:Help  q:Quit",
                " g:注册热加载  t:自检  x:重载Codex  c:命令行显示  a:管理员终端  l:切换语言  1-3:切换页  ?:帮助  q:退出")
        };
        buf.WriteText(0, keysY, keys, CellStyle.FooterBar, buf.Width);
    }

    private void DrawModal(ScreenBuffer buf)
    {
        int mw = Math.Min(buf.Width - 4, 68);
        int mh = Math.Min(buf.Height - 4, 17);
        int mx = (buf.Width - mw) / 2;
        int my = (buf.Height - mh) / 2;

        buf.DrawBox(mx, my, mw, mh, CellStyle.ModalBorder, CellStyle.ModalBg, _modalTitle);
        int innerW = mw - 4;

        switch (_modal)
        {
            case ModalKind.Help:
                var help = EmcpLang.IsZh
                    ? new[]
                    {
                        "emcp — MCP 共享终端工具",
                        "",
                        "导航：",
                        "  1 / 2 / 3 / Tab   切换页面（MCP 列表 / 组网 / 系统）",
                        "  ↑↓ 或 j/k         上下选择",
                        "  ←→ 或 f           按设备筛选 MCP",
                        "",
                        "操作：",
                        "  回车 / 空格       挂载或取消挂载到 AI 工具",
                        "  a / d             添加或删除 MCP / 直连对端",
                        "  p / i             检测工具 / 查看完整工具列表",
                        "  r / ? / q         刷新 / 帮助 / 退出"
                    }
                    : new[]
                    {
                        "emcp — A TUI for MCP sharing",
                        "",
                        "Navigation:",
                        "  1 / 2 / 3 / Tab   Switch views (MCPs / Network / System)",
                        "  ↑↓ or j/k         Select item",
                        "  ←→ or f           Filter MCPs by device",
                        "",
                        "Actions:",
                        "  Enter / Space     Mount or unmount for AI tools",
                        "  a / d             Add or delete MCP / direct peer",
                        "  p / i             Probe tools / Full tool list",
                        "  r / ? / q         Refresh / Help / Quit"
                    };
                for (int i = 0; i < help.Length && my + 1 + i < my + mh - 1; i++)
                    buf.WriteText(mx + 2, my + 1 + i, help[i], i == 0 ? CellStyle.BoldCyan : CellStyle.ModalBg, innerW);
                break;

            case ModalKind.MountApps:
                var apps = _engine.GetAppSummaries();
                var mounted = _mountLocalRow?.MountedApps ?? _mountRemoteRow?.MountedApps ?? new HashSet<string>();
                buf.WriteText(mx + 2, my + 1, T("Space/Enter: toggle mount    Esc: close", "空格/回车：勾选或取消    Esc：关闭"), CellStyle.Dim, innerW);
                for (int i = 0; i < apps.Count && my + 3 + i < my + mh - 1; i++)
                {
                    var a = apps[i];
                    bool isMounted = mounted.Contains(a.Id);
                    bool sel = i == _modalSelection;
                    if (sel) buf.FillRect(mx + 1, my + 3 + i, mw - 2, 1, CellStyle.ModalSelected);
                    var chk = isMounted ? "[x]" : "[ ]";
                    var tag = a.HasHotReloadGateway ? T("⚡hot-reload", "⚡热加载") : T("config-file", "配置文件");
                    var inst = a.Installed ? T("installed", "已安装") : T("not found", "未安装");
                    var line = $"{chk} {a.Name,-18} ({inst})  {tag}";
                    buf.WriteText(mx + 2, my + 3 + i, line, sel ? CellStyle.ModalSelected : isMounted ? CellStyle.BoldGreen : CellStyle.ModalBg, innerW);
                }
                break;

            case ModalKind.Inspect:
                for (int i = 0; i < mh - 2 && _inspectScroll + i < _inspectLines.Count; i++)
                    buf.WriteText(mx + 2, my + 1 + i, _inspectLines[_inspectScroll + i], CellStyle.ModalBg, innerW);
                break;

            case ModalKind.AddMcp:
            case ModalKind.AddPeer:
            case ModalKind.ConnectNetwork:
                buf.WriteText(mx + 2, my + 1, T("Tab/↑↓: next field   Enter: submit   Esc: cancel", "Tab/↑↓：切换输入框   回车：提交   Esc：取消"), CellStyle.Dim, innerW);
                for (int i = 0; i < _formFields.Count; i++)
                {
                    int fy = my + 3 + i * 2;
                    if (fy + 1 >= my + mh - 1) break;
                    var f = _formFields[i];
                    bool active = i == _formFieldIndex;
                    buf.WriteText(mx + 2, fy, f.Label + ":", active ? CellStyle.BoldCyan : CellStyle.ModalBg, innerW);
                    var display = string.IsNullOrEmpty(f.Value)
                        ? (active ? "▏" + f.Placeholder : f.Placeholder)
                        : (active ? f.Value + "▏" : f.Value);
                    var style = active ? CellStyle.ModalSelected : string.IsNullOrEmpty(f.Value) ? CellStyle.Dim : CellStyle.ModalBg;
                    if (active) buf.FillRect(mx + 2, fy + 1, innerW, 1, CellStyle.ModalSelected);
                    buf.WriteText(mx + 2, fy + 1, display, style, innerW);
                }
                break;
        }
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
        CliDisplayModes.All => T("all", "全部显示"),
        CliDisplayModes.None => T("none", "全部隐藏"),
        _ => T("remote_only", "仅远端")
    };

    private void AdjustScroll(int total, int visible)
    {
        if (total <= 0) { _selectedIndex = 0; _scrollOffset = 0; return; }
        _selectedIndex = Math.Clamp(_selectedIndex, 0, total - 1);
        if (_selectedIndex < _scrollOffset) _scrollOffset = _selectedIndex;
        else if (_selectedIndex >= _scrollOffset + visible) _scrollOffset = _selectedIndex - visible + 1;
    }
}
