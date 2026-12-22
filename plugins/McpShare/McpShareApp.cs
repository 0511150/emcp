using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using McpShare.Apps;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare;

/// <summary>某个 AI 应用的读取结果。</summary>
internal sealed record AppState(IReadOnlyList<AppMcpEntry> Entries, string? Error, bool Installed);

/// <summary>其他设备（运行本插件）的目录。</summary>
internal sealed class RemoteDevice
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public string NetworkId { get; set; } = string.Empty;
    public string NetworkName { get; set; } = string.Empty;
    /// <summary>对方插件的目录协议版本（发现服务 meta.v）；与本机不同时不能共享。</summary>
    public int Version { get; set; }
    public int Rev { get; set; } = -1;
    public CatalogDocument? Catalog { get; set; }
    public string? Error { get; set; }
    public bool Online { get; set; }
}

/// <summary>本机列表的一行：按名称合并各应用里的同名 MCP，以及本插件添加的服务。</summary>
internal sealed record LocalRow(string Name, McpDefinition Definition, IReadOnlySet<string> Apps, bool Conflict, LocalService? Service);

/// <summary>
/// 插件主体：读取各 AI 应用的 MCP、在组网里提供本机服务、读取组网内其他设备的目录、把组网服务（直连地址）写入应用。网关回调（<see cref="IGatewayHost"/>）也在这里。
/// </summary>
internal sealed partial class McpShareApp : IGatewayHost, IAsyncDisposable
{
    public const string MenuId = "main";

    private readonly object _lock = new();
    private readonly SemaphoreSlim _uiGate = new(1, 1);
    private readonly RefreshQueue _remoteRefresh = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly PluginHost _host;
    private bool _iconsUploaded;
    private readonly JsonFileStore _files;
    private readonly Settings _settings;
    private readonly string _deviceId;
    private readonly IReadOnlyList<IAppAdapter> _adapters;
    private readonly Dictionary<string, AppState> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteDevice> _remotes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpProbeResult> _probes = new(StringComparer.Ordinal);
    /// <summary>正在读取工具的行（值为读取任务，读完时完成）。</summary>
    private readonly ConcurrentDictionary<string, Task> _probing = new(StringComparer.Ordinal);
    /// <summary>读取工具时所用定义的指纹：定义变了才重新读取，其余只在手动刷新时读取。</summary>
    private readonly ConcurrentDictionary<string, string> _probeFp = new(StringComparer.Ordinal);
    /// <summary>同时读取工具的数量上限（启动时 stdio MCP 各要启动一个进程）。</summary>
    private readonly SemaphoreSlim _probeGate = new(3, 3);
    private int _metaDirty;
    private readonly Gateway _gateway;
    private readonly AntigravityMcpGateway _antigravityGateway = new("antigravity", compatTools: false, endpointPath: AntigravityMcpGateway.EndpointPath);
    private readonly AntigravityMcpGateway _codexGateway = new("codex", compatTools: true, endpointPath: AntigravityMcpGateway.CodexEndpointPath);
    private readonly LocalMcpGatewayHost _hotReloadHost;
    private readonly object _antigravityConfigLock = new();
    private readonly object _codexConfigLock = new();
    private readonly CancellationTokenSource _cts = new();
    private AppConfigWatcher? _watcher;
    private List<CliInfo> _clis = [];
    private bool _cliScanning;
    /// <summary>命令行工具至少检测完成过一次（之前不按检测结果过滤）。</summary>
    private bool _clisScanned;
    private List<HostNetworkStatus> _networks = [];
    private List<ServicePeerInfo> _servicePeers = [];
    private readonly Dictionary<string, List<HostPeerInfo>> _peers = new(StringComparer.Ordinal);
    private int _rev;
    private int _dirty = 1;

