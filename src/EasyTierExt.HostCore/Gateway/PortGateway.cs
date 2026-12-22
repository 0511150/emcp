using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Gateway;

/// <summary>
/// 统一端口网关（协议见 <see cref="PortGatewayProtocol"/>）：在每个运行中网络的虚拟 IP 上监听 TCP / UDP 65000，
/// 按服务名转给插件登记的本机回环端口；插件要发出的 UDP 包经 <see cref="UdpRelayPort"/> 交给网关，从 65000 发出。
/// 主程序内部（发现服务）用 <see cref="RegisterHostChannel"/> 直接收发 <c>host.*</c> 频道。
/// </summary>
public sealed class PortGateway : IAsyncDisposable
{
    /// <summary>当前正在转发的 TCP 连接数（不再硬编码 512 上限静默丢弃）。</summary>
    public int ActiveConnections => Volatile.Read(ref _connections);

    /// <summary>对端连上后必须在这段时间内发完前导一行。</summary>
    public static readonly TimeSpan PreambleTimeout = TimeSpan.FromSeconds(15);

    private const int UdpBufferBytes = 64 * 1024;
    private const int SioUdpConnReset = -1744830452;

    private readonly Func<List<HostNetworkStatus>> _networksProvider;
    private readonly object _syncLock = new();
    private readonly Dictionary<IPAddress, Endpoint> _endpoints = new();
    private readonly ConcurrentDictionary<string, Registration> _services = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Registration> _byUdpPort = new();
    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Action<ReadOnlyMemory<byte>, IPEndPoint, IPAddress>> _hostChannels = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private Socket? _relay;
    private Task? _syncLoop;
    private int _connections;
    private volatile bool _disposed;

    public PortGateway(Func<List<HostNetworkStatus>> networksProvider, int port = PortGatewayProtocol.Port)
    {
        _networksProvider = networksProvider;
        Port = port;
    }

    /// <summary>网关端口（TCP 与 UDP 同号）。</summary>
    public int Port { get; }

    /// <summary>本机回环上的 UDP 中转端口（<see cref="Start"/> 之后可用）。</summary>
    public int UdpRelayPort => _relay?.LocalEndPoint is IPEndPoint ep ? ep.Port : 0;

    /// <summary>监听地址或登记的服务变化时触发（发现服务据此立即重新广播）。</summary>
    public event Action? Changed;

    /// <summary>诊断日志（可选）。</summary>
    public Action<string>? Log { get; set; }

    public void Start()
    {
        if (_relay is not null) return;
        var relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        DisableConnReset(relay);
        relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _relay = relay;
        _ = Task.Run(RelayLoopAsync);
        _syncLoop = Task.Run(SyncLoopAsync);
    }

    /// <summary>当前在 <paramref name="address"/> 上是否已监听（TCP 与 UDP 都成功）。</summary>
    public bool IsListening(IPAddress address)
    {
        lock (_syncLock) return _endpoints.ContainsKey(PortGatewayProtocol.Normalize(address));
    }

    /// <summary>是否有插件登记了服务 <paramref name="service"/>。</summary>
    public bool HasService(string service) => _services.ContainsKey(service);

    /// <summary>当前监听的地址。</summary>
    public IReadOnlyList<IPAddress> ListeningAddresses
    {
        get { lock (_syncLock) return [.. _endpoints.Keys]; }
    }

    // ---------------- 登记 ----------------

