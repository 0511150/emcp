using System.Net;
using System.Net.Sockets;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Http;

/// <summary>
/// 在一组地址的同一端口上监听（本机各虚拟 IP，或 127.0.0.1），每个连接交给处理函数。地址变化时只增减对应的监听。
/// </summary>
public sealed class TcpListenerSet : IAsyncDisposable
{
    private readonly Func<TcpClient, CancellationToken, Task> _handler;
    private readonly int _maxConnections;
    private readonly object _lock = new();
    private readonly Dictionary<IPAddress, TcpListener> _listeners = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<TcpClient> _clients = [];

    public TcpListenerSet(int port, Func<TcpClient, CancellationToken, Task> handler, int maxConnections = 0)
    {
        Port = port;
        _handler = handler;
        _maxConnections = maxConnections;
    }

    public int Port { get; private set; }

    /// <summary>最近一次绑定失败的说明（全部成功时为 null）。</summary>
    public string? LastError { get; private set; }

    public IReadOnlyList<IPAddress> Addresses
    {
        get { lock (_lock) return [.. _listeners.Keys]; }
    }

    public int ConnectionCount
    {
        get { lock (_lock) return _clients.Count; }
    }

    /// <summary>只在这些地址上监听。端口为 0 时第一次绑定由系统分配，之后各地址沿用同一端口（测试用）。</summary>
    public void SetAddresses(IEnumerable<IPAddress> addresses)
    {
        var wanted = addresses.Distinct().ToHashSet();
        lock (_lock)
        {
            if (_cts.IsCancellationRequested) return;
            foreach (var ip in _listeners.Keys.Where(ip => !wanted.Contains(ip)).ToList())
            {
                try { _listeners[ip].Stop(); } catch { }
                _listeners.Remove(ip);
            }
            string? error = null;
            foreach (var ip in wanted.Where(ip => !_listeners.ContainsKey(ip)))
            {
                try
                {
                    var listener = new TcpListener(ip, Port);
                    // 不与其他程序共用端口：被占用时如实报告
                    listener.ExclusiveAddressUse = OperatingSystem.IsWindows();
                    listener.Start(64);
                    if (Port == 0) Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    _listeners[ip] = listener;
                    _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
                }
                catch (Exception ex)
                {
                    error = ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }
                        ? Tr($"{ip}:{Port} 已被占用", $"{ip}:{Port} is already in use")
                        : $"{ip}:{Port} {ex.Message}";
                }
            }
            LastError = error;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            lock (_lock)
            {
                if (_maxConnections > 0 && _clients.Count >= _maxConnections)
                {
                    client.Dispose();
                    continue;
                }
                _clients.Add(client);
            }
            client.NoDelay = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _handler(client, ct).ConfigureAwait(false);
                }
                catch
                {
                    // 单个连接的异常不影响监听
                }
                finally
                {
                    lock (_lock) _clients.Remove(client);
                    client.Dispose();
                }
            });
        }
    }

    private int _disposed;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return ValueTask.CompletedTask;
        lock (_lock)
        {
            _cts.Cancel();
            foreach (var l in _listeners.Values)
            {
                try { l.Stop(); } catch { }
            }
            _listeners.Clear();
            foreach (var c in _clients) c.Dispose();
            _clients.Clear();
        }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
