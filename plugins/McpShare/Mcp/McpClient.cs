using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using McpShare.Http;
using McpShare.Model;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Mcp;

/// <summary>工具摘要。</summary>
public sealed record McpToolInfo(string Name, string? Description);

/// <summary>探测结果：能否连上、服务器信息、工具列表与 initialize 往返延迟。</summary>
public sealed record McpProbeResult(bool Ok, string? Error, string? ServerName, string? ServerVersion, string? ProtocolVersion,
    IReadOnlyList<McpToolInfo> Tools, long LatencyMs, DateTime Time)
{
    public static McpProbeResult Fail(string error) => new(false, error, null, null, null, [], 0, DateTime.Now);
}

/// <summary>MCP 客户端传输：发请求等响应、发通知。</summary>
public interface IMcpClientTransport : IAsyncDisposable
{
    Task<JsonObject> RequestAsync(string method, JsonNode? @params, CancellationToken ct);
    Task NotifyAsync(string method, JsonNode? @params, CancellationToken ct);
}

/// <summary>MCP 客户端：探测服务器（initialize → tools/list）。</summary>
public static class McpClient
{
    /// <summary>不走系统代理（127.0.0.1 与虚拟 IP 都不应经过代理）。</summary>
    public static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = ConnectAsync
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    /// <summary>
    /// 经对方主程序统一端口网关访问目录用的客户端（连上 65000 后先发前导一行 <c>ETGW1 mcp-share</c>）。
    /// 与 <see cref="Http"/> 分开，免得连接池把同一 <c>IP:65000</c> 上直连（旧主程序）与经网关的连接混用。
    /// </summary>
    public static readonly HttpClient GatewayHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = ConnectAsync
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    /// <summary>请求选项：连接时使用的本机地址（访问其他设备时用本机在该网络里的虚拟 IP，对方据此识别设备）。</summary>
    public static readonly HttpRequestOptionsKey<IPAddress> LocalBind = new("McpShare.LocalBind");

