using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>在宿主网关登记 / 注销服务名（<see cref="PluginHost"/> 实现；测试可换成直接调用宿主网关）。</summary>
public interface IGatewayRegistrar
{
    Task<GatewayRegisterResult> RegisterGatewayAsync(string service, int tcpPort, int udpPort);
    Task UnregisterGatewayAsync(string service, string? kind = null);
}

/// <summary>
/// 连接对端插件时选择端口：对端支持统一端口网关（<see cref="ServicePeerInfo.GatewayPort"/> &gt; 0）就连 65000 并先发前导一行，
/// 否则连旧端口（过渡期，见 docs/统一端口65000.md）。
/// </summary>
public static class PortGatewayClient
{
    /// <summary>是否经网关连接这个对端。</summary>
    public static bool UsesGateway(ServicePeerInfo peer) => peer.GatewayPort is > 0 and <= 65535;

    /// <summary>要连接的端口：网关端口，或对端登记的旧端口（没有时用 <paramref name="legacyPort"/>）。</summary>
    public static int ResolvePort(ServicePeerInfo peer, int legacyPort) =>
        UsesGateway(peer) ? peer.GatewayPort : peer.Port > 0 ? peer.Port : legacyPort;

    /// <summary>经网关连接时要发的服务名，不经网关时为 null。</summary>
    public static string? ResolveService(ServicePeerInfo peer, string service) => UsesGateway(peer) ? service : null;

