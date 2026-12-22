using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.PluginKit;
using McpShare.Mcp;
using McpShare.Net;

namespace Emcp.Net;

/// <summary>用户通过 emcp 配置的独立 EasyTier 组网参数。</summary>
public sealed class EmcpNetworkConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Secret { get; set; } = string.Empty;
    public string PeerUrl { get; set; } = "tcp://public.easytier.top:11010";
    /// <summary>留空时使用 EasyTier DHCP（-d）。</summary>
    public string? StaticIpv4 { get; set; }
    /// <summary>完全信任该网络（与 EasyTier-With-Extension 保持一致的安全模型）。</summary>
    public bool Trusted { get; set; } = true;
    /// <summary>启动 emcp 时自动连接。</summary>
    public bool AutoStart { get; set; }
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
    private readonly Action<string> _log;
    private readonly PortGateway _portGateway;
    private readonly DiscoveryService _discovery;
    private readonly ConcurrentDictionary<string, ManagedCoreProcess> _managedCores = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();

    private List<HostNetworkStatus> _networks = [];
    private List<HostPeerInfo> _peers = [];
    private List<string> _manualPeers = [];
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
        bool enableNetworkServices = true)
    {
        _log = log ?? (_ => { });
        _gatewayPort = gatewayPort;
        _enableNetworkServices = enableNetworkServices;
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

    public void SetManualPeers(IEnumerable<string> ips)
    {
        lock (_lock)
        {
            _manualPeers = ips
                .Select(s => s.Trim())
                .Where(s => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        RefreshSnapshot();
        if (_started && _enableNetworkServices) _ = _discovery.BroadcastOnceAsync();
    }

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
        RefreshSnapshot();
        if (_enableNetworkServices)
        {
            _portGateway.Start();
            _discovery.Start();
            _pollTask = Task.Run(PollLoopAsync);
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
            // 将手动指定的对端 IP 附到所有运行中的网络，便于广播 host.discovery
            if (_manualPeers.Count > 0)
            {
                var nets = string.IsNullOrWhiteSpace(networkId)
                    ? _networks.Where(n => n.Running).ToList()
                    : _networks.Where(n => n.Running && n.NetworkId == networkId).ToList();
                foreach (var n in nets)
                {
                    foreach (var ip in _manualPeers)
                    {
                        if (string.Equals(HostNetworks.StripPrefix(n.Ipv4), ip, StringComparison.Ordinal)) continue;
                        if (result.Any(x => x.NetworkId == n.NetworkId && HostNetworks.StripPrefix(x.Ipv4) == ip)) continue;
                        result.Add(new HostPeerInfo
                        {
                            NetworkId = n.NetworkId,
                            Ipv4 = ip,
                            Hostname = ip,
                            RouteType = "direct",
                            LatencyMs = "-"
                        });
                    }
                }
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

    public Task<(bool Ok, string Message)> StartManagedNetworkAsync(EmcpNetworkConfig config, CancellationToken ct = default)
    {
        var corePath = EasyTierCorePath;
        if (string.IsNullOrEmpty(corePath))
        {
            return Task.FromResult((false, "easytier-core not found (install it to PATH or ~/.emcp/bin/)"));
        }

        var id = string.IsNullOrWhiteSpace(config.Id) ? $"emcp-{config.Name}" : config.Id;
        if (_managedCores.ContainsKey(id))
        {
            return Task.FromResult((true, $"Network '{config.Name}' is already running"));
        }

        var args = new List<string>
        {
            "--network-name", config.Name,
            "--network-secret", config.Secret
        };
        if (!string.IsNullOrWhiteSpace(config.PeerUrl))
        {
            foreach (var peer in config.PeerUrl.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                args.Add("-p");
                args.Add(peer);
            }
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

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = corePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            var proc = Process.Start(psi);
            if (proc is null) return Task.FromResult((false, "Failed to start easytier-core process"));

            var managed = new ManagedCoreProcess(id, config, proc);
            _managedCores[id] = managed;
            _ = Task.Run(() => DrainOutputAsync(managed));
            _log($"[easytier] Started network \"{config.Name}\" (PID {proc.Id})");
            RefreshSnapshot();
            return Task.FromResult((true, $"Started easytier-core (PID {proc.Id}), waiting for virtual IP..."));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"Failed to start easytier-core: {ex.Message}"));
        }
    }

    public Task<bool> StopManagedNetworkAsync(string id)
    {
        if (!_managedCores.TryRemove(id, out var managed)) return Task.FromResult(false);
        managed.Dispose();
        _log($"[easytier] Stopped network \"{managed.Config.Name}\"");
        RefreshSnapshot();
        return Task.FromResult(true);
    }

    public IReadOnlyList<(string Id, EmcpNetworkConfig Config, bool Running, int Pid)> GetManagedNetworks() =>
        _managedCores.Values.Select(m => (m.Id, m.Config, !m.HasExited, m.Pid)).ToList();

    private async Task DrainOutputAsync(ManagedCoreProcess managed)
    {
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
                n.Trusted = !_untrustedNetworkIds.Contains(n.NetworkId);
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
        foreach (var m in _managedCores.Values) m.Dispose();
        _managedCores.Clear();
        await _discovery.DisposeAsync().ConfigureAwait(false);
        await _portGateway.DisposeAsync().ConfigureAwait(false);
        if (_pollTask is not null)
        {
            try { await _pollTask.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }

    private sealed class ManagedCoreProcess(string id, EmcpNetworkConfig config, Process process) : IDisposable
    {
        public string Id { get; } = id;
        public EmcpNetworkConfig Config { get; } = config;
        public Process Process { get; } = process;
        public int Pid { get; } = process.Id;
        public bool HasExited
        {
            get { try { return Process.HasExited; } catch { return true; } }
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            try { Process.Dispose(); } catch { }
        }
    }
}