    /// <summary>请求选项：经对方网关连接时的服务名，连上后先发前导一行（只用于 <see cref="GatewayHttp"/>）。</summary>
    public static readonly HttpRequestOptionsKey<string> GatewayService = new("McpShare.GatewayService");

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        context.InitialRequestMessage.Options.TryGetValue(LocalBind, out var bind);
        context.InitialRequestMessage.Options.TryGetValue(GatewayService, out var service);
        var socket = bind is null
            ? new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
            : new System.Net.Sockets.Socket(bind.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        socket.NoDelay = true;
        try
        {
            if (bind is not null) socket.Bind(new IPEndPoint(bind, 0));
            await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
            if (service is not null) await EasyTierExt.PluginKit.PortGatewayClient.SendPreambleAsync(socket, service, ct).ConfigureAwait(false);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static JsonObject ClientInitializeParams() => new()
    {
        ["protocolVersion"] = JsonRpc.ProtocolVersion,
        ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "easytier-mcp-share", ["version"] = "1.0.0" }
    };

    /// <summary>
    /// 探测 HTTP 服务器：先按 Streamable HTTP，失败且可能是旧 SSE 传输时再按 SSE。
    /// <paramref name="localBind"/> 为连接时使用的本机地址（访问其他设备时用本机在该网络里的虚拟 IP，对方据此识别设备）。
    /// </summary>
    public static async Task<McpProbeResult> ProbeHttpAsync(string url, IReadOnlyDictionary<string, string>? headers, McpTransport hint, TimeSpan timeout, CancellationToken ct, IPAddress? localBind = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        if (hint != McpTransport.Sse)
        {
            var first = await TryProbeAsync(() => Task.FromResult<IMcpClientTransport>(new StreamableHttpClientTransport(url, headers, localBind)), cts.Token).ConfigureAwait(false);
            if (first.Ok || first.Error is not { } err || !err.StartsWith("HTTP 4", StringComparison.Ordinal)) return first;
            if (err.StartsWith("HTTP 401", StringComparison.Ordinal) || err.StartsWith("HTTP 403", StringComparison.Ordinal))
            {
                return first with { Error = err.StartsWith("HTTP 401", StringComparison.Ordinal) ? Tr("需要登录授权（401）", "Sign-in required (401)") : Tr("没有访问权限（403）", "Access denied (403)") };
            }
            var legacy = await TryProbeAsync(() => Task.FromResult<IMcpClientTransport>(new LegacySseClientTransport(url, headers, localBind)), cts.Token).ConfigureAwait(false);
            return legacy.Ok ? legacy : first;
        }
        return await TryProbeAsync(() => Task.FromResult<IMcpClientTransport>(new LegacySseClientTransport(url, headers, localBind)), cts.Token).ConfigureAwait(false);
    }

    /// <summary>探测 stdio 服务器：启动一次进程，问完即结束。</summary>
    public static async Task<McpProbeResult> ProbeStdioAsync(McpDefinition definition, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        return await TryProbeAsync(() => Task.FromResult<IMcpClientTransport>(new SessionClientTransport(StdioSession.Start(definition))), cts.Token).ConfigureAwait(false);
    }

    /// <summary>探测进程内的后端（CLI）。</summary>
    public static async Task<McpProbeResult> ProbeBackendAsync(IMcpBackend backend, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        return await TryProbeAsync(async () => new SessionClientTransport(await backend.StartSessionAsync(new McpCaller("local", "本机", "127.0.0.1"), ct).ConfigureAwait(false)), cts.Token).ConfigureAwait(false);
    }

    private static async Task<McpProbeResult> TryProbeAsync(Func<Task<IMcpClientTransport>> create, CancellationToken ct)
    {
        IMcpClientTransport? transport = null;
        try
        {
            transport = await create().ConfigureAwait(false);
            return await ProbeAsync(transport, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return McpProbeResult.Fail(Tr("超时", "Timed out"));
        }
        catch (Exception ex)
        {
            return McpProbeResult.Fail(Describe(ex));
        }
        finally
        {
            if (transport is not null)
            {
                try { await transport.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
            }
        }
    }

    public static string Describe(Exception ex) => ex switch
    {
        HttpRequestException { InnerException: System.Net.Sockets.SocketException se } => se.SocketErrorCode switch
        {
            System.Net.Sockets.SocketError.ConnectionRefused => Tr("连接被拒绝（服务未运行）", "Connection refused (the service isn't running)"),
            System.Net.Sockets.SocketError.TimedOut => Tr("连接超时", "Connection timed out"),
            System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkUnreachable => Tr("网络不可达", "Network unreachable"),
            _ => se.Message
        },
        TimeoutException or OperationCanceledException => Tr("连接超时", "Connection timed out"),
        FileNotFoundException => ex.Message,
        McpRpcException rpc => rpc.Message,
        _ => ex.Message
    };

    public static async Task<McpProbeResult> ProbeAsync(IMcpClientTransport transport, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var init = await transport.RequestAsync("initialize", ClientInitializeParams(), ct).ConfigureAwait(false);
        long latency = sw.ElapsedMilliseconds;
        var info = init["serverInfo"];
        string? name = JsonRpc.GetString(info, "name");
        string? version = JsonRpc.GetString(info, "version");
        string? protocol = JsonRpc.GetString(init, "protocolVersion");
        await transport.NotifyAsync("notifications/initialized", null, ct).ConfigureAwait(false);

        var tools = new List<McpToolInfo>();
        if (init["capabilities"] is JsonObject caps && caps.ContainsKey("tools"))
        {
            string? cursor = null;
            for (int page = 0; page < 20; page++)
            {
                var p = cursor is null ? null : new JsonObject { ["cursor"] = cursor };
                var list = await transport.RequestAsync("tools/list", p, ct).ConfigureAwait(false);
                if (list["tools"] is JsonArray arr)
                {
                    foreach (var t in arr)
                    {
                        if (JsonRpc.GetString(t, "name") is { } n) tools.Add(new McpToolInfo(n, JsonRpc.GetString(t, "description")));
                    }
                }
                cursor = JsonRpc.GetString(list, "nextCursor");
                if (string.IsNullOrEmpty(cursor)) break;
            }
        }
        return new McpProbeResult(true, null, name, version, protocol, tools, latency, DateTime.Now);
    }
}

/// <summary>JSON-RPC 错误响应。</summary>
public sealed class McpRpcException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>经 <see cref="IMcpSession"/>（stdio 进程或进程内后端）通信。</summary>
public sealed class SessionClientTransport : IMcpClientTransport
{
    private readonly IMcpSession _session;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
    private int _nextId;

    public SessionClientTransport(IMcpSession session)
    {
        _session = session;
        _ = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var msg in _session.Output.ReadAllAsync().ConfigureAwait(false))
            {
                if (JsonRpc.IsResponse(msg) && _pending.TryRemove(JsonRpc.IdKey(msg), out var tcs)) tcs.TrySetResult((JsonObject)msg);
                else if (JsonRpc.IsRequest(msg))
                {
                    // 探测客户端不支持服务器发起的请求
                    await _session.SendAsync(JsonRpc.Error(msg["id"], JsonRpc.MethodNotFound, Tr("客户端不支持", "Not supported by the client")), CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch
        {
        }
        foreach (var kv in _pending) kv.Value.TrySetException(new IOException(_session.ExitReason ?? Tr("MCP 服务器已退出", "The MCP server has exited")));
    }

    public async Task<JsonObject> RequestAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = tcs;
        await _session.SendAsync(JsonRpc.Request(id, method, @params), ct).ConfigureAwait(false);
        var response = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        return StreamableHttpClientTransport.UnwrapResult(response);
    }

    public Task NotifyAsync(string method, JsonNode? @params, CancellationToken ct) => _session.SendAsync(JsonRpc.Notification(method, @params), ct);

    public ValueTask DisposeAsync() => _session.DisposeAsync();
}

/// <summary>Streamable HTTP 客户端传输。</summary>
public sealed class StreamableHttpClientTransport(string url, IReadOnlyDictionary<string, string>? headers, IPAddress? localBind = null) : IMcpClientTransport
{
    private string? _sessionId;
    private string? _protocolVersion;
    private int _nextId;

    public string? SessionId => _sessionId;

    private HttpRequestMessage NewRequest(HttpMethod method, HttpContent? content)
    {
        var req = new HttpRequestMessage(method, url) { Content = content };
        if (localBind is not null) req.Options.Set(McpClient.LocalBind, localBind);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (_sessionId is not null) req.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, _sessionId);
        if (_protocolVersion is not null) req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocolVersion);
        if (headers is not null)
        {
            foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        return req;
    }

    public async Task<JsonObject> RequestAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        var msg = JsonRpc.Request(id, method, @params);
        using var req = NewRequest(HttpMethod.Post, new StringContent(msg.ToJsonString(), Encoding.UTF8, "application/json"));
        using var resp = await McpClient.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await SafeReadAsync(resp, ct).ConfigureAwait(false);
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}{(body.Length > 0 ? "：" + body : string.Empty)}", null, resp.StatusCode);
        }
        if (resp.Headers.TryGetValues(StreamableHttpServer.SessionHeader, out var sids)) _sessionId = sids.FirstOrDefault() ?? _sessionId;
        string idKey = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var media = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        JsonObject? found = null;
        if (media.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await foreach (var ev in SseParser.ReadAsync(reader, ct).ConfigureAwait(false))
            {
                if (ev.Event != "message") continue;
                JsonNode? node;
                try { node = JsonNode.Parse(ev.Data); } catch { continue; }
                if (JsonRpc.IsResponse(node) && JsonRpc.IdKey(node) == idKey)
                {
                    found = (JsonObject)node!;
                    break;
                }
            }
        }
        else
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var nodes = JsonRpc.ParseBatch(Encoding.UTF8.GetBytes(text), out _) ?? [];
            found = nodes.OfType<JsonObject>().FirstOrDefault(n => JsonRpc.IsResponse(n) && JsonRpc.IdKey(n) == idKey);
        }
        if (found is null) throw new InvalidDataException(Tr("服务器没有返回响应", "The server returned no response"));
        var result = UnwrapResult(found);
        if (method == "initialize") _protocolVersion = JsonRpc.GetString(result, "protocolVersion");
        return result;
    }

    public static JsonObject UnwrapResult(JsonObject response)
    {
        if (response["error"] is JsonObject err)
        {
            int code = err["code"] is JsonValue c && c.TryGetValue<int>(out var n) ? n : 0;
            throw new McpRpcException(code, JsonRpc.GetString(err, "message") ?? Tr("服务器返回错误", "The server returned an error"));
        }
        return response["result"] as JsonObject ?? new JsonObject();
    }

    public async Task NotifyAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        using var req = NewRequest(HttpMethod.Post, new StringContent(JsonRpc.Notification(method, @params).ToJsonString(), Encoding.UTF8, "application/json"));
        using var resp = await McpClient.Http.SendAsync(req, ct).ConfigureAwait(false);
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var s = (await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
            if (JsonRpc.ParseBatch(Encoding.UTF8.GetBytes(s), out _) is [JsonObject o])
            {
                s = JsonRpc.GetString(o, "error") ?? JsonRpc.GetString(o["error"], "message") ?? s;
            }
            return s.Length > 120 ? s[..120] + "…" : s;
        }
        catch
        {
            return string.Empty;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_sessionId is null) return;
        try
        {
            using var req = NewRequest(HttpMethod.Delete, null);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var _ = await McpClient.Http.SendAsync(req, cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }
}