    public GatewayRegisterResult Register(string pluginId, GatewayRegisterParams req)
    {
        if (!PortGatewayProtocol.IsServiceOwnedBy(req.Service, pluginId))
        {
            throw new ArgumentException(Tr($"服务名 {req.Service} 必须是插件 ID 或以“插件ID.”开头。", $"Service name {req.Service} must be the plugin ID or start with \"<plugin ID>.\"."));
        }
        if (req.TcpPort is < 0 or > 65535 || req.UdpPort is < 0 or > 65535 || req.TcpPort == 0 && req.UdpPort == 0)
        {
            throw new ArgumentException(Tr("无效的回环端口。", "Invalid loopback port."));
        }
        if (req.UdpPort > 0 && _byUdpPort.TryGetValue(req.UdpPort, out var other) &&
            !string.Equals(other.PluginId, pluginId, StringComparison.Ordinal))
        {
            throw new ArgumentException(Tr("该 UDP 端口已被其他插件登记。", "This UDP port is already registered by another plugin."));
        }

        var secret = _secrets.GetOrAdd(pluginId, _ => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
        lock (_services)
        {
            int tcp = req.TcpPort, udp = req.UdpPort;
            if (_services.TryGetValue(req.Service, out var old))
            {
                if (!string.Equals(old.PluginId, pluginId, StringComparison.Ordinal)) throw new ArgumentException(Tr("服务名已被占用。", "The service name is already taken."));
                // 同一服务名可以分开登记 TCP 与 UDP（如 GatewayTcpListener 与 GatewayUdpChannel），这里合并
                if (tcp == 0) tcp = old.TcpPort;
                if (udp == 0) udp = old.UdpPort;
                if (old.UdpPort > 0) _byUdpPort.TryRemove(new KeyValuePair<int, Registration>(old.UdpPort, old));
            }
            var reg = new Registration(pluginId, req.Service, tcp, udp, secret);
            _services[req.Service] = reg;
            if (reg.UdpPort > 0) _byUdpPort[reg.UdpPort] = reg;
        }
        Changed?.Invoke();
        return new GatewayRegisterResult { Port = Port, UdpRelayPort = UdpRelayPort, Secret = secret };
    }

    /// <summary>注销服务名；<paramref name="kind"/> 为 <c>tcp</c> / <c>udp</c> 时只注销该部分，null 时全部注销。</summary>
    public void Unregister(string pluginId, string service, string? kind = null)
    {
        lock (_services)
        {
            if (!_services.TryGetValue(service, out var reg) || !string.Equals(reg.PluginId, pluginId, StringComparison.Ordinal)) return;
            int tcp = kind == "udp" ? reg.TcpPort : 0;
            int udp = kind == "tcp" ? reg.UdpPort : 0;
            if (reg.UdpPort > 0 && udp == 0) _byUdpPort.TryRemove(new KeyValuePair<int, Registration>(reg.UdpPort, reg));
            if (tcp == 0 && udp == 0)
            {
                _services.TryRemove(new KeyValuePair<string, Registration>(service, reg));
            }
            else
            {
                var next = reg with { TcpPort = tcp, UdpPort = udp };
                _services[service] = next;
                if (udp > 0) _byUdpPort[udp] = next;
            }
        }
        Changed?.Invoke();
    }

    /// <summary>插件退出：注销它登记的全部服务，下次启动换新密钥。</summary>
    public void UnregisterPlugin(string pluginId)
    {
        bool any = false;
        lock (_services)
        {
            foreach (var reg in _services.Values.Where(r => string.Equals(r.PluginId, pluginId, StringComparison.Ordinal)).ToList())
            {
                if (_services.TryRemove(new KeyValuePair<string, Registration>(reg.Service, reg)))
                {
                    any = true;
                    if (reg.UdpPort > 0) _byUdpPort.TryRemove(new KeyValuePair<int, Registration>(reg.UdpPort, reg));
                }
            }
        }
        _secrets.TryRemove(pluginId, out _);
        if (any) Changed?.Invoke();
    }

    /// <summary>主程序内部频道（名称以 <c>host.</c> 开头）。处理函数在收包线程上同步调用，数据只在调用期间有效。</summary>
    public void RegisterHostChannel(string channel, Action<ReadOnlyMemory<byte>, IPEndPoint, IPAddress> handler)
    {
        if (!channel.StartsWith(PortGatewayProtocol.HostChannelPrefix, StringComparison.Ordinal) || !PortGatewayProtocol.IsValidServiceName(channel))
        {
            throw new ArgumentException(Tr("内部频道必须以 host. 开头。", "Internal channels must start with host."), nameof(channel));
        }
        _hostChannels[channel] = handler;
    }

    /// <summary>从网关端口发出一个 UDP 包到对端的 <paramref name="channel"/> 频道。没有可用的监听地址时返回 false。</summary>
    public bool SendUdp(IPAddress? local, IPEndPoint remote, string channel, ReadOnlySpan<byte> payload)
    {
        var ep = PickEndpoint(local, remote.Address);
        if (ep is null) return false;
        var buf = ArrayPool<byte>.Shared.Rent(PortGatewayProtocol.MaxWireHeaderBytes + payload.Length);
        try
        {
            int h = PortGatewayProtocol.WriteWireHeader(buf, channel);
            payload.CopyTo(buf.AsSpan(h));
            ep.Udp.SendTo(buf, 0, h + payload.Length, SocketFlags.None, remote);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    // ---------------- 监听地址 ----------------

    private async Task SyncLoopAsync()
    {
        var lastTickUtc = DateTime.UtcNow;
        while (!_cts.IsCancellationRequested)
        {
            var nowUtc = DateTime.UtcNow;
            bool resumed = nowUtc - lastTickUtc > TimeSpan.FromSeconds(20);
            lastTickUtc = nowUtc;
            try
            {
                if (resumed)
                {
                    // 系统从休眠/睡眠唤醒：虚拟网卡可能已重建，等 2 秒后重绑全部监听套接字，避免 65000 端口僵死
                    await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                    RebindAll();
                    lastTickUtc = DateTime.UtcNow;
                }
                else
                {
                    Sync();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Log?.Invoke($"网关同步监听地址失败：{ex.Message}"); }
            try { await Task.Delay(2000, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>强制重建全部监听套接字（用于系统休眠唤醒或虚拟网卡重置后恢复 TCP / UDP 65000）。</summary>
    public void RebindAll()
    {
        if (_disposed) return;
        lock (_syncLock)
        {
            if (_disposed) return;
            foreach (var ep in _endpoints.Values) ep.Dispose();
            _endpoints.Clear();
        }
        Sync();
    }

    /// <summary>单个监听套接字连续异常时丢弃并尝试重新绑定（例如网卡重建、IP 闪断）。</summary>
    private void RebindEndpoint(Endpoint failed)
    {
        if (_disposed) return;
        bool removed = false;
        lock (_syncLock)
        {
            if (_endpoints.TryGetValue(failed.Address, out var current) && ReferenceEquals(current, failed))
            {
                _endpoints.Remove(failed.Address);
                failed.Dispose();
                removed = true;
            }
        }
        if (removed)
        {
            Log?.Invoke($"网关监听 {failed.Address}:{Port} 异常，正在重新绑定");
            Sync();
        }
    }

    /// <summary>按运行中的网络增删监听地址（定时调用，也可在网络变化时立即调用）。</summary>
    public void Sync()
    {
        if (_disposed) return;
        var wanted = new HashSet<IPAddress>();
        foreach (var n in _networksProvider())
        {
            if (!n.Running) continue;
            var raw = n.Ipv4?.Split('/')[0].Trim();
            if (IPAddress.TryParse(raw, out var ip)) wanted.Add(PortGatewayProtocol.Normalize(ip));
        }

        bool changed = false;
        lock (_syncLock)
        {
            if (_disposed) return;
            foreach (var ip in _endpoints.Keys.ToList())
            {
                if (wanted.Contains(ip)) continue;
                _endpoints.Remove(ip, out var old);
                old?.Dispose();
                changed = true;
            }
            foreach (var ip in wanted)
            {
                if (_endpoints.ContainsKey(ip)) continue;
                var ep = TryBind(ip);
                if (ep is null) continue;
                _endpoints[ip] = ep;
                changed = true;
                _ = Task.Run(() => AcceptLoopAsync(ep));
                _ = Task.Run(() => UdpLoopAsync(ep));
            }
        }
        if (changed) Changed?.Invoke();
    }

    private Endpoint? TryBind(IPAddress ip)
    {
        Socket? tcp = null, udp = null;
        try
        {
            tcp = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            if (OperatingSystem.IsWindows()) tcp.ExclusiveAddressUse = true;
            tcp.Bind(new IPEndPoint(ip, Port));
            tcp.Listen(int.MaxValue);
            udp = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            if (OperatingSystem.IsWindows()) udp.ExclusiveAddressUse = true;
            DisableConnReset(udp);
            try { udp.ReceiveBufferSize = 4 * 1024 * 1024; udp.SendBufferSize = 4 * 1024 * 1024; } catch (SocketException) { }
            udp.Bind(new IPEndPoint(ip, Port));
            Log?.Invoke($"网关开始监听 {ip}:{Port}");
            return new Endpoint(ip, tcp, udp);
        }
        catch (Exception ex)
        {
            tcp?.Dispose();
            udp?.Dispose();
            Log?.Invoke($"网关无法监听 {ip}:{Port}：{ex.Message}");
            return null;
        }
    }

    private Endpoint? PickEndpoint(IPAddress? local, IPAddress remote)
    {
        lock (_syncLock)
        {
            if (_endpoints.Count == 0) return null;
            if (local is not null && _endpoints.TryGetValue(PortGatewayProtocol.Normalize(local), out var exact)) return exact;
            if (_endpoints.Count == 1) return _endpoints.Values.First();
            // 多个网络时选与对端地址公共前缀最长的（同一网段）
            remote = PortGatewayProtocol.Normalize(remote);
            return _endpoints.Values.OrderByDescending(e => CommonPrefixBits(e.Address, remote)).First();
        }
    }

    private static int CommonPrefixBits(IPAddress a, IPAddress b)
    {
        if (a.AddressFamily != b.AddressFamily) return -1;
        var x = a.GetAddressBytes();
        var y = b.GetAddressBytes();
        int bits = 0;
        for (int i = 0; i < x.Length; i++)
        {
            int diff = x[i] ^ y[i];
            if (diff == 0) { bits += 8; continue; }
            bits += System.Numerics.BitOperations.LeadingZeroCount((uint)diff) - 24;
            break;
        }
        return bits;
    }

    // ---------------- TCP ----------------

    private async Task AcceptLoopAsync(Endpoint ep)
    {
        int errors = 0;
        while (!ep.IsDisposed && !_cts.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await ep.Tcp.AcceptAsync(_cts.Token).ConfigureAwait(false);
                errors = 0;
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ep.IsDisposed) break;
                if (++errors >= 5)
                {
                    RebindEndpoint(ep);
                    break;
                }
                try { await Task.Delay(50 * errors, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            Interlocked.Increment(ref _connections);
            _ = Task.Run(async () =>
            {
                try { await HandleTcpAsync(client).ConfigureAwait(false); }
                catch (Exception) { }
                finally
                {
                    client.Dispose();
                    Interlocked.Decrement(ref _connections);
                }
            });
        }
    }

    private async Task HandleTcpAsync(Socket client)
    {
        client.NoDelay = true;
        string? line;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            timeout.CancelAfter(PreambleTimeout);
            line = await PortGatewayProtocol.ReadLineAsync(client, PortGatewayProtocol.MaxPreambleBytes, timeout.Token).ConfigureAwait(false);
        }
        if (line is null || !PortGatewayProtocol.TryParseTcpPreamble(line, out var service)) return;
        if (!_services.TryGetValue(service, out var reg) || reg.TcpPort == 0) return;

        var remote = (IPEndPoint)client.RemoteEndPoint!;
        var local = (IPEndPoint)client.LocalEndPoint!;
        using var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await upstream.ConnectAsync(new IPEndPoint(IPAddress.Loopback, reg.TcpPort), timeout.Token).ConfigureAwait(false);
        }
        await upstream.SendAsync(PortGatewayProtocol.BuildForwardHeader(reg.Secret, remote, local), SocketFlags.None, _cts.Token).ConfigureAwait(false);

        var a = PumpAsync(client, upstream);
        var b = PumpAsync(upstream, client);
        await Task.WhenAll(a, b).ConfigureAwait(false);
    }

    /// <summary>单向转发；对方关闭发送时向另一端转达（半关闭），出错时关闭两端。</summary>
    private async Task PumpAsync(Socket from, Socket to)
    {
        var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                int n = await from.ReceiveAsync(buf, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    try { to.Shutdown(SocketShutdown.Send); } catch (Exception) { }
                    return;
                }
                int sent = 0;
                while (sent < n)
                {
                    sent += await to.SendAsync(buf.AsMemory(sent, n - sent), SocketFlags.None, _cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception)
        {
            try { from.Close(0); } catch (Exception) { }
            try { to.Close(0); } catch (Exception) { }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    // ---------------- UDP ----------------

    private async Task UdpLoopAsync(Endpoint ep)
    {
        var buf = new byte[UdpBufferBytes];
        var outBuf = new byte[UdpBufferBytes + PortGatewayProtocol.MaxLoopHeaderBytes];
        EndPoint any = new IPEndPoint(ep.Address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        int errors = 0;
        while (!ep.IsDisposed && !_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await ep.Udp.ReceiveFromAsync(buf, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
                errors = 0;
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ep.IsDisposed) break;
                if (++errors >= 10)
                {
                    RebindEndpoint(ep);
                    break;
                }
                if (errors >= 5)
                {
                    try { await Task.Delay(Math.Min(1000, 50 * errors), _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
                continue;
            }

            try
            {
                var remote = (IPEndPoint)r.RemoteEndPoint;
                var packet = buf.AsSpan(0, r.ReceivedBytes);
                if (!PortGatewayProtocol.TryParseWireHeader(packet, out var channel, out int off)) continue;

                if (channel.StartsWith(PortGatewayProtocol.HostChannelPrefix, StringComparison.Ordinal))
                {
                    if (_hostChannels.TryGetValue(channel, out var handler))
                    {
                        handler(buf.AsMemory(off, r.ReceivedBytes - off), remote, ep.Address);
                    }
                    continue;
                }

                if (!_services.TryGetValue(channel, out var reg) || reg.UdpPort == 0 || _relay is null) continue;
                int h = PortGatewayProtocol.WriteLoopInboundHeader(outBuf, remote, ep.Address);
                int len = r.ReceivedBytes - off;
                Buffer.BlockCopy(buf, off, outBuf, h, len);
                _relay.SendTo(outBuf, 0, h + len, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, reg.UdpPort));
            }
            catch (Exception)
            {
                // 单个包出错（插件刚退出等）不影响后续
            }
        }
    }

    /// <summary>插件经回环发来的 UDP：校验来源是已登记的插件端口，再从网关端口发出。</summary>
    private async Task RelayLoopAsync()
    {
        var relay = _relay!;
        var buf = new byte[UdpBufferBytes + PortGatewayProtocol.MaxLoopHeaderBytes];
        var outBuf = new byte[UdpBufferBytes + PortGatewayProtocol.MaxWireHeaderBytes];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await relay.ReceiveFromAsync(buf, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            try
            {
                var src = (IPEndPoint)r.RemoteEndPoint;
                if (!IPAddress.IsLoopback(src.Address) || !_byUdpPort.ContainsKey(src.Port)) continue;
                var packet = buf.AsSpan(0, r.ReceivedBytes);
                if (!PortGatewayProtocol.TryParseLoopOutbound(packet, out var remote, out var local, out var channel, out int off)) continue;
                var ep = PickEndpoint(local, remote.Address);
                if (ep is null) continue;
                int h = PortGatewayProtocol.WriteWireHeader(outBuf, channel);
                int len = r.ReceivedBytes - off;
                Buffer.BlockCopy(buf, off, outBuf, h, len);
                ep.Udp.SendTo(outBuf, 0, h + len, SocketFlags.None, remote);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void DisableConnReset(Socket udp)
    {
        // Windows：对端端口不可达（ICMP）时不要让后续接收抛 ConnectionReset
        if (!OperatingSystem.IsWindows()) return;
        try { udp.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); } catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        lock (_syncLock)
        {
            foreach (var ep in _endpoints.Values) ep.Dispose();
            _endpoints.Clear();
        }
        _relay?.Dispose();
        if (_syncLoop is not null)
        {
            try { await _syncLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch (Exception) { }
        }
        // _cts 不释放：仍在收尾的转发任务可能还会读取它的 Token
    }

    private sealed record Registration(string PluginId, string Service, int TcpPort, int UdpPort, string Secret);

    private sealed class Endpoint(IPAddress address, Socket tcp, Socket udp) : IDisposable
    {
        public IPAddress Address { get; } = address;
        public Socket Tcp { get; } = tcp;
        public Socket Udp { get; } = udp;
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
            Tcp.Dispose();
            Udp.Dispose();
        }
    }
}
