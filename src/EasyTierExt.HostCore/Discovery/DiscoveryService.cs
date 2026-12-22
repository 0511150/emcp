using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Gateway;

namespace EasyTierExt.HostCore.Discovery;

/// <summary>
/// 节点之间交换“本机有哪些插件服务”的发现广播。3.0.0 起经统一端口网关（UDP 65000 的 <c>host.discovery</c> 频道）收发；
/// 过渡期（<see cref="PortGatewayProtocol.LegacyPortsEnabled"/>）同时监听旧端口 UDP 39527，对还没确认支持网关的对端仍发往 39527。
/// </summary>
public sealed class DiscoveryService : IAsyncDisposable
{
    /// <summary>旧的发现端口（过渡期保留）。</summary>
    public const int DefaultDiscoveryPort = 39527;

    /// <summary>超过这段时间没有收到对端的广播，就不再认为它支持网关。</summary>
    private static readonly TimeSpan GatewayPeerTtl = TimeSpan.FromSeconds(15);

    private readonly Func<List<HostNetworkStatus>> _networksProvider;
    private readonly Func<string?, List<HostPeerInfo>> _peersProvider;
    private readonly int _listenPort;
    private readonly PortGateway? _gateway;
    private readonly ConcurrentDictionary<string, RegisteredPluginService> _localServices = new();
    private readonly ConcurrentDictionary<string, NetworkUdpListener> _listeners = new();
    private readonly ConcurrentDictionary<string, RemotePluginEntry> _remoteEntries = new();
    private readonly ConcurrentDictionary<string, GatewayPeer> _gatewayPeers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly int? _targetPortOverride;
    private readonly object _listenersLock = new();
    private Task? _loopTask;
    private volatile bool _disposed;

    public event Action<string, List<ServicePeerInfo>>? DiscoveryUpdated;

    public DiscoveryService(
        Func<List<HostNetworkStatus>> networksProvider,
        Func<string?, List<HostPeerInfo>> peersProvider,
        int listenPort = DefaultDiscoveryPort,
        int? targetPortOverride = null,
        PortGateway? gateway = null)
    {
        _networksProvider = networksProvider;
        _peersProvider = peersProvider;
        _listenPort = listenPort;
        _targetPortOverride = targetPortOverride;
        _gateway = gateway;
        if (_gateway is not null)
        {
            _gateway.RegisterHostChannel(PortGatewayProtocol.DiscoveryChannel, OnGatewayPacket);
            _gateway.Changed += () => _ = BroadcastOnceAsync();
        }
    }

    /// <summary>是否还监听旧端口 39527（过渡期，或没有网关时）。</summary>
    private bool UseLegacyPort => _gateway is null || PortGatewayProtocol.LegacyPortsEnabled;

    public void Start()
    {
        _loopTask ??= Task.Run(ProbeAndPruneLoopAsync);
    }

    public void RegisterService(string pluginId, int port, string proto, JsonElement meta, List<string>? networkIds)
    {
        _localServices[pluginId] = new RegisteredPluginService(pluginId, port, proto, meta.Clone(), networkIds);
        _ = BroadcastOnceAsync();
    }

    public void UpdateMeta(string pluginId, JsonElement meta, List<string>? networkIds)
    {
        if (_localServices.TryGetValue(pluginId, out var existing))
        {
            _localServices[pluginId] = existing with
            {
                Meta = meta.Clone(),
                NetworkIds = networkIds ?? existing.NetworkIds
            };
            _ = BroadcastOnceAsync();
        }
    }

    public void UnregisterPlugin(string pluginId)
    {
        _localServices.TryRemove(pluginId, out _);
    }

    public List<ServicePeerInfo> GetServicePeers(string pluginId, string? networkId = null)
    {
        // 节点表里同一网络同一 IP 可能出现多次（对方重连、旧节点尚未过期）：不能用 ToDictionary（重复键会让插件启动失败），
        // 优先取 P2P 的那一条
        var peers = new Dictionary<string, HostPeerInfo>(StringComparer.Ordinal);
        foreach (var p in _peersProvider(networkId))
        {
            var key = $"{p.NetworkId}|{p.Ipv4}";
            if (!peers.TryGetValue(key, out var existing) || IsRelay(existing.RouteType) && !IsRelay(p.RouteType)) peers[key] = p;
        }
        var networks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in _networksProvider()) networks.TryAdd(n.NetworkId, NetworkLabel.Of(n.DisplayName, n.NetworkName));

        var result = new List<ServicePeerInfo>();
        foreach (var entry in _remoteEntries.Values)
        {
            if (!string.Equals(entry.PluginId, pluginId, StringComparison.Ordinal))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(networkId) && !string.Equals(entry.NetworkId, networkId, StringComparison.Ordinal))
            {
                continue;
            }

