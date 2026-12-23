using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.PluginKit;
using McpShare.Mcp;
using McpShare.Net;

namespace Emcp.Net;

/// <summary>用户通过 emcp 配置的独立 EasyTier 组网参数。</summary>
public sealed class EmcpNetworkConfig
{
    public const string ProtocolDefault = "default";
    public const string ProtocolKcp = "kcp";
    public const string ProtocolQuic = "quic";

    public string Id { get; set; } = string.Empty;
    /// <summary>用户自定义的配置显示名称（留空时回退为 <see cref="Name"/>）。</summary>
    public string ConfigName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Secret { get; set; } = string.Empty;
    /// <summary>EasyTier 节点名（--hostname，留空时使用本机主机名）。</summary>
    public string Hostname { get; set; } = string.Empty;
    public string PeerProtocol { get; set; } = PeerAddresses.Tcp;
    public string PeerUrl { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(ConfigName) ? Name : ConfigName.Trim();
    /// <summary>留空时使用 EasyTier DHCP（-d）。</summary>
    public string? StaticIpv4 { get; set; }
    /// <summary>
    /// 虚拟网内 TCP 代理协议（与 Peer URL 协议独立）：
    /// <c>default</c>（不启用代理，原生透传）、<c>kcp</c>（<c>--enable-kcp-proxy</c>）、<c>quic</c>（<c>--enable-quic-proxy</c>）。
    /// </summary>
    public string ProxyProtocol { get; set; } = ProtocolDefault;
    /// <summary>
    /// UDP 前向纠错（FEC，需 EasyTier 2.7.1+）：开启时启用 <c>--enable-udp-fec</c>，
    /// 并按 <see cref="ProxyProtocol"/> 自动附加 <c>--enable-udp-fec-kcp</c> 或 <c>--enable-udp-fec-quic</c>。
    /// </summary>
    public bool Fec { get; set; }
    /// <summary>完全信任该网络（与 EasyTier-With-Extension 保持一致的安全模型）。</summary>
    public bool Trusted { get; set; } = true;
    /// <summary>启动 emcp 时自动连接（默认开启；仅在用户手动停止后置为 true 才不自动连）。</summary>
    public bool ManuallyStopped { get; set; }
    /// <summary>兼容旧版配置字段。</summary>
    public bool AutoStart { get; set; } = true;

    public static string NormalizeProxyProtocol(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            ProtocolKcp => ProtocolKcp,
            ProtocolQuic => ProtocolQuic,
            _ => ProtocolDefault
        };
}

public sealed class DetachedCoreRecord
{
    public string Id { get; set; } = string.Empty;
    public int Pid { get; set; }
    public bool UseSudo { get; set; }
    public string LogPath { get; set; } = string.Empty;
    public EmcpNetworkConfig Config { get; set; } = new();
}

/// <summary>
/// 独立网络宿主：让 emcp 脱离 EasyTier-With-Extension 桌面主程序也能独立运行，
/// 同时复用 <see cref="PortGateway"/>（TCP/UDP 65000）与 <see cref="DiscoveryService"/>（<c>host.discovery</c>），
/// 实现与 EasyTier-With-Extension 的 <c>mcp-share</c> 插件 100% 协议互通。
/// </summary>
public sealed class StandaloneNetworkHost : IGatewayRegistrar, IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly int _gatewayPort;
    private readonly bool _enableNetworkServices;
    private readonly string? _dataDir;
    private readonly Action<string> _log;
    private readonly PortGateway _portGateway;
    private readonly DiscoveryService _discovery;
    private readonly ConcurrentDictionary<string, ManagedCoreProcess> _managedCores = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();

    private List<HostNetworkStatus> _networks = [];
    private List<HostPeerInfo> _peers = [];
    private HashSet<string> _untrustedNetworkIds = new(StringComparer.Ordinal);
    private bool _customTopology;
    private Task? _pollTask;
    private bool _started;
    private int _disposed;

    public event Action? NetworksChanged;
    public event Action<List<ServicePeerInfo>>? DiscoveryUpdated;

