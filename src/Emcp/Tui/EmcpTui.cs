using Emcp.Core;
using Emcp.Net;
using McpShare.Model;

namespace Emcp.Tui;

public enum TuiTab
{
    Local = 0,
    Remote = 1,
    Gateways = 2,
    Network = 3,
    Logs = 4
}

/// <summary>
/// emcp — A TUI for MCP sharing.
/// 交互式终端界面，支持独立运行及与 EasyTier-With-Extension 的 mcp-share 插件互通。
/// </summary>
public sealed class EmcpTui
{
    private readonly EmcpEngine _engine;
    private readonly object _uiLock = new();

    private TuiTab _tab = TuiTab.Local;
    private int _selectedIndex;
    private int _scrollOffset;
    private string _statusMessage = "Ready — press ? for help, 1-5 to switch tabs, Enter to mount";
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

    // Input modal fields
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

    public EmcpTui(EmcpEngine engine)
    {
        _engine = engine;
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

        // 进入备用屏幕缓冲区并隐藏光标
        Console.Write("\x1b[?1049h\x1b[?25l");
        try
        {
            while (_running && !ct.IsCancellationRequested)
            {
                int w = Math.Max(40, SafeWindowWidth());
                int h = Math.Max(14, SafeWindowHeight());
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

                // 轮询按键（最多 60ms，兼顾低 CPU 与即时响应）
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
            // 恢复主屏幕与光标
            Console.Write("\x1b[0m\x1b[?25h\x1b[?1049l");
        }
    }

    private static int SafeWindowWidth()
    {
        try { return Console.WindowWidth; } catch { return 100; }
    }

    private static int SafeWindowHeight()
    {
        try { return Console.WindowHeight; } catch { return 30; }
    }

    // ---------------- 按键处理 ----------------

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
                SwitchTab(TuiTab.Local);
                return;
            case ConsoleKey.D2:
                SwitchTab(TuiTab.Remote);
                return;
            case ConsoleKey.D3:
                SwitchTab(TuiTab.Gateways);
                return;
            case ConsoleKey.D4:
                SwitchTab(TuiTab.Network);
                return;
            case ConsoleKey.D5:
                SwitchTab(TuiTab.Logs);
                return;
            case ConsoleKey.Tab:
                int delta = key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1;
                SwitchTab((TuiTab)(((int)_tab + delta + 5) % 5));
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
            case TuiTab.Local:
                await HandleLocalTabKeyAsync(key).ConfigureAwait(false);
                break;
            case TuiTab.Remote:
                await HandleRemoteTabKeyAsync(key).ConfigureAwait(false);
                break;
            case TuiTab.Gateways:
                await HandleGatewayTabKeyAsync(key, ct).ConfigureAwait(false);
                break;
            case TuiTab.Network:
                await HandleNetworkTabKeyAsync(key, ct).ConfigureAwait(false);
                break;
            case TuiTab.Logs:
                HandleLogsTabKey(key);
                break;
        }
    }

    private void SwitchTab(TuiTab next)
    {
        _tab = next;
        _selectedIndex = 0;
        _scrollOffset = 0;
    }

    private void MoveSelection(int delta)
    {
        int count = GetCurrentTabItemCount();
        if (count <= 0) { _selectedIndex = 0; return; }
        _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, count - 1);
    }

    private int GetCurrentTabItemCount() => _tab switch
    {
        TuiTab.Local => _engine.GetLocalRows().Count,
        TuiTab.Remote => BuildRemoteFlatItems().Count,
        TuiTab.Gateways => _engine.GetGatewayInfos().Count,
        TuiTab.Network => _engine.Network.GetNetworksSnapshot().Count + _engine.ManualPeers.Count,
        TuiTab.Logs => _engine.GetLogs().Count,
        _ => 0
    };

    private async Task HandleLocalTabKeyAsync(ConsoleKeyInfo key)
    {
        var rows = _engine.GetLocalRows();
        var sel = _selectedIndex >= 0 && _selectedIndex < rows.Count ? rows[_selectedIndex] : null;

        switch (key.Key)
        {
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                if (sel is not null) OpenMountModal(local: sel);
                break;
            case ConsoleKey.A:
                OpenAddMcpModal();
                break;
            case ConsoleKey.D:
                if (sel is not null)
                {
                    var (ok, msg) = _engine.DeleteLocalMcp(sel.Name);
                    SetStatus(msg, !ok);
                }
                break;
            case ConsoleKey.P:
                if (sel is not null)
                {
                    SetStatus($"Probing {sel.Name}…");
                    _ = _engine.ProbeRowAsync(sel);
                }
                break;
            case ConsoleKey.I:
                if (sel is not null) OpenInspectLocal(sel);
                break;
            case ConsoleKey.C:
                var mode = _engine.CycleCliDisplayMode();
                SetStatus($"CLI display mode: {mode}");
                break;
            case ConsoleKey.R:
                _engine.ReloadAllApps();
                _engine.ProbeMissing();
                await _engine.SyncGatewayAsync().ConfigureAwait(false);
                SetStatus("Refreshed local AI CLI configs and probed MCPs");
                break;
        }
    }

    private async Task HandleRemoteTabKeyAsync(ConsoleKeyInfo key)
    {
        var items = BuildRemoteFlatItems();
        var sel = _selectedIndex >= 0 && _selectedIndex < items.Count ? items[_selectedIndex] : null;

        switch (key.Key)
        {
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                if (sel?.Service is { } svc) OpenMountModal(remote: svc);
                break;
            case ConsoleKey.I:
                if (sel?.Service is { } svc2) OpenInspectRemote(svc2);
                break;
            case ConsoleKey.A:
                OpenAddPeerModal();
                break;
            case ConsoleKey.R:
                SetStatus("Refreshing remote peer catalogs…");
                await _engine.RefreshRemotesAsync().ConfigureAwait(false);
                SetStatus("Remote peer catalogs refreshed");
                break;
        }
    }

    private async Task HandleGatewayTabKeyAsync(ConsoleKeyInfo key, CancellationToken ct)
    {
        switch (key.Key)
        {
            case ConsoleKey.G:
                SetStatus("Registering use-unlisted-tools-here for installed AI CLIs…");
                int n = await _engine.EnsureInstalledGatewaysRegisteredAsync().ConfigureAwait(false);
                SetStatus($"Registered hot-reload gateway for {n} installed CLI(s)");
                break;
            case ConsoleKey.T:
                SetStatus("Running live MCP JSON-RPC self-test on local gateways…");
                _lastGatewayTests = await _engine.TestHotReloadGatewaysAsync(ct).ConfigureAwait(false);
                int passed = _lastGatewayTests.Count(r => r.Ok);
                SetStatus($"Gateway self-test complete: {passed}/{_lastGatewayTests.Count} listening & verified");
                break;
            case ConsoleKey.X:
                bool reloaded = await _engine.TriggerCodexControlReloadAsync(ct).ConfigureAwait(false);
                SetStatus(reloaded
                    ? "Codex control socket reloaded (config/mcpServer/reload)"
                    : "Codex control socket not found (Codex CLI uses use-unlisted-tools-here gateway)", !reloaded);
                break;
            case ConsoleKey.R:
                _engine.ReloadAllApps();
                SetStatus("Reloaded gateway & AI CLI states");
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
                    SetStatus($"Network \"{nets[_selectedIndex].DisplayName}\" trusted = {trusted}");
                }
                break;
            case ConsoleKey.D:
                if (_selectedIndex >= nets.Count && _selectedIndex - nets.Count < manuals.Count)
                {
                    var ip = manuals[_selectedIndex - nets.Count];
                    var (ok, msg) = _engine.RemoveManualPeer(ip);
                    SetStatus(msg, !ok);
                }
                break;
            case ConsoleKey.S:
                var managed = _engine.Network.GetManagedNetworks();
                if (managed.Count > 0)
                {
                    await _engine.Network.StopManagedNetworkAsync(managed[0].Id).ConfigureAwait(false);
                    SetStatus($"Stopped managed EasyTier network \"{managed[0].Config.Name}\"");
                }
                else
                {
                    SetStatus("No managed EasyTier network is currently running", isError: true);
                }
                break;
            case ConsoleKey.R:
                _engine.Network.RefreshSnapshot();
                await _engine.SyncGatewayAsync().ConfigureAwait(false);
                await _engine.RefreshRemotesAsync().ConfigureAwait(false);
                SetStatus("Refreshed virtual interfaces, PortGateway 65000, and peers");
                break;
        }
    }

    private void HandleLogsTabKey(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.C:
                SetStatus($"CLI display mode: {_engine.CycleCliDisplayMode()}");
                break;
            case ConsoleKey.A:
                SetStatus($"Shell Admin mode: {(_engine.ToggleShellAdmin() ? "ON" : "OFF")}");
                break;
            case ConsoleKey.G:
                SetStatus($"Auto-register hot-reload gateways: {(_engine.ToggleAutoRegisterGateways() ? "ON" : "OFF")}");
                break;
        }
    }

    // ---------------- 弹窗处理 ----------------

    private void OpenMountModal(LocalMcpRow? local = null, RemoteServiceView? remote = null)
    {
        _mountLocalRow = local;
        _mountRemoteRow = remote;
        _modalTitle = local is not null ? $"Mount Local: {local.Name}" : $"Mount Remote: {remote?.EntryName}";
        _modalSelection = 0;
        _modal = ModalKind.MountApps;
    }

    private void OpenAddMcpModal()
    {
        _modalTitle = "Add Local MCP Server";
        _formFields =
        [
            ("Name", "", "e.g. my-mcp"),
            ("URL or Command", "", "http://127.0.0.1:8080/mcp  OR  npx -y @org/mcp-server")
        ];
        _formFieldIndex = 0;
        _modal = ModalKind.AddMcp;
    }

    private void OpenAddPeerModal()
    {
        _modalTitle = "Add Direct Peer (EasyTier / LAN IPv4)";
        _formFields =
        [
            ("Peer IPv4", "", "e.g. 10.10.10.2")
        ];
        _formFieldIndex = 0;
        _modal = ModalKind.AddPeer;
    }

    private void OpenConnectNetworkModal()
    {
        _modalTitle = "Connect EasyTier Network (Standalone)";
        _formFields =
        [
            ("Network Name", "", "e.g. my-mcp-net"),
            ("Network Secret", "", "shared secret"),
            ("Peer Node URL", "tcp://public.easytier.top:11010", "tcp://..."),
            ("Static IPv4 (opt)", "", "leave blank for DHCP")
        ];
        _formFieldIndex = 0;
        _modal = ModalKind.ConnectNetwork;
    }

    private void OpenInspectLocal(LocalMcpRow row)
    {
        _modalTitle = $"Inspect: {row.Name}";
        _inspectScroll = 0;
        var lines = new List<string>
        {
            $"Kind       : {row.Kind}",
            $"Service ID : {row.ServiceId}",
            $"Port       : {(row.Port > 0 ? row.Port.ToString() : "-")}",
            $"Published  : {(row.Running ? "Listening" : "Local only")}",
            $"Endpoint   : {row.Definition.Summary()}",
            $"Mounted in : {(row.MountedApps.Count > 0 ? string.Join(", ", row.MountedApps) : "(none)")}",
            ""
        };
        if (row.Probe is { Ok: true } p)
        {
            lines.Add($"Tools ({p.Tools.Count}, {p.LatencyMs}ms):");
            foreach (var t in p.Tools)
            {
                lines.Add($"  • {t.Name}");
                if (!string.IsNullOrWhiteSpace(t.Description))
                    lines.Add($"      {t.Description.Replace('\n', ' ').Trim()}");
            }
        }
        else if (row.Probe is { Ok: false } err)
        {
            lines.Add($"Probe Error: {err.Error}");
        }
        else
        {
            lines.Add("Tools: (not probed yet — press 'p' to probe)");
        }
        _inspectLines = lines;
        _modal = ModalKind.Inspect;
    }

    private void OpenInspectRemote(RemoteServiceView remote)
    {
        _modalTitle = $"Inspect Remote: {remote.Service.Name} @ {remote.DeviceName}";
        _inspectScroll = 0;
        var lines = new List<string>
        {
            $"Device     : {remote.DeviceName} ({remote.DeviceIp})",
            $"Entry Name : {remote.EntryName}",
            $"Kind       : {remote.Service.Kind}",
            $"Endpoint   : http://{remote.DeviceIp}:{remote.Service.Port}{remote.Service.Path}",
            $"Status     : {(remote.Service.Running ? "Running" : remote.Service.Error ?? "Stopped")}",
            $"Mounted in : {(remote.MountedApps.Count > 0 ? string.Join(", ", remote.MountedApps) : "(none)")}",
            ""
        };
        if (remote.Service.Tools is { Count: > 0 } tools)
        {
            lines.Add($"Tools ({tools.Count}):");
            foreach (var t in tools)
            {
                lines.Add($"  • {t.Name}");
                if (!string.IsNullOrWhiteSpace(t.Description))
                    lines.Add($"      {t.Description.Replace('\n', ' ').Trim()}");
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
                    var appId = apps[_modalSelection].Id;
                    if (_mountLocalRow is not null)
                    {
                        var fresh = _engine.GetLocalRows().FirstOrDefault(r => r.ServiceId == _mountLocalRow.ServiceId) ?? _mountLocalRow;
                        var (ok, msg) = _engine.ToggleLocalMount(fresh, appId);
                        _mountLocalRow = _engine.GetLocalRows().FirstOrDefault(r => r.ServiceId == fresh.ServiceId) ?? fresh;
                        SetStatus(msg, !ok);
                    }
                    else if (_mountRemoteRow is not null)
                    {
                        var fresh = _engine.GetRemoteDevices().SelectMany(d => d.Services)
                            .FirstOrDefault(s => s.DeviceId == _mountRemoteRow.DeviceId && s.Service.Id == _mountRemoteRow.Service.Id) ?? _mountRemoteRow;
                        var (ok, msg) = _engine.ToggleRemoteMount(fresh, appId);
                        _mountRemoteRow = _engine.GetRemoteDevices().SelectMany(d => d.Services)
                            .FirstOrDefault(s => s.DeviceId == fresh.DeviceId && s.Service.Id == fresh.Service.Id) ?? fresh;
                        SetStatus(msg, !ok);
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
                SetStatus("Name and URL/Command are required", isError: true);
                return;
            }
            McpDefinition def;
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                def = McpDefinition.ForUrl(target);
            }
            else
            {
                var parts = SplitCommandLine(target);
                def = McpDefinition.ForCommand(parts[0], parts.Skip(1));
            }
            var (ok, msg) = _engine.AddLocalMcp(name, def);
            SetStatus(msg, !ok);
            if (ok) _modal = ModalKind.None;
        }
        else if (_modal == ModalKind.AddPeer)
        {
            var ip = _formFields[0].Value.Trim();
            var (ok, msg) = _engine.AddManualPeer(ip);
            SetStatus(msg, !ok);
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

    // ---------------- 帧渲染 ----------------

    public ScreenBuffer RenderFrame(int width, int height)
    {
        var buf = new ScreenBuffer(width, height);
        DrawHeader(buf);
        DrawTabs(buf);

        int bodyY = 2;
        int bodyH = Math.Max(4, height - 4);
        switch (_tab)
        {
            case TuiTab.Local:
                DrawLocalTab(buf, bodyY, bodyH);
                break;
            case TuiTab.Remote:
                DrawRemoteTab(buf, bodyY, bodyH);
                break;
            case TuiTab.Gateways:
                DrawGatewaysTab(buf, bodyY, bodyH);
                break;
            case TuiTab.Network:
                DrawNetworkTab(buf, bodyY, bodyH);
                break;
            case TuiTab.Logs:
                DrawLogsTab(buf, bodyY, bodyH);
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
        var ipText = ips.Count > 0 ? string.Join(", ", ips) : "local-only";
        var gwBadge = _engine.Network.GatewayListening ? "● GW:65000" : "○ GW:idle";
        var peerCount = _engine.GetRemoteDevices().Count(d => d.Online);

        buf.WriteText(1, 0, "emcp — A TUI for MCP sharing", CellStyle.HeaderBar, buf.Width - 2);
        var right = $" {gwBadge} | {ipText} | Peers:{peerCount} ";
        int rx = Math.Max(32, buf.Width - ScreenBuffer.DisplayWidth(right) - 1);
        buf.WriteText(rx, 0, right, CellStyle.HeaderBar, buf.Width - rx);
    }

    private void DrawTabs(ScreenBuffer buf)
    {
        buf.FillRect(0, 1, buf.Width, 1, CellStyle.Dim);
        var tabs = new[]
        {
            (TuiTab.Local, " 1:Local MCPs "),
            (TuiTab.Remote, " 2:Remote Peers "),
            (TuiTab.Gateways, " 3:Hot-Reload "),
            (TuiTab.Network, " 4:Network "),
            (TuiTab.Logs, " 5:Logs & Config ")
        };
        int x = 1;
        foreach (var (t, label) in tabs)
        {
            var style = t == _tab ? CellStyle.TabActive : CellStyle.TabInactive;
            x += buf.WriteText(x, 1, label, style, buf.Width - x) + 1;
        }
    }

    private void DrawLocalTab(ScreenBuffer buf, int y, int h)
    {
        var rows = _engine.GetLocalRows();
        var apps = _engine.GetAppSummaries();
        int installedCount = apps.Count(a => a.Installed);
        buf.DrawBox(0, y, buf.Width, h, CellStyle.Cyan, CellStyle.Default,
            $"Local MCPs ({rows.Count}) — Installed CLIs: {installedCount}/{apps.Count} — CLI mode: {_engine.CliDisplayMode}");

        int innerY = y + 1;
        int innerW = buf.Width - 2;
        buf.WriteText(2, innerY, FormatLocalHeader(innerW - 2), CellStyle.Bold, innerW - 2);

        int listY = innerY + 1;
        int visible = Math.Max(1, h - 3);
        AdjustScroll(rows.Count, visible);

        if (rows.Count == 0)
        {
            buf.WriteText(3, listY + 1, "No local MCPs detected. Press 'a' to add one, or 'r' to rescan.", CellStyle.Dim, innerW - 4);
            return;
        }

        for (int i = 0; i < visible && _scrollOffset + i < rows.Count; i++)
        {
            int idx = _scrollOffset + i;
            var r = rows[idx];
            bool selected = idx == _selectedIndex;
            if (selected) buf.FillRect(1, listY + i, innerW, 1, CellStyle.SelectedRow);

            var kindTag = r.Kind switch
            {
                ServiceKind.Http => "HTTP ",
                ServiceKind.Stdio => "STDIO",
                ServiceKind.Shell => "SHELL",
                _ => "CLI  "
            };
            var probeStr = r.Kind is ServiceKind.Shell or ServiceKind.Cli
                ? (r.Running ? "ready" : "local")
                : r.Probing ? "probing…"
                : r.Probe is { Ok: true } p ? $"{p.Tools.Count} tools ({p.LatencyMs}ms)"
                : r.Probe is { Ok: false } e ? $"err: {ScreenBuffer.Truncate(e.Error, 18)}"
                : "not probed";
            var portStr = r.Port > 0 ? r.Port.ToString() : "-";
            var appBadges = FormatAppBadges(r.MountedApps);
            var name = r.IsProjectLocal ? r.Name + " (.mcp.json)" : r.Name;

            var line = $"{ScreenBuffer.Truncate(name, 26),-26} {kindTag,-6} {portStr,-6} {ScreenBuffer.Truncate(probeStr, 22),-22} {appBadges}";
            var style = selected ? CellStyle.SelectedRow
                : r.Kind == ServiceKind.Shell ? CellStyle.Yellow
                : r.Probe is { Ok: false } ? CellStyle.Red
                : CellStyle.Default;
            buf.WriteText(2, listY + i, line, style, innerW - 2);
        }
    }

    private static string FormatLocalHeader(int w) =>
        ScreenBuffer.Truncate($"{"NAME",-26} {"KIND",-6} {"PORT",-6} {"TOOLS / STATUS",-22} {"MOUNTED AI CLIs"}", w);

    private static string FormatAppBadges(IReadOnlySet<string> appIds)
    {
        if (appIds.Count == 0) return "-";
        return string.Join(" ", appIds.OrderBy(x => x, StringComparer.Ordinal).Select(id => id switch
        {
            "claude" => "[Claude]",
            "codex" => "[Codex]",
            "antigravity" => "[Agy]",
            "gemini" => "[Gemini]",
            "opencode" => "[OpenCode]",
            "kimi" => "[Kimi]",
            "minimax" => "[MiniMax]",
            "grok" => "[Grok]",
            "dsh" => "[DSH]",
            _ => $"[{id}]"
        }));
    }

    private sealed record RemoteFlatItem(RemoteDeviceView Device, RemoteServiceView? Service);

    private List<RemoteFlatItem> BuildRemoteFlatItems()
    {
        var list = new List<RemoteFlatItem>();
        foreach (var d in _engine.GetRemoteDevices())
        {
            list.Add(new RemoteFlatItem(d, null));
            foreach (var s in d.Services) list.Add(new RemoteFlatItem(d, s));
        }
        return list;
    }

    private void DrawRemoteTab(ScreenBuffer buf, int y, int h)
    {
        var devices = _engine.GetRemoteDevices();
        var items = BuildRemoteFlatItems();
        buf.DrawBox(0, y, buf.Width, h, CellStyle.Cyan, CellStyle.Default,
            $"Remote Peers ({devices.Count}) — Interoperable with EasyTier-With-Extension mcp-share");

        int innerW = buf.Width - 2;
        int listY = y + 1;
        int visible = Math.Max(1, h - 2);
        AdjustScroll(items.Count, visible);

        if (items.Count == 0)
        {
            buf.WriteText(3, listY + 1, "No remote peers discovered yet.", CellStyle.Dim, innerW - 4);
            buf.WriteText(3, listY + 2, "Tip: Connect an EasyTier network in [4:Network] or press 'a' to add a peer IP directly.", CellStyle.Dim, innerW - 4);
            return;
        }

        for (int i = 0; i < visible && _scrollOffset + i < items.Count; i++)
        {
            int idx = _scrollOffset + i;
            var item = items[idx];
            bool selected = idx == _selectedIndex;
            if (selected) buf.FillRect(1, listY + i, innerW, 1, CellStyle.SelectedRow);

            if (item.Service is null)
            {
                var d = item.Device;
                var dot = d.Online ? "●" : "○";
                var info = $"{dot} {d.Name} ({d.Ip}) [{d.Os}] — {d.State}" + (d.Error is not null ? $" ({d.Error})" : $" — {d.Services.Count} service(s)");
                var style = selected ? CellStyle.SelectedRow : d.Online ? CellStyle.BoldGreen : CellStyle.Dim;
                buf.WriteText(2, listY + i, info, style, innerW - 2);
            }
            else
            {
                var s = item.Service;
                var tools = s.Service.ToolCount is { } tc ? $"{tc} tools" : "-";
                var line = $"   ├─ {ScreenBuffer.Truncate(s.Service.Name, 24),-24} {s.Service.Kind.ToUpperInvariant(),-6} :{s.Service.Port,-6} {tools,-10} {FormatAppBadges(s.MountedApps)}";
                var style = selected ? CellStyle.SelectedRow : CellStyle.Default;
                buf.WriteText(2, listY + i, line, style, innerW - 2);
            }
        }
    }

    private void DrawGatewaysTab(ScreenBuffer buf, int y, int h)
    {
        var gws = _engine.GetGatewayInfos();
        buf.DrawBox(0, y, buf.Width, h, CellStyle.Cyan, CellStyle.Default,
            "CLI Hot-Reload Gateways (use-unlisted-tools-here) — Zero-Restart Dynamic MCP");

        int innerW = buf.Width - 2;
        int row = y + 1;
        buf.WriteText(2, row++, "CLI vs Desktop difference: Claude Code CLI & Codex CLI cache tools at startup; emcp runs local", CellStyle.Dim, innerW - 2);
        buf.WriteText(2, row++, "loopback gateways (compat meta-tools + notifications/tools/list_changed) + dual-write configs.", CellStyle.Dim, innerW - 2);
        row++;

        for (int i = 0; i < gws.Count && row + 2 < y + h - 1; i++)
        {
            var g = gws[i];
            bool selected = i == _selectedIndex;
            if (selected) buf.FillRect(1, row, innerW, 1, CellStyle.SelectedRow);

            var status = g.Listening ? $"● LISTENING {g.Url}" : "○ IDLE (not started)";
            var reg = g.RegisteredInConfig ? "registered" : "not registered";
            var sock = g.AppId == "codex" ? (g.ControlSocketPresent ? " | control-sock:YES" : " | control-sock:no") : "";
            var line1 = $"{g.AppName,-18} {status,-34} [{reg}] sessions={g.ActiveSessions} backends={g.HostedBackends}{sock}";
            buf.WriteText(2, row++, line1, selected ? CellStyle.SelectedRow : g.Listening ? CellStyle.BoldGreen : CellStyle.Dim, innerW - 2);
            buf.WriteText(4, row++, $"Strategy: {g.ModeDescription}", CellStyle.Dim, innerW - 4);
            if (g.BackendNames.Count > 0 && row < y + h - 1)
                buf.WriteText(4, row++, $"Dynamic backends: {string.Join(", ", g.BackendNames)}", CellStyle.Yellow, innerW - 4);
            row++;
        }

        if (_lastGatewayTests is { Count: > 0 } tests && row < y + h - 2)
        {
            buf.WriteText(2, row++, "Latest Live JSON-RPC Self-Test:", CellStyle.BoldCyan, innerW - 2);
            foreach (var t in tests)
            {
                if (row >= y + h - 1) break;
                var icon = t.Ok ? "✓" : "✗";
                buf.WriteText(4, row++, $"{icon} {t.AppName,-18} {t.Detail}", t.Ok ? CellStyle.Green : CellStyle.Yellow, innerW - 4);
            }
        }
    }

    private void DrawNetworkTab(ScreenBuffer buf, int y, int h)
    {
        var nets = _engine.Network.GetNetworksSnapshot();
        var manuals = _engine.ManualPeers;
        var managed = _engine.Network.GetManagedNetworks();
        buf.DrawBox(0, y, buf.Width, h, CellStyle.Cyan, CellStyle.Default,
            "EasyTier Network & Unified Port 65000 Interop");

        int innerW = buf.Width - 2;
        int row = y + 1;
        var coreStatus = _engine.Network.EasyTierCorePath is not null ? "found" : "not found (install easytier-core)";
        var cliStatus = _engine.Network.EasyTierCliPath is not null ? "found" : "not found";
        var gwStatus = _engine.Network.GatewayListening
            ? $"Listening TCP/UDP {_engine.Network.GatewayPort} on {string.Join(", ", _engine.Network.ListeningAddresses)}"
            : "Idle (no virtual IP or port 65000 held by EasyTier-With-Extension)";

        buf.WriteText(2, row++, $"PortGateway 65000 : {gwStatus}", _engine.Network.GatewayListening ? CellStyle.Green : CellStyle.Yellow, innerW - 2);
        buf.WriteText(2, row++, $"easytier-core     : {coreStatus}   |   easytier-cli: {cliStatus}", CellStyle.Dim, innerW - 2);
        if (managed.Count > 0)
        {
            var m = managed[0];
            buf.WriteText(2, row++, $"Managed Core      : {m.Config.Name} (PID {m.Pid}, {(m.Running ? "running" : "exited")})", CellStyle.BoldCyan, innerW - 2);
        }
        row++;

        buf.WriteText(2, row++, "Virtual Interfaces (press 't' to toggle Trust):", CellStyle.Bold, innerW - 2);
        int idx = 0;
        if (nets.Count == 0)
        {
            buf.WriteText(4, row++, "(no EasyTier/TUN virtual interface detected — press 'n' to connect or 'a' to add peer IP)", CellStyle.Dim, innerW - 4);
        }
        else
        {
            foreach (var n in nets)
            {
                if (row >= y + h - 3) break;
                bool selected = idx == _selectedIndex;
                if (selected) buf.FillRect(1, row, innerW, 1, CellStyle.SelectedRow);
                var trust = n.Trusted ? "TRUSTED" : "UNTRUSTED";
                buf.WriteText(4, row++, $"{n.DisplayName,-18} {n.Ipv4,-18} [{trust}]  {n.NetworkName}", selected ? CellStyle.SelectedRow : n.Trusted ? CellStyle.Green : CellStyle.Yellow, innerW - 4);
                idx++;
            }
        }

        row++;
        if (row < y + h - 2)
        {
            buf.WriteText(2, row++, "Manual Direct Peers (press 'a' to add, 'd' to remove):", CellStyle.Bold, innerW - 2);
            if (manuals.Count == 0 && row < y + h - 1)
            {
                buf.WriteText(4, row++, "(none)", CellStyle.Dim, innerW - 4);
            }
            foreach (var ip in manuals)
            {
                if (row >= y + h - 1) break;
                bool selected = idx == _selectedIndex;
                if (selected) buf.FillRect(1, row, innerW, 1, CellStyle.SelectedRow);
                buf.WriteText(4, row++, $"• {ip} (port 65000 gateway / direct fallback)", selected ? CellStyle.SelectedRow : CellStyle.Default, innerW - 4);
                idx++;
            }
        }
    }

    private void DrawLogsTab(ScreenBuffer buf, int y, int h)
    {
        var logs = _engine.GetLogs();
        var (pStart, pEnd) = _engine.PortRange;
        buf.DrawBox(0, y, buf.Width, h, CellStyle.Cyan, CellStyle.Default,
            $"Logs & Settings — Data: {_engine.DataDirectory}");

        int innerW = buf.Width - 2;
        int row = y + 1;
        buf.WriteText(2, row++,
            $"Ports: {pStart}-{pEnd} | CLI Display [c]: {_engine.CliDisplayMode} | Shell Admin [a]: {(_engine.ShellAdmin ? "ON" : "OFF")} | Auto-Gateways [g]: {(_engine.AutoRegisterGateways ? "ON" : "OFF")}",
            CellStyle.BoldCyan, innerW - 2);
        row++;

        int visible = Math.Max(1, y + h - 1 - row);
        int start = Math.Max(0, logs.Count - visible);
        for (int i = start; i < logs.Count && row < y + h - 1; i++)
        {
            var e = logs[i];
            var style = e.Level switch
            {
                "ERR" => CellStyle.Red,
                "WARN" => CellStyle.Yellow,
                "MOUNT" or "GW" or "TEST" => CellStyle.Green,
                _ => CellStyle.Dim
            };
            buf.WriteText(2, row++, $"{e.Timestamp:HH:mm:ss} [{e.Level,-7}] {e.Message}", style, innerW - 2);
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
            TuiTab.Local => " ↑↓/jk:Move  Enter:Mount  a:Add  d:Del  p:Probe  i:Inspect  c:CLIs  r:Refresh  1-5:Tabs  ?:Help  q:Quit",
            TuiTab.Remote => " ↑↓/jk:Move  Enter:Mount  i:Inspect  a:Add Peer  r:Refresh  1-5:Tabs  ?:Help  q:Quit",
            TuiTab.Gateways => " ↑↓/jk:Move  g:Register Gateways  t:Self-Test  x:Codex Reload  r:Refresh  1-5:Tabs  ?:Help  q:Quit",
            TuiTab.Network => " ↑↓/jk:Move  n:Connect EasyTier  s:Stop  t:Trust  a:Add Peer  d:Del Peer  r:Refresh  ?:Help  q:Quit",
            _ => " c:CLI Display  a:Shell Admin  g:Auto-Gateways  1-5:Tabs  ?:Help  q:Quit"
        };
        buf.WriteText(0, keysY, keys, CellStyle.FooterBar, buf.Width);
    }

    private void DrawModal(ScreenBuffer buf)
    {
        int mw = Math.Min(buf.Width - 4, 72);
        int mh = Math.Min(buf.Height - 4, 18);
        int mx = (buf.Width - mw) / 2;
        int my = (buf.Height - mh) / 2;

        buf.DrawBox(mx, my, mw, mh, CellStyle.ModalBorder, CellStyle.ModalBg, _modalTitle);
        int innerW = mw - 4;

        switch (_modal)
        {
            case ModalKind.Help:
                var help = new[]
                {
                    "emcp — A TUI for MCP sharing (Standalone & EasyTier-With-Extension Interop)",
                    "",
                    "Global Keys:",
                    "  1-5 / Tab    Switch tabs (Local / Remote / Hot-Reload / Network / Logs)",
                    "  ↑↓ or j/k    Navigate rows",
                    "  ?            Toggle this help",
                    "  q / Ctrl+C   Quit",
                    "",
                    "Hot-Reload Gateways:",
                    "  Claude Code CLI, Codex CLI, and Antigravity CLI get a local loopback",
                    "  'use-unlisted-tools-here' MCP gateway + dual-write native config.",
                    "",
                    "Press Esc or Enter to close."
                };
                for (int i = 0; i < help.Length && my + 1 + i < my + mh - 1; i++)
                    buf.WriteText(mx + 2, my + 1 + i, help[i], i == 0 ? CellStyle.BoldCyan : CellStyle.ModalBg, innerW);
                break;

            case ModalKind.MountApps:
                var apps = _engine.GetAppSummaries();
                var mounted = _mountLocalRow?.MountedApps ?? _mountRemoteRow?.MountedApps ?? new HashSet<string>();
                buf.WriteText(mx + 2, my + 1, "Space/Enter: toggle mount (hot-reload where supported)  Esc: close", CellStyle.Dim, innerW);
                for (int i = 0; i < apps.Count && my + 3 + i < my + mh - 1; i++)
                {
                    var a = apps[i];
                    bool isMounted = mounted.Contains(a.Id);
                    bool sel = i == _modalSelection;
                    if (sel) buf.FillRect(mx + 1, my + 3 + i, mw - 2, 1, CellStyle.ModalSelected);
                    var chk = isMounted ? "[x]" : "[ ]";
                    var tag = a.HasHotReloadGateway ? "⚡hot-reload" : "config-file";
                    var inst = a.Installed ? "installed" : "not found";
                    var line = $"{chk} {a.Name,-18} ({inst,-9}) {tag}";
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
                buf.WriteText(mx + 2, my + 1, "Tab/↑↓: switch field   Enter: next/submit   Esc: cancel", CellStyle.Dim, innerW);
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

    private void AdjustScroll(int total, int visible)
    {
        if (total <= 0) { _selectedIndex = 0; _scrollOffset = 0; return; }
        _selectedIndex = Math.Clamp(_selectedIndex, 0, total - 1);
        if (_selectedIndex < _scrollOffset) _scrollOffset = _selectedIndex;
        else if (_selectedIndex >= _scrollOffset + visible) _scrollOffset = _selectedIndex - visible + 1;
    }
}
