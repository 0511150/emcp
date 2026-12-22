using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Http;

/// <summary>访问检查的结果。</summary>
public readonly record struct AccessDecision(bool Allowed, int Status = 403, string? Message = null)
{
    public static readonly AccessDecision Allow = new(true);

    public static AccessDecision Deny(string message, int status = 403) => new(false, status, message);
}

/// <summary>
/// 按 HTTP 转发到上游（本机 MCP，或其他设备发布的服务）：逐个请求改写 <c>Host</c> / <c>Origin</c> 为上游地址后转发，
/// 响应原样流式回传（chunked、SSE 不缓冲）。按 HTTP 而不是纯 TCP 转发，是因为 MCP SDK 对本机监听默认开启 DNS rebinding 防护，
/// 只接受 <c>Host: 127.0.0.1</c> / <c>localhost</c>。
/// </summary>
public sealed class HttpProxy
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<(string Host, int Port)?> _target;
    private readonly Func<IPEndPoint, HttpHead, CancellationToken, Task<AccessDecision>>? _authorize;
    private readonly Func<IPAddress?>? _localBind;
    private readonly Action<HttpHead>? _decorate;
    private readonly Func<bool>? _tls;

    /// <param name="target">上游地址（每个请求读取，对方 IP 变化后自动生效；null 表示对方不在线）。</param>
    /// <param name="authorize">每个请求的访问检查；null 时全部允许。</param>
    /// <param name="localBind">连接上游时使用的本机地址（多个网络时选对应网络的虚拟 IP）；null 时由系统选择。</param>
    /// <param name="decorate">转发前再改写请求头（发布时去掉配对密钥并附上登录令牌）。</param>
    /// <param name="tls">上游是否为 HTTPS（登录后共享的互联网 MCP）；null 为 HTTP。</param>
    public HttpProxy(Func<(string Host, int Port)?> target, Func<IPEndPoint, HttpHead, CancellationToken, Task<AccessDecision>>? authorize = null,
        Func<IPAddress?>? localBind = null, Action<HttpHead>? decorate = null, Func<bool>? tls = null)
    {
        _target = target;
        _authorize = authorize;
        _localBind = localBind;
        _decorate = decorate;
        _tls = tls;
    }

    /// <summary>转发的请求数（界面统计）。</summary>
    public long Requests => Interlocked.Read(ref _requests);
    private long _requests;

    public string? LastError { get; private set; }

    public async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        var remote = client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0);
        var clientStream = client.GetStream();
        var clientReader = new HttpReader(clientStream);
        TcpClient? upstream = null;
        Stream? upstreamStream = null;
        HttpReader? upstreamReader = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HttpHead? request;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idle.CancelAfter(IdleTimeout);
                    try
                    {
                        request = await clientReader.ReadHeadAsync(idle.Token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException ex)
                    {
                        await HttpResponses.WriteErrorAsync(clientStream, 400, ex.Message, ct, close: true).ConfigureAwait(false);
                        return;
                    }
                }
                if (request is null) return;
                Interlocked.Increment(ref _requests);

                if (_authorize is not null)
                {
                    var decision = await _authorize(remote, request, ct).ConfigureAwait(false);
                    if (!decision.Allowed)
                    {
                        await HttpBody.DrainAsync(clientReader, request, ct).ConfigureAwait(false);
                        await HttpResponses.WriteErrorAsync(clientStream, decision.Status, decision.Message ?? Tr("没有访问权限", "Access denied"), ct, close: !request.KeepAlive).ConfigureAwait(false);
                        if (!request.KeepAlive) return;
                        continue;
                    }
                }

                if (_target() is not var (host, port))
                {
                    await HttpBody.DrainAsync(clientReader, request, ct).ConfigureAwait(false);
                    await HttpResponses.WriteErrorAsync(clientStream, 503, Tr("对方设备不在线", "The other device is offline"), ct, close: !request.KeepAlive).ConfigureAwait(false);
                    if (!request.KeepAlive) return;
                    continue;
                }
                bool tls = _tls?.Invoke() == true;
                string authority = tls && port == 443 ? host : FormatAuthority(host, port);
                bool clientKeepAlive = request.KeepAlive;
                bool upgrade = request.HasToken("Connection", "upgrade") && request.Get("Upgrade") is not null;
                RewriteRequest(request, authority);
                _decorate?.Invoke(request);

                if (upstream is not null && !IsSocketAlive(upstream.Client))
                {
                    upstreamStream?.Dispose();
                    upstreamStream = null;
                    upstream.Dispose();
                    upstream = null;
                    upstreamReader = null;
                }

                // 复用旧上游连接时，若请求体不大则先缓冲，万一上游刚在空闲期关闭连接可无感重连重发一次
                // 读响应失败时，上游可能已经执行了 POST。只允许自动重发只读请求。
                bool canBuffer = request.Method is "GET" or "HEAD" or "OPTIONS" && !upgrade && !request.IsChunked && (request.ContentLength is null or <= 1024 * 1024);
                byte[]? bufferedBody = null;
                if (upstream is not null && canBuffer)
                {
                    bufferedBody = await HttpBody.ReadAllAsync(clientReader, request, 1024 * 1024, ct).ConfigureAwait(false);
                }

                byte[] headBytes = request.Serialize();
                HttpHead? response = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    bool reused = upstream is not null;
                    if (upstream is null)
                    {
                        try
                        {
                            upstream = await ConnectAsync(host, port, ct).ConfigureAwait(false);
                            upstreamStream = upstream.GetStream();
                            if (tls)
                            {
                                var ssl = new SslStream(upstreamStream, leaveInnerStreamOpen: false);
                                upstreamStream = ssl;
                                using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                hs.CancelAfter(ConnectTimeout);
                                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, hs.Token).ConfigureAwait(false);
                            }
                            upstreamReader = new HttpReader(upstreamStream!);
                        }
                        catch (Exception ex)
                        {
                            LastError = ex.Message;
                            upstreamStream?.Dispose();
                            upstreamStream = null;
                            upstream?.Dispose();
                            upstream = null;
                            upstreamReader = null;
                            if (bufferedBody is null) await HttpBody.DrainAsync(clientReader, request, ct).ConfigureAwait(false);
                            await HttpResponses.WriteErrorAsync(clientStream, 502, Tr($"无法连接 {authority}（对端设备可能已掉线或目标服务未运行，请提醒用户检查对端在线状态与组网连接）：{ex.Message}", $"Can't connect to {authority} (the peer device may be offline or the service isn't running; please remind the user to check peer status and network connectivity): {ex.Message}"), ct, close: !clientKeepAlive).ConfigureAwait(false);
                            if (!clientKeepAlive) return;
                            break;
                        }
                    }

                    try
                    {
                        await upstreamStream!.WriteAsync(headBytes, ct).ConfigureAwait(false);
                        if (bufferedBody is not null)
                        {
                            if (bufferedBody.Length > 0) await upstreamStream.WriteAsync(bufferedBody, ct).ConfigureAwait(false);
                            await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await HttpBody.RelayAsync(clientReader, upstreamStream, request, request.Method, ct).ConfigureAwait(false);
                        }

                        while (true)
                        {
                            var head = await upstreamReader!.ReadHeadAsync(ct).ConfigureAwait(false) ?? throw new IOException(Tr("上游关闭了连接", "The upstream closed the connection"));
                            if (head.Status is >= 100 and < 200 and not 101)
                            {
                                await clientStream.WriteAsync(head.Serialize(), ct).ConfigureAwait(false);
                                continue;
                            }
                            response = head;
                            break;
                        }
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
                    {
                        upstreamStream?.Dispose();
                        upstreamStream = null;
                        upstream.Dispose();
                        upstream = null;
                        upstreamReader = null;
                        if (reused && bufferedBody is not null && attempt == 0) continue;
                        if (request.Method == "POST")
                        {
                            LastError = Tr("上游连接中断，操作可能已执行。请先确认结果再重试。", "Upstream disconnected. The operation may have completed. Check the result before retrying.");
                            await HttpResponses.WriteErrorAsync(clientStream, 502, LastError, ct, close: true).ConfigureAwait(false);
                            return;
                        }
                        LastError = ex.Message;
                        await HttpResponses.WriteErrorAsync(clientStream, 502, Tr($"上游连接中断（{authority}，对端设备可能已掉线或组网断开，请提醒用户检查对端在线状态）：{ex.Message}", $"Upstream connection closed ({authority}; the peer device may have gone offline — please remind the user to check peer connectivity): {ex.Message}"), ct, close: true).ConfigureAwait(false);
                        return;
                    }
                }
                if (response is null) continue;

                if (response.Status == 101 && upgrade)
                {
                    await clientStream.WriteAsync(response.Serialize(), ct).ConfigureAwait(false);
                    await PipeAsync(clientReader, clientStream, upstreamReader!, upstreamStream!, ct).ConfigureAwait(false);
                    return;
                }

                bool upstreamKeepAlive = response.KeepAlive;
                if (!clientKeepAlive) response.Set("Connection", "close");
                await clientStream.WriteAsync(response.Serialize(), ct).ConfigureAwait(false);
                bool reusable = await HttpBody.RelayAsync(upstreamReader!, clientStream, response, request.Method, ct).ConfigureAwait(false);
                await clientStream.FlushAsync(ct).ConfigureAwait(false);
                if (!reusable) return; // 以关闭连接结束的响应：客户端也要靠关闭来判断结束
                if (!upstreamKeepAlive)
                {
                    upstreamStream!.Dispose();
                    upstreamStream = null;
                    upstream.Dispose();
                    upstream = null;
                    upstreamReader = null;
                }
                if (!clientKeepAlive) return;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
        {
            // 任一端断开
        }
        finally
        {
            upstreamStream?.Dispose();
            upstream?.Dispose();
        }
    }

    private static bool IsSocketAlive(Socket socket)
    {
        try
        {
            return socket.Connected && !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>改写转发的请求头：Host / Origin 换成上游地址，去掉逐跳字段。</summary>
    public static void RewriteRequest(HttpHead request, string authority)
    {
        request.Set("Host", authority);
        if (request.Get("Origin") is { Length: > 0 } origin && Uri.TryCreate(origin, UriKind.Absolute, out var o))
        {
            request.Set("Origin", $"{o.Scheme}://{authority}");
        }
        request.Remove("Proxy-Connection");
        request.Remove("Expect"); // 不处理 100-continue：直接发送报文体
        // 绝对形式的请求目标改成路径
        if (Uri.TryCreate(request.Target, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
        {
            request.Target = abs.PathAndQuery;
        }
    }

    public static string FormatAuthority(string host, int port) =>
        (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]" : host) + ":" + port;

    private async Task<TcpClient> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var bind = _localBind?.Invoke();
        var client = bind is null ? new TcpClient() : new TcpClient(new IPEndPoint(bind, 0));
        client.NoDelay = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ConnectTimeout);
        try
        {
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException(Tr("连接超时", "Connection timed out"));
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task PipeAsync(HttpReader clientReader, Stream clientStream, HttpReader upstreamReader, Stream upstreamStream, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Copy(HttpReader from, Stream to)
        {
            var buf = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    int n = await from.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    await to.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                cts.Cancel();
            }
        }
        await Task.WhenAll(Copy(clientReader, upstreamStream), Copy(upstreamReader, clientStream)).ConfigureAwait(false);
    }
}
