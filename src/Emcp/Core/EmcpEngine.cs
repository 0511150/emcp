using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using Emcp.Apps;
using Emcp.Net;
using McpShare.Apps;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;

namespace Emcp.Core;

public sealed class EmcpSettings
{
    public Settings Core { get; set; } = new();
    public int ClaudeGatewayPort { get; set; }
    public Dictionary<string, McpDefinition> ClaudeBackends { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> ClaudeBackendTimestamps { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> ExtraGatewayPorts { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, McpDefinition>> ExtraGatewayBackends { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, DateTimeOffset>> ExtraGatewayBackendTimestamps { get; set; } = new(StringComparer.Ordinal);
    public List<string> UntrustedNetworks { get; set; } = [];
    public List<EmcpNetworkConfig> SavedNetworks { get; set; } = [];
    public string? CustomHostname { get; set; }
    public string? Language { get; set; }
    public bool AutoRegisterGateways { get; set; } = true;

    public void Normalize()
    {
        Core ??= new Settings();
        Core.Normalize();
        ClaudeBackends = ClaudeBackends is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, McpDefinition>(ClaudeBackends, StringComparer.Ordinal);
        ClaudeBackendTimestamps = ClaudeBackendTimestamps is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, DateTimeOffset>(ClaudeBackendTimestamps, StringComparer.Ordinal);
        if (ClaudeGatewayPort is < 1024 or > 65535) ClaudeGatewayPort = 0;
        ExtraGatewayPorts = ExtraGatewayPorts is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, int>(ExtraGatewayPorts, StringComparer.Ordinal);
        ExtraGatewayBackends = ExtraGatewayBackends is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, Dictionary<string, McpDefinition>>(ExtraGatewayBackends, StringComparer.Ordinal);
        ExtraGatewayBackendTimestamps = ExtraGatewayBackendTimestamps is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, Dictionary<string, DateTimeOffset>>(ExtraGatewayBackendTimestamps, StringComparer.Ordinal);
        UntrustedNetworks ??= [];
        SavedNetworks ??= [];
    }
}

public sealed record LogEntry(DateTimeOffset Timestamp, string Level, string Message);

public sealed record AppSummary(string Id, string Name, string ConfigPath, bool Installed, int EntryCount, string? Error, bool HasHotReloadGateway);

public sealed record LocalMcpRow(
    string Name,
    string ServiceId,
    ServiceKind Kind,
    McpDefinition Definition,
    IReadOnlySet<string> MountedApps,
    int Port,
    bool Running,
    int Sessions,
    bool Auto,
    bool IsProjectLocal,
    McpProbeResult? Probe,
    bool Probing);

public sealed record RemoteServiceView(
    string DeviceId,
    string DeviceName,
    string DeviceIp,
    CatalogService Service,
    string EntryName,
    IReadOnlySet<string> MountedApps);

public sealed record RemoteDeviceView(
    string Id,
    string Name,
    string Ip,
    string Os,
    string NetworkId,
    string NetworkName,
    bool Online,
    string State,
    string? Error,
    IReadOnlyList<RemoteServiceView> Services);

public sealed record GatewayInfo(
    string AppId,
    string AppName,
    string ModeDescription,
    bool Listening,
    string Url,
    int Port,
    int ActiveSessions,
    int HostedBackends,
    IReadOnlyList<string> BackendNames,
    bool RegisteredInConfig,
    bool SupportsCompatTools,
    bool ControlSocketPresent);

public sealed record GatewayTestResult(string AppId, string AppName, bool Ok, int ToolCount, long LatencyMs, string Detail);

/// <summary>
/// emcp 核心引擎：独立运行，负责本机 AI CLI 配置读写、三端本地热加载 MCP 网关（Claude Code / Codex / Antigravity）、
/// 本机 MCP/CLI/Shell 对外发布（65001-65535）、以及与 EasyTier-With-Extension 互通的 65000 统一网关与目录发现。
/// </summary>
public sealed class EmcpEngine : IGatewayHost, IAsyncDisposable
{
    public const string LocalShellSource = "local-shell";

    private readonly object _lock = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _probeGate = new(3, 3);
    private readonly ConcurrentDictionary<string, object> _appConfigLocks = new(StringComparer.Ordinal);
    private object ConfigLockFor(string appId) => _appConfigLocks.GetOrAdd(appId, _ => new object());

    private readonly string _dataDir;
    private readonly AppEnvironment _env;
    private readonly string _workingDir;
    private readonly JsonFileStore _files;
    private readonly EmcpSettings _settings;
    private readonly string _deviceId;
    private readonly IReadOnlyList<IAppAdapter> _adapters;
    private readonly StandaloneNetworkHost _network;
    private readonly Gateway _gateway;

    private readonly AntigravityMcpGateway _claudeGateway = new("claude", compatTools: false);
    private readonly AntigravityMcpGateway _codexGateway = new("codex", compatTools: true);
    private readonly AntigravityMcpGateway _kimiGateway = new("kimi", compatTools: true);
    private readonly AntigravityMcpGateway _grokGateway = new("grok", compatTools: true);
    private readonly AntigravityMcpGateway _deepseekGateway = new("deepseek", compatTools: true);
    private readonly AntigravityMcpGateway _antigravityGateway = new("antigravity", compatTools: false);

    private IEnumerable<(string AppId, AntigravityMcpGateway Gateway)> ActiveGateways =>
    [
        ("claude", _claudeGateway),
        ("codex", _codexGateway),
        ("kimi", _kimiGateway),
        ("grok", _grokGateway),
        ("deepseek", _deepseekGateway)
    ];

    private static readonly string[] NativeHotReloadAppIds = ["antigravity", "opencode", "minimax"];

    private readonly Dictionary<string, (IReadOnlyList<AppMcpEntry> Entries, string? Error, bool Installed)> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemotePeerState> _remotes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpProbeResult> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _probing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _probeFp = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<LogEntry> _logs = new();
    private readonly CancellationTokenSource _cts = new();

    private AppConfigWatcher? _watcher;
    private List<AppMcpEntry> _projectEntries = [];
    private List<CliInfo> _clis = [];
    private bool _clisScanned;
    private List<ServicePeerInfo> _servicePeers = [];
    private UpdateInfo? _availableUpdate;
    private string? _installedUpdateVersion;
    private int _checkingUpdate;
    private Task? _tickTask;
    private int _rev;
    private int _disposed;

    public event Action? StateChanged;

    public EmcpEngine(
        string? dataDirectory = null,
        AppEnvironment? env = null,
        string? workingDirectory = null,
        int gatewayPort = EasyTierExt.Contracts.Ipc.PortGatewayProtocol.Port,
        bool enableNetworkServices = true)
    {
        _dataDir = ResolveDataDir(dataDirectory);
        Directory.CreateDirectory(_dataDir);
        _env = env ?? AppEnvironment.Current();
        _workingDir = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory;
        _files = new JsonFileStore(_dataDir, _lock, McpJson.Indented);
        _settings = _files.Load<EmcpSettings>("settings.json") ?? new EmcpSettings();
        _settings.Normalize();
        // 默认不开启管理员权限，每次启动均为普通用户
        _settings.Core.ShellAdmin = false;
        if (!EmcpLang.HasExplicitOverride && !string.IsNullOrWhiteSpace(_settings.Language))
            EmcpLang.SetLanguage(_settings.Language);
        _deviceId = LoadOrCreateDeviceId();
        _adapters = CliAppAdapters.CreateAll(_env);
        _network = new StandaloneNetworkHost(msg => Log("NET", msg), gatewayPort, enableNetworkServices, _dataDir);
        _gateway = new Gateway(this, catalogPort: gatewayPort, deferCatalog: true);

        _network.SetUntrustedNetworks(_settings.UntrustedNetworks);
        _network.NetworksChanged += () =>
        {
            _ = SyncGatewayAsync();
            _ = RefreshRemotesAsync();
            NotifyChanged();
        };
        _network.DiscoveryUpdated += peers =>
        {
            lock (_lock) _servicePeers = peers;
            _ = RefreshRemotesAsync();
            NotifyChanged();
        };
    }

    public string DataDirectory => _dataDir;
    public string DeviceId => _deviceId;
    public string DeviceName
    {
        get
        {
            var running = _network.GetManagedNetworks()
                .FirstOrDefault(m => m.Running && !string.IsNullOrWhiteSpace(m.Config.Hostname));
            if (running.Config is not null) return running.Config.Hostname.Trim();
            lock (_lock)
            {
                var saved = _settings.SavedNetworks.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n.Hostname));
                if (saved is not null) return saved.Hostname.Trim();
            }
            return Environment.MachineName;
        }
    }

    public void SetLanguage(string lang)
    {
        var normalized = lang.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";
        EmcpLang.SetLanguage(normalized);
        lock (_lock)
        {
            _settings.Language = normalized;
        }
        SaveSettings();
    }
    public StandaloneNetworkHost Network => _network;
    public AntigravityMcpGateway ClaudeGateway => _claudeGateway;
    public AntigravityMcpGateway CodexGateway => _codexGateway;
    public AntigravityMcpGateway AntigravityGateway => _antigravityGateway;
    public IReadOnlyList<IAppAdapter> Adapters => _adapters;
    public UpdateInfo? AvailableUpdate => _availableUpdate;
    public string? InstalledUpdateVersion => _installedUpdateVersion;

    internal void MarkUpdateInstalled(string version)
    {
        _installedUpdateVersion = version;
        _availableUpdate = null;
        NotifyChanged();
    }

    public async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _checkingUpdate, 1, 0) != 0)
            return _availableUpdate;
        try
        {
            var info = await AutoUpdater.CheckForUpdateAsync(ct).ConfigureAwait(false);
            if (info is not null && !string.Equals(info.LatestVersion, _installedUpdateVersion, StringComparison.OrdinalIgnoreCase))
            {
                bool isNewNotice = !string.Equals(_availableUpdate?.LatestVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase);
                _availableUpdate = info;
                if (isNewNotice) Log("INFO", $"New version available: v{info.LatestVersion}");
                NotifyChanged();
            }
            return info;
        }
        finally
        {
            Interlocked.Exchange(ref _checkingUpdate, 0);
        }
    }

    public async Task<(bool Ok, string Message)> ApplyAvailableUpdateAsync(CancellationToken ct = default)
    {
        if (_installedUpdateVersion is { } installed)
            return (true, EmcpLang.T($"v{installed} is already installed. Select Restart to apply.", $"v{installed} 已安装完成，请选择重启生效。"));
        var info = _availableUpdate ?? await CheckForUpdateAsync(ct).ConfigureAwait(false);
        if (info is null)
            return (true, EmcpLang.T($"Already up to date (v{Program.AppVersion})", $"当前已是最新版本（v{Program.AppVersion}）"));
        var res = await AutoUpdater.ApplyUpdateAsync(info, ct).ConfigureAwait(false);
        if (res.Ok)
        {
            _installedUpdateVersion = info.LatestVersion;
            _availableUpdate = null;
        }
        Log(res.Ok ? "INFO" : "ERR", res.Message);
        NotifyChanged();
        return res;
    }

    private static string ResolveDataDir(string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir)) return explicitDir;
        if (Environment.GetEnvironmentVariable("EMCP_DATA_DIR") is { Length: > 0 } envDir) return envDir;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".emcp");
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        Log("INFO", $"emcp starting (device={DeviceName}, id={_deviceId[..8]}…, data={_dataDir})");

        InitializeLocalMcpGateways();
        ReloadAllApps();
        _watcher = new AppConfigWatcher(_adapters, id =>
        {
            ReloadApp(id);
            Log("CFG", $"Detected config change in {id}");
            NotifyChanged();
        });

        ReconcileServices();
        _network.Start();

        // 启动目录（经 PortGateway 65000 注册 mcp-share，与 EasyTier-With-Extension 100% 互通）
        await _gateway.StartCatalogAsync(_network).ConfigureAwait(false);
        await SyncGatewayAsync().ConfigureAwait(false);
        _network.RegisterDiscovery(_network.GatewayPort, DiscoveryMeta());

        // 始终自动为已安装的 AI 工具注册热加载（与桌面端 MCP 插件一致，不可关闭）
        _ = Task.Run(EnsureInstalledGatewaysRegisteredAsync, _cts.Token);

        // 自动连接所有已保存且未被用户手动关闭的 EasyTier 网络（已在后台运行的直接复用，不重连）
        foreach (var net in _settings.SavedNetworks.Where(n => !n.ManuallyStopped).ToList())
        {
            if (_network.IsManagedNetworkRunning(net.Id))
            {
                Log("NET", $"Network \"{net.DisplayName}\" already running (reattached, no reconnect)");
                continue;
            }
            var (ok, msg) = await _network.StartManagedNetworkAsync(net, ct).ConfigureAwait(false);
            Log(ok ? "NET" : "WARN", msg);
        }

        _ = Task.Run(ScanClisAsync, _cts.Token);
        _ = Task.Run(RefreshRemotesAsync, _cts.Token);
        _ = Task.Run(() => CheckForUpdateAsync(_cts.Token), _cts.Token);
        ProbeMissing();

        _tickTask = Task.Run(BackgroundTickLoopAsync);
        NotifyChanged();
    }

    private async Task BackgroundTickLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        int tick = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                tick++;
                _network.RefreshSnapshot();
                await RefreshRemotesAsync().ConfigureAwait(false);
                if (tick % 12 == 0)
                {
                    _gateway.RecheckDirect();
                }
                NotifyChanged();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---------------- 日志与配置 ----------------

    public void Log(string level, string message)
    {
        _logs.Enqueue(new LogEntry(DateTimeOffset.Now, level, message));
        while (_logs.Count > 250) _logs.TryDequeue(out _);
    }

    public IReadOnlyList<LogEntry> GetLogs() => _logs.ToArray();

    private void NotifyChanged() => StateChanged?.Invoke();

    private void SaveSettings()
    {
        _files.Save("settings.json", _settings);
        Interlocked.Increment(ref _rev);
        _network.UpdateDiscoveryMeta(DiscoveryMeta());
        NotifyChanged();
    }

    private object DiscoveryMeta() => new { v = CatalogProtocol.Version, id = _deviceId, rev = Volatile.Read(ref _rev) };

    private string LoadOrCreateDeviceId()
    {
        var idObj = _files.Load<DeviceIdentity>("identity.json");
        if (idObj is not null && CatalogProtocol.IsValidDeviceId(idObj.DeviceId)) return idObj.DeviceId;
        idObj = new DeviceIdentity { DeviceId = Guid.NewGuid().ToString("N") };
        _files.Save("identity.json", idObj);
        return idObj.DeviceId;
    }

    private sealed class DeviceIdentity
    {
        public string DeviceId { get; set; } = string.Empty;
    }

    // ---------------- 本地热加载 MCP 网关（仅需网关的 CLI：Claude Code / Codex；Antigravity 原生监听配置热加载，无需网关） ----------------

    private void InitializeLocalMcpGateways()
    {
        foreach (var (appId, gw) in ActiveGateways)
        {
            var id = appId;
            gw.BackendsPruned += pruned => OnGatewayBackendsPruned(id, pruned);
            Dictionary<string, McpDefinition> backends;
            Dictionary<string, DateTimeOffset> timestamps;
            int preferredPort;
            lock (_lock)
            {
                (backends, timestamps) = GatewayStorageLocked(id);
                preferredPort = GatewayPortLocked(id);
            }
            InitSingleGateway(id, gw, backends, timestamps, preferredPort);
        }
    }

    private void InitSingleGateway(
        string appId,
        AntigravityMcpGateway gw,
        Dictionary<string, McpDefinition> backends,
        Dictionary<string, DateTimeOffset> timestamps,
        int preferredPort)
    {
        Dictionary<string, McpDefinition> copy;
        Dictionary<string, DateTimeOffset> tsCopy;
        lock (_lock)
        {
            copy = new Dictionary<string, McpDefinition>(backends, StringComparer.Ordinal);
            tsCopy = new Dictionary<string, DateTimeOffset>(timestamps, StringComparer.Ordinal);
        }
        gw.LoadBackends(copy, tsCopy);

        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return;
        bool installed = adapter.IsInstalled();
        bool alreadyConfigured = false;
        try
        {
            alreadyConfigured = adapter.Read().Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
        }
        catch
        {
        }
        if (!installed && copy.Count == 0 && !alreadyConfigured) return;

        EnsureGatewayStarted(appId, preferredPort);
    }

    private void OnGatewayBackendsPruned(string appId, IReadOnlyList<string> pruned)
    {
        if (pruned.Count == 0) return;
        bool changed = false;
        lock (_lock)
        {
            var (backends, timestamps) = GatewayStorageLocked(appId);
            foreach (var name in pruned)
            {
                changed |= backends.Remove(name);
                changed |= timestamps.Remove(name);
            }
        }
        if (changed)
        {
            Log("GW", $"Pruned {pruned.Count} reloaded backend(s) from {appId} gateway: {string.Join(", ", pruned)}");
            SaveSettings();
        }
    }

    private (Dictionary<string, McpDefinition> Backends, Dictionary<string, DateTimeOffset> Timestamps) GatewayStorageLocked(string appId)
    {
        if (appId == "claude") return (_settings.ClaudeBackends, _settings.ClaudeBackendTimestamps);
        if (appId == "codex") return (_settings.Core.CodexBackends, _settings.Core.CodexBackendTimestamps);
        if (appId == "antigravity") return (_settings.Core.AntigravityBackends, _settings.Core.AntigravityBackendTimestamps);
        if (!_settings.ExtraGatewayBackends.TryGetValue(appId, out var b))
            _settings.ExtraGatewayBackends[appId] = b = new Dictionary<string, McpDefinition>(StringComparer.Ordinal);
        if (!_settings.ExtraGatewayBackendTimestamps.TryGetValue(appId, out var t))
            _settings.ExtraGatewayBackendTimestamps[appId] = t = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        return (b, t);
    }

    private int GatewayPortLocked(string appId) => appId switch
    {
        "claude" => _settings.ClaudeGatewayPort,
        "codex" => _settings.Core.CodexGatewayPort,
        "antigravity" => _settings.Core.AntigravityGatewayPort,
        _ => _settings.ExtraGatewayPorts.TryGetValue(appId, out var p) ? p : 0
    };

    private AntigravityMcpGateway? GatewayFor(string appId) => appId switch
    {
        "claude" => _claudeGateway,
        "codex" => _codexGateway,
        "kimi" => _kimiGateway,
        "grok" => _grokGateway,
        "deepseek" => _deepseekGateway,
        _ => null
    };

    public bool EnsureGatewayStarted(string appId, int preferredPort = 0)
    {
        var gw = GatewayFor(appId);
        if (gw is null) return false;
        int minGwPort = Math.Max(CatalogProtocol.DefaultFirstServicePort + 1, _settings.Core.PortStart + 1);
        if (preferredPort <= 0)
        {
            lock (_lock) preferredPort = GatewayPortLocked(appId);
        }
        if (preferredPort < minGwPort || preferredPort > _settings.Core.PortEnd)
            preferredPort = 0;

        bool started = gw.EnsureStarted(preferredPort, p =>
        {
            lock (_lock)
            {
                // 严格遵守端口规划：65000 统一网关，65001 Full Shell Access，65002+ 其他 MCP 与本地热加载网关
                if (p < minGwPort || p > _settings.Core.PortEnd) return false;
                if (p == CatalogProtocol.Port || p == CatalogProtocol.DefaultFirstServicePort) return false;
                if (_settings.Core.Services.Any(s => s.Port == p)) return false;
                foreach (var (otherId, otherGw) in ActiveGateways)
                {
                    if (otherId == appId) continue;
                    if (p == otherGw.Port || p == GatewayPortLocked(otherId)) return false;
                }
                return true;
            }
        });
        if (!started) return false;

        bool portChanged = false;
        lock (_lock)
        {
            switch (appId)
            {
                case "claude" when _settings.ClaudeGatewayPort != gw.Port:
                    _settings.ClaudeGatewayPort = gw.Port;
                    portChanged = true;
                    break;
                case "codex" when _settings.Core.CodexGatewayPort != gw.Port:
                    _settings.Core.CodexGatewayPort = gw.Port;
                    portChanged = true;
                    break;
                case "antigravity" when _settings.Core.AntigravityGatewayPort != gw.Port:
                    _settings.Core.AntigravityGatewayPort = gw.Port;
                    portChanged = true;
                    break;
                default:
                    if (appId is not ("claude" or "codex" or "antigravity")
                        && (!_settings.ExtraGatewayPorts.TryGetValue(appId, out var cur) || cur != gw.Port))
                    {
                        _settings.ExtraGatewayPorts[appId] = gw.Port;
                        portChanged = true;
                    }
                    break;
            }
        }
        if (portChanged) SaveSettings();
        Log("GW", $"{appId} hot-reload gateway listening on {gw.Url}");
        return true;
    }

    private static void RegisterGenericGateway(IAppAdapter adapter, string url)
    {
        try { adapter.Remove(AntigravityMcpGateway.LegacyServerName); } catch (InvalidDataException) { }
        try
        {
            if (adapter.Read().FirstOrDefault(e => e.Name == AntigravityMcpGateway.ServerName) is { Definition.IsRemote: true } existing
                && string.Equals(existing.Definition.Url, url, StringComparison.Ordinal))
            {
                return;
            }
        }
        catch (InvalidDataException)
        {
        }
        adapter.Upsert(AntigravityMcpGateway.ServerName, McpDefinition.ForUrl(url));
    }

    public async Task<int> EnsureInstalledGatewaysRegisteredAsync()
    {
        int count = 0;
        await Task.Run(() =>
        {
            foreach (var (appId, gw) in ActiveGateways)
            {
                var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
                if (adapter is null || !adapter.IsInstalled()) continue;
                if (!EnsureGatewayStarted(appId)) continue;
                lock (ConfigLockFor(appId))
                {
                    if (appId == "claude")
                        CliAppAdapters.EnsureClaudeGatewayRegistered(adapter, _env, AntigravityMcpGateway.ServerName, gw.Url);
                    else if (adapter is CodexAdapter codex)
                        codex.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, gw.Url);
                    else
                        RegisterGenericGateway(adapter, gw.Url);
                }
                ReloadApp(appId);
                count++;
            }

            // 原生支持配置文件热加载的 CLI（Antigravity / OpenCode / MiniMax Code）不需要网关；清理历史残留
            foreach (var nativeId in NativeHotReloadAppIds)
            {
                var adapter = _adapters.FirstOrDefault(a => a.Id == nativeId);
                if (adapter is null || !adapter.IsInstalled()) continue;
                lock (ConfigLockFor(nativeId))
                {
                    try
                    {
                        var entries = adapter.Read();
                        if (entries.Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name)))
                        {
                            adapter.Remove(AntigravityMcpGateway.ServerName);
                            adapter.Remove(AntigravityMcpGateway.LegacyServerName);
                        }
                    }
                    catch
                    {
                    }
                }
                ReloadApp(nativeId);
            }
        }, _cts.Token).ConfigureAwait(false);

        if (_adapters.OfType<CodexAdapter>().FirstOrDefault() is { } c && c.IsInstalled())
        {
            _ = c.TryReloadControlSocketAsync(_cts.Token);
        }
        NotifyChanged();
        return count;
    }

    public async Task<IReadOnlyList<GatewayTestResult>> TestHotReloadGatewaysAsync(CancellationToken ct = default)
    {
        var results = new List<GatewayTestResult>();
        var specs = new (string Id, string Name, AntigravityMcpGateway Gw)[]
        {
            ("claude", "Claude Code CLI", _claudeGateway),
            ("codex", "Codex CLI", _codexGateway),
            ("kimi", "Kimi Code CLI", _kimiGateway),
            ("grok", "Grok Build CLI", _grokGateway),
            ("deepseek", "DeepSeek Harness", _deepseekGateway)
        };

        foreach (var (id, name, gw) in specs)
        {
            if (!gw.Listening)
            {
                results.Add(new GatewayTestResult(id, name, false, 0, 0, "Gateway not started (app not installed or idle)"));
                continue;
            }
            try
            {
                var probe = await McpClient.ProbeHttpAsync(gw.Url, null, McpTransport.Http, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (probe.Ok)
                {
                    var detail = $"OK ({probe.Tools.Count} tools, {probe.LatencyMs}ms, compat={gw.CompatToolsEnabled})";
                    Log("TEST", $"{name} gateway self-test: {detail}");
                    results.Add(new GatewayTestResult(id, name, true, probe.Tools.Count, probe.LatencyMs, detail));
                }
                else
                {
                    Log("WARN", $"{name} gateway self-test failed: {probe.Error}");
                    results.Add(new GatewayTestResult(id, name, false, 0, probe.LatencyMs, probe.Error ?? "Probe failed"));
                }
            }
            catch (Exception ex)
            {
                results.Add(new GatewayTestResult(id, name, false, 0, 0, ex.Message));
            }
        }
        NotifyChanged();
        return results;
    }

    public async Task<bool> TriggerCodexControlReloadAsync(CancellationToken ct = default)
    {
        var codex = _adapters.OfType<CodexAdapter>().FirstOrDefault();
        if (codex is null) return false;
        bool ok = await codex.TryReloadControlSocketAsync(ct).ConfigureAwait(false);
        if (ok)
        {
            _codexGateway.MarkNativeReloadVerified(DateTimeOffset.UtcNow, currentSessionsReloaded: true);
            Log("GW", "Codex control socket reloaded (config/mcpServer/reload)");
        }
        else
        {
            Log("INFO", "Codex control socket not present (Codex CLI uses use-unlisted-tools-here gateway instead)");
        }
        NotifyChanged();
        return ok;
    }

    // ---------------- 应用读取与写入 ----------------

    public void ReloadAllApps()
    {
        foreach (var a in _adapters) ReloadApp(a.Id);
        var proj = CliAppAdapters.ReadProjectMcpJson(_workingDir);
        lock (_lock) _projectEntries = proj.ToList();
        ReconcileServices();
    }

    private void ReloadApp(string appId)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return;
        (IReadOnlyList<AppMcpEntry> Entries, string? Error, bool Installed) state;
        try
        {
            var entries = adapter.Read();
            var gw = GatewayFor(appId);
            if (gw is not null)
            {
                var merged = new Dictionary<string, AppMcpEntry>(StringComparer.Ordinal);
                foreach (var e in gw.ReadEntries()) merged[e.Name] = e;
                foreach (var e in entries)
                {
                    if (AntigravityMcpGateway.IsGatewayServerName(e.Name)) continue;
                    merged[e.Name] = e;
                }
                entries = merged.Values.ToList();
            }
            state = (entries, null, adapter.IsInstalled());
        }
        catch (Exception ex)
        {
            state = ([], ex.Message, adapter.IsInstalled());
        }
        lock (_lock) _apps[appId] = state;
    }

    private McpDefinition DefinitionForApp(IAppAdapter adapter, McpDefinition def)
    {
        if (!def.IsRemote || adapter.SupportsRemote) return def.Clone();
        var (exe, args) = ResolveSelfLaunch();
        args.AddRange(["--stdio-bridge", def.Url ?? string.Empty]);
        foreach (var (k, v) in def.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            args.AddRange(["--header", $"{k}: {v}"]);
        return McpDefinition.ForCommand(exe, args);
    }

    private static (string Exe, List<string> Args) ResolveSelfLaunch()
    {
        var procPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(procPath))
        {
            var name = Path.GetFileNameWithoutExtension(procPath);
            if (!string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
                return (procPath, []);
        }
        var dll = typeof(EmcpEngine).Assembly.Location;
        return ("dotnet", [dll]);
    }

    public (bool Ok, string Message) MountToApp(string appId, string entryName, McpDefinition def, string source)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return (false, $"Unknown app: {appId}");
        try
        {
            var written = DefinitionForApp(adapter, def);
            var gw = GatewayFor(appId);
            if (gw is not null)
            {
                if (!EnsureGatewayStarted(appId))
                    return (false, $"Failed to start local hot-reload gateway for {adapter.Name}");

                lock (ConfigLockFor(appId))
                {
                    if (!AntigravityMcpGateway.IsGatewayServerName(entryName))
                        adapter.Upsert(entryName, written);

                    if (appId == "claude")
                        CliAppAdapters.EnsureClaudeGatewayRegistered(adapter, _env, AntigravityMcpGateway.ServerName, gw.Url);
                    else if (adapter is CodexAdapter codex)
                        codex.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, gw.Url);
                    else
                        RegisterGenericGateway(adapter, gw.Url);
                }

                var addedAt = gw.UpsertBackend(entryName, written);
                lock (_lock)
                {
                    var (backends, timestamps) = GatewayStorageLocked(appId);
                    backends[entryName] = written.Clone();
                    timestamps[entryName] = addedAt;
                    _settings.Core.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == entryName);
                    _settings.Core.Bindings.Add(new AppBinding
                    {
                        AppId = appId,
                        EntryName = entryName,
                        Fingerprint = written.Fingerprint(),
                        Source = source
                    });
                }
                SaveSettings();
                ReloadApp(appId);
                if (adapter is CodexAdapter cx)
                {
                    _ = Task.Run(async () =>
                    {
                        if (await cx.TryReloadControlSocketAsync(_cts.Token).ConfigureAwait(false))
                            _codexGateway.MarkNativeReloadVerified(DateTimeOffset.UtcNow, currentSessionsReloaded: true);
                    });
                }
                Log("MOUNT", $"Mounted \"{entryName}\" -> {adapter.Name} (native + hot-reload gateway)");
                NotifyChanged();
                return (true, $"Mounted \"{entryName}\" to {adapter.Name} (hot-reload active)");
            }

            adapter.Upsert(entryName, written);
            lock (_lock)
            {
                _settings.Core.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == entryName);
                _settings.Core.Bindings.Add(new AppBinding
                {
                    AppId = appId,
                    EntryName = entryName,
                    Fingerprint = written.Fingerprint(),
                    Source = source
                });
            }
            SaveSettings();
            ReloadApp(appId);
            Log("MOUNT", $"Mounted \"{entryName}\" -> {adapter.Name}");
            NotifyChanged();
            return (true, $"Mounted \"{entryName}\" to {adapter.Name}");
        }
        catch (Exception ex)
        {
            Log("ERR", $"Mount \"{entryName}\" -> {adapter.Name} failed: {ex.Message}");
            return (false, $"Failed: {ex.Message}");
        }
    }

    public (bool Ok, string Message) UnmountFromApp(string appId, string entryName)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return (false, $"Unknown app: {appId}");
        try
        {
            var gw = GatewayFor(appId);
            if (gw is not null)
            {
                gw.RemoveBackend(entryName);
                lock (ConfigLockFor(appId))
                {
                    try { adapter.Remove(entryName); } catch (InvalidDataException) { }
                }
                lock (_lock)
                {
                    var (backends, timestamps) = GatewayStorageLocked(appId);
                    backends.Remove(entryName);
                    timestamps.Remove(entryName);
                    _settings.Core.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == entryName);
                }
                SaveSettings();
                ReloadApp(appId);
                if (adapter is CodexAdapter cx) _ = cx.TryReloadControlSocketAsync(_cts.Token);
                Log("UNMOUNT", $"Unmounted \"{entryName}\" from {adapter.Name}");
                NotifyChanged();
                return (true, $"Unmounted \"{entryName}\" from {adapter.Name}");
            }

            adapter.Remove(entryName);
            lock (_lock) _settings.Core.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == entryName);
            SaveSettings();
            ReloadApp(appId);
            Log("UNMOUNT", $"Unmounted \"{entryName}\" from {adapter.Name}");
            NotifyChanged();
            return (true, $"Unmounted \"{entryName}\" from {adapter.Name}");
        }
        catch (Exception ex)
        {
            Log("ERR", $"Unmount \"{entryName}\" from {adapter.Name} failed: {ex.Message}");
            return (false, $"Failed: {ex.Message}");
        }
    }

    public (bool Ok, string Message) ToggleLocalMount(LocalMcpRow row, string appId)
    {
        if (row.Kind == ServiceKind.Shell)
        {
            var entryName = LocalShellEntryName;
            if (row.MountedApps.Contains(appId)) return UnmountFromApp(appId, entryName);
            McpDefinition? def;
            lock (_lock) def = LocalShellDefinitionLocked();
            if (def is null) return (false, "Local shell port not assigned yet");
            return MountToApp(appId, entryName, def, LocalShellSource);
        }

        if (row.MountedApps.Contains(appId)) return UnmountFromApp(appId, row.Name);
        return MountToApp(appId, row.Name, row.Definition, "copy");
    }

    public (bool Ok, string Message) ToggleRemoteMount(RemoteServiceView remote, string appId)
    {
        if (remote.MountedApps.Contains(appId)) return UnmountFromApp(appId, remote.EntryName);
        var def = McpDefinition.ForUrl($"http://{remote.DeviceIp}:{remote.Service.Port}{remote.Service.Path}");
        return MountToApp(appId, remote.EntryName, def, $"remote:{remote.DeviceId}/{remote.Service.Id}");
    }

    public (bool Ok, string Message) AddLocalMcp(string name, McpDefinition def)
    {
        name = name.Trim();
        if (string.IsNullOrEmpty(name)) return (false, "Name cannot be empty");
        lock (_lock)
        {
            if (_settings.Core.Services.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase) && !s.Auto))
                return (false, $"Service \"{name}\" already exists");
            var kind = def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
            _settings.Core.Services.Add(new LocalService
            {
                Id = ServiceIds.Unique(ServiceIds.FromName(name), id => _settings.Core.Services.Any(x => x.Id == id)),
                Name = name,
                Kind = kind,
                Definition = def.Clone(),
                Auto = false
            });
            AssignPortsLocked();
        }
        SaveSettings();
        _ = SyncGatewayAsync();
        ProbeDefinition("l:" + name, def);
        Log("ADD", $"Added manual MCP \"{name}\" ({def.Summary()})");
        NotifyChanged();
        return (true, $"Added \"{name}\"");
    }

    public (bool Ok, string Message) DeleteLocalMcp(string name)
    {
        bool removed;
        lock (_lock)
        {
            removed = _settings.Core.Services.RemoveAll(s => !s.Auto && string.Equals(s.Name, name, StringComparison.Ordinal)) > 0;
        }
        if (!removed) return (false, "Only manually added MCPs can be deleted here");
        SaveSettings();
        _ = SyncGatewayAsync();
        Log("DEL", $"Deleted manual MCP \"{name}\"");
        NotifyChanged();
        return (true, $"Deleted \"{name}\"");
    }

    // ---------------- 服务协调与端口分配 ----------------

    private void ReconcileServices()
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var (name, def) in CollectAppMcpsLocked())
            {
                var kind = def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
                var existing = _settings.Core.Services.FirstOrDefault(s => s.Kind is ServiceKind.Http or ServiceKind.Stdio && s.Name == name);
                if (existing is null)
                {
                    _settings.Core.Services.Add(new LocalService
                    {
                        Id = ServiceIds.Unique(ServiceIds.FromName(name), id => _settings.Core.Services.Any(x => x.Id == id)),
                        Name = name,
                        Kind = kind,
                        Definition = def.Clone(),
                        Auto = true
                    });
                    changed = true;
                }
                else if (existing.Kind != kind || existing.Definition.Fingerprint() != def.Fingerprint())
                {
                    existing.Kind = kind;
                    existing.Definition = def.Clone();
                    changed = true;
                }
            }

            if (_settings.Core.ShellEnabled && !_settings.Core.Services.Any(s => s.Kind == ServiceKind.Shell))
            {
                _settings.Core.Services.Add(new LocalService
                {
                    Id = ServiceIds.Unique(ShellAccess.ServiceId, id => _settings.Core.Services.Any(x => x.Id == id)),
                    Name = ShellAccess.EntryBaseName,
                    Kind = ServiceKind.Shell,
                    Auto = true
                });
                changed = true;
            }

            foreach (var c in _clis)
            {
                if (_settings.Core.Services.Any(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, c.Path))) continue;
                _settings.Core.Services.Add(new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(c.Name), id => _settings.Core.Services.Any(x => x.Id == id)),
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
            _ = SyncGatewayAsync();
        }
    }

    private Dictionary<string, McpDefinition> CollectAppMcpsLocked()
    {
        var map = new Dictionary<string, McpDefinition>(StringComparer.Ordinal);
        foreach (var a in _adapters)
        {
            if (!_apps.TryGetValue(a.Id, out var st)) continue;
            foreach (var e in st.Entries)
            {
                if (IsManagedEntryLocked(a.Id, e.Name)) continue;
                map.TryAdd(e.Name, e.Definition);
            }
        }
        foreach (var e in _projectEntries)
        {
            map.TryAdd(e.Name, e.Definition);
        }
        return map;
    }

    private bool IsManagedEntryLocked(string appId, string name) =>
        _settings.Core.Bindings.Any(b => b.AppId == appId && b.EntryName == name &&
            (b.Source.StartsWith("remote:", StringComparison.Ordinal) || b.Source == LocalShellSource));

    private bool AssignPortsLocked()
    {
        bool changed = false;
        int shellPort = CatalogProtocol.DefaultFirstServicePort; // 65001 专用于 Full Shell Access
        int firstOtherPort = Math.Max(shellPort + 1, _settings.Core.PortStart + 1); // 65002+

        // 1. 确保 Full Shell Access 固定占用 65001
        if (_settings.Core.Services.FirstOrDefault(s => s.Kind == ServiceKind.Shell) is { } shellSvc)
        {
            foreach (var other in _settings.Core.Services.Where(x => x.Id != shellSvc.Id && x.Port == shellPort))
            {
                other.Port = 0;
                changed = true;
            }
            if (shellSvc.Port != shellPort)
            {
                shellSvc.Port = shellPort;
                changed = true;
            }
        }

        // 2. 其他 MCP / CLI 服务严格分配 65002+
        foreach (var s in _settings.Core.Services)
        {
            if (s.Kind == ServiceKind.Shell) continue;
            bool bad = s.Port < firstOtherPort || s.Port > _settings.Core.PortEnd
                || s.Port == CatalogProtocol.Port || s.Port == shellPort
                || IsGatewayPortLocked(s.Port)
                || _settings.Core.Services.Any(x => x.Id != s.Id && x.Port == s.Port);
            if (!bad) continue;
            int wanted = s.Kind == ServiceKind.Http && Uri.TryCreate(s.Definition.Url, UriKind.Absolute, out var u) ? u.Port : 0;
            s.Port = 0;
            s.Port = wanted >= firstOtherPort && wanted <= _settings.Core.PortEnd
                && wanted != CatalogProtocol.Port && wanted != shellPort
                && !IsGatewayPortLocked(wanted)
                && !_settings.Core.Services.Any(x => x.Id != s.Id && x.Port == wanted)
                ? wanted
                : AllocatePortLocked(s.Id);
            changed = true;
        }
        return changed;
    }

    private bool IsGatewayPortLocked(int port)
    {
        if (port <= 0) return false;
        foreach (var (appId, gw) in ActiveGateways)
        {
            if (port == gw.Port || port == GatewayPortLocked(appId)) return true;
        }
        return false;
    }

    private int AllocatePortLocked(string? exceptServiceId = null)
    {
        int start = Math.Max(CatalogProtocol.DefaultFirstServicePort + 1, _settings.Core.PortStart + 1);
        for (int p = start; p <= _settings.Core.PortEnd; p++)
        {
            if (p == CatalogProtocol.Port || p == CatalogProtocol.DefaultFirstServicePort) continue;
            if (IsGatewayPortLocked(p)) continue;
            if (_settings.Core.Services.Any(s => s.Id != exceptServiceId && s.Port == p)) continue;
            if (!Gateway.IsPortFree(p)) continue;
            return p;
        }
        return 0;
    }

    private List<LocalService> ServedServices()
    {
        lock (_lock)
        {
            var inApps = CollectAppMcpsLocked().Keys.ToHashSet(StringComparer.Ordinal);
            return _settings.Core.Services.Where(s => s.Port != 0 && s.Kind switch
            {
                ServiceKind.Cli => !_clisScanned || _clis.Any(c => PathEquals(c.Path, s.CliPath)),
                ServiceKind.Shell => _settings.Core.ShellEnabled,
                _ => (!s.Auto || inApps.Contains(s.Name)) && IsServable(s.Definition)
            }).ToList();
        }
    }

    private static bool IsServable(McpDefinition def) => def.IsRemote
        ? Uri.TryCreate(def.Url, UriKind.Absolute, out var u) && u.Scheme == "http"
        : !string.IsNullOrWhiteSpace(def.Command);

    public async Task SyncGatewayAsync()
    {
        await _syncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var addresses = HostNetworks.RunningAddresses(_network.GetNetworksSnapshot());
            _gateway.SetAddresses(addresses);
            await _gateway.SyncServicesAsync(ServedServices()).ConfigureAwait(false);
        }
        finally
        {
            _syncGate.Release();
        }
        NotifyChanged();
    }

    // ---------------- 探测与 CLI 扫描 ----------------

    public void ProbeMissing()
    {
        foreach (var row in GetLocalRows())
        {
            if (row.Kind is ServiceKind.Cli or ServiceKind.Shell) continue;
            string key = "l:" + row.Name;
            if (_probeFp.TryGetValue(key, out var fp) && fp == row.Definition.Fingerprint()) continue;
            ProbeDefinition(key, row.Definition);
        }
    }

    public Task ProbeRowAsync(LocalMcpRow row)
    {
        if (row.Kind is ServiceKind.Cli or ServiceKind.Shell) return Task.CompletedTask;
        return ProbeDefinition("l:" + row.Name, row.Definition);
    }

    private Task ProbeDefinition(string key, McpDefinition def)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_probing.TryAdd(key, done.Task)) return _probing.TryGetValue(key, out var running) ? running : Task.CompletedTask;
        _probeFp[key] = def.Fingerprint();
        NotifyChanged();
        _ = Task.Run(async () =>
        {
            try
            {
                await _probeGate.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    _probes[key] = def.IsRemote
                        ? await McpClient.ProbeHttpAsync(def.Url ?? string.Empty, def.Headers, def.Transport, TimeSpan.FromSeconds(15), _cts.Token).ConfigureAwait(false)
                        : await McpClient.ProbeStdioAsync(def, TimeSpan.FromSeconds(30), _cts.Token).ConfigureAwait(false);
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
                Interlocked.Increment(ref _rev);
                _network.UpdateDiscoveryMeta(DiscoveryMeta());
                NotifyChanged();
                done.TrySetResult();
            }
        });
        return done.Task;
    }

    private async Task ScanClisAsync()
    {
        try
        {
            var found = await CliCatalog.DetectAsync(_settings.Core.CustomClis, _cts.Token).ConfigureAwait(false);
            lock (_lock)
            {
                _clis = found.Where(c => !_settings.Core.HiddenClis.Contains(c.Name)).ToList();
                _clisScanned = true;
            }
            ReconcileServices();
            await SyncGatewayAsync().ConfigureAwait(false);
            Log("CLI", $"Detected {_clis.Count} local CLI tool(s)");
        }
        catch
        {
        }
    }

    // ---------------- 远端设备发现与目录拉取 ----------------

    public async Task RefreshRemotesAsync()
    {
        var networks = _network.GetNetworksSnapshot();
        List<ServicePeerInfo> peers;
        lock (_lock)
        {
            peers = [.. _servicePeers];
        }

        var targets = new Dictionary<string, (string Ip, bool ViaGateway, string NetId, string NetName, string Hostname)>(StringComparer.Ordinal);
        foreach (var p in ServicePeerMeta.OrderByRoute(peers))
        {
            var id = ServicePeerMeta.DeviceId(p, CatalogProtocol.IsValidDeviceId);
            if (id is null || id == _deviceId) continue;
            if (!HostNetworks.IsTrustedNetwork(networks, p.NetworkId)) continue;
            var ip = HostNetworks.StripPrefix(p.Ipv4) ?? string.Empty;
            if (string.IsNullOrEmpty(ip)) continue;
            targets.TryAdd(id, (ip, PortGatewayClient.UsesGateway(p), p.NetworkId, p.NetworkName, p.Hostname));
        }

        lock (_lock)
        {
            foreach (var r in _remotes.Values)
            {
                if (!targets.ContainsKey(r.Key)) r.Online = false;
            }
        }

        await Task.WhenAll(targets.Select(async kv =>
        {
            var (key, t) = (kv.Key, kv.Value);
            var localBind = HostNetworks.LocalAddressFor(networks, t.NetId);
            CatalogDocument? doc = null;
            string? err = null;
            try
            {
                doc = await CatalogClient.GetAsync(t.Ip, t.ViaGateway, _deviceId, DeviceName, localBind, null, _cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (t.ViaGateway)
            {
                // 若通过 65000 网关失败，尝试直连 65000 兼容旧版本
                try
                {
                    doc = await CatalogClient.GetAsync(t.Ip, false, _deviceId, DeviceName, localBind, null, _cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    err = McpClient.Describe(ex);
                }
            }
            catch (Exception ex)
            {
                err = McpClient.Describe(ex);
            }

            lock (_lock)
            {
                var realKey = doc is { Id.Length: > 0 } ? doc.Id : key;
                if (!_remotes.TryGetValue(realKey, out var state))
                    _remotes[realKey] = state = new RemotePeerState { Key = realKey, Id = doc?.Id ?? key };
                state.Ip = t.Ip;
                state.NetworkId = t.NetId;
                state.NetworkName = t.NetName;
                state.Online = doc is not null;
                if (doc is not null)
                {
                    state.Id = doc.Id;
                    state.Name = doc.Name.Length > 0 ? doc.Name : t.Hostname;
                    state.Os = doc.Os;
                    state.Catalog = doc;
                    state.Error = null;
                }
                else
                {
                    state.Name = t.Hostname;
                    state.Error = err;
                }
            }
        })).ConfigureAwait(false);

        NotifyChanged();
    }

    public string CycleCliDisplayMode()
    {
        string next;
        lock (_lock)
        {
            var cur = CliDisplayModes.Normalize(_settings.Core.CliDisplay, _settings.Core.ShowLocalClis);
            next = cur switch
            {
                CliDisplayModes.RemoteOnly => CliDisplayModes.All,
                CliDisplayModes.All => CliDisplayModes.None,
                _ => CliDisplayModes.RemoteOnly
            };
            _settings.Core.CliDisplay = next;
            _settings.Core.ShowLocalClis = next == CliDisplayModes.All;
        }
        SaveSettings();
        return next;
    }

    public async Task<bool> ToggleShellAdminAsync()
    {
        bool val;
        lock (_lock)
        {
            _settings.Core.ShellAdmin = !_settings.Core.ShellAdmin;
            val = _settings.Core.ShellAdmin;
        }
        SaveSettings();
        await SyncGatewayAsync().ConfigureAwait(false);
        return val;
    }

    public bool ToggleAutoRegisterGateways()
    {
        bool val;
        lock (_lock)
        {
            _settings.AutoRegisterGateways = !_settings.AutoRegisterGateways;
            val = _settings.AutoRegisterGateways;
        }
        SaveSettings();
        return val;
    }

    public string CliDisplayMode
    {
        get { lock (_lock) return CliDisplayModes.Normalize(_settings.Core.CliDisplay, _settings.Core.ShowLocalClis); }
    }

    public bool ShellAdmin
    {
        get { lock (_lock) return _settings.Core.ShellAdmin; }
    }

    public (int Start, int End) PortRange
    {
        get { lock (_lock) return (_settings.Core.PortStart, _settings.Core.PortEnd); }
    }

    public IReadOnlyList<EmcpNetworkConfig> SavedNetworks
    {
        get { lock (_lock) return [.. _settings.SavedNetworks]; }
    }

    public async Task<(bool Ok, string Message)> SaveAndStartNetworkAsync(EmcpNetworkConfig config, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.ConfigName))
            return (false, EmcpLang.T("Config name is required", "配置名称不能为空"));
        if (string.IsNullOrWhiteSpace(config.Name))
            return (false, EmcpLang.T("Network name is required", "网络名称不能为空"));
        if (string.IsNullOrWhiteSpace(config.Id))
            config.Id = ServiceIds.FromName(config.ConfigName);
        config.ManuallyStopped = false;
        config.AutoStart = true;
        lock (_lock)
        {
            _settings.SavedNetworks.RemoveAll(n => n.Id == config.Id);
            _settings.SavedNetworks.Add(config);
        }
        SaveSettings();
        return await _network.StartManagedNetworkAsync(config, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message)> StartSavedNetworkAsync(string id, CancellationToken ct = default)
    {
        EmcpNetworkConfig? cfg;
        lock (_lock)
        {
            cfg = _settings.SavedNetworks.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (cfg is not null)
            {
                cfg.ManuallyStopped = false;
                cfg.AutoStart = true;
            }
        }
        if (cfg is null) return (false, $"Saved network '{id}' not found");
        SaveSettings();
        return await _network.StartManagedNetworkAsync(cfg, ct).ConfigureAwait(false);
    }

    public async Task<bool> StopSavedNetworkAsync(string id)
    {
        lock (_lock)
        {
            var cfg = _settings.SavedNetworks.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (cfg is not null)
            {
                cfg.ManuallyStopped = true;
                cfg.AutoStart = false;
            }
        }
        SaveSettings();
        return await _network.StopManagedNetworkAsync(id).ConfigureAwait(false);
    }

    // ---------------- IGatewayHost 实现（100% 兼容 EasyTier-With-Extension 协议） ----------------

    private static IPAddress NormalizeIp(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    private static bool IsLoopback(IPAddress ip) => ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback);

    private bool IsTrustedIp(IPAddress ip)
    {
        var norm = NormalizeIp(ip);
        var text = norm.ToString();
        var networks = _network.GetNetworksSnapshot();
        if (HostNetworks.IsTrustedAddress(networks, norm)) return true;
        lock (_lock)
        {
            return _servicePeers.Any(p => HostNetworks.StripPrefix(p.Ipv4) == text && HostNetworks.IsTrustedNetwork(networks, p.NetworkId));
        }
    }

    private string ShareStateFor(IPEndPoint remote, out bool trusted)
    {
        trusted = false;
        if (IsLoopback(NormalizeIp(remote.Address))) return CatalogShareState.Shared;
        trusted = IsTrustedIp(remote.Address);
        return trusted ? CatalogShareState.Shared : CatalogShareState.None;
    }

    public Task<AccessDecision> AuthorizeAsync(LocalService service, IPEndPoint remote, string? key, CancellationToken ct)
    {
        if (service.Kind == ServiceKind.Shell)
        {
            var ip = NormalizeIp(remote.Address);
            if (IsLoopback(ip))
            {
                string expected;
                lock (_lock) expected = _settings.Core.ShellLocalKey;
                bool ok = key is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(expected));
                return Task.FromResult(ok ? AccessDecision.Allow : AccessDecision.Deny("Local shell requires emcp local key"));
            }
        }
        return Task.FromResult(ShareStateFor(remote, out _) == CatalogShareState.Shared
            ? AccessDecision.Allow
            : AccessDecision.Deny($"{DeviceName} only shares MCP on trusted networks"));
    }

    public McpCaller DescribeCaller(IPEndPoint remote)
    {
        var ip = NormalizeIp(remote.Address).ToString();
        return new McpCaller(DeviceKeys.ForIp(ip), ip, ip);
    }

    public void OnNativeRequest(LocalService service, IPEndPoint remote)
    {
        if (!IsLoopback(NormalizeIp(remote.Address))) return;
        string entryName = service.Kind == ServiceKind.Shell ? LocalShellEntryName : service.Name;
        if (_claudeGateway.GetBackendAddedAtUtc(entryName) is { } clTs) _claudeGateway.MarkNativeReloadVerified(clTs);
        if (_codexGateway.GetBackendAddedAtUtc(entryName) is { } cxTs) _codexGateway.MarkNativeReloadVerified(cxTs);
        if (_antigravityGateway.GetBackendAddedAtUtc(entryName) is { } agTs) _antigravityGateway.MarkNativeReloadVerified(agTs);
    }

    public CatalogDocument BuildCatalog(IPEndPoint remote, string? claimedId, string claimedName, string? key)
    {
        string state = ShareStateFor(remote, out bool trusted);
        var doc = new CatalogDocument
        {
            Id = _deviceId,
            Name = DeviceName,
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
                entry.Tools = tools.Select(t => new CatalogTool { Name = JsonRpc.GetString(t, "name") ?? "", Description = JsonRpc.GetString(t, "description") }).ToList();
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
            doc.Clis.Add(new CatalogCli { Name = c.Name, DisplayName = c.DisplayName, Version = c.Version });
        }
        return doc;
    }

    public Task<CatalogReply> PairAsync(IPEndPoint remote, string? claimedId, string claimedName, CatalogPairBody body, CancellationToken ct) =>
        Task.FromResult(ShareStateFor(remote, out _) == CatalogShareState.Shared
            ? new CatalogReply { Ok = true }
            : new CatalogReply { Ok = false, Message = "Only trusted networks are shared" });

    public CatalogReply Unpair(IPEndPoint remote, string? claimedId, string? key) => new() { Ok = true };

    public CliTarget CliTargetFor(LocalService service)
    {
        if (service.Kind == ServiceKind.Shell)
        {
            bool admin;
            lock (_lock) admin = _settings.Core.ShellAdmin;
            var (shellPath, _, shellName) = ShellAccess.Resolve();
            return new CliTarget(service.Id, ShellAccess.DisplayName, shellPath, shellName, "Shell on this device", null, DeviceName, IsShell: true, Admin: admin);
        }
        CliInfo? info;
        lock (_lock) info = _clis.FirstOrDefault(c => PathEquals(c.Path, service.CliPath));
        return new CliTarget(service.Id, info?.DisplayName ?? service.Name, service.CliPath ?? "", info?.Version ?? "",
            service.CliDescription ?? info?.Description ?? "Command-line tool", service.CliCwd, DeviceName);
    }

    public void OnCliCall(CliCallRecord record)
    {
        try
        {
            File.AppendAllText(_files.PathOf("audit.log"), JsonSerializer.Serialize(record, McpJson.Options) + "\n");
            Log("AUDIT", $"CLI call {record.Cli} from {record.Device} ({record.RemoteIp}) exit={record.ExitCode} ({record.DurationMs}ms)");
        }
        catch
        {
        }
    }

    // ---------------- 只读视图快照（供 TUI 与 CLI 子命令渲染） ----------------

    public string LocalShellEntryName => ServiceIds.FromName($"{ShellAccess.EntryBaseName}-{DeviceName}");

    private McpDefinition? LocalShellDefinitionLocked()
    {
        if (_settings.Core.Services.FirstOrDefault(x => x.Kind == ServiceKind.Shell) is not { Port: > 0 } s) return null;
        var def = McpDefinition.ForUrl($"http://127.0.0.1:{s.Port}{s.PublicPath}");
        def.Headers[CatalogProtocol.KeyHeader] = _settings.Core.ShellLocalKey;
        return def;
    }

    public IReadOnlyList<AppSummary> GetAppSummaries()
    {
        lock (_lock)
        {
            return _adapters.Select(a =>
            {
                _apps.TryGetValue(a.Id, out var st);
                return new AppSummary(
                    a.Id,
                    a.Name,
                    a.ConfigPath,
                    st.Installed,
                    st.Entries?.Count ?? 0,
                    st.Error,
                    GatewayFor(a.Id) is not null);
            }).ToList();
        }
    }

    public IReadOnlyList<LocalMcpRow> GetLocalRows()
    {
        var rows = new List<LocalMcpRow>();
        lock (_lock)
        {
            var byName = new Dictionary<string, (McpDefinition Def, HashSet<string> Apps, bool IsProject)>(StringComparer.Ordinal);
            foreach (var a in _adapters)
            {
                if (!_apps.TryGetValue(a.Id, out var st)) continue;
                foreach (var e in st.Entries)
                {
                    if (IsManagedEntryLocked(a.Id, e.Name)) continue;
                    if (!byName.TryGetValue(e.Name, out var entry))
                        byName[e.Name] = entry = (e.Definition, new HashSet<string>(StringComparer.Ordinal), false);
                    entry.Apps.Add(a.Id);
                }
            }
            foreach (var e in _projectEntries)
            {
                if (!byName.ContainsKey(e.Name))
                    byName[e.Name] = (e.Definition, new HashSet<string>(StringComparer.Ordinal), true);
            }

            foreach (var (name, item) in byName)
            {
                var svc = _settings.Core.Services.FirstOrDefault(s => s.Kind is ServiceKind.Http or ServiceKind.Stdio && s.Name == name);
                var status = svc is not null ? _gateway.StatusOf(svc.Id) : null;
                _probes.TryGetValue("l:" + name, out var probe);
                rows.Add(new LocalMcpRow(
                    name,
                    svc?.Id ?? ServiceIds.FromName(name),
                    item.Def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio,
                    item.Def,
                    item.Apps,
                    svc?.Port ?? 0,
                    status?.Running ?? false,
                    status?.Sessions ?? 0,
                    svc?.Auto ?? true,
                    item.IsProject,
                    probe,
                    _probing.ContainsKey("l:" + name)));
            }

            foreach (var s in _settings.Core.Services.Where(s => s.Kind is ServiceKind.Http or ServiceKind.Stdio && !s.Auto && !byName.ContainsKey(s.Name)))
            {
                var status = _gateway.StatusOf(s.Id);
                _probes.TryGetValue("l:" + s.Name, out var probe);
                rows.Add(new LocalMcpRow(
                    s.Name,
                    s.Id,
                    s.Kind,
                    s.Definition,
                    new HashSet<string>(StringComparer.Ordinal),
                    s.Port,
                    status?.Running ?? false,
                    status?.Sessions ?? 0,
                    false,
                    false,
                    probe,
                    _probing.ContainsKey("l:" + s.Name)));
            }

            // Full Shell Access
            if (_settings.Core.Services.FirstOrDefault(s => s.Kind == ServiceKind.Shell) is { } shellSvc)
            {
                var shellApps = _settings.Core.Bindings
                    .Where(b => b.Source == LocalShellSource)
                    .Where(b => _apps.TryGetValue(b.AppId, out var st) && st.Entries.Any(e => e.Name == b.EntryName))
                    .Select(b => b.AppId)
                    .ToHashSet(StringComparer.Ordinal);
                var status = _gateway.StatusOf(shellSvc.Id);
                rows.Add(new LocalMcpRow(
                    ShellAccess.DisplayName,
                    shellSvc.Id,
                    ServiceKind.Shell,
                    LocalShellDefinitionLocked() ?? new McpDefinition(),
                    shellApps,
                    shellSvc.Port,
                    status?.Running ?? false,
                    status?.Sessions ?? 0,
                    true,
                    false,
                    null,
                    false));
            }

            // 本机 CLI（仅当显示模式为 all 时列出）
            if (_settings.Core.ShowLocalCliRows)
            {
                foreach (var s in _settings.Core.Services.Where(s => s.Kind == ServiceKind.Cli))
                {
                    var status = _gateway.StatusOf(s.Id);
                    rows.Add(new LocalMcpRow(
                        s.Name,
                        s.Id,
                        ServiceKind.Cli,
                        new McpDefinition { Transport = McpTransport.Stdio, Command = s.CliPath },
                        new HashSet<string>(StringComparer.Ordinal),
                        s.Port,
                        status?.Running ?? false,
                        status?.Sessions ?? 0,
                        true,
                        false,
                        null,
                        false));
                }
            }
        }

        return rows
            .OrderBy(r => r.Kind switch { ServiceKind.Http => 0, ServiceKind.Stdio => 1, ServiceKind.Shell => 2, _ => 3 })
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<RemoteDeviceView> GetRemoteDevices()
    {
        lock (_lock)
        {
            var result = new List<RemoteDeviceView>();
            bool showRemoteCli = _settings.Core.ShowRemoteCliRows;
            foreach (var d in _remotes.Values.OrderByDescending(x => x.Online).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var svcs = new List<RemoteServiceView>();
                if (d.Catalog is { State: CatalogShareState.Shared } cat)
                {
                    foreach (var s in cat.Services)
                    {
                        if (s.Kind == "cli" && !showRemoteCli) continue;
                        // 过滤对端 AI 应用配置里回环挂载自身 Shell 后被二次导出的重复 HTTP 条目（如 full-shell-access-for-cli-gaming）
                        if (s.Kind == "http" && IsReexportedShellEntry(s.Name)) continue;
                        var entryName = ServiceIds.FromName($"{s.Name}-{d.Name}");
                        var source = $"remote:{d.Id}/{s.Id}";
                        var mounted = _settings.Core.Bindings
                            .Where(b => b.Source == source)
                            .Where(b => _apps.TryGetValue(b.AppId, out var st) && st.Entries.Any(e => e.Name == b.EntryName))
                            .Select(b => b.AppId)
                            .ToHashSet(StringComparer.Ordinal);
                        svcs.Add(new RemoteServiceView(d.Id, d.Name, d.Ip, s, entryName, mounted));
                    }
                }
                result.Add(new RemoteDeviceView(
                    d.Id,
                    d.Name,
                    d.Ip,
                    d.Os,
                    d.NetworkId,
                    d.NetworkName,
                    d.Online,
                    d.Catalog?.State ?? (d.Error is not null ? "error" : "offline"),
                    d.Error,
                    svcs));
            }
            return result;
        }
    }

    public IReadOnlyList<GatewayInfo> GetGatewayInfos()
    {
        var list = new List<GatewayInfo>();
        AddGatewayInfo(list, "claude", "Claude Code CLI", "native notifications/tools/list_changed + ~/.claude.json", _claudeGateway, false);
        var codexAdapter = _adapters.OfType<CodexAdapter>().FirstOrDefault();
        bool codexSock = codexAdapter is not null && File.Exists(codexAdapter.ControlSocketPath);
        AddGatewayInfo(list, "codex", "Codex CLI / App", "compat meta-tools + list_changed + control socket + config.toml", _codexGateway, codexSock);
        AddGatewayInfo(list, "kimi", "Kimi Code CLI", "compat meta-tools + ~/.kimi-code/mcp.json", _kimiGateway, false);
        AddGatewayInfo(list, "grok", "Grok Build CLI", "compat meta-tools + ~/.grok/config.toml", _grokGateway, false);
        AddGatewayInfo(list, "deepseek", "DeepSeek Harness", "compat meta-tools + ~/.dsh/cordis.patch.yml", _deepseekGateway, false);
        return list;
    }

    private void AddGatewayInfo(List<GatewayInfo> list, string appId, string appName, string mode, AntigravityMcpGateway gw, bool controlSocket)
    {
        bool registered = false;
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is not null)
        {
            try
            {
                registered = adapter.Read().Any(e => AntigravityMcpGateway.IsGatewayServerName(e.Name));
            }
            catch
            {
            }
        }
        var entries = gw.ReadEntries();
        list.Add(new GatewayInfo(
            appId,
            appName,
            mode,
            gw.Listening,
            gw.Url,
            gw.Port,
            gw.SessionCount,
            entries.Count,
            entries.Select(e => e.Name).ToList(),
            registered,
            gw.CompatToolsEnabled,
            controlSocket));
    }

    private static bool PathEquals(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static bool IsReexportedShellEntry(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.StartsWith(ShellAccess.EntryBaseName + "-", StringComparison.OrdinalIgnoreCase)
            || name.Equals(ShellAccess.EntryBaseName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("full-shell-access-", StringComparison.OrdinalIgnoreCase));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        _watcher?.Dispose();
        if (_tickTask is not null)
        {
            try { await _tickTask.ConfigureAwait(false); } catch { }
        }
        await _claudeGateway.DisposeAsync().ConfigureAwait(false);
        await _codexGateway.DisposeAsync().ConfigureAwait(false);
        await _kimiGateway.DisposeAsync().ConfigureAwait(false);
        await _grokGateway.DisposeAsync().ConfigureAwait(false);
        await _deepseekGateway.DisposeAsync().ConfigureAwait(false);
        await _antigravityGateway.DisposeAsync().ConfigureAwait(false);
        await _gateway.DisposeAsync().ConfigureAwait(false);
        await _network.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed class RemotePeerState
    {
        public string Key { get; init; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Ip { get; set; } = string.Empty;
        public string Os { get; set; } = string.Empty;
        public string NetworkId { get; set; } = string.Empty;
        public string NetworkName { get; set; } = string.Empty;
        public bool Online { get; set; }
        public CatalogDocument? Catalog { get; set; }
        public string? Error { get; set; }
    }
}
