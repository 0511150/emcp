using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpShare.Http;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Mcp;

/// <summary>
/// MCP Streamable HTTP 服务端（2025-03-26 / 2025-06-18 规范）：把 <see cref="IMcpBackend"/>（stdio 进程或内置 CLI 服务器）发布为
/// <c>POST / GET / DELETE &lt;path&gt;</c>。每个 <c>Mcp-Session-Id</c> 对应一个后端会话（stdio 服务器有状态，只服务一个客户端）。
/// </summary>
public sealed class StreamableHttpServer : IAsyncDisposable
{
    public const string SessionHeader = "Mcp-Session-Id";
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromHours(6);
    /// <summary>按可用内存自适应单次请求体上限（64 MiB ~ 512 MiB），避免大工具返回/参数误触 413 且防止畸形头打爆内存。</summary>
    internal static int MaxBodyBytes { get; } = ComputeAdaptiveMaxBodyBytes();
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(20);

    private static int ComputeAdaptiveMaxBodyBytes()
    {
        const long minBytes = 64L * 1024 * 1024;
        const long maxBytes = 512L * 1024 * 1024;
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (total <= 0) return (int)minBytes;
        return (int)Math.Clamp(total / 32, minBytes, maxBytes);
    }

    private readonly IMcpBackend _backend;
    private readonly string _path;
    private readonly Func<IPEndPoint, HttpHead, CancellationToken, Task<(AccessDecision Decision, McpCaller Caller)>> _authorize;
    private readonly Action<IMcpSession>? _onGetStreamClosed;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _sweeper;