    public McpShareApp(PluginLaunchArgs launch)
    {
        _files = new JsonFileStore(launch.DataDirectory, _lock, McpJson.Indented);
        _settings = _files.Load<Settings>("settings.json") ?? new Settings();
        _settings.Normalize();
        _deviceId = LoadOrCreateDeviceId();
        _adapters = AppAdapters.CreateAll(AppEnvironment.Current());
        _hotReloadHost = new LocalMcpGatewayHost(_antigravityGateway, _codexGateway);
        _gateway = new Gateway(this, deferCatalog: true);
        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                lock (_lock) _networks = ev.Networks;
                Quietly.Fire(SyncGatewayAsync);
                // 信任的网络变化时组网设备随之出现 / 消失
                Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                MarkDirty();
                return Task.CompletedTask;
            },
            PeersUpdated = ev =>
            {
                lock (_lock) _peers[ev.NetworkId] = ev.Peers;
                return Task.CompletedTask;
            },
            DiscoveryUpdated = ev =>
            {
                lock (_lock) _servicePeers = ev.ServicePeers;
                Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: true));
                return Task.CompletedTask;
            },
            PageOpened = ev =>
            {
                if (ev.MenuId != MenuId) return Task.CompletedTask;
                Quietly.Fire(async () =>
                {
                    await RefreshValuesAsync(force: true);
                    await RefreshRemotesAsync(onlyChanged: false);
                });
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MenuId, HandleUiActionAsync)
        });
    }

    public async Task RunAsync()
    {
        await _host.ConnectAsync();
        // 应用图标上传一次，勾选列头用 asset: 引用；主程序不支持资源时直接发 base64
        _iconsUploaded = await _host.PutAssetsAsync(_adapters.Select(a => (Id: AppIcons.AssetId(a.Id), Data: AppIcons.Png(a.Id)))
            .Where(x => x.Data is not null).Select(x => (x.Id, x.Data!)));
        List<HostNetworkStatus> networks = await _host.GetNetworksAsync();
        lock (_lock) _networks = networks;

        InitializeLocalMcpGateways();
        foreach (var a in _adapters) ReloadApp(a.Id);
        ApplyAutoApproveOnce();
        _watcher = new AppConfigWatcher(_adapters, id =>
        {
            ReloadApp(id);
            MarkDirty();
        });
        EnsurePortsInRange();
        ReconcileServices();

        await RebuildSchemaAsync();
        // 启动后立即在后台为已安装的 Antigravity / Codex 注册 use-unlisted-tools-here，不阻塞页面与发现初始化
        Quietly.Fire(EnsureInstalledGatewaysRegisteredAsync);
        // 主程序有统一端口网关时目录经网关（65000 属于主程序），旧主程序上插件自己监听 65000；先登记网关再登记发现
        await _gateway.StartCatalogAsync(_host.SupportsGateway ? _host : null);
        await SyncGatewayAsync();
        await _host.RegisterDiscoveryAsync(CatalogProtocol.Port, DiscoveryMeta());
        List<ServicePeerInfo> peers = await _host.GetServicePeersAsync();
        lock (_lock) _servicePeers = peers;
        await LoadPeersAsync();

        Quietly.Fire(ScanClisAsync);
        Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
        ProbeMissing();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _ = Task.Run(async () =>
        {
            long tick = 0;
            var lastTickUtc = DateTime.UtcNow;
            try
            {
                while (await timer.WaitForNextTickAsync())
                {
                    tick++;
                    var nowUtc = DateTime.UtcNow;
                    bool resumed = nowUtc - lastTickUtc > TimeSpan.FromSeconds(20);
                    lastTickUtc = nowUtc;
                    if (resumed)
                    {
                        // 系统刚从休眠/睡眠唤醒：立刻重检直连、刷新临期令牌并全量刷新对端状态
                        _gateway.RecheckDirect();
                        Quietly.Fire(RefreshExpiringTokensAsync);
                        Quietly.Fire(LoadPeersAsync);
                        Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                    }
                    else
                    {
                        if (tick % 15 == 0) Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                        if (tick % 60 == 0)
                        {
                            _gateway.RecheckDirect();
                            Quietly.Fire(RefreshExpiringTokensAsync);
                            Quietly.Fire(LoadPeersAsync);
                        }
                    }
                    if (tick % 3 == 0) MarkDirty(); // 会话数等实时状态
                    if (Interlocked.Exchange(ref _metaDirty, 0) == 1)
                    {
                        // 工具读取完成后通知其他设备重新读取目录（合并成每秒最多一次）
                        Interlocked.Increment(ref _rev);
                        Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
                    }
                    if (Interlocked.Exchange(ref _dirty, 0) == 1) await Quietly.RunAsync(() => RefreshValuesAsync(force: false));
                }
            }
            catch (ObjectDisposedException)
            {
            }
        });

        await _host.Exited;
        timer.Dispose();
    }

    private void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    private Task NotifyAsync(string text, string severity = UiNotifySeverities.Info) => Quietly.RunAsync(() => _host.NotifyAsync(text, severity));

    private void SaveSettings()
    {
        _files.Save("settings.json", _settings);
        Interlocked.Increment(ref _rev);
        Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
        MarkDirty();
    }

    private object DiscoveryMeta() => new { v = CatalogProtocol.Version, id = _deviceId, rev = Volatile.Read(ref _rev) };

    private string LoadOrCreateDeviceId()
    {
        var identity = _files.Load<DeviceIdentity>("identity.json");
        if (identity is not null && CatalogProtocol.IsValidDeviceId(identity.DeviceId)) return identity.DeviceId;
        identity = new DeviceIdentity { DeviceId = Guid.NewGuid().ToString("N") };
        _files.Save("identity.json", identity);
        return identity.DeviceId;
    }

    private sealed class DeviceIdentity
    {
        public string DeviceId { get; set; } = string.Empty;
    }

    private string SelfName
    {
        get { lock (_lock) return HostNetworks.LocalName(_networks); }
    }

    private async Task LoadPeersAsync()
    {
        try
        {
            var peers = await _host.Ipc.SendRequestAsync<List<HostPeerInfo>>(IpcMethods.HostGetPeers, new GetPeersParams()) ?? [];
            lock (_lock)
            {
                _peers.Clear();
                foreach (var g in peers.GroupBy(p => p.NetworkId)) _peers[g.Key] = g.ToList();
            }
        }
        catch
        {
        }
    }

    // ---------------- 本机 AI 应用 ----------------

    /// <summary>
    /// 升级到 1.8.0 后第一次启动：把本插件之前写进各应用的条目按原定义重写一次，补上工具自动审批（见 <see cref="IAppAdapter.Upsert"/>）。
    /// 写入的内容指纹不变，应用里已被删除的条目不重新写入。
    /// </summary>
    private void ApplyAutoApproveOnce()
    {
        List<AppBinding> bindings;
        lock (_lock)
        {
            if (_settings.AutoApproveApplied) return;
            bindings = [.. _settings.Bindings];
        }
        foreach (var b in bindings)
        {
            var adapter = _adapters.FirstOrDefault(a => a.Id == b.AppId);
            if (adapter is null or AntigravityAdapter or CodexAdapter) continue;
            AppState? st;
            lock (_lock) _apps.TryGetValue(b.AppId, out st);
            if (st?.Entries.FirstOrDefault(e => e.Name == b.EntryName) is not { } entry) continue;
            try
            {
                adapter.Upsert(b.EntryName, entry.Definition);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                // 配置文件暂时不可写：下次启动不再重试，用户重新勾选即可
            }
        }
        lock (_lock) _settings.AutoApproveApplied = true;
        SaveSettings();
        foreach (var a in _adapters) ReloadApp(a.Id);
    }

    private void InitializeLocalMcpGateways()
    {
        _antigravityGateway.BackendsPruned += pruned => OnGatewayBackendsPruned("antigravity", pruned);
        _codexGateway.BackendsPruned += pruned => OnGatewayBackendsPruned("codex", pruned);
        InitializeAntigravityGateway();
        InitializeCodexGateway();
    }

    private void OnGatewayBackendsPruned(string appId, IReadOnlyList<string> pruned)
    {
        if (pruned.Count == 0) return;
        bool changed = false;
        lock (_lock)
        {
            var backends = appId == "antigravity" ? _settings.AntigravityBackends : _settings.CodexBackends;
            var timestamps = appId == "antigravity" ? _settings.AntigravityBackendTimestamps : _settings.CodexBackendTimestamps;
            foreach (var name in pruned)
            {
                changed |= backends.Remove(name);
                changed |= timestamps.Remove(name);
            }
        }
        if (changed) SaveSettings();
    }

    private void InitializeAntigravityGateway()
    {
        Dictionary<string, McpDefinition> backends;
        Dictionary<string, DateTimeOffset> timestamps;
        int preferredPort;
        lock (_lock)
        {
            backends = new Dictionary<string, McpDefinition>(_settings.AntigravityBackends, StringComparer.Ordinal);
            timestamps = new Dictionary<string, DateTimeOffset>(_settings.AntigravityBackendTimestamps, StringComparer.Ordinal);
            preferredPort = _settings.AntigravityGatewayPort;
        }
        _antigravityGateway.LoadBackends(backends, timestamps);

        var agy = _adapters.OfType<AntigravityAdapter>().FirstOrDefault();
        if (agy is null) return;

        bool alreadyConfigured = false;
        HashSet<string>? existingNative = null;
        lock (_antigravityConfigLock)
        {
            try
            {
                var nativeEntries = agy.Read();
                alreadyConfigured = nativeEntries.Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
                existingNative = nativeEntries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            }
            catch (InvalidDataException)
            {
            }

            // 兼容旧版只写网关未双写原生配置的条目：启动时补齐到原生配置，确保会话切换清理网关后正式工具仍在
            if (existingNative is not null && backends.Count > 0)
            {
                foreach (var (name, def) in backends)
                {
                    if (AntigravityMcpGateway.IsGatewayServerName(name) || existingNative.Contains(name)) continue;
                    try { agy.Upsert(name, def); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                }
            }
        }

        if (!agy.IsInstalled() && backends.Count == 0 && !alreadyConfigured) return;

        EnsureAntigravityGatewayStarted(preferredPort);
    }

    private void InitializeCodexGateway()
    {
        Dictionary<string, McpDefinition> backends;
        Dictionary<string, DateTimeOffset> timestamps;
        int preferredPort;
        lock (_lock)
        {
            backends = new Dictionary<string, McpDefinition>(_settings.CodexBackends, StringComparer.Ordinal);
            timestamps = new Dictionary<string, DateTimeOffset>(_settings.CodexBackendTimestamps, StringComparer.Ordinal);
            preferredPort = _settings.CodexGatewayPort;
        }
        _codexGateway.LoadBackends(backends, timestamps);

        var codex = _adapters.OfType<CodexAdapter>().FirstOrDefault();
        if (codex is null) return;

        bool alreadyConfigured = false;
        HashSet<string>? existingNative = null;
        lock (_codexConfigLock)
        {
            try
            {
                var nativeEntries = codex.Read();
                alreadyConfigured = nativeEntries.Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
                existingNative = nativeEntries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            }
            catch (InvalidDataException)
            {
            }

            // 兼容旧版只写网关未双写原生配置的条目：启动时补齐到原生 config.toml，确保会话切换清理网关后正式工具仍在
            if (existingNative is not null && backends.Count > 0)
            {
                foreach (var (name, def) in backends)
                {
                    if (AntigravityMcpGateway.IsGatewayServerName(name) || existingNative.Contains(name)) continue;
                    try { codex.Upsert(name, def); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                }
            }
        }

        if (!codex.IsInstalled() && backends.Count == 0 && !alreadyConfigured) return;

        EnsureCodexGatewayStarted(preferredPort);
    }

    /// <summary>
    /// 插件安装/启动或手动刷新时，自动为本机已安装的 Antigravity 与 Codex 注册 <c>use-unlisted-tools-here</c>，
    /// 使已有会话在首次勾选 MCP 时即可直接热加载；未安装的应用不创建多余配置。
    /// </summary>
    private async Task EnsureInstalledGatewaysRegisteredAsync()
    {
        bool newlyRegistered = false;
        bool codexUpdated = false;
        CodexAdapter? codexAdapter = null;

        await Task.Run(() =>
        {
            if (_cts.IsCancellationRequested) return;

            var agy = _adapters.OfType<AntigravityAdapter>().FirstOrDefault();
            if (agy is not null)
            {
                var (updated, added) = EnsureAntigravityRegisteredCore(agy);
                newlyRegistered |= added;
                if (updated) ReloadApp(agy.Id);
            }

            var codex = _adapters.OfType<CodexAdapter>().FirstOrDefault();
            if (codex is not null)
            {
                var (updated, added) = EnsureCodexRegisteredCore(codex);
                newlyRegistered |= added;
                codexUpdated = updated;
                codexAdapter = codex;
                if (updated) ReloadApp(codex.Id);
            }
        }, _cts.Token).ConfigureAwait(false);

        if (codexUpdated && codexAdapter is not null)
        {
            Quietly.Fire(() => codexAdapter.TryReloadControlSocketAsync(_cts.Token));
        }

        if (newlyRegistered)
        {
            bool showHint = false;
            lock (_lock)
            {
                if (!_settings.GatewayHintShown)
                {
                    _settings.GatewayHintShown = true;
                    showHint = true;
                }
            }
            if (showHint)
            {
                SaveSettings();
                await ShowGatewayHintOnceAsync().ConfigureAwait(false);
            }
        }
    }

    private (bool Updated, bool NewlyRegistered) EnsureAntigravityRegisteredCore(AntigravityAdapter agy)
    {
        bool hasBackends;
        lock (_lock) hasBackends = _settings.AntigravityBackends.Count > 0;

        bool wasConfigured = false;
        lock (_antigravityConfigLock)
        {
            try
            {
                wasConfigured = agy.Read().Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
            }
            catch (InvalidDataException)
            {
            }
        }

        if (!agy.IsInstalled() && !hasBackends && !wasConfigured) return (false, false);
        if (!EnsureAntigravityGatewayStarted()) return (false, false);

        string targetUrl = _antigravityGateway.Url;
        lock (_antigravityConfigLock)
        {
            bool hasLegacy = false;
            bool exactMatch = false;
            try
            {
                var entries = agy.Read();
                wasConfigured = entries.Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
                hasLegacy = entries.Any(e => string.Equals(e.Name, AntigravityMcpGateway.LegacyServerName, StringComparison.Ordinal));
                exactMatch = entries.Any(e =>
                    string.Equals(e.Name, AntigravityMcpGateway.ServerName, StringComparison.Ordinal)
                    && e.Definition.IsRemote
                    && string.Equals(e.Definition.Url, targetUrl, StringComparison.Ordinal));
            }
            catch (InvalidDataException)
            {
            }

            if (exactMatch && !hasLegacy) return (false, false);

            try
            {
                agy.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, targetUrl);
                return (true, !wasConfigured);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return (false, false);
            }
        }
    }

    private (bool Updated, bool NewlyRegistered) EnsureCodexRegisteredCore(CodexAdapter codex)
    {
        bool hasBackends;
        lock (_lock) hasBackends = _settings.CodexBackends.Count > 0;

        bool wasConfigured = false;
        lock (_codexConfigLock)
        {
            try
            {
                wasConfigured = codex.Read().Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
            }
            catch (InvalidDataException)
            {
            }
        }

        if (!codex.IsInstalled() && !hasBackends && !wasConfigured) return (false, false);
        if (!EnsureCodexGatewayStarted()) return (false, false);

        string targetUrl = _codexGateway.Url;
        lock (_codexConfigLock)
        {
            bool hasLegacy = false;
            bool exactMatch = false;
            try
            {
                var entries = codex.Read();
                wasConfigured = entries.Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
                hasLegacy = entries.Any(e => string.Equals(e.Name, AntigravityMcpGateway.LegacyServerName, StringComparison.Ordinal));
                exactMatch = entries.Any(e =>
                    string.Equals(e.Name, AntigravityMcpGateway.ServerName, StringComparison.Ordinal)
                    && e.Definition.IsRemote
                    && string.Equals(e.Definition.Url, targetUrl, StringComparison.Ordinal));
            }
            catch (InvalidDataException)
            {
            }

            if (exactMatch && !hasLegacy) return (false, false);

            try
            {
                codex.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, targetUrl);
                return (true, !wasConfigured);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return (false, false);
            }
        }
    }

    /// <summary>端口段内锁定给本机热加载网关的端口（默认 65001，跳过 65000 目录端口）。须持有 _lock。</summary>
    private int LockedHotReloadPortLocked()
    {
        for (int p = _settings.PortStart; p <= _settings.PortEnd; p++)
        {
            if (p != CatalogProtocol.Port) return p;
        }
        return CatalogProtocol.DefaultFirstServicePort;
    }

    /// <summary>该端口是否已保留给本机热加载网关（默认锁定 65001；组网 MCP 服务从其余端口分配）。须持有 _lock。</summary>
    private bool IsReservedHotReloadPortLocked(int port)
    {
        if (port <= 0) return false;
        int activePort = _hotReloadHost.Port;
        if (activePort > 0 && _settings.InPortRange(activePort)) return port == activePort;
        return _settings.PortEnd > _settings.PortStart && port == LockedHotReloadPortLocked();
    }

    private bool EnsureHotReloadGatewayStarted()
    {
        int locked, start, end;
        lock (_lock)
        {
            locked = LockedHotReloadPortLocked();
            start = _settings.PortStart;
            end = _settings.PortEnd;
        }
        bool started = _hotReloadHost.EnsureStarted(locked, start, end);
        if (!started) return false;
        SyncHotReloadPortInSettings(_hotReloadHost.Port);
        return true;
    }

    private void SyncHotReloadPortInSettings(int port)
    {
        bool portChanged = false;
        lock (_lock)
        {
            if (_settings.AntigravityGatewayPort != port)
            {
                _settings.AntigravityGatewayPort = port;
                portChanged = true;
            }
            if (_settings.CodexGatewayPort != port)
            {
                _settings.CodexGatewayPort = port;
                portChanged = true;
            }
        }
        if (portChanged) SaveSettings();
    }

    private async Task RebindHotReloadGatewayIfNeededAsync()
    {
        if (!_hotReloadHost.Listening) return;
        int locked, start, end;
        lock (_lock)
        {
            locked = LockedHotReloadPortLocked();
            start = _settings.PortStart;
            end = _settings.PortEnd;
        }
        if (_hotReloadHost.Port == locked) return;
        if (await _hotReloadHost.RebindAsync(locked, start, end).ConfigureAwait(false))
        {
            SyncHotReloadPortInSettings(_hotReloadHost.Port);
            await EnsureInstalledGatewaysRegisteredAsync().ConfigureAwait(false);
        }
    }

    private bool EnsureAntigravityGatewayStarted(int preferredPort = 0) => EnsureHotReloadGatewayStarted();

    private bool EnsureCodexGatewayStarted(int preferredPort = 0) => EnsureHotReloadGatewayStarted();

    private void ReloadApp(string appId)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return;
        AppState state;
        try
        {
            var entries = adapter.Read();
            var localGateway = appId switch
            {
                "antigravity" => _antigravityGateway,
                "codex" => _codexGateway,
                _ => null
            };
            if (localGateway is not null)
            {
                var merged = new Dictionary<string, AppMcpEntry>(StringComparer.Ordinal);
                foreach (var e in localGateway.ReadEntries()) merged[e.Name] = e;
                foreach (var e in entries)
                {
                    if (AntigravityMcpGateway.IsGatewayServerName(e.Name)) continue;
                    merged[e.Name] = e;
                }
                entries = merged.Values.ToList();
            }
            state = new AppState(entries, null, adapter.IsInstalled());
        }
        catch (Exception ex)
        {
            state = new AppState([], ex.Message, adapter.IsInstalled());
        }
        lock (_lock) _apps[appId] = state;
        ReconcileServices();
    }

    /// <summary>
    /// 让服务与本机列表一致：各应用里的 MCP 与检测到的命令行工具各自动对应一个服务（与本机共享的设备即可使用，没有单独的“发布”），
    /// 应用里的定义变了服务跟着变，没有端口或端口不在段内的在段内分配；随后读取还没读过（或定义变了）的 MCP 的工具。
    /// </summary>
    /// <remarks>应用里暂时没有的自动服务不删除（只是不显示、不提供），重新出现时沿用原来的端口，其他设备写入的地址不用改。</remarks>
    private void ReconcileServices()
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var row in BuildLocalRowsLocked().Where(r => r.Apps.Count > 0))
            {
                var kind = row.Definition.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
                var s = row.Service;
                if (s is null)
                {
                    _settings.Services.Add(new LocalService
                    {
                        Id = ServiceIds.Unique(ServiceIds.FromName(row.Name), id => _settings.Services.Any(x => x.Id == id)),
                        Name = row.Name,
                        Kind = kind,
                        Definition = row.Definition.Clone(),
                        Auto = true
                    });
                    changed = true;
                }
                else if (s.Kind != kind || s.Definition.Fingerprint() != row.Definition.Fingerprint())
                {
                    s.Kind = kind;
                    s.Definition = row.Definition.Clone();
                    changed = true;
                }
            }
            // Full Shell Access For CLI：1.7.0 起始终开启
            if (_settings.ShellEnabled && !_settings.Services.Any(x => x.Kind == ServiceKind.Shell))
            {
                _settings.Services.Add(new LocalService
                {
                    Id = ServiceIds.Unique(ShellAccess.ServiceId, id => _settings.Services.Any(x => x.Id == id)),
                    Name = ShellAccess.EntryBaseName,
                    Kind = ServiceKind.Shell,
                    Auto = true
                });
                changed = true;
            }
            foreach (var c in _clis)
            {
                if (_settings.Services.Any(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, c.Path))) continue;
                _settings.Services.Add(new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(c.Name), id => _settings.Services.Any(x => x.Id == id)),
                    Name = c.DisplayName,
                    Kind = ServiceKind.Cli,
                    CliPath = c.Path,
                    CliDescription = c.Description,
                    Auto = true
                });
                changed = true;
            }
            changed |= AssignPortsLocked();
        }
        if (changed)
        {
            SaveSettings();
            Quietly.Fire(SyncGatewayAsync);
        }
        ProbeMissing();
        MarkDirty();
    }

    private List<LocalRow> BuildLocalRowsLocked()
    {
        var rows = new List<LocalRow>();
        var byName = new Dictionary<string, List<AppMcpEntry>>(StringComparer.Ordinal);
        foreach (var a in _adapters)
        {
            if (!_apps.TryGetValue(a.Id, out var st)) continue;
            foreach (var e in st.Entries)
            {
                if (IsManagedEntryLocked(a.Id, e.Name)) continue;
                if (!byName.TryGetValue(e.Name, out var list)) byName[e.Name] = list = [];
                list.Add(e);
            }
        }
        foreach (var (name, entries) in byName)
        {
            var def = entries[0].Definition;
            bool conflict = entries.Select(e => e.Definition.Fingerprint()).Distinct().Count() > 1;
            var service = _settings.Services.FirstOrDefault(s => s.Kind != ServiceKind.Cli && s.Name == name);
            rows.Add(new LocalRow(name, def, entries.Select(e => e.AppId).ToHashSet(StringComparer.Ordinal), conflict, service));
        }
        // 本插件里添加的 MCP（没有写入任何应用也列出）；应用里已经没有的自动服务不列出
        foreach (var s in _settings.Services.Where(s => s.Kind != ServiceKind.Cli && !s.Auto && !byName.ContainsKey(s.Name)))
        {
            rows.Add(new LocalRow(s.Name, s.Definition, new HashSet<string>(), false, s));
        }
        return rows.OrderBy(r => r.Definition.IsRemote ? 0 : 1)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>本插件写进应用的组网服务与本机 shell 条目：不是本机的 MCP，不在本机列表里显示、不再发布。</summary>
    private bool IsManagedEntryLocked(string appId, string name) =>
        _settings.Bindings.Any(b => b.AppId == appId && b.EntryName == name &&
                                    (b.Source.StartsWith("remote:", StringComparison.Ordinal) || b.Source == LocalShellSource));

    private List<LocalRow> LocalRows()
    {
        lock (_lock) return BuildLocalRowsLocked();
    }

    /// <summary>写入一个应用：应用不支持 HTTP 时改写成本插件的 stdio 客户端桥。</summary>
    private McpDefinition DefinitionForApp(IAppAdapter adapter, McpDefinition def)
    {
        if (!def.IsRemote || adapter.SupportsRemote) return def.Clone();
        var (exe, args) = PluginSelfLaunch.Resolve("McpShare");
        // 请求头（组网服务的配对密钥等）经 --header 交给桥
        args.AddRange(["--stdio-bridge", def.Url ?? string.Empty]);
        foreach (var (k, v) in def.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)) args.AddRange(["--header", $"{k}: {v}"]);
        return McpDefinition.ForCommand(exe, args);
    }

    private bool WriteToApp(string appId, string name, McpDefinition def, string source)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return false;
        try
        {
            var written = DefinitionForApp(adapter, def);
            if (adapter is AntigravityAdapter agy)
            {
                if (!EnsureAntigravityGatewayStarted())
                    throw new IOException(Tr("无法启动 Antigravity 本地 MCP Gateway", "Failed to start the local Antigravity MCP Gateway"));
                // 双写：原生配置（重启后直连转正）+ 网关热加载（当前会话立即生效）
                lock (_antigravityConfigLock)
                {
                    if (!AntigravityMcpGateway.IsGatewayServerName(name))
                        agy.Upsert(name, written);
                    agy.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, _antigravityGateway.Url);
                }
                var addedAt = _antigravityGateway.UpsertBackend(name, written);
                bool showHint = false;
                lock (_lock)
                {
                    _settings.AntigravityBackends[name] = written.Clone();
                    _settings.AntigravityBackendTimestamps[name] = addedAt;
                    _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
                    _settings.Bindings.Add(new AppBinding { AppId = appId, EntryName = name, Fingerprint = written.Fingerprint(), Source = source });
                    if (!_settings.GatewayHintShown)
                    {
                        _settings.GatewayHintShown = true;
                        showHint = true;
                    }
                }
                SaveSettings();
                ReloadApp(appId);
                if (showHint) Quietly.Fire(ShowGatewayHintOnceAsync);
                return true;
            }
            if (adapter is CodexAdapter codex)
            {
                if (!EnsureCodexGatewayStarted())
                    throw new IOException(Tr("无法启动 Codex 本地 MCP Gateway", "Failed to start the local Codex MCP Gateway"));
                // 双写：原生 config.toml（重启/重载后直连转正）+ 网关热加载（当前会话立即生效）
                lock (_codexConfigLock)
                {
                    if (!AntigravityMcpGateway.IsGatewayServerName(name))
                        codex.Upsert(name, written);
                    codex.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, _codexGateway.Url);
                }
                var addedAt = _codexGateway.UpsertBackend(name, written);
                bool showHint = false;
                lock (_lock)
                {
                    _settings.CodexBackends[name] = written.Clone();
                    _settings.CodexBackendTimestamps[name] = addedAt;
                    _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
                    _settings.Bindings.Add(new AppBinding { AppId = appId, EntryName = name, Fingerprint = written.Fingerprint(), Source = source });
                    if (!_settings.GatewayHintShown)
                    {
                        _settings.GatewayHintShown = true;
                        showHint = true;
                    }
                }
                SaveSettings();
                ReloadApp(appId);
                if (showHint) Quietly.Fire(ShowGatewayHintOnceAsync);
                Quietly.Fire(async () =>
                {
                    if (await codex.TryReloadControlSocketAsync(_cts.Token).ConfigureAwait(false))
                        _codexGateway.MarkNativeReloadVerified(DateTimeOffset.UtcNow, currentSessionsReloaded: true);
                });
                return true;
            }
            adapter.Upsert(name, written);
            lock (_lock)
            {
                _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
                _settings.Bindings.Add(new AppBinding { AppId = appId, EntryName = name, Fingerprint = written.Fingerprint(), Source = source });
            }
            ReloadApp(appId);
            return true;
        }
        catch (Exception ex)
        {
            Quietly.Fire(() => NotifyAsync(Tr($"写入 {adapter.Name} 失败：{Shorten(ex.Message, 40)}", $"Failed to write to {adapter.Name}: {Shorten(ex.Message, 40)}"), UiNotifySeverities.Error));
            return false;
        }
    }

    private bool RemoveFromApp(string appId, string name)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return false;
        try
        {
            if (adapter is AntigravityAdapter agy)
            {
                bool removedFromGateway = _antigravityGateway.RemoveBackend(name);
                bool removedFromFile = false;
                lock (_antigravityConfigLock)
                {
                    try { removedFromFile = agy.Remove(name); } catch (InvalidDataException) { }
                }
                lock (_lock)
                {
                    _settings.AntigravityBackends.Remove(name);
                    _settings.AntigravityBackendTimestamps.Remove(name);
                    _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
                }
                if (removedFromGateway || removedFromFile) SaveSettings();
                ReloadApp(appId);
                return true;
            }
            if (adapter is CodexAdapter codex)
            {
                bool removedFromGateway = _codexGateway.RemoveBackend(name);
                bool removedFromFile = false;
                lock (_codexConfigLock)
                {
                    try { removedFromFile = codex.Remove(name); } catch (InvalidDataException) { }
                }
                lock (_lock)
                {
                    _settings.CodexBackends.Remove(name);
                    _settings.CodexBackendTimestamps.Remove(name);
                    _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
                }
                if (removedFromGateway || removedFromFile) SaveSettings();
                ReloadApp(appId);
                Quietly.Fire(() => codex.TryReloadControlSocketAsync(_cts.Token));
                return true;
            }
            adapter.Remove(name);
            lock (_lock) _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
            ReloadApp(appId);
            return true;
        }
        catch (Exception ex)
        {
            Quietly.Fire(() => NotifyAsync(Tr($"修改 {adapter.Name} 失败：{Shorten(ex.Message, 40)}", $"Failed to change {adapter.Name}: {Shorten(ex.Message, 40)}"), UiNotifySeverities.Error));
            return false;
        }
    }

    private static string Shorten(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    // ---------------- 探测 ----------------

    /// <summary>读取还没读过（或定义变了）的本机 MCP 的工具；启动时读取一次，之后只在手动刷新时重新读取。</summary>
    private void ProbeMissing()
    {
        foreach (var row in LocalRows())
        {
            string key = "l:" + row.Name;
            if (_probeFp.TryGetValue(key, out var fp) && fp == row.Definition.Fingerprint()) continue;
            ProbeDefinition(key, row.Definition);
        }
    }

    /// <summary>重新读取本机列表一行的工具（手动刷新）。</summary>
    private Task ProbeRow(LocalRow row) => ProbeDefinition("l:" + row.Name, row.Definition);

    /// <summary>
    /// 连接 MCP 并读取工具列表，结果显示在列表行里，也放进给其他设备的目录；返回读取任务（已在读取时返回进行中的那次）。
    /// 读取期间行里保留上次的结果，读完只更新结果变了的行。<paramref name="localBind"/> 为访问其他设备时用的本机虚拟 IP。
    /// </summary>
    private Task ProbeDefinition(string key, McpDefinition def, IReadOnlyDictionary<string, string>? extraHeaders = null, IPAddress? localBind = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_probing.TryAdd(key, done.Task)) return _probing.TryGetValue(key, out var running) ? running : Task.CompletedTask;
        _probeFp[key] = def.Fingerprint();
        MarkDirty();
        _ = Task.Run(async () =>
        {
            try
            {
                await _probeGate.WaitAsync(_cts.Token);
                try
                {
                    var headers = new Dictionary<string, string>(def.Headers, StringComparer.OrdinalIgnoreCase);
                    if (extraHeaders is not null) foreach (var kv in extraHeaders) headers[kv.Key] = kv.Value;
                    if (extraHeaders is null && await FreshAuthorizationAsync(def, _cts.Token) is { } auth) headers["Authorization"] = auth;
                    _probes[key] = def.IsRemote
                        ? await McpClient.ProbeHttpAsync(def.Url ?? string.Empty, headers, def.Transport, TimeSpan.FromSeconds(30), _cts.Token, localBind)
                        : await McpClient.ProbeStdioAsync(def, TimeSpan.FromSeconds(60), _cts.Token);
                }
                finally
                {
                    _probeGate.Release();
                }
            }
            catch
            {
            }
            finally
            {
                _probing.TryRemove(key, out _);
                if (key.StartsWith("l:", StringComparison.Ordinal)) Interlocked.Exchange(ref _metaDirty, 1);
                MarkDirty();
                done.TrySetResult();
            }
        });
        return done.Task;
    }

    // ---------------- 命令行工具 ----------------

    private async Task ScanClisAsync()
    {
        List<string> custom;
        lock (_lock)
        {
            if (_cliScanning) return;
            _cliScanning = true;
            custom = [.. _settings.CustomClis];
        }
        MarkDirty();
        try
        {
            var found = await CliCatalog.DetectAsync(custom, _cts.Token);
            lock (_lock)
            {
                _clis = found.Where(c => !_settings.HiddenClis.Contains(c.Name)).ToList();
                _clisScanned = true;
            }
            ReconcileServices();
            await SyncGatewayAsync();
        }
        finally
        {
            List<CliInfo> scanned;
            lock (_lock)
            {
                _cliScanning = false;
                scanned = [.. _clis];
            }
            Interlocked.Increment(ref _rev);
            Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
            MarkDirty();
        }
    }

    /// <summary>Windows 上管理员 shell 的助手（开启管理员权限后启动）。</summary>
    public ElevatedShell? ElevatedShell { get; private set; }

    public CliTarget CliTargetFor(LocalService service)
    {
        if (service.Kind == ServiceKind.Shell)
        {
            bool admin;
            lock (_lock) admin = _settings.ShellAdmin;
            var (shellPath, _, shellName) = ShellAccess.Resolve();
            return new CliTarget(service.Id, ShellAccess.DisplayName, shellPath, shellName, Tr("本机 shell", "Shell on this device"), null, SelfName, IsShell: true, Admin: admin);
        }
        CliInfo? info;
        lock (_lock) info = _clis.FirstOrDefault(c => PathEquals(c.Path, service.CliPath));
        string path = service.CliPath ?? string.Empty;
        return new CliTarget(service.Id, info?.DisplayName ?? service.Name, path, info?.Version ?? string.Empty,
            service.CliDescription ?? info?.Description ?? Tr("命令行工具", "Command-line tool"), service.CliCwd, SelfName);
    }

    private static bool PathEquals(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>命令行工具被调用：只追加到数据目录的 audit.log（页面不显示）。</summary>
    public void OnCliCall(CliCallRecord record)
    {
        try
        {
            File.AppendAllText(_files.PathOf("audit.log"), JsonSerializer.Serialize(record, McpJson.Options) + "\n");
        }
        catch
        {
        }
    }

    // ---------------- 组网服务 ----------------

    /// <summary>
    /// 当前在组网里提供的服务：本插件里添加的与各应用里的 MCP（HTTPS 的互联网服务各设备可直接访问，不提供），
    /// 以及检测到的命令行工具。
    /// </summary>
    private List<LocalService> ServedServices()
    {
        lock (_lock)
        {
            var inApps = _apps.Values.SelectMany(a => a.Entries).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            return _settings.Services.Where(s => s.Port != 0 && s.Kind switch
            {
                ServiceKind.Cli => !_clisScanned || _clis.Any(c => PathEquals(c.Path, s.CliPath)),
                ServiceKind.Shell => _settings.ShellEnabled,
                _ => (!s.Auto || inApps.Contains(s.Name)) && IsServable(s.Definition)
            }).ToList();
        }
    }

    /// <summary>能否在组网里提供：本机 http:// 地址、本机已登录的 https:// 服务（转发时附上本机令牌）或 stdio 命令。</summary>
    private bool IsServable(McpDefinition def) => def.IsRemote
        ? Uri.TryCreate(def.Url, UriKind.Absolute, out var u) && (u.Scheme == "http" || (u.Scheme == "https" && !HasAuthorizationHeader(def) && HasToken(def.Url)))
        : !string.IsNullOrWhiteSpace(def.Command);

    private async Task SyncGatewayAsync()
    {
        await _syncGate.WaitAsync();
        try
        {
            IReadOnlyList<IPAddress> addresses;
            lock (_lock) addresses = HostNetworks.RunningAddresses(_networks);
            _gateway.SetAddresses(addresses);
            await _gateway.SyncServicesAsync(ServedServices());
        }
        finally
        {
            _syncGate.Release();
        }
        MarkDirty();
    }

    /// <summary>访问某台设备时使用的本机地址（本机在该网络里的虚拟 IP）。</summary>
    private IPAddress? LocalBindFor(RemoteDevice d)
    {
        lock (_lock) return HostNetworks.LocalAddressFor(_networks, d.NetworkId);
    }

    /// <summary>在发布端口段里分配一个端口（跳过 65000 目录端口与热加载锁定端口，默认从 65002 起分配）。</summary>
    private int AllocatePort(string? exceptServiceId = null)
    {
        lock (_lock)
        {
            for (int p = _settings.PortStart; p <= _settings.PortEnd; p++)
            {
                if (p == CatalogProtocol.Port || IsReservedHotReloadPortLocked(p)) continue;
                if (_settings.Services.Any(s => s.Id != exceptServiceId && s.Port == p)) continue;
                if (!Gateway.IsPortFree(p)) continue;
                return p;
            }
        }
        return 0;
    }

    /// <summary>
    /// 给没有端口、端口不在段内、占用了热加载锁定端口或与其他服务冲突的服务在段内分配端口（HTTP 服务的原端口在段内且未冲突时沿用）。须持有 _lock。
    /// </summary>
    private bool AssignPortsLocked()
    {
        bool changed = false;
        foreach (var s in _settings.Services)
        {
            bool bad = s.Port == 0 || s.Port == CatalogProtocol.Port || IsReservedHotReloadPortLocked(s.Port) || !_settings.InPortRange(s.Port)
                       || _settings.Services.Any(x => x.Id != s.Id && x.Port == s.Port);
            if (!bad) continue;
            int wanted = s.Kind == ServiceKind.Http && Uri.TryCreate(s.Definition.Url, UriKind.Absolute, out var u) ? u.Port : 0;
            s.Port = 0;
            s.Port = wanted > 0 && wanted != CatalogProtocol.Port && !IsReservedHotReloadPortLocked(wanted) && _settings.InPortRange(wanted) && !_settings.Services.Any(x => x.Id != s.Id && x.Port == wanted)
                ? wanted
                : AllocatePort(s.Id);
            changed = true;
        }
        return changed;
    }

    /// <summary>端口段改变后（或启动时）把段外的服务端口重新分配到段内。</summary>
    private void EnsurePortsInRange()
    {
        bool changed;
        lock (_lock) changed = AssignPortsLocked();
        if (changed) SaveSettings();
    }

    // ---------------- 访问控制：只在完全信任的网络中共享，本机选择接受哪些设备 ----------------

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private static bool IsLocalEndpoint(IPAddress ip) =>
        ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback);

    /// <summary>对方主程序有统一端口网关（发现里带网关端口）时，目录经它的网关访问；否则直连对方插件的 65000。</summary>
    private bool CatalogViaGateway(string ip)
    {
        lock (_lock)
        {
            return _servicePeers.Any(p => HostNetworks.StripPrefix(p.Ipv4) == ip && EasyTierExt.PluginKit.PortGatewayClient.UsesGateway(p));
        }
    }

    /// <summary>来源 IP 对应的设备 ID（运行本插件的设备，由发现服务给出）。</summary>
    private string? DeviceIdForIp(string ip)
    {
        lock (_lock)
        {
            return _servicePeers.Where(p => HostNetworks.StripPrefix(p.Ipv4) == ip && HostNetworks.IsTrustedNetwork(_networks, p.NetworkId))
                .Select(p => ServicePeerMeta.DeviceId(p, CatalogProtocol.IsValidDeviceId)).FirstOrDefault(id => id is not null);
        }
    }

    private string NameForIp(string ip)
    {
        lock (_lock)
        {
            var sp = _servicePeers.FirstOrDefault(p => HostNetworks.StripPrefix(p.Ipv4) == ip && p.Hostname.Length > 0);
            if (sp is not null) return sp.Hostname;
            var peer = _peers.Values.SelectMany(l => l).FirstOrDefault(p => HostNetworks.StripPrefix(p.Ipv4) == ip && p.Hostname.Length > 0);
            return peer?.Hostname ?? ip;
        }
    }

    /// <summary>本机完全信任该地址所在的网络（主程序网络设置“完全信任该网络”）：只要属于信任网段或已发现的信任网络节点即放行。</summary>
    private bool IsTrustedIp(IPAddress ip)
    {
        var norm = Normalize(ip);
        var text = norm.ToString();
        lock (_lock)
        {
            if (HostNetworks.IsTrustedAddress(_networks, norm)) return true;
            return _servicePeers.Any(p => HostNetworks.StripPrefix(p.Ipv4) == text && HostNetworks.IsTrustedNetwork(_networks, p.NetworkId));
        }
    }

    /// <summary>本机有正在运行、完全信任的网络（没有时组网共享不可用）。</summary>
    private bool AnyTrustedNetwork()
    {
        lock (_lock) return _networks.Any(n => n.Running && n.Trusted);
    }

    /// <summary>信任网络中的设备自动共享整个网络的 MCP，无需配对或逐台接受。</summary>
    private string ShareStateFor(IPEndPoint remote, string? key, out bool trusted)
    {
        _ = key;
        trusted = false;
        if (IsLocalEndpoint(Normalize(remote.Address))) return CatalogShareState.Shared;
        trusted = IsTrustedIp(remote.Address);
        return trusted ? CatalogShareState.Shared : CatalogShareState.None;
    }

    public void OnNativeRequest(LocalService service, IPEndPoint remote)
    {
        if (!IsLocalEndpoint(Normalize(remote.Address))) return;
        string entryName = service.Kind == ServiceKind.Shell ? LocalShellEntryName : service.Name;
        if (_antigravityGateway.GetBackendAddedAtUtc(entryName) is { } agyTs)
            _antigravityGateway.MarkNativeReloadVerified(agyTs);
        if (_codexGateway.GetBackendAddedAtUtc(entryName) is { } codexTs)
            _codexGateway.MarkNativeReloadVerified(codexTs);
    }

    public McpCaller DescribeCaller(IPEndPoint remote)
    {
        string ip = Normalize(remote.Address).ToString();
        var id = DeviceIdForIp(ip);
        return new McpCaller(id is null ? DeviceKeys.ForIp(ip) : DeviceKeys.ForId(id), NameForIp(ip), ip);
    }

    public Task<AccessDecision> AuthorizeAsync(LocalService service, IPEndPoint remote, string? key, CancellationToken ct)
    {
        if (service.Kind == ServiceKind.Shell)
        {
            var ip = Normalize(remote.Address);
            bool validLocalKey = false;
            if (key is not null)
            {
                string expected;
                lock (_lock) expected = _settings.ShellLocalKey;
                validLocalKey = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(expected));
            }
            // 本机经 127.0.0.1 / ::1 访问本机 shell：必须带本机密钥（本插件写进本机应用的条目带着它），本机其他程序不能借用
            if (IsLocalEndpoint(ip))
            {
                return Task.FromResult(validLocalKey
                    ? AccessDecision.Allow
                    : AccessDecision.Deny(Tr("本机的 shell 只接受 MCP 共享写进本机应用的条目", "This device's shell only accepts entries that MCP Share wrote to apps on this device")));
            }
        }
        return Task.FromResult(ShareStateFor(remote, key, out _) == CatalogShareState.Shared
            ? AccessDecision.Allow
            : AccessDecision.Deny(Tr($"{SelfName} 只与完全信任的网络中的设备共享 MCP", $"{SelfName} only shares MCP with devices on fully trusted networks")));
    }

    // ---------------- 目录（本机作为服务端） ----------------

    public CatalogDocument BuildCatalog(IPEndPoint remote, string? claimedId, string claimedName, string? key)
    {
        string state = ShareStateFor(remote, key, out bool trusted);
        var doc = new CatalogDocument
        {
            Id = _deviceId,
            Name = SelfName,
            Os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
            State = state,
            Trusted = trusted
        };
        if (state != CatalogShareState.Shared) return doc;
        var services = ServedServices();
        List<CliInfo> clis;
        lock (_lock) clis = [.. _clis];
        foreach (var s in services)
        {
            var status = _gateway.StatusOf(s.Id);
            var entry = new CatalogService
            {
                Id = s.Id,
                Name = s.Name,
                Kind = s.Kind.ToString().ToLowerInvariant(),
                Port = s.Port,
                Path = s.PublicPath,
                Running = status?.Running ?? false,
                Error = status?.Error,
                Sessions = status?.Sessions ?? 0
            };
            if (s.Kind is ServiceKind.Cli or ServiceKind.Shell)
            {
                var target = CliTargetFor(s);
                var tools = CliBackend.ToolDefinitions(target);
                entry.ServerName = "easytier-cli-" + s.Id;
                if (target.IsShell) entry.Admin = target.Admin;
                entry.ToolCount = tools.Count;
                entry.Tools = tools.Select(t => new CatalogTool { Name = JsonRpc.GetString(t, "name") ?? string.Empty, Description = JsonRpc.GetString(t, "description") }).ToList();
            }
            else if (_probes.TryGetValue("l:" + s.Name, out var probe) && probe.Ok)
            {
                entry.ServerName = probe.ServerName;
                entry.ToolCount = probe.Tools.Count;
                entry.Tools = probe.Tools.Select(t => new CatalogTool { Name = t.Name, Description = t.Description }).ToList();
            }
            doc.Services.Add(entry);
        }
        foreach (var c in clis)
        {
            doc.Clis.Add(new CatalogCli
            {
                Name = c.Name,
                DisplayName = c.DisplayName,
                Version = c.Version
            });
        }
        return doc;
    }

    /// <summary>旧版本（1.5 及之前）发来的配对请求：不再配对，来源在本机完全信任的网络中时直接同意。</summary>
    public Task<CatalogReply> PairAsync(IPEndPoint remote, string? claimedId, string claimedName, CatalogPairBody body, CancellationToken ct) =>
        Task.FromResult(ShareStateFor(remote, null, out _) == CatalogShareState.Shared
            ? new CatalogReply { Ok = true }
            : new CatalogReply { Ok = false, Message = Tr("对方只与完全信任的网络中的设备共享 MCP", "The other device only shares MCP with devices on fully trusted networks") });

    /// <summary>旧版本的取消配对：没有配对记录，直接回复成功。</summary>
    public CatalogReply Unpair(IPEndPoint remote, string? claimedId, string? key) => new() { Ok = true };

    // ---------------- 组网内其他设备 ----------------

    private Task RefreshRemotesAsync(bool onlyChanged) =>
        _remoteRefresh.RunAsync(onlyChanged, RefreshRemoteBatchAsync);

    private async Task RefreshRemoteBatchAsync(bool onlyChanged)
    {
        List<ServicePeerInfo> peers;
        lock (_lock) peers = [.. _servicePeers];
        List<HostNetworkStatus> networks;
        lock (_lock) networks = [.. _networks];
        // 只看本机完全信任的网络里的设备（没有信任的网络时组网共享不可用）
        var online = new Dictionary<string, ServicePeerInfo>(StringComparer.Ordinal);
        foreach (var p in ServicePeerMeta.OrderByRoute(peers))
        {
            var id = ServicePeerMeta.DeviceId(p, CatalogProtocol.IsValidDeviceId);
            if (id is null || id == _deviceId || online.ContainsKey(id)) continue;
            if (!HostNetworks.IsTrustedNetwork(networks, p.NetworkId)) continue;
            online[id] = p;
        }
        static int MetaInt(ServicePeerInfo p, string name) =>
            p.Meta.ValueKind == JsonValueKind.Object && p.Meta.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
        var fetch = new List<(RemoteDevice Device, string Ip)>();
        var reconnectedIds = new List<string>();
        lock (_lock)
        {
            foreach (var d in _remotes.Values)
            {
                if (!online.ContainsKey(d.Id)) d.Online = false;
            }
            foreach (var (id, p) in online)
            {
                if (!_remotes.TryGetValue(id, out var d)) _remotes[id] = d = new RemoteDevice { Id = id };
                bool wasOnline = d.Online;
                int rev = MetaInt(p, "rev");
                var ip = HostNetworks.StripPrefix(p.Ipv4) ?? string.Empty;
                // 对端从离线恢复上线、此前有拉取错误、版本/IP 变化或尚未拉取目录时，均立即重新拉取目录
                bool changed = !wasOnline || d.Rev != rev || d.Ip != ip || d.Catalog is null || d.Error is not null;
                // 读到过目录时沿用对方插件报告的名称，刷新期间不闪回组网主机名
                if (d.Catalog is not { Name.Length: > 0 }) d.Name = p.Hostname.Length > 0 ? p.Hostname : ip;
                d.Ip = ip;
                d.NetworkId = p.NetworkId;
                d.NetworkName = p.NetworkName;
                d.Version = MetaInt(p, "v");
                d.Rev = rev;
                d.Online = true;
                if (!wasOnline)
                {
                    d.Error = null;
                    reconnectedIds.Add(id);
                }
                if (d.Version != CatalogProtocol.Version)
                {
                    d.Catalog = null;
                    d.Error = Tr("插件版本不兼容", "Incompatible plugin version");
                    continue;
                }
                if (!onlyChanged || changed) fetch.Add((d, ip));
            }
        }
        foreach (var id in reconnectedIds) ForgetRemoteProbes(id);

        await Task.WhenAll(fetch.Select(async f =>
        {
            try
            {
                var doc = await CatalogClient.GetAsync(f.Ip, CatalogViaGateway(f.Ip), _deviceId, SelfName, LocalBindFor(f.Device), null, _cts.Token);
                bool shareChanged;
                lock (_lock)
                {
                    shareChanged = f.Device.Catalog?.State != CatalogShareState.Shared || doc.State != CatalogShareState.Shared;
                    f.Device.Catalog = doc;
                    f.Device.Error = null;
                    if (doc.Name.Length > 0) f.Device.Name = doc.Name;
                }
                // 对方共享状态变了（不再共享、重新共享）：之前读到的工具或失败原因已过时，改按目录显示
                if (shareChanged) ForgetRemoteProbes(f.Device.Id);
            }
            catch (Exception ex)
            {
                lock (_lock) f.Device.Error = McpClient.Describe(ex);
            }
        }));
        SyncRemoteBindings();
        MarkDirty();
        ScheduleRemoteRetryIfNeeded();
    }

    private int _remoteRetryScheduled;

    /// <summary>若有在线且版本兼容的设备拉取目录失败，10 秒后自动重试一次，避免一直停在错误状态。</summary>
    private void ScheduleRemoteRetryIfNeeded()
    {
        bool anyFailed;
        lock (_lock)
        {
            anyFailed = _remotes.Values.Any(d => d.Online && d.Version == CatalogProtocol.Version && d.Catalog is null && d.Error is not null);
        }
        if (!anyFailed || _cts.IsCancellationRequested) return;
        if (Interlocked.Exchange(ref _remoteRetryScheduled, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _remoteRetryScheduled, 0);
                await SyncHostNetworksAndPeersAsync().ConfigureAwait(false);
                await RefreshRemotesAsync(onlyChanged: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch
            {
                Interlocked.Exchange(ref _remoteRetryScheduled, 0);
            }
        });
    }

    /// <summary>向宿主重新拉取最新的网络状态与发现节点，避免手动刷新或重试时仍沿用过期 IP / 节点列表。</summary>
    private async Task SyncHostNetworksAndPeersAsync()
    {
        try
        {
            var networks = await _host.GetNetworksAsync().ConfigureAwait(false);
            var peers = await _host.GetServicePeersAsync().ConfigureAwait(false);
            lock (_lock)
            {
                _networks = networks;
                _servicePeers = peers;
            }
        }
        catch
        {
            // 测试或宿主管线暂不可用时沿用已有缓存
        }
    }

    /// <summary>丢弃某台设备各服务上次读取工具的结果。</summary>
    private void ForgetRemoteProbes(string deviceId)
    {
        string prefix = $"r:{deviceId}/";
        foreach (var key in _probes.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) _probes.TryRemove(key, out _);
    }

    /// <summary>
    /// 组网服务写进应用的定义：直接访问对方的 <c>http://虚拟 IP:端口/路径</c>（不经本机转发；对方按来源网络是否完全信任决定能否访问）。
    /// </summary>
    private static McpDefinition RemoteDefinition(RemoteDevice device, CatalogService service) =>
        McpDefinition.ForUrl($"http://{device.Ip}:{service.Port}{service.Path}");

    /// <summary>
    /// 对方的地址或端口变了（或是旧版写入的 127.0.0.1 挂载地址）：把写进应用的组网服务改成当前的直连地址。
    /// 对方离线或已不再提供该服务时保持原样。
    /// </summary>
    private void SyncRemoteBindings()
    {
        List<(AppBinding Binding, McpDefinition Def)> updates = [];
        lock (_lock)
        {
            // 本机 shell 的端口或密钥变了：改写写进本机应用的条目
            if (LocalShellDefinitionLocked() is { } shellDef)
            {
                foreach (var b in _settings.Bindings.Where(b => b.Source == LocalShellSource))
                {
                    if (_adapters.FirstOrDefault(a => a.Id == b.AppId) is { } shellApp && DefinitionForApp(shellApp, shellDef).Fingerprint() != b.Fingerprint)
                        updates.Add((b, shellDef));
                }
            }
            foreach (var b in _settings.Bindings.Where(b => b.Source.StartsWith("remote:", StringComparison.Ordinal)))
            {
                var parts = b.Source["remote:".Length..].Split('/', 2);
                if (parts.Length != 2 || !_remotes.TryGetValue(parts[0], out var d) || !d.Online || d.Ip.Length == 0) continue;
                if (d.Catalog?.Services.FirstOrDefault(s => s.Id == parts[1]) is not { } svc) continue;
                var adapter = _adapters.FirstOrDefault(a => a.Id == b.AppId);
                if (adapter is null) continue;
                var def = RemoteDefinition(d, svc);
                if (DefinitionForApp(adapter, def).Fingerprint() != b.Fingerprint) updates.Add((b, def));
            }
        }
        foreach (var (b, def) in updates) WriteToApp(b.AppId, b.EntryName, def, b.Source);
        if (updates.Count > 0) SaveSettings();
    }

    /// <summary>写进本机应用的本机 shell 条目的来源（<see cref="AppBinding.Source"/>）。</summary>
    internal const string LocalShellSource = "local-shell";

    /// <summary>本机 shell 写进本机应用时使用的名称（与组网服务的命名相同：服务名-设备名）。</summary>
    private string LocalShellEntryName => ServiceIds.FromName($"{ShellAccess.EntryBaseName}-{SelfName}");

    /// <summary>本机 shell 写进本机应用的定义：经回环 127.0.0.1 访问，带本机密钥；还没有分配端口时为 null。</summary>
    private McpDefinition? LocalShellDefinitionLocked()
    {
        if (_settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Shell) is not { Port: > 0 } s) return null;
        var def = McpDefinition.ForUrl($"http://127.0.0.1:{s.Port}{s.PublicPath}");
        def.Headers[CatalogProtocol.KeyHeader] = _settings.ShellLocalKey;
        return def;
    }

    /// <summary>写进了本机 shell 的应用（按本插件的记录，且应用配置里还有该条目）：应用 id -> 条目名。</summary>
    private Dictionary<string, string> LocalShellApps()
    {
        lock (_lock)
        {
            return _settings.Bindings.Where(b => b.Source == LocalShellSource)
                .Where(b => _apps.TryGetValue(b.AppId, out var st) && st.Entries.Any(e => e.Name == b.EntryName))
                .GroupBy(b => b.AppId).ToDictionary(g => g.Key, g => g.First().EntryName, StringComparer.Ordinal);
        }
    }

    /// <summary>远端服务写进本机应用时使用的名称。</summary>
    private static string RemoteEntryName(RemoteDevice device, CatalogService service) =>
        ServiceIds.FromName($"{service.Name}-{device.Name}");

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _watcher?.Dispose();
        await _hotReloadHost.DisposeAsync();
        await _antigravityGateway.DisposeAsync();
        await _codexGateway.DisposeAsync();
        await _gateway.DisposeAsync();
        if (ElevatedShell is { } elevated) await elevated.DisposeAsync();
        await _host.DisposeAsync();
    }

    /// <summary>切换 shell 的管理员权限（1.7.0 起 shell 共享始终开启）；Windows 上开启管理员权限时启动经 UAC 确认的助手。</summary>
    private async Task SetShellAsync(bool? enabled, bool? admin)
    {
        lock (_lock)
        {
            if (enabled is { } e) _settings.ShellEnabled = e;
            if (admin is { } a) _settings.ShellAdmin = a;
        }
        SaveSettings();
        bool wantHelper;
        lock (_lock) wantHelper = _settings.ShellEnabled && _settings.ShellAdmin && OperatingSystem.IsWindows() && !ShellAccess.IsPrivileged;
        if (wantHelper) await StartElevatedShellAsync();
        else if (ElevatedShell is { } helper)
        {
            ElevatedShell = null;
            await helper.DisposeAsync();
        }
        ReconcileServices();
        await SyncGatewayAsync();
        Interlocked.Increment(ref _rev);
        Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
        MarkDirty();
    }

    /// <summary>启动 Windows 管理员 shell 助手（弹出 UAC 提示）；失败时通知原因。</summary>
    private async Task StartElevatedShellAsync()
    {
        var helper = ElevatedShell ??= new ElevatedShell();
        if (helper.Running) return;
        await NotifyAsync(Tr("请在系统提示（UAC）中确认，启动管理员 shell", "Confirm the system prompt (UAC) to start the admin shell."));
        if (await helper.StartAsync(_cts.Token) is { } error) await NotifyAsync(error, UiNotifySeverities.Warning);
        else await NotifyAsync(Tr("管理员 shell 已启动", "Admin shell started"), UiNotifySeverities.Success);
        MarkDirty();
    }
}