    public StandaloneNetworkHost(
        Action<string>? log = null,
        int gatewayPort = PortGatewayProtocol.Port,
        bool enableNetworkServices = true,
        string? dataDirectory = null)
    {
        _log = log ?? (_ => { });
        _gatewayPort = gatewayPort;
        _enableNetworkServices = enableNetworkServices;
        _dataDir = string.IsNullOrWhiteSpace(dataDirectory) ? null : dataDirectory;
        _portGateway = new PortGateway(GetNetworksSnapshot, gatewayPort)
        {
            Log = msg => _log($"[gateway] {msg}")
        };
        _discovery = new DiscoveryService(
            GetNetworksSnapshot,
            GetPeersSnapshot,
            gateway: _portGateway);
        _discovery.DiscoveryUpdated += (pluginId, peers) =>
        {
            if (string.Equals(pluginId, CatalogProtocol.GatewayService, StringComparison.Ordinal))
            {
                DiscoveryUpdated?.Invoke(peers);
            }
        };
    }

    public int GatewayPort => _gatewayPort;
    public bool GatewayListening => _portGateway.ListeningAddresses.Count > 0;
    public IReadOnlyList<IPAddress> ListeningAddresses => _portGateway.ListeningAddresses;
    public string? EasyTierCorePath => ResolveEasyTierBinary("easytier-core");
    public string? EasyTierCliPath => ResolveEasyTierBinary("easytier-cli");

    public void SetUntrustedNetworks(IEnumerable<string> networkIds)
    {
        lock (_lock)
        {
            _untrustedNetworkIds = new HashSet<string>(networkIds, StringComparer.Ordinal);
        }
        RefreshSnapshot();
    }

    public bool ToggleNetworkTrust(string networkId)
    {
        bool nowTrusted;
        lock (_lock)
        {
            if (_untrustedNetworkIds.Remove(networkId))
                nowTrusted = true;
            else
            {
                _untrustedNetworkIds.Add(networkId);
                nowTrusted = false;
            }
        }
        RefreshSnapshot();
        return nowTrusted;
    }

    public IReadOnlySet<string> GetUntrustedNetworks()
    {
        lock (_lock) return new HashSet<string>(_untrustedNetworkIds, StringComparer.Ordinal);
    }

    /// <summary>注入自定义网络与节点列表（供测试或自定义拓扑使用）。</summary>
    public void SetCustomTopology(IReadOnlyList<HostNetworkStatus> networks, IReadOnlyList<HostPeerInfo>? peers = null)
    {
        lock (_lock)
        {
            _customTopology = true;
            _networks = networks.ToList();
            _peers = peers?.ToList() ?? [];
        }
        NetworksChanged?.Invoke();
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        AdoptDetachedNetworks();
        RefreshSnapshot();
        if (_enableNetworkServices)
        {
            _portGateway.Start();
            _discovery.Start();
            _pollTask = Task.Run(PollLoopAsync);
        }
    }

    public bool IsManagedNetworkRunning(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (!_managedCores.TryGetValue(id, out var m)) return false;
        if (!m.HasExited) return true;
        _managedCores.TryRemove(id, out _);
        DeleteDetachedCoreRecord(id);
        return false;
    }