    public StreamableHttpServer(IMcpBackend backend, string path,
        Func<IPEndPoint, HttpHead, CancellationToken, Task<(AccessDecision, McpCaller)>> authorize,
        int maxSessions = 0, TimeSpan? idleTimeout = null, Action<IMcpSession>? onGetStreamClosed = null)
    {
        _backend = backend;
        _path = path;
        _authorize = authorize;
        _onGetStreamClosed = onGetStreamClosed;
        MaxSessions = maxSessions;
        IdleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public int MaxSessions { get; }
    public TimeSpan IdleTimeout { get; }

    public int SessionCount => _sessions.Count;

    /// <summary>当前会话的调用方（界面显示“谁在用”）。</summary>
    public IReadOnlyList<McpCaller> Callers => _sessions.Values.Select(s => s.Caller).ToList();

    /// <summary>会话出错结束时的说明（最近一次）。</summary>
    public string? LastError { get; private set; }

    public async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        ct = linked.Token;
        var remote = client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0);
        var stream = client.GetStream();
        var reader = new HttpReader(stream);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HttpHead? request;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idle.CancelAfter(TimeSpan.FromMinutes(5));
                    request = await reader.ReadHeadAsync(idle.Token).ConfigureAwait(false);
                }
                if (request is null) return;
                byte[] body;
                try
                {
                    body = await HttpBody.ReadAllAsync(reader, request, MaxBodyBytes, ct).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    await HttpResponses.WriteErrorAsync(stream, 413, ex.Message, ct, close: true).ConfigureAwait(false);
                    return;
                }
                bool keep = await HandleRequestAsync(stream, remote, request, body, ct).ConfigureAwait(false);
                if (!keep || !request.KeepAlive) return;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
        {
        }
    }

    /// <summary>处理一个请求；返回 false 时关闭连接。</summary>
    internal async Task<bool> HandleRequestAsync(Stream stream, IPEndPoint remote, HttpHead request, byte[] body, CancellationToken ct)
    {
        if (!string.Equals(request.Path.TrimEnd('/'), _path.TrimEnd('/'), StringComparison.Ordinal))
        {
            await HttpResponses.WriteErrorAsync(stream, 404, Tr("路径不存在，MCP 端点为 ", "Path not found. The MCP endpoint is ") + _path, ct).ConfigureAwait(false);
            return true;
        }
        var (decision, caller) = await _authorize(remote, request, ct).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            await HttpResponses.WriteErrorAsync(stream, decision.Status, decision.Message ?? Tr("没有访问权限", "Access denied"), ct).ConfigureAwait(false);
            return true;
        }
        switch (request.Method)
        {
            case "POST": return await HandlePostAsync(stream, request, body, caller, ct).ConfigureAwait(false);
            case "GET": return await HandleGetAsync(stream, request, ct).ConfigureAwait(false);
            case "DELETE":
                if (request.Get(SessionHeader) is { } sid && _sessions.TryRemove(sid, out var s))
                {
                    await s.DisposeAsync().ConfigureAwait(false);
                    await HttpResponses.WriteAsync(stream, 200, null, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
                }
                else
                {
                    await HttpResponses.WriteErrorAsync(stream, 404, Tr("会话不存在", "Session not found"), ct).ConfigureAwait(false);
                }
                return true;
            case "OPTIONS":
                await HttpResponses.WriteAsync(stream, 204, null, ReadOnlyMemory<byte>.Empty, ct,
                    [new("Allow", "GET, POST, DELETE, OPTIONS")]).ConfigureAwait(false);
                return true;
            default:
                await HttpResponses.WriteAsync(stream, 405, null, ReadOnlyMemory<byte>.Empty, ct, [new("Allow", "GET, POST, DELETE")]).ConfigureAwait(false);
                return true;
        }
    }

    private async Task<bool> HandlePostAsync(Stream stream, HttpHead request, byte[] body, McpCaller caller, CancellationToken ct)
    {
        var messages = JsonRpc.ParseBatch(body, out bool isBatch);
        if (messages is null)
        {
            await WriteRpcErrorAsync(stream, 400, -32700, Tr("无效的 JSON-RPC 消息", "Invalid JSON-RPC message"), ct).ConfigureAwait(false);
            return true;
        }

        Session? session;
        bool created = false;
        var sid = request.Get(SessionHeader);
        bool isInitialize = messages.Any(m => JsonRpc.Method(m) == "initialize" && JsonRpc.IsRequest(m));
        if (sid is null || isInitialize)
        {
            if (!isInitialize)
            {
                // Antigravity 2.0+ 在 initialize 之前会先发不带 Mcp-Session-Id 的 server/discover 探测；
                // 返回标准 JSON-RPC -32601（Method not found）即可让客户端平滑回退到 initialize。
                if (messages.All(m => JsonRpc.Method(m) == "server/discover" && JsonRpc.IsRequest(m)))
                {
                    var errors = messages.Select(m => (JsonNode)JsonRpc.Error(m["id"], JsonRpc.MethodNotFound, "Method not found: server/discover")).ToArray();
                    var json = isBatch ? new JsonArray(errors).ToJsonString() : errors[0].ToJsonString();
                    await HttpResponses.WriteJsonAsync(stream, 200, json, ct).ConfigureAwait(false);
                    return true;
                }
                await WriteRpcErrorAsync(stream, 400, -32000, Tr("缺少 Mcp-Session-Id：请先发送 initialize", "Missing Mcp-Session-Id: send initialize first"), ct).ConfigureAwait(false);
                return true;
            }
            if (MaxSessions > 0 && _sessions.Count >= MaxSessions)
            {
                Sweep();
                if (_sessions.Count >= MaxSessions)
                {
                    await WriteRpcErrorAsync(stream, 503, -32000, Tr($"会话数已达上限（{MaxSessions}）", $"Too many sessions (limit {MaxSessions})"), ct).ConfigureAwait(false);
                    return true;
                }
            }
            IMcpSession backend;
            try
            {
                backend = await _backend.StartSessionAsync(caller, _cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                await WriteRpcErrorAsync(stream, 500, -32000, Tr("启动 MCP 服务器失败：", "Failed to start the MCP server: ") + ex.Message, ct).ConfigureAwait(false);
                return true;
            }
            session = new Session(NewSessionId(), caller, backend, this);
            _sessions[session.Id] = session;
            session.Start();
            created = true;
        }
        else if (!_sessions.TryGetValue(sid, out session))
        {
            await WriteRpcErrorAsync(stream, 404, -32001, Tr("会话不存在或已结束，请重新 initialize", "The session doesn't exist or has ended. Send initialize again."), ct).ConfigureAwait(false);
            return true;
        }
        session.Touch();

        bool wantsSse = request.Get("Accept") is { } accept && accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
        var requestIds = messages.Where(JsonRpc.IsRequest).Select(JsonRpc.IdKey).ToList();
        // 只接受 JSON 的客户端：等全部响应，期间服务器发出的其他消息交给 GET 流
        PostStream? post = requestIds.Count > 0 ? session.OpenPost(requestIds, forwardOthersToGet: !wantsSse) : null;
        try
        {
            foreach (var m in messages) await session.Backend.SendAsync(m, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (post is not null) session.ClosePost(post);
            await WriteRpcErrorAsync(stream, 500, -32000, Tr("MCP 服务器不可用：", "The MCP server is unavailable: ") + (session.Backend.ExitReason ?? ex.Message), ct).ConfigureAwait(false);
            return true;
        }

        var headers = new List<KeyValuePair<string, string>>();
        if (created) headers.Add(new(SessionHeader, session.Id));

        if (post is null)
        {
            await HttpResponses.WriteAsync(stream, 202, null, ReadOnlyMemory<byte>.Empty, ct, headers).ConfigureAwait(false);
            return true;
        }

        try
        {
            if (wantsSse)
            {
                var sse = await SseWriter.StartAsync(stream, headers, ct).ConfigureAwait(false);
                await foreach (var msg in post.ReadAllAsync(KeepAliveInterval, ct).ConfigureAwait(false))
                {
                    if (msg is null) await sse.WriteCommentAsync("ping", ct).ConfigureAwait(false);
                    else await sse.WriteMessageAsync(msg.ToJsonString(), ct).ConfigureAwait(false);
                }
                await sse.EndAsync(ct).ConfigureAwait(false);
                return true;
            }

            var responses = new List<JsonNode>();
            await foreach (var msg in post.ReadAllAsync(null, ct).ConfigureAwait(false))
            {
                if (msg is not null && JsonRpc.IsResponse(msg)) responses.Add(msg);
            }
            var json = isBatch || responses.Count != 1 ? new JsonArray(responses.Select(r => r.DeepClone()).ToArray()).ToJsonString() : responses[0].ToJsonString();
            await HttpResponses.WriteJsonAsync(stream, 200, json, ct, headers).ConfigureAwait(false);
            return true;
        }
        finally
        {
            session.ClosePost(post);
        }
    }

    private async Task<bool> HandleGetAsync(Stream stream, HttpHead request, CancellationToken ct)
    {
        if (request.Get("Accept") is not { } accept || !accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await HttpResponses.WriteAsync(stream, 405, null, ReadOnlyMemory<byte>.Empty, ct, [new("Allow", "POST, DELETE")]).ConfigureAwait(false);
            return true;
        }
        var getSid = request.Get(SessionHeader);
        if (getSid is null || !_sessions.TryGetValue(getSid, out var session))
        {
            await HttpResponses.WriteErrorAsync(stream, getSid is null ? 400 : 404, Tr("会话不存在", "Session not found"), ct).ConfigureAwait(false);
            return true;
        }
        var get = session.OpenGet();
        using var disconnectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var disconnectWatcher = Task.Run(async () =>
        {
            var probe = new byte[1];
            try
            {
                while (!disconnectCts.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(probe, disconnectCts.Token).ConfigureAwait(false);
                    if (n == 0) break;
                }
            }
            catch
            {
            }
            try { disconnectCts.Cancel(); } catch (ObjectDisposedException) { }
        }, CancellationToken.None);
        try
        {
            var sse = await SseWriter.StartAsync(stream, null, disconnectCts.Token).ConfigureAwait(false);
            await foreach (var msg in get.ReadAllAsync(KeepAliveInterval, disconnectCts.Token).ConfigureAwait(false))
            {
                if (msg is null)
                {
                    // 保活心跳不刷新活跃时间，避免空转的僵尸 SSE 流永远无法满 6 小时淘汰
                    await sse.WriteCommentAsync("ping", disconnectCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await sse.WriteMessageAsync(msg.ToJsonString(), disconnectCts.Token).ConfigureAwait(false);
                    session.Touch();
                }
            }
            await sse.EndAsync(disconnectCts.Token).ConfigureAwait(false);
            return false;
        }
        finally
        {
            try { disconnectCts.Cancel(); } catch (ObjectDisposedException) { }
            session.CloseGet(get);
            if (!session.Ended && !session.HasOpenStreams)
                _onGetStreamClosed?.Invoke(session.Backend);
            _ = disconnectWatcher;
        }
    }

    private static Task WriteRpcErrorAsync(Stream stream, int status, int code, string message, CancellationToken ct) =>
        HttpResponses.WriteJsonAsync(stream, status, JsonRpc.Error(null, code, message).ToJsonString(), ct);

    private static string NewSessionId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    internal void Sweep(DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        foreach (var s in _sessions.Values)
        {
            // 不打断正在执行的 POST 请求；其余会话（含仅空挂 GET SSE 流的僵尸会话）满 IdleTimeout（默认 6h）自动淘汰
            if (s.Ended || (!s.HasActivePosts && now - s.LastActive >= IdleTimeout))
            {
                if (_sessions.TryRemove(s.Id, out var removed)) _ = removed.DisposeAsync().AsTask();
            }
        }
    }

    private void OnSessionEnded(Session s)
    {
        if (s.Backend.ExitReason is { } reason) LastError = reason;
        _sessions.TryRemove(s.Id, out _);
    }

    /// <summary>清理满足条件且当前没有活跃流连接的空闲会话。</summary>
    public async Task<int> PruneIdleSessionsAsync(Func<IMcpSession, bool> predicate)
    {
        int removedCount = 0;
        foreach (var s in _sessions.Values.ToArray())
        {
            if (s.Ended || s.HasOpenStreams || !predicate(s.Backend)) continue;
            if (_sessions.TryRemove(s.Id, out var removed))
            {
                await removed.DisposeAsync().ConfigureAwait(false);
                removedCount++;
            }
        }
        return removedCount;
    }

    /// <summary>结束全部会话（服务停止发布时）。</summary>
    public async Task CloseAllAsync()
    {
        foreach (var id in _sessions.Keys.ToList())
        {
            if (_sessions.TryRemove(id, out var s)) await s.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _sweeper.DisposeAsync().ConfigureAwait(false);
        await CloseAllAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    /// <summary>发给某个 HTTP 响应（POST 的 SSE 流 / JSON，或 GET 流）的消息队列。</summary>
    private sealed class PostStream
    {
        private readonly Channel<JsonNode> _channel = Channel.CreateUnbounded<JsonNode>();
        private readonly HashSet<string> _waiting;

        public PostStream(IEnumerable<string>? ids) => _waiting = ids is null ? [] : new HashSet<string>(ids, StringComparer.Ordinal);

        public bool IsGet { get; init; }
        public bool ForwardOthersToGet { get; init; }
        public IReadOnlyCollection<string> Waiting => _waiting;

        public bool Waits(string idKey)
        {
            lock (_waiting) return _waiting.Contains(idKey);
        }

        /// <summary>投递消息；是本流等待的最后一个响应时结束本流。</summary>
        public void Deliver(JsonNode msg, string? responseId)
        {
            _channel.Writer.TryWrite(msg);
            if (responseId is null) return;
            lock (_waiting)
            {
                _waiting.Remove(responseId);
                if (_waiting.Count == 0 && !IsGet) _channel.Writer.TryComplete();
            }
        }

        public void Complete() => _channel.Writer.TryComplete();

        /// <summary>逐条读出；<paramref name="keepAlive"/> 不为 null 时，空闲达到该间隔返回一个 null（调用方发保活注释）。</summary>
        public async IAsyncEnumerable<JsonNode?> ReadAllAsync(TimeSpan? keepAlive, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var reader = _channel.Reader;
            while (true)
            {
                Task<bool> wait = reader.WaitToReadAsync(ct).AsTask();
                if (keepAlive is { } interval)
                {
                    var done = await Task.WhenAny(wait, Task.Delay(interval, ct)).ConfigureAwait(false);
                    if (done != wait)
                    {
                        yield return null;
                        continue;
                    }
                }
                if (!await wait.ConfigureAwait(false)) yield break;
                while (reader.TryRead(out var msg)) yield return msg;
            }
        }
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly StreamableHttpServer _owner;
        private readonly object _lock = new();
        private readonly List<PostStream> _posts = [];
        private readonly Queue<JsonNode> _backlog = new();
        private PostStream? _get;
        private long _lastActive = DateTime.UtcNow.Ticks;
        private int _disposed;

        public Session(string id, McpCaller caller, IMcpSession backend, StreamableHttpServer owner)
        {
            Id = id;
            Caller = caller;
            Backend = backend;
            _owner = owner;
        }

        public string Id { get; }
        public McpCaller Caller { get; }
        public IMcpSession Backend { get; }
        public bool Ended { get; private set; }

        public DateTime LastActive => new(Interlocked.Read(ref _lastActive), DateTimeKind.Utc);

        public bool HasActivePosts
        {
            get { lock (_lock) return _posts.Count > 0; }
        }

        public bool HasOpenStreams
        {
            get { lock (_lock) return _posts.Count > 0 || _get is not null; }
        }

        public void Touch() => Interlocked.Exchange(ref _lastActive, DateTime.UtcNow.Ticks);

        public void Start() => _ = Task.Run(PumpAsync);

        public PostStream OpenPost(IEnumerable<string> ids, bool forwardOthersToGet)
        {
            var p = new PostStream(ids) { ForwardOthersToGet = forwardOthersToGet };
            lock (_lock)
            {
                if (Ended) p.Complete();
                else _posts.Add(p);
            }
            return p;
        }

        public void ClosePost(PostStream p)
        {
            lock (_lock) _posts.Remove(p);
            p.Complete();
            Touch();
        }

        public PostStream OpenGet()
        {
            var g = new PostStream(null) { IsGet = true };
            lock (_lock)
            {
                _get?.Complete(); // 每个会话只保留一个 GET 流
                _get = g;
                while (_backlog.TryDequeue(out var m)) g.Deliver(m, null);
                if (Ended) g.Complete();
            }
            return g;
        }

        public void CloseGet(PostStream g)
        {
            lock (_lock)
            {
                if (_get == g) _get = null;
            }
            g.Complete();
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (var msg in Backend.Output.ReadAllAsync().ConfigureAwait(false)) Route(msg);
            }
            catch
            {
            }
            End();
        }

        private void Route(JsonNode msg)
        {
            Touch();
            lock (_lock)
            {
                if (JsonRpc.IsResponse(msg))
                {
                    var id = JsonRpc.IdKey(msg);
                    var target = _posts.FirstOrDefault(p => p.Waits(id));
                    if (target is not null)
                    {
                        target.Deliver(msg, id);
                        return;
                    }
                }
                // 服务器的通知 / 请求：交给最近打开、仍在等待的 POST 流（SSE），否则交给 GET 流，都没有时暂存
                var post = _posts.LastOrDefault(p => !p.ForwardOthersToGet && p.Waiting.Count > 0);
                if (post is not null)
                {
                    post.Deliver(msg, null);
                }
                else if (_get is not null)
                {
                    _get.Deliver(msg, null);
                }
                else
                {
                    if (_backlog.Count >= 200) _backlog.Dequeue();
                    _backlog.Enqueue(msg);
                }
            }
        }

        private void End()
        {
            List<PostStream> posts;
            lock (_lock)
            {
                if (Ended) return;
                Ended = true;
                posts = [.. _posts];
            }
            var reason = Backend.ExitReason ?? Tr("MCP 服务器已退出", "The MCP server has exited");
            foreach (var p in posts)
            {
                foreach (var id in p.Waiting.ToList())
                {
                    p.Deliver(JsonRpc.Error(JsonNode.Parse(id), JsonRpc.ServerError, reason), id);
                }
                p.Complete();
            }
            lock (_lock) _get?.Complete();
            _owner.OnSessionEnded(this);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try { await Backend.DisposeAsync().ConfigureAwait(false); } catch { }
            End();
        }
    }
}