            peers.TryGetValue($"{entry.NetworkId}|{entry.Ipv4}", out var livePeer);
            networks.TryGetValue(entry.NetworkId, out var netName);

            result.Add(new ServicePeerInfo
            {
                NetworkId = entry.NetworkId,
                NetworkName = netName ?? entry.NetworkId,
                Ipv4 = entry.Ipv4,
                Hostname = livePeer?.Hostname ?? entry.Hostname,
                RouteType = livePeer?.RouteType ?? "relay",
                LatencyMs = livePeer?.LatencyMs ?? "-",
                Port = entry.Port,
                Proto = entry.Proto,
                Meta = entry.Meta.Clone(),
                GatewayPort = entry.GatewayPort
            });
        }
        return result;
    }

    private static bool IsRelay(string? routeType) => string.IsNullOrEmpty(routeType) || routeType.Contains("relay", StringComparison.OrdinalIgnoreCase);

    public async Task BroadcastOnceAsync()
    {
        SyncListeners();
        var networks = _networksProvider();
        foreach (var net in networks)
        {
            if (!net.Running || !IPAddress.TryParse(net.Ipv4, out var localIp))
            {
                continue;
            }
            _listeners.TryGetValue(net.NetworkId, out var listener);
            bool gatewayUp = _gateway is not null && _gateway.IsListening(localIp);
            if (listener is null && !gatewayUp)
            {
                continue;
            }

            var packet = BuildPacket("announce", net);
            if (packet is null)
            {
                continue;
            }

            var peers = _peersProvider(net.NetworkId);
            int targetPort = _targetPortOverride ?? _listenPort;
            foreach (var peer in peers)
            {
                if (!IPAddress.TryParse(peer.Ipv4, out var peerIp))
                {
                    continue;
                }
                try
                {
                    // 已确认支持网关的对端（或旧端口已经移除时）走 65000，其余仍发往旧端口
                    int gwPort = KnownGatewayPort(peer.Ipv4);
                    if (gatewayUp && (gwPort > 0 || listener is null))
                    {
                        _gateway!.SendUdp(localIp, new IPEndPoint(peerIp, gwPort > 0 ? gwPort : _gateway.Port), PortGatewayProtocol.DiscoveryChannel, packet);
                    }
                    else if (listener is not null)
                    {
                        await listener.Client.SendAsync(packet, packet.Length, new IPEndPoint(peerIp, targetPort));
                    }
                }
                catch
                {
                }
            }
        }
    }

    private int KnownGatewayPort(string ipv4) =>
        _gatewayPeers.TryGetValue(ipv4, out var gp) && DateTime.UtcNow - gp.LastSeenUtc < GatewayPeerTtl ? gp.Port : 0;

    private async Task ProbeAndPruneLoopAsync()
    {
        var lastTickUtc = DateTime.UtcNow;
        while (!_cts.IsCancellationRequested)
        {
            var nowUtc = DateTime.UtcNow;
            // 正常每 3 秒广播。错过两轮后先给对端应答时间，避免先触发 12 秒过期。
            bool resumedFromSleep = NeedsResumeGrace(nowUtc - lastTickUtc);
            lastTickUtc = nowUtc;

            try
            {
                if (resumedFromSleep)
                {
                    // 系统刚从休眠/睡眠唤醒：每个对端只宽限一次，收到新广播后才恢复宽限资格
                    RefreshLastSeenOnResume(nowUtc);
                }
                await BroadcastOnceAsync();
                var afterBroadcast = DateTime.UtcNow;
                if (NeedsResumeGrace(afterBroadcast - nowUtc)) RefreshLastSeenOnResume(afterBroadcast);
                PruneExpired();
            }
            catch
            {
            }

            try
            {
                await Task.Delay(3000, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal static bool NeedsResumeGrace(TimeSpan gap) => gap >= TimeSpan.FromSeconds(9);

    private void RefreshLastSeenOnResume(DateTime nowUtc)
    {
        foreach (var (key, entry) in _remoteEntries)
        {
            if (!entry.GraceUsed) _remoteEntries.TryUpdate(key, entry with { LastSeenUtc = nowUtc, GraceUsed = true }, entry);
        }
        foreach (var (ip, gp) in _gatewayPeers)
        {
            if (!gp.GraceUsed) _gatewayPeers.TryUpdate(ip, gp with { LastSeenUtc = nowUtc, GraceUsed = true }, gp);
        }
    }

    private void SyncListeners()
    {
        lock (_listenersLock)
        {
            if (_disposed)
            {
                return;
            }
            var active = new Dictionary<string, HostNetworkStatus>(StringComparer.Ordinal);
            if (UseLegacyPort)
            {
                foreach (var n in _networksProvider().Where(n => n.Running && IPAddress.TryParse(n.Ipv4, out _))) active.TryAdd(n.NetworkId, n);
            }

            foreach (var key in _listeners.Keys.ToList())
            {
                if (!active.TryGetValue(key, out var net) || !_listeners.TryGetValue(key, out var existing) || existing.BoundIp != net.Ipv4)
                {
                    if (_listeners.TryRemove(key, out var old))
                    {
                        old.Dispose();
                    }
                }
            }

            foreach (var (netId, net) in active)
            {
                if (_listeners.ContainsKey(netId))
                {
                    continue;
                }

                if (!IPAddress.TryParse(net.Ipv4, out var ip))
                {
                    continue;
                }

                try
                {
                    var udp = new UdpClient(new IPEndPoint(ip, _listenPort));
                    var wrapper = new NetworkUdpListener(netId, net.Ipv4, udp);
                    if (_listeners.TryAdd(netId, wrapper))
                    {
                        _ = Task.Run(() => ReceiveLoopAsync(wrapper));
                    }
                    else
                    {
                        wrapper.Dispose();
                    }
                }
                catch
                {
                }
            }
        }
    }

    private async Task ReceiveLoopAsync(NetworkUdpListener listener)
    {
        int consecutiveErrors = 0;
        while (!_cts.IsCancellationRequested && !listener.IsDisposed)
        {
            UdpReceiveResult result;
            try
            {
                result = await listener.Client.ReceiveAsync(_cts.Token);
                consecutiveErrors = 0;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (listener.IsDisposed) break;
                // 偶发错误（如 Windows 上 ICMP 端口不可达导致的 ConnectionReset）立即重试；
                // 连续出错（Linux / macOS 上虚拟网卡被核心重建、地址暂时消失等）时退避，避免空转占满 CPU
                if (++consecutiveErrors >= 5)
                {
                    try
                    {
                        await Task.Delay(Math.Min(1000, 50 * consecutiveErrors), _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                continue;
            }

            try
            {
                var net = _networksProvider().FirstOrDefault(n => n.NetworkId == listener.NetworkId);
                var ack = HandlePacket(result.Buffer, result.RemoteEndPoint, net);
                if (ack is not null)
                {
                    await listener.Client.SendAsync(ack, ack.Length, result.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (listener.IsDisposed) break;
            }
        }
    }

    /// <summary>网关 <c>host.discovery</c> 频道收到的广播（在网关收包线程上调用）。</summary>
    private void OnGatewayPacket(ReadOnlyMemory<byte> payload, IPEndPoint remote, IPAddress local)
    {
        try
        {
            var localText = local.ToString();
            var net = _networksProvider().FirstOrDefault(n => n.Running && n.Ipv4?.Split('/')[0].Trim() == localText);
            var ack = HandlePacket(payload.Span, remote, net);
            if (ack is not null)
            {
                _gateway!.SendUdp(local, remote, PortGatewayProtocol.DiscoveryChannel, ack);
            }
        }
        catch
        {
        }
    }

    /// <summary>处理一个发现包，返回要回给对方的 ack（不需要回复时为 null）。</summary>
    private byte[]? HandlePacket(ReadOnlySpan<byte> data, IPEndPoint remote, HostNetworkStatus? receivingNet)
    {
        var packet = JsonSerializer.Deserialize<DiscoveryPacket>(Encoding.UTF8.GetString(data));
        if (packet is null || packet.Magic != "ETEXT1")
        {
            return null;
        }

        var senderIp = PortGatewayProtocol.Normalize(remote.Address).ToString();
        if (packet.Gateway is > 0 and <= 65535)
        {
            _gatewayPeers[senderIp] = new GatewayPeer(packet.Gateway, DateTime.UtcNow);
        }

        // 按收到报文的本机网络记录：各设备的网络 ID 是本地随机生成的，对方报文里的 network_id 与本机不同，
        // 用它去查本机的节点表会查不到（链路显示成 relay、延迟为空、所属网络显示成对方的 ID）
        var networkId = receivingNet?.NetworkId ?? packet.NetworkId;
        var affectedPlugins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var svc in packet.Services)
        {
            var key = $"{networkId}|{senderIp}|{svc.PluginId}";
            _remoteEntries[key] = new RemotePluginEntry(
                networkId,
                senderIp,
                packet.Hostname,
                svc.PluginId,
                svc.Port,
                svc.Proto,
                svc.Meta.Clone(),
                DateTime.UtcNow,
                svc.Gateway is > 0 and <= 65535 ? svc.Gateway : 0);
            affectedPlugins.Add(svc.PluginId);
        }

        foreach (var pluginId in affectedPlugins)
        {
            DiscoveryUpdated?.Invoke(pluginId, GetServicePeers(pluginId));
        }

        return packet.Type == "announce" && receivingNet is not null ? BuildPacket("ack", receivingNet) : null;
    }

    private void PruneExpired()
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-12);
        var affected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, entry) in _remoteEntries)
        {
            if (entry.LastSeenUtc < cutoff && _remoteEntries.TryRemove(new KeyValuePair<string, RemotePluginEntry>(key, entry)))
            {
                affected.Add(entry.PluginId);
            }
        }
        foreach (var (ip, gp) in _gatewayPeers)
        {
            if (DateTime.UtcNow - gp.LastSeenUtc > GatewayPeerTtl) _gatewayPeers.TryRemove(new KeyValuePair<string, GatewayPeer>(ip, gp));
        }

        foreach (var pluginId in affected)
        {
            DiscoveryUpdated?.Invoke(pluginId, GetServicePeers(pluginId));
        }
    }

    private byte[]? BuildPacket(string type, HostNetworkStatus net)
    {
        int gw = _gateway is not null && IPAddress.TryParse(net.Ipv4?.Split('/')[0].Trim(), out var ip) && _gateway.IsListening(ip)
            ? _gateway.Port
            : 0;

        var services = new List<DiscoveryServiceItem>();
        foreach (var svc in _localServices.Values)
        {
            if (svc.NetworkIds is { Count: > 0 } && !svc.NetworkIds.Contains(net.NetworkId))
            {
                continue;
            }
            services.Add(new DiscoveryServiceItem
            {
                PluginId = svc.PluginId,
                Port = svc.Port,
                Proto = svc.Proto,
                Meta = svc.Meta,
                Gateway = gw > 0 && _gateway!.HasService(svc.PluginId) ? gw : 0
            });
        }

        if (services.Count == 0 && type == "announce")
        {
            return null;
        }

        var packet = new DiscoveryPacket
        {
            Magic = "ETEXT1",
            Type = type,
            NetworkId = net.NetworkId,
            Hostname = net.Hostname,
            Ipv4 = net.Ipv4,
            Gateway = gw,
            Services = services
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(packet));
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _cts.Cancel();
        lock (_listenersLock)
        {
            foreach (var l in _listeners.Values)
            {
                l.Dispose();
            }
            _listeners.Clear();
        }
        if (_loopTask is not null)
        {
            try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
        _cts.Dispose();
    }

    private sealed record RegisteredPluginService(string PluginId, int Port, string Proto, JsonElement Meta, List<string>? NetworkIds);
    private sealed record RemotePluginEntry(string NetworkId, string Ipv4, string Hostname, string PluginId, int Port, string Proto, JsonElement Meta, DateTime LastSeenUtc, int GatewayPort, bool GraceUsed = false);
    private sealed record GatewayPeer(int Port, DateTime LastSeenUtc, bool GraceUsed = false);

    private sealed class NetworkUdpListener(string networkId, string boundIp, UdpClient client) : IDisposable
    {
        public string NetworkId { get; } = networkId;
        public string BoundIp { get; } = boundIp;
        public UdpClient Client { get; } = client;
        public bool IsDisposed { get; private set; }
        public void Dispose()
        {
            IsDisposed = true;
            Client.Dispose();
        }
    }

    private sealed class DiscoveryPacket
    {
        [JsonPropertyName("magic")] public string Magic { get; set; } = string.Empty;
        [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
        [JsonPropertyName("network_id")] public string NetworkId { get; set; } = string.Empty;
        [JsonPropertyName("hostname")] public string Hostname { get; set; } = string.Empty;
        [JsonPropertyName("ipv4")] public string Ipv4 { get; set; } = string.Empty;
        /// <summary>发送方主程序的网关端口（3.0.0 起；旧版本没有此字段）。</summary>
        [JsonPropertyName("gw")] public int Gateway { get; set; }
        [JsonPropertyName("services")] public List<DiscoveryServiceItem> Services { get; set; } = [];
    }

    private sealed class DiscoveryServiceItem
    {
        [JsonPropertyName("plugin_id")] public string PluginId { get; set; } = string.Empty;
        [JsonPropertyName("port")] public int Port { get; set; }
        [JsonPropertyName("proto")] public string Proto { get; set; } = "tcp";
        [JsonPropertyName("meta")] public JsonElement Meta { get; set; }
        /// <summary>该插件已在网关登记同名服务时为网关端口，否则 0（3.0.0 起）。</summary>
        [JsonPropertyName("gw")] public int Gateway { get; set; }
    }
}