    /// <summary>
    /// 启动时自动接管已在后台独立运行的 easytier-core 进程，避免重启 emcp 时重连网络。
    /// </summary>
    public int AdoptDetachedNetworks(Func<int, bool>? pidAliveProbe = null)
    {
        var dir = CoresDir;
        if (dir is null || !Directory.Exists(dir)) return 0;
        var probe = pidAliveProbe ?? IsEasyTierPidAlive;
        int adopted = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var rec = JsonSerializer.Deserialize<DetachedCoreRecord>(File.ReadAllText(file));
                if (rec is null || string.IsNullOrWhiteSpace(rec.Id) || rec.Pid <= 0)
                {
                    TryDeleteFile(file);
                    continue;
                }
                if (probe(rec.Pid))
                {
                    _managedCores[rec.Id] = ManagedCoreProcess.Detached(rec.Id, rec.Config, rec.Pid, rec.UseSudo, rec.LogPath, probe);
                    _log($"[easytier] Reattached to running network \"{rec.Config.DisplayName}\" (PID {rec.Pid})");
                    adopted++;
                }
                else
                {
                    TryDeleteFile(file);
                }
            }
            catch
            {
                TryDeleteFile(file);
            }
        }
        return adopted;
    }

    private string? CoresDir => _dataDir is null ? null : Path.Combine(_dataDir, "cores");
    private string? LogsDir => _dataDir is null ? null : Path.Combine(_dataDir, "logs");

    private static string SanitizeFileId(string id)
    {
        var chars = id.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var s = new string(chars).Trim('_');
        return string.IsNullOrEmpty(s) ? "default" : s;
    }

    private string? CoreRecordPath(string id) =>
        CoresDir is { } d ? Path.Combine(d, SanitizeFileId(id) + ".json") : null;

    internal void SaveDetachedCoreRecord(DetachedCoreRecord record)
    {
        var path = CoreRecordPath(record.Id);
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(record));
        }
        catch
        {
        }
    }

    private void DeleteDetachedCoreRecord(string id)
    {
        var path = CoreRecordPath(id);
        if (path is not null) TryDeleteFile(path);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    internal static bool IsEasyTierPidAlive(int pid)
    {
        if (pid <= 0) return false;
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var statusPath = $"/proc/{pid}/status";
                var cmdlinePath = $"/proc/{pid}/cmdline";
                if (!File.Exists(cmdlinePath)) return false;
                if (File.Exists(statusPath))
                {
                    foreach (var line in File.ReadLines(statusPath))
                    {
                        if (line.StartsWith("State:", StringComparison.Ordinal))
                        {
                            if (line.Contains("\tZ", StringComparison.Ordinal) || line.Contains(" Z ", StringComparison.Ordinal))
                                return false;
                            break;
                        }
                    }
                }
                var raw = File.ReadAllText(cmdlinePath).Replace('\0', ' ');
                return raw.Contains("easytier-core", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public void RegisterDiscovery(int port, object meta)
    {
        if (!_enableNetworkServices) return;
        var el = JsonSerializer.SerializeToElement(meta);
        _discovery.RegisterService(CatalogProtocol.GatewayService, port, "tcp", el, null);
    }

    public void UpdateDiscoveryMeta(object meta)
    {
        if (!_enableNetworkServices) return;
        var el = JsonSerializer.SerializeToElement(meta);
        _discovery.UpdateMeta(CatalogProtocol.GatewayService, el, null);
    }

    public List<ServicePeerInfo> GetServicePeers() =>
        _discovery.GetServicePeers(CatalogProtocol.GatewayService);

    public List<HostNetworkStatus> GetNetworksSnapshot()
    {
        lock (_lock) return [.. _networks];
    }

    public List<HostPeerInfo> GetPeersSnapshot(string? networkId = null)
    {
        lock (_lock)
        {
            var result = new List<HostPeerInfo>();
            foreach (var p in _peers)
            {
                if (string.IsNullOrWhiteSpace(networkId) || string.Equals(p.NetworkId, networkId, StringComparison.Ordinal))
                    result.Add(p);
            }
            return result;
        }
    }

    // ---------------- IGatewayRegistrar（同进程直连 PortGateway） ----------------

    public Task<GatewayRegisterResult> RegisterGatewayAsync(string service, int tcpPort, int udpPort)
    {
        var result = _portGateway.Register(CatalogProtocol.GatewayService, new GatewayRegisterParams
        {
            Service = service,
            TcpPort = tcpPort,
            UdpPort = udpPort
        });
        return Task.FromResult(result);
    }

    public Task UnregisterGatewayAsync(string service, string? kind = null)
    {
        _portGateway.Unregister(CatalogProtocol.GatewayService, service, kind);
        return Task.CompletedTask;
    }

    // ---------------- 独立启动 / 停止 easytier-core ----------------

    public static IReadOnlyList<string> ExpandPeerUrls(string? rawPeerUrl, string? defaultScheme = null)
    {
        if (string.IsNullOrWhiteSpace(rawPeerUrl)) return [];
        var scheme = string.IsNullOrWhiteSpace(defaultScheme) ? PeerAddresses.Tcp : defaultScheme.Trim().ToLowerInvariant();
        var entries = rawPeerUrl.Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return PeerAddresses.Expand(scheme, entries);
    }

    public static List<string> BuildEasyTierArgs(EmcpNetworkConfig config, bool includeFec = true)
    {
        var args = new List<string>
        {
            "--network-name", config.Name,
            "--network-secret", config.Secret
        };
        if (!string.IsNullOrWhiteSpace(config.Hostname))
        {
            args.Add("--hostname");
            args.Add(config.Hostname.Trim());
        }
        foreach (var peer in ExpandPeerUrls(config.PeerUrl, config.PeerProtocol))
        {
            args.Add("-p");
            args.Add(peer);
        }
        if (!string.IsNullOrWhiteSpace(config.StaticIpv4))
        {
            args.Add("--ipv4");
            args.Add(config.StaticIpv4.Trim());
        }
        else
        {
            args.Add("-d");
        }

        var proto = EmcpNetworkConfig.NormalizeProxyProtocol(config.ProxyProtocol);
        if (proto == EmcpNetworkConfig.ProtocolKcp)
            args.Add("--enable-kcp-proxy");
        else if (proto == EmcpNetworkConfig.ProtocolQuic)
            args.Add("--enable-quic-proxy");

        if (includeFec && config.Fec)
        {
            args.Add("--enable-udp-fec");
            if (proto == EmcpNetworkConfig.ProtocolKcp)
                args.Add("--enable-udp-fec-kcp");
            else if (proto == EmcpNetworkConfig.ProtocolQuic)
                args.Add("--enable-udp-fec-quic");
        }

        return args;
    }

    public async Task<(bool Ok, string Message)> StartManagedNetworkAsync(EmcpNetworkConfig config, CancellationToken ct = default)
    {
        var corePath = EasyTierCorePath;
        if (string.IsNullOrEmpty(corePath))
        {
            return (false, "easytier-core not found (install it to PATH or ~/.emcp/bin/)");
        }

        var id = string.IsNullOrWhiteSpace(config.Id) ? $"emcp-{config.Name}" : config.Id;
        if (_managedCores.TryGetValue(id, out var existing))
        {
            if (!existing.HasExited)
                return (true, $"Network '{config.DisplayName}' is already running (PID {existing.Pid})");
            _managedCores.TryRemove(id, out _);
            DeleteDetachedCoreRecord(id);
        }

        bool useSudo = false;
        if (OperatingSystem.IsLinux())
        {
            var (okPriv, sudoFallback, privMsg) = PrepareLinuxCorePrivilege(corePath);
            if (!okPriv)
                return (false, privMsg);
            useSudo = sudoFallback;
            if (!string.IsNullOrEmpty(privMsg))
                _log($"[easytier] {privMsg}");
        }

        bool fecDowngraded = false;
        var args = BuildEasyTierArgs(config, includeFec: true);
        try
        {
            if (OperatingSystem.IsLinux() && _dataDir is not null)
            {
                var logDir = LogsDir!;
                Directory.CreateDirectory(logDir);
                var logPath = Path.Combine(logDir, $"easytier-{SanitizeFileId(id)}.log");
                long logOffset = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;

                var pid = SpawnDetachedLinuxCore(corePath, args, useSudo, logPath);
                if (pid <= 0) return (false, "Failed to start detached easytier-core process");

                if (config.Fec)
                {
                    var earlyErr = await ProbeEarlyUnsupportedFecDetachedAsync(pid, logPath, logOffset, ct).ConfigureAwait(false);
                    if (earlyErr is not null)
                    {
                        fecDowngraded = true;
                        _log($"[easytier:{config.Name}] Core rejected UDP FEC flags ({earlyErr}); retrying without FEC (requires EasyTier 2.7.1+)");
                        pid = SpawnDetachedLinuxCore(corePath, BuildEasyTierArgs(config, includeFec: false), useSudo, logPath);
                        if (pid <= 0) return (false, "Failed to start detached easytier-core process");
                    }
                }

                var managedDetached = ManagedCoreProcess.Detached(id, config, pid, useSudo, logPath, IsEasyTierPidAlive);
                _managedCores[id] = managedDetached;
                SaveDetachedCoreRecord(new DetachedCoreRecord
                {
                    Id = id,
                    Pid = pid,
                    UseSudo = useSudo,
                    LogPath = logPath,
                    Config = config
                });
                _log($"[easytier] Started detached network \"{config.DisplayName}\" (PID {pid}, proxy={EmcpNetworkConfig.NormalizeProxyProtocol(config.ProxyProtocol)}, fec={(config.Fec && !fecDowngraded ? "on" : "off")})");
                RefreshSnapshot();
                return fecDowngraded
                    ? (true, $"Started easytier-core (PID {pid}) without FEC (core < 2.7.1)")
                    : (true, $"Started easytier-core (PID {pid}), waiting for virtual IP...");
            }

            var proc = SpawnCore(corePath, args, useSudo);
            if (proc is null) return (false, "Failed to start easytier-core process");

            if (config.Fec)
            {
                // Detect older easytier-core (< 2.7.1) that rejects --enable-udp-fec* immediately
                var earlyErr = await ProbeEarlyUnsupportedFecAsync(proc, ct).ConfigureAwait(false);
                if (earlyErr is not null)
                {
                    try { proc.Dispose(); } catch { }
                    fecDowngraded = true;
                    _log($"[easytier:{config.Name}] Core rejected UDP FEC flags ({earlyErr}); retrying without FEC (requires EasyTier 2.7.1+)");
                    proc = SpawnCore(corePath, BuildEasyTierArgs(config, includeFec: false), useSudo);
                    if (proc is null) return (false, "Failed to start easytier-core process");
                }
            }

            var managed = ManagedCoreProcess.Attached(id, config, proc);
            _managedCores[id] = managed;
            _ = Task.Run(() => DrainOutputAsync(managed));
            _log($"[easytier] Started network \"{config.Name}\" (PID {proc.Id}, proxy={EmcpNetworkConfig.NormalizeProxyProtocol(config.ProxyProtocol)}, fec={(config.Fec && !fecDowngraded ? "on" : "off")})");
            RefreshSnapshot();
            return fecDowngraded
                ? (true, $"Started easytier-core (PID {proc.Id}) without FEC (core < 2.7.1)")
                : (true, $"Started easytier-core (PID {proc.Id}), waiting for virtual IP...");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to start easytier-core: {ex.Message}");
        }
    }

    internal static (bool Ok, bool UseSudo, string Message) ResolveLinuxCoreLaunch(
        string corePath,
        bool isRoot,
        bool hasCap,
        Func<bool> trySudoSetcap,
        Func<bool> canPasswordlessSudo)
    {
        if (isRoot || hasCap)
            return (true, false, string.Empty);

        if (trySudoSetcap())
            return (true, false, $"Granted cap_net_admin,cap_net_raw+ep to {corePath}");

        if (canPasswordlessSudo())
            return (true, true, "Launching easytier-core via passwordless sudo");

        return (false, false,
            $"easytier-core lacks CAP_NET_ADMIN (Operation not permitted). Run once: sudo setcap cap_net_admin,cap_net_raw+ep {corePath} (or run emcp with sudo).");
    }

    private static (bool Ok, bool UseSudo, string Message) PrepareLinuxCorePrivilege(string corePath)
    {
        var probe = LinuxCoreProbe.Detect(corePath);
        return ResolveLinuxCoreLaunch(
            corePath,
            probe.IsRoot,
            probe.HasCapability,
            trySudoSetcap: () => TryGrantNetAdminViaSudoSetcap(corePath, probe),
            canPasswordlessSudo: CanPasswordlessSudo);
    }

    private static bool TryGrantNetAdminViaSudoSetcap(string corePath, LinuxCoreProbe probe)
    {
        if (probe.IsNosuid || probe.SetcapPath is null || ProcessLauncher.Resolve("sudo") is null) return false;
        try
        {
            var psi = new ProcessStartInfo("sudo")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add(probe.SetcapPath);
            psi.ArgumentList.Add(LinuxCorePrivilege.Capabilities);
            psi.ArgumentList.Add(corePath);
            using var p = Process.Start(psi);
            if (p is null || !p.WaitForExit(3000) || p.ExitCode != 0) return false;
            return LinuxCoreProbe.Detect(corePath).HasCapability;
        }
        catch
        {
            return false;
        }
    }

    private static bool CanPasswordlessSudo()
    {
        if (ProcessLauncher.Resolve("sudo") is null) return false;
        try
        {
            var psi = new ProcessStartInfo("sudo")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("true");
            using var p = Process.Start(psi);
            return p is not null && p.WaitForExit(2000) && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static Process? SpawnCore(string corePath, List<string> args, bool useSudo = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = useSudo ? "sudo" : corePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (useSudo)
        {
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add(corePath);
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi);
    }

    private static async Task<string?> ProbeEarlyUnsupportedFecAsync(Process proc, CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(450);
            try { await proc.WaitForExitAsync(probeCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return null; }

            if (!proc.HasExited || proc.ExitCode == 0) return null;
            var err = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            if (err.Contains("enable-udp-fec", StringComparison.OrdinalIgnoreCase)
                || err.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase)
                || err.Contains("unrecognized", StringComparison.OrdinalIgnoreCase))
            {
                return err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "unsupported flag";
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static int SpawnDetachedLinuxCore(string corePath, List<string> args, bool useSudo, string logPath)
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("log=\"$1\"; shift; if command -v setsid >/dev/null 2>&1; then setsid \"$@\" </dev/null >>\"$log\" 2>&1 & else nohup \"$@\" </dev/null >>\"$log\" 2>&1 & fi; echo $!");
        psi.ArgumentList.Add("_");
        psi.ArgumentList.Add(logPath);
        if (useSudo)
        {
            psi.ArgumentList.Add("sudo");
            psi.ArgumentList.Add("-n");
        }
        psi.ArgumentList.Add(corePath);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var launcher = Process.Start(psi);
        if (launcher is null) return 0;
        var stdout = launcher.StandardOutput.ReadToEnd().Trim();
        launcher.WaitForExit(3000);
        return int.TryParse(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim(), out var pid) ? pid : 0;
    }

    private static async Task<string?> ProbeEarlyUnsupportedFecDetachedAsync(int pid, string logPath, long logOffset, CancellationToken ct)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(450);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
                if (!IsEasyTierPidAlive(pid))
                {
                    if (!File.Exists(logPath)) return null;
                    using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (logOffset > 0 && logOffset < fs.Length) fs.Seek(logOffset, SeekOrigin.Begin);
                    using var sr = new StreamReader(fs);
                    var err = await sr.ReadToEndAsync(ct).ConfigureAwait(false);
                    if (err.Contains("enable-udp-fec", StringComparison.OrdinalIgnoreCase)
                        || err.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase)
                        || err.Contains("unrecognized", StringComparison.OrdinalIgnoreCase))
                    {
                        return err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "unsupported flag";
                    }
                    return null;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public Task<bool> StopManagedNetworkAsync(string id)
    {
        DeleteDetachedCoreRecord(id);
        if (!_managedCores.TryRemove(id, out var managed)) return Task.FromResult(false);
        managed.StopAndKill();
        _log($"[easytier] Stopped network \"{managed.Config.DisplayName}\" (PID {managed.Pid})");
        RefreshSnapshot();
        return Task.FromResult(true);
    }

    public IReadOnlyList<(string Id, EmcpNetworkConfig Config, bool Running, int Pid)> GetManagedNetworks() =>
        _managedCores.Values.Select(m => (m.Id, m.Config, !m.HasExited, m.Pid)).ToList();

    private async Task DrainOutputAsync(ManagedCoreProcess managed)
    {
        if (managed.Process is null) return;
        try
        {
            while (await managed.Process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line)) _log($"[easytier:{managed.Config.Name}] {line}");
            }
        }
        catch
        {
        }
    }

    // ---------------- 自动探测虚拟网卡与 easytier-cli 节点 ----------------

    private async Task PollLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4), _cts.Token).ConfigureAwait(false);
                RefreshSnapshot();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    public void RefreshSnapshot()
    {
        if (!_enableNetworkServices) return;
        lock (_lock)
        {
            if (_customTopology) return;
        }

        var detected = DetectVirtualNetworks();
        var cliPeers = QueryEasyTierCliPeers(detected);

        bool changed;
        lock (_lock)
        {
            foreach (var n in detected)
            {
                n.Trusted = true;
            }
            changed = !NetworksEqual(_networks, detected);
            _networks = detected;
            _peers = cliPeers;
        }
        if (changed) NetworksChanged?.Invoke();
    }

    private static bool NetworksEqual(List<HostNetworkStatus> a, List<HostNetworkStatus> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].NetworkId != b[i].NetworkId || a[i].Ipv4 != b[i].Ipv4 || a[i].Running != b[i].Running || a[i].Trusted != b[i].Trusted)
                return false;
        }
        return true;
    }

    private static List<HostNetworkStatus> DetectVirtualNetworks()
    {
        var result = new List<HostNetworkStatus>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;

                var name = nic.Name ?? string.Empty;
                var desc = nic.Description ?? string.Empty;
                bool looksVirtual =
                    name.Contains("easytier", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("easytier", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("wintun", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("tun", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("utun", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("et", StringComparison.OrdinalIgnoreCase);

                if (!looksVirtual) continue;

                var props = nic.GetIPProperties();
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = uni.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue; // link-local

                    int prefix = uni.PrefixLength > 0 ? uni.PrefixLength : 24;
                    var ipStr = $"{uni.Address}/{prefix}";
                    result.Add(new HostNetworkStatus
                    {
                        NetworkId = $"nic:{name}",
                        DisplayName = name,
                        NetworkName = desc.Length > 0 ? desc : name,
                        Running = true,
                        Ipv4 = ipStr,
                        Hostname = Environment.MachineName,
                        Trusted = true
                    });
                }
            }
        }
        catch
        {
        }
        return result;
    }

    private List<HostPeerInfo> QueryEasyTierCliPeers(List<HostNetworkStatus> networks)
    {
        var cli = EasyTierCliPath;
        if (string.IsNullOrEmpty(cli) || networks.Count == 0) return [];
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cli,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add("peer");
            using var proc = Process.Start(psi);
            if (proc is null) return [];
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(2000) || proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) return [];

            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var defaultNetId = networks[0].NetworkId;
            var localIps = networks.Select(n => HostNetworks.StripPrefix(n.Ipv4)).Where(x => x is not null).ToHashSet(StringComparer.Ordinal);
            var peers = new List<HostPeerInfo>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var ipv4 = GetJsonString(item, "ipv4");
                var cleanIp = HostNetworks.StripPrefix(ipv4);
                if (string.IsNullOrEmpty(cleanIp) || !IPAddress.TryParse(cleanIp, out _)) continue;
                if (localIps.Contains(cleanIp)) continue;
                var hostname = GetJsonString(item, "hostname") ?? cleanIp;
                var cost = GetJsonString(item, "cost") ?? "relay";
                var lat = GetJsonString(item, "lat_ms") ?? "-";
                peers.Add(new HostPeerInfo
                {
                    NetworkId = defaultNetId,
                    Ipv4 = cleanIp,
                    Hostname = hostname,
                    RouteType = cost.Contains("Local", StringComparison.OrdinalIgnoreCase) || cost.Contains("p2p", StringComparison.OrdinalIgnoreCase) ? "p2p" : "relay",
                    LatencyMs = lat
                });
            }
            return peers;
        }
        catch
        {
            return [];
        }
    }

    private static string? GetJsonString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString() : null;

    public static string? ResolveEasyTierBinary(string baseName)
    {
        var resolved = ProcessLauncher.Resolve(baseName);
        if (resolved is not null) return resolved;

        var exeName = OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(home, ".local", "bin", exeName),
            Path.Combine("/usr/local/bin", exeName),
            Path.Combine(home, ".emcp", "bin", exeName),
            Path.Combine(AppContext.BaseDirectory, exeName),
            Path.Combine(AppContext.BaseDirectory, "core", exeName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyTierWithExtension", "core", exeName),
            Path.Combine(home, ".local", "share", "EasyTierWithExtension", "core", exeName)
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        // 解耦：退出或重启 emcp 时不终止独立运行的 easytier-core 进程，仅释放非独立子进程句柄
        foreach (var m in _managedCores.Values)
        {
            if (!m.IsDetached) m.StopAndKill();
        }
        _managedCores.Clear();
        await _discovery.DisposeAsync().ConfigureAwait(false);
        await _portGateway.DisposeAsync().ConfigureAwait(false);
        if (_pollTask is not null)
        {
            try { await _pollTask.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }

    private sealed class ManagedCoreProcess
    {
        private readonly Func<int, bool>? _pidAliveProbe;

        private ManagedCoreProcess(string id, EmcpNetworkConfig config, Process? process, int pid, bool isDetached, bool useSudo, string? logPath, Func<int, bool>? pidAliveProbe)
        {
            Id = id;
            Config = config;
            Process = process;
            Pid = pid;
            IsDetached = isDetached;
            UseSudo = useSudo;
            LogPath = logPath;
            _pidAliveProbe = pidAliveProbe;
        }

        public static ManagedCoreProcess Attached(string id, EmcpNetworkConfig config, Process process) =>
            new(id, config, process, process.Id, isDetached: false, useSudo: false, logPath: null, pidAliveProbe: null);

        public static ManagedCoreProcess Detached(string id, EmcpNetworkConfig config, int pid, bool useSudo, string? logPath, Func<int, bool> pidAliveProbe) =>
            new(id, config, null, pid, isDetached: true, useSudo: useSudo, logPath: logPath, pidAliveProbe: pidAliveProbe);

        public string Id { get; }
        public EmcpNetworkConfig Config { get; }
        public Process? Process { get; }
        public int Pid { get; }
        public bool IsDetached { get; }
        public bool UseSudo { get; }
        public string? LogPath { get; }

        public bool HasExited
        {
            get
            {
                if (IsDetached)
                    return !(_pidAliveProbe?.Invoke(Pid) ?? IsEasyTierPidAlive(Pid));
                try { return Process?.HasExited ?? true; } catch { return true; }
            }
        }

        public void StopAndKill()
        {
            if (IsDetached)
            {
                KillDetachedProcess(Pid, UseSudo);
                return;
            }
            try
            {
                if (Process is not null && !Process.HasExited) Process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            try { Process?.Dispose(); } catch { }
        }

        private static void KillDetachedProcess(int pid, bool useSudo)
        {
            if (pid <= 0) return;
            if (OperatingSystem.IsLinux())
            {
                RunKillCommand("-TERM", $"-{pid}", useSudo);
                RunKillCommand("-TERM", $"{pid}", useSudo);
                var deadline = DateTime.UtcNow.AddMilliseconds(1200);
                while (DateTime.UtcNow < deadline && IsEasyTierPidAlive(pid))
                    Thread.Sleep(50);
                if (IsEasyTierPidAlive(pid))
                {
                    RunKillCommand("-KILL", $"-{pid}", useSudo);
                    RunKillCommand("-KILL", $"{pid}", useSudo);
                }
                return;
            }
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }

        private static void RunKillCommand(string signal, string target, bool useSudo)
        {
            try
            {
                var psi = new ProcessStartInfo(useSudo ? "sudo" : "kill")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (useSudo)
                {
                    psi.ArgumentList.Add("-n");
                    psi.ArgumentList.Add("kill");
                }
                psi.ArgumentList.Add(signal);
                psi.ArgumentList.Add(target);
                using var p = Process.Start(psi);
                p?.WaitForExit(1500);
            }
            catch
            {
            }
        }
    }
}