    /// <summary>连上网关后发送前导一行（之后就是插件自己的协议）。</summary>
    public static async Task SendPreambleAsync(Socket socket, string service, CancellationToken ct = default)
    {
        var bytes = PortGatewayProtocol.BuildTcpPreamble(service);
        int sent = 0;
        while (sent < bytes.Length)
        {
            sent += await socket.SendAsync(bytes.AsMemory(sent), SocketFlags.None, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc cref="SendPreambleAsync(Socket, string, CancellationToken)"/>
    public static async Task SendPreambleAsync(Stream stream, string service, CancellationToken ct = default)
    {
        await stream.WriteAsync(PortGatewayProtocol.BuildTcpPreamble(service), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 建立 TCP 连接：<paramref name="service"/> 不为 null 时连的是对端网关，连上后先发前导一行。
    /// <paramref name="localBind"/> 不为 null 时以它为源地址。失败时抛出异常（已关闭套接字）。
    /// </summary>
    public static async Task<Socket> ConnectAsync(IPEndPoint target, string? service, IPAddress? localBind, CancellationToken ct = default)
    {
        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (localBind is not null)
            {
                try { socket.Bind(new IPEndPoint(localBind, 0)); } catch (SocketException) { }
            }
            await socket.ConnectAsync(target, ct).ConfigureAwait(false);
            if (service is not null) await SendPreambleAsync(socket, service, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>经网关接入的一条 TCP 连接：<see cref="Client"/> 是来自宿主的回环连接，对端与本机地址取自宿主写的头一行。</summary>
public sealed record GatewayTcpAccepted(TcpClient Client, IPEndPoint RemoteEndPoint, IPEndPoint LocalEndPoint);

/// <summary>
/// 经统一端口网关接收 TCP 连接：在 127.0.0.1 随机端口监听并登记服务名，对端连 65000 并发送该服务名后由宿主转到这里。
/// 用法与 TcpListener 类似（<see cref="AcceptAsync"/>），对端地址用 <see cref="GatewayTcpAccepted.RemoteEndPoint"/>（不是回环地址）。
/// </summary>
public sealed class GatewayTcpListener : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly IGatewayRegistrar _registrar;
    private readonly Channel<GatewayTcpAccepted> _accepted = Channel.CreateUnbounded<GatewayTcpAccepted>();
    private readonly CancellationTokenSource _cts = new();
    private string _secret = string.Empty;
    private bool _disposed;

    private GatewayTcpListener(IGatewayRegistrar registrar, string service)
    {
        _registrar = registrar;
        Service = service;
        _listener = new TcpListener(IPAddress.Loopback, 0);
    }

    public string Service { get; }

    /// <summary>本机回环监听端口。</summary>
    public int LoopbackPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>开始监听并登记 <paramref name="service"/>；登记失败时抛出异常。</summary>
    public static async Task<GatewayTcpListener> StartAsync(IGatewayRegistrar registrar, string service)
    {
        var l = new GatewayTcpListener(registrar, service);
        try
        {
            l._listener.Start();
            var result = await registrar.RegisterGatewayAsync(service, l.LoopbackPort, 0).ConfigureAwait(false);
            l._secret = result.Secret;
            _ = Task.Run(l.AcceptLoopAsync);
            return l;
        }
        catch
        {
            await l.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>等待下一条经网关接入的连接。</summary>
    public async Task<GatewayTcpAccepted> AcceptAsync(CancellationToken ct = default) =>
        await _accepted.Reader.ReadAsync(ct).ConfigureAwait(false);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (_disposed) break;
                continue;
            }

            _ = Task.Run(() => ReadHeaderAsync(client));
        }
    }

    private async Task ReadHeaderAsync(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            string? line;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                line = await PortGatewayProtocol.ReadLineAsync(client.Client, PortGatewayProtocol.MaxForwardHeaderBytes, timeout.Token).ConfigureAwait(false);
            }
            if (line is null || !PortGatewayProtocol.TryParseForwardHeader(line, _secret, out var remote, out var local))
            {
                client.Dispose();
                return;
            }
            if (!_accepted.Writer.TryWrite(new GatewayTcpAccepted(client, remote, local))) client.Dispose();
        }
        catch (Exception)
        {
            client.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch (Exception) { }
        _accepted.Writer.TryComplete();
        while (_accepted.Reader.TryRead(out var left)) left.Client.Dispose();
        try { await _registrar.UnregisterGatewayAsync(Service, "tcp").ConfigureAwait(false); } catch (Exception) { }
    }
}

/// <summary>经网关收到的一个 UDP 包。<see cref="RemoteEndPoint"/> 是对端地址（端口是对端网关端口），<see cref="LocalAddress"/> 是本机收包的虚拟 IP。</summary>
public readonly record struct GatewayDatagram(byte[] Buffer, IPEndPoint RemoteEndPoint, IPAddress LocalAddress);

/// <summary>
/// 经统一端口网关收发 UDP：在 127.0.0.1 随机端口绑定并登记频道名，对端发往 65000 该频道的包由宿主转到这里；
/// 发出的包交给宿主，从本机 65000 发往对端网关的指定频道。
/// </summary>
public sealed class GatewayUdpChannel : IDisposable
{
    private readonly Socket _socket;
    private readonly IGatewayRegistrar _registrar;
    private IPEndPoint _relay = new(IPAddress.Loopback, 0);
    private bool _disposed;

    private GatewayUdpChannel(IGatewayRegistrar registrar, string channel)
    {
        _registrar = registrar;
        Channel = channel;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {
            // 宿主中转端口不可达（ICMP）时不要让后续接收抛 ConnectionReset
            try { _socket.IOControl(-1744830452, [0, 0, 0, 0], null); } catch (Exception) { }
        }
    }

    /// <summary>本频道名（对端发包时填它）。</summary>
    public string Channel { get; }

    /// <summary>宿主的网关端口（对端地址用它，一般是 65000）。</summary>
    public int GatewayPort { get; private set; }

    /// <summary>绑定回环端口并登记频道；登记失败时抛出异常。</summary>
    public static async Task<GatewayUdpChannel> OpenAsync(IGatewayRegistrar registrar, string channel, int receiveBufferBytes = 0)
    {
        var c = new GatewayUdpChannel(registrar, channel);
        try
        {
            if (receiveBufferBytes > 0)
            {
                try { c._socket.ReceiveBufferSize = receiveBufferBytes; } catch (SocketException) { }
            }
            c._socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)c._socket.LocalEndPoint!).Port;
            var result = await registrar.RegisterGatewayAsync(channel, 0, port).ConfigureAwait(false);
            c._relay = new IPEndPoint(IPAddress.Loopback, result.UdpRelayPort);
            c.GatewayPort = result.Port;
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    /// <summary>等待下一个经网关收到的包（忽略不是来自宿主中转端口的包）。</summary>
    public async ValueTask<GatewayDatagram> ReceiveAsync(CancellationToken ct = default)
    {
        var buf = ArrayPool<byte>.Shared.Rent(64 * 1024 + PortGatewayProtocol.MaxLoopHeaderBytes);
        try
        {
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                var r = await _socket.ReceiveFromAsync(buf, SocketFlags.None, any, ct).ConfigureAwait(false);
                var src = (IPEndPoint)r.RemoteEndPoint;
                if (!IPAddress.IsLoopback(src.Address) || src.Port != _relay.Port) continue;
                if (!PortGatewayProtocol.TryParseLoopInbound(buf.AsSpan(0, r.ReceivedBytes), out var remote, out var local, out int off)) continue;
                var payload = buf.AsSpan(off, r.ReceivedBytes - off).ToArray();
                return new GatewayDatagram(payload, remote, local);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>
    /// 经宿主网关发出一个包到对端 <paramref name="remote"/>（地址 + 对端网关端口）的 <paramref name="remoteChannel"/> 频道。
    /// <paramref name="local"/> 指定从哪个本机虚拟 IP 发出（null 时宿主按对端地址选择）。出错时抛出 <see cref="SocketException"/>。
    /// </summary>
    public void Send(ReadOnlySpan<byte> payload, IPEndPoint remote, string remoteChannel, IPAddress? local = null)
    {
        var buf = ArrayPool<byte>.Shared.Rent(PortGatewayProtocol.MaxLoopHeaderBytes + payload.Length);
        try
        {
            int h = PortGatewayProtocol.WriteLoopOutboundHeader(buf, remote, local, remoteChannel);
            payload.CopyTo(buf.AsSpan(h));
            _socket.SendTo(buf, 0, h + payload.Length, SocketFlags.None, _relay);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _socket.Dispose();
        _ = _registrar.UnregisterGatewayAsync(Channel, "udp");
    }
}