/// <summary>旧的 HTTP + SSE 传输（2024-11-05）：GET 打开事件流，收到 endpoint 事件后向该地址 POST。</summary>
public sealed class LegacySseClientTransport : IMcpClientTransport
{
    private readonly string _url;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly IPAddress? _localBind;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<string> _endpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
    private int _nextId;

    public LegacySseClientTransport(string url, IReadOnlyDictionary<string, string>? headers, IPAddress? localBind = null)
    {
        _url = url;
        _headers = headers;
        _localBind = localBind;
        _ = Task.Run(ReadEventsAsync);
    }

    private void AddHeaders(HttpRequestMessage req)
    {
        if (_localBind is not null) req.Options.Set(McpClient.LocalBind, _localBind);
        if (_headers is null) return;
        foreach (var kv in _headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
    }

    private async Task ReadEventsAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            AddHeaders(req);
            using var resp = await McpClient.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", null, resp.StatusCode);
            using var stream = await resp.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await foreach (var ev in SseParser.ReadAsync(reader, _cts.Token).ConfigureAwait(false))
            {
                if (ev.Event == "endpoint")
                {
                    _endpoint.TrySetResult(new Uri(new Uri(_url), ev.Data.Trim()).ToString());
                    continue;
                }
                JsonNode? node;
                try { node = JsonNode.Parse(ev.Data); } catch { continue; }
                if (JsonRpc.IsResponse(node) && _pending.TryRemove(JsonRpc.IdKey(node), out var tcs)) tcs.TrySetResult((JsonObject)node!);
            }
            throw new IOException(Tr("事件流已结束", "The event stream ended"));
        }
        catch (Exception ex)
        {
            _endpoint.TrySetException(ex);
            foreach (var kv in _pending) kv.Value.TrySetException(ex);
        }
    }

    private async Task PostAsync(JsonNode msg, CancellationToken ct)
    {
        var endpoint = await _endpoint.Task.WaitAsync(ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(msg.ToJsonString(), Encoding.UTF8, "application/json") };
        AddHeaders(req);
        using var resp = await McpClient.Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", null, resp.StatusCode);
    }

    public async Task<JsonObject> RequestAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = tcs;
        await PostAsync(JsonRpc.Request(id, method, @params), ct).ConfigureAwait(false);
        return StreamableHttpClientTransport.UnwrapResult(await tcs.Task.WaitAsync(ct).ConfigureAwait(false));
    }

    public Task NotifyAsync(string method, JsonNode? @params, CancellationToken ct) => PostAsync(JsonRpc.Notification(method, @params), ct);

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        return ValueTask.CompletedTask;
    }
}
