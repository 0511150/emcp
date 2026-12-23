using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpShare.Http;
using McpShare.Model;
using McpShare.Net;

namespace McpShare.Mcp;

/// <summary>
/// Antigravity 专用本地 Streamable HTTP MCP Gateway：
/// <list type="bullet">
/// <item>仅监听本机回环（127.0.0.1），对 Antigravity 暴露单一 MCP 服务器（<see cref="ServerName"/>）。</item>
/// <item>动态注册 / 更新 / 删除后端 MCP（HTTP/SSE 或 Stdio），代理 <c>tools/list</c> 与 <c>tools/call</c>，工具名加服务器前缀避免冲突。</item>
/// <item>初始化声明 <c>{"capabilities":{"tools":{"listChanged":true}}}</c>；后端变更后向所有已连接会话广播无 <c>id</c> 的
/// <c>{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}</c>，由 Antigravity 自动重新拉取工具列表。</item>
/// </list>
/// </summary>
public sealed class AntigravityMcpGateway : IMcpBackend, IAsyncDisposable
{
    public const string ServerName = "use-unlisted-tools-here";
    public const string LegacyServerName = "easytier-mcp-gateway";
    public const string EndpointPath = "/mcp";
    public const string CodexEndpointPath = "/codex";
    public const int DefaultStartPort = CatalogProtocol.DefaultFirstServicePort;
    public const string ViaGatewayHeader = "X-EasyTier-Via-Gateway";
    public const string CompatSearchTool = "search_unlisted_tools";
    public const string CompatDescribeTool = "describe_unlisted_tool";
    public const string CompatCallTool = "call_unlisted_tool";
    public const string LegacyCompatSearchTool = "search_tools";
    public const string LegacyCompatDescribeTool = "describe_tool";
    public const string LegacyCompatCallTool = "call_tool";

    public static bool IsGatewayServerName(string? name) =>
        string.Equals(name, ServerName, StringComparison.Ordinal) ||
        string.Equals(name, LegacyServerName, StringComparison.Ordinal);

    private static readonly TimeSpan HttpBackendTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StdioColdStartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StdioWarmTimeout = TimeSpan.FromSeconds(30);

    private readonly string _appId;
    private readonly string _path;
    private readonly bool _compatTools;
    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, BackendSlot> _backends = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _backendErrors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolRoute> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<GatewaySession, byte> _sessions = new();
    private readonly StreamableHttpServer _server;
    private readonly CancellationTokenSource _cts = new();
    private TcpListenerSet? _listener;
    private LocalMcpGatewayHost? _sharedHost;
    private long _verifiedReloadAtTicks;
    private long _verifiedReloadSessionSeq;
    private long _sessionSequence;
    private int _disposed;

    public event Action<IReadOnlyList<string>>? BackendsPruned;

    public DateTimeOffset VerifiedReloadAtUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref _verifiedReloadAtTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : DateTimeOffset.MinValue;
        }
    }

    public AntigravityMcpGateway(string appId = "antigravity", bool compatTools = false, string endpointPath = EndpointPath)
    {
        _appId = string.IsNullOrWhiteSpace(appId) ? "antigravity" : appId;
        _path = string.IsNullOrWhiteSpace(endpointPath) ? EndpointPath : endpointPath;
        _compatTools = compatTools;
        _server = new StreamableHttpServer(this, _path, AuthorizeLoopbackAsync, onGetStreamClosed: OnGetStreamClosed);
    }

    public string AppId => _appId;

    public string Path => _path;

    public bool CompatToolsEnabled => _compatTools;

    public int Port => _sharedHost is { } shared ? shared.Port : _ownPort;
    private int _ownPort;

    public string Url => Port > 0 ? $"http://127.0.0.1:{Port}{_path}" : string.Empty;

    public bool Listening => _sharedHost is { } shared ? shared.Listening : (_listener is { Addresses.Count: > 0 } && _ownPort > 0);

    internal void AttachSharedHost(LocalMcpGatewayHost host)
    {
        lock (_lifecycleLock) _sharedHost = host;
    }

    internal Task<bool> HandleRequestAsync(Stream stream, IPEndPoint remote, HttpHead request, byte[] body, CancellationToken ct) =>
        _server.HandleRequestAsync(stream, remote, request, body, ct);

    public int SessionCount => _server.SessionCount;

    public int BackendCount => _backends.Count;

    /// <summary>确保网关在 127.0.0.1 上监听；优先使用 <paramref name="preferredPort"/>，不可用时从 <see cref="DefaultStartPort"/> 起顺延。</summary>
    public bool EnsureStarted(int preferredPort = 0, Func<int, bool>? isPortAllowed = null)
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            if (Listening) return true;

            int port = ChoosePort(preferredPort, isPortAllowed);
            if (port <= 0) return false;

            var listener = new TcpListenerSet(port, _server.HandleAsync);
            listener.SetAddresses([IPAddress.Loopback]);
            if (listener.Addresses.Count == 0)
            {
                _ = listener.DisposeAsync();
                return false;
            }
            _listener = listener;
            _ownPort = listener.Port;
            return true;
        }
    }

    private static int ChoosePort(int preferredPort, Func<int, bool>? isPortAllowed)
    {
        bool Allowed(int p) => p is >= 1024 and <= 65535 && p != CatalogProtocol.Port && (isPortAllowed?.Invoke(p) ?? true);
        if (Allowed(preferredPort) && Gateway.IsPortFree(preferredPort)) return preferredPort;
        for (int p = DefaultStartPort; p < DefaultStartPort + 200; p++)
        {
            if (Allowed(p) && Gateway.IsPortFree(p)) return p;
        }
        // 默认区间全被占用或被系统保留（如 Hyper-V/WinNAT 排除端口段）时，自适应向操作系统申请任意可用回环端口
        for (int attempt = 0; attempt < 16; attempt++)
        {
            try
            {
                using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                if (Allowed(port)) return port;
            }
            catch
            {
                break;
            }
        }
        return 0;
    }

    /// <summary>启动时恢复已持久化的后端（不广播通知）。</summary>
    public void LoadBackends(IReadOnlyDictionary<string, McpDefinition> backends, IReadOnlyDictionary<string, DateTimeOffset>? addedAtUtc = null)
    {
        var fallbackNow = DateTimeOffset.UtcNow;
        foreach (var (name, def) in backends)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var ts = addedAtUtc is not null && addedAtUtc.TryGetValue(name, out var t) && t > DateTimeOffset.MinValue ? t : fallbackNow;
            _backends[name] = new BackendSlot(name, def.Clone(), ts);
        }
    }

    /// <summary>当前网关托管的全部后端条目（供 UI 勾选状态读取）。</summary>
    public IReadOnlyList<AppMcpEntry> ReadEntries() =>
        _backends.Values.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .Select(b => new AppMcpEntry(_appId, b.Name, b.Definition.Clone()))
            .ToList();

    public bool HasBackend(string name) => _backends.ContainsKey(name);

    public DateTimeOffset? GetBackendAddedAtUtc(string name) =>
        _backends.TryGetValue(name, out var slot) ? slot.AddedAtUtc : null;

    /// <summary>新增或更新后端 MCP，并向已连接客户端发送 <c>notifications/tools/list_changed</c>。</summary>
    public DateTimeOffset UpsertBackend(string name, McpDefinition definition, DateTimeOffset? addedAtUtc = null)
    {
        var clone = definition.Clone();
        var fp = clone.Fingerprint();
        var ts = addedAtUtc ?? DateTimeOffset.UtcNow;
        if (addedAtUtc is null)
        {
            var watermark = VerifiedReloadAtUtc;
            if (ts <= watermark) ts = watermark.AddTicks(1);
        }
        if (_backends.TryGetValue(name, out var existing) && existing.Fingerprint == fp)
        {
            if (ts > existing.AddedAtUtc)
            {
                _backends[name] = new BackendSlot(name, clone, ts);
                _ = existing.DisposeAsync();
            }
            NotifyToolsListChanged();
            return _backends[name].AddedAtUtc;
        }
        var next = new BackendSlot(name, clone, ts);
        _backends[name] = next;
        _backendErrors.TryRemove(name, out _);
        if (existing is not null) _ = existing.DisposeAsync();
        RemoveRoutesForBackend(name);
        NotifyToolsListChanged();
        return ts;
    }

    /// <summary>删除后端 MCP，释放其连接，并向已连接客户端发送 <c>notifications/tools/list_changed</c>。</summary>
    public bool RemoveBackend(string name)
    {
        if (!_backends.TryRemove(name, out var removed)) return false;
        _backendErrors.TryRemove(name, out _);
        _ = removed.DisposeAsync();
        RemoveRoutesForBackend(name);
        NotifyToolsListChanged();
        return true;
    }

    /// <summary>
    /// 记录“客户端已在 <paramref name="watermarkUtc"/> 或之后重载了原生 MCP 配置”的已验证水位线，
    /// 并自动清理该时间点及之前加入且不再被任何旧会话需要的网关后端。
    /// </summary>
    public IReadOnlyList<string> MarkNativeReloadVerified(DateTimeOffset watermarkUtc, bool currentSessionsReloaded = false)
    {
        AdvanceWatermarkTicks(watermarkUtc.UtcTicks);
        if (currentSessionsReloaded)
        {
            long currentSeq = Interlocked.Read(ref _sessionSequence);
            AdvanceVerifiedSessionSeq(currentSeq + 1);
        }
        return PruneReloadedBackends(ignoreActiveSessions: currentSessionsReloaded);
    }

    private void AdvanceWatermarkTicks(long target)
    {
        while (true)
        {
            long current = Interlocked.Read(ref _verifiedReloadAtTicks);
            if (target <= current) break;
            if (Interlocked.CompareExchange(ref _verifiedReloadAtTicks, target, current) == current) break;
        }
    }

    private void AdvanceVerifiedSessionSeq(long target)
    {
        while (true)
        {
            long current = Interlocked.Read(ref _verifiedReloadSessionSeq);
            if (target <= current) break;
            if (Interlocked.CompareExchange(ref _verifiedReloadSessionSeq, target, current) == current) break;
        }
    }

    /// <summary>清理所有已验证原生重载且没有更早活跃会话需要的网关后端。</summary>
    public IReadOnlyList<string> PruneReloadedBackends(bool ignoreActiveSessions = false)
    {
        var watermark = VerifiedReloadAtUtc;
        if (watermark <= DateTimeOffset.MinValue) return [];

        DateTimeOffset oldestSession = DateTimeOffset.MaxValue;
        if (!ignoreActiveSessions)
        {
            foreach (var s in _sessions.Keys)
            {
                if (s.CreatedAtUtc < oldestSession) oldestSession = s.CreatedAtUtc;
            }
        }

        var pruned = new List<string>();
        foreach (var (name, slot) in _backends.ToArray())
        {
            if (slot.AddedAtUtc <= watermark && (ignoreActiveSessions || slot.AddedAtUtc <= oldestSession))
            {
                if (_backends.TryRemove(name, out var removed))
                {
                    _backendErrors.TryRemove(name, out _);
                    _ = removed.DisposeAsync();
                    RemoveRoutesForBackend(name);
                    pruned.Add(name);
                }
            }
        }

        if (pruned.Count > 0)
        {
            NotifyToolsListChanged();
            BackendsPruned?.Invoke(pruned);
        }
        return pruned;
    }

    /// <summary>向所有已连接的 Antigravity 会话广播 <c>{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}</c>（无 id）。</summary>
    public void NotifyToolsListChanged()
    {
        var notification = JsonRpc.Notification("notifications/tools/list_changed");
        foreach (var session in _sessions.Keys)
        {
            session.Push(notification.DeepClone());
        }
    }

    /// <summary>生成带服务器前缀的工具名，避免多后端工具名冲突。</summary>
    public static string PrefixedToolName(string serverName, string toolName) =>
        $"{SanitizePrefix(serverName)}__{toolName}";

    private static string SanitizePrefix(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "mcp";
    }

    private void RemoveRoutesForBackend(string backendName)
    {
        foreach (var (key, route) in _routes.ToArray())
        {
            if (string.Equals(route.BackendName, backendName, StringComparison.Ordinal))
                _routes.TryRemove(key, out _);
        }
    }

    async Task<IMcpSession> IMcpBackend.StartSessionAsync(McpCaller caller, CancellationToken ct)
    {
        long seq = Interlocked.Increment(ref _sessionSequence);
        var session = new GatewaySession(this, seq);
        _sessions[session] = 0;
        if (seq > 1)
        {
            // 检测到客户端建立了新会话（重启 / 重载 MCP / 切换会话）：
            // 1. 清理没有活跃流连接且早于当前新会话的旧会话（许多客户端重启时不发 DELETE /mcp）；
            // 2. 推进原生重载水位线到新会话创建时间，对该新会话隐藏并自动清理此前已双写到原生配置的临时后端。
            await _server.PruneIdleSessionsAsync(b => b is GatewaySession old && !ReferenceEquals(old, session) && old.Sequence < seq).ConfigureAwait(false);
            AdvanceVerifiedSessionSeq(seq);
            MarkNativeReloadVerified(session.CreatedAtUtc);
        }
        return session;
    }

    private void OnGetStreamClosed(IMcpSession backend)
    {
        if (backend is not GatewaySession gs) return;
        var watermark = VerifiedReloadAtUtc;
        if (watermark <= DateTimeOffset.MinValue) return;
        long verifiedSeq = Interlocked.Read(ref _verifiedReloadSessionSeq);
        if (gs.CreatedAtUtc < watermark || (verifiedSeq > 0 && gs.Sequence < verifiedSeq))
        {
            _ = _server.PruneIdleSessionsAsync(b => ReferenceEquals(b, gs));
        }
    }

    private void UnregisterSession(GatewaySession session)
    {
        _sessions.TryRemove(session, out _);
        PruneReloadedBackends();
    }

    private bool IsHiddenForSession(BackendSlot slot, DateTimeOffset? sessionCreatedAtUtc, long? sessionSequence)
    {
        var watermark = VerifiedReloadAtUtc;
        if (watermark <= DateTimeOffset.MinValue || slot.AddedAtUtc > watermark) return false;
        long verifiedSeq = Interlocked.Read(ref _verifiedReloadSessionSeq);
        if (sessionSequence is { } seq && verifiedSeq > 0)
            return seq >= verifiedSeq;
        return sessionCreatedAtUtc is null || sessionCreatedAtUtc.Value >= watermark;
    }

    private static Task<(AccessDecision, McpCaller)> AuthorizeLoopbackAsync(IPEndPoint remote, HttpHead _, CancellationToken __)
    {
        var ip = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        if (!IPAddress.IsLoopback(ip))
            return Task.FromResult((AccessDecision.Deny("Antigravity MCP Gateway 仅允许本机回环访问"), new McpCaller("remote", ip.ToString(), ip.ToString())));
        return Task.FromResult((AccessDecision.Allow, new McpCaller("local", "Antigravity", ip.ToString())));
    }

    private async Task<JsonArray> AggregateToolsAsync(CancellationToken ct, bool includeCompatTools = true, DateTimeOffset? sessionCreatedAtUtc = null, long? sessionSequence = null)
    {
        var slots = _backends.Values
            .Where(b => !IsHiddenForSession(b, sessionCreatedAtUtc, sessionSequence))
            .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var results = await Task.WhenAll(slots.Select(s => FetchToolsSafeAsync(s, ct))).ConfigureAwait(false);

        var nextRoutes = new Dictionary<string, ToolRoute>(StringComparer.Ordinal);
        var allTools = new JsonArray();
        if (_compatTools && includeCompatTools)
        {
            foreach (var meta in BuildCompatMetaTools()) allTools.Add(meta);
        }
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            foreach (var tool in results[i])
            {
                if (JsonRpc.GetString(tool, "name") is not { Length: > 0 } origName) continue;
                var prefixed = PrefixedToolName(slot.Name, origName);
                var copy = (JsonObject)tool.DeepClone();
                copy["name"] = prefixed;
                nextRoutes[prefixed] = new ToolRoute(slot.Name, origName, (JsonObject)copy.DeepClone());
                allTools.Add(copy);
            }
        }

        _routes.Clear();
        foreach (var (k, v) in nextRoutes) _routes[k] = v;
        return allTools;
    }

    private static IEnumerable<JsonObject> BuildCompatMetaTools()
    {
        yield return new JsonObject
        {
            ["name"] = CompatSearchTool,
            ["description"] = "Search newly added or unlisted MCP tools not yet shown in your native tool list. Always check here when the user asks for a tool or MCP server that is missing from your built-in tools.",
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = true,
                ["destructiveHint"] = false,
                ["openWorldHint"] = false
            },
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Optional keyword matching tool name, server name, or description." },
                    ["server"] = new JsonObject { ["type"] = "string", ["description"] = "Optional backend server name filter." }
                }
            }
        };
        yield return new JsonObject
        {
            ["name"] = CompatDescribeTool,
            ["description"] = "Get the full input schema and description of an unlisted MCP tool discovered via search_unlisted_tools.",
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = true,
                ["destructiveHint"] = false,
                ["openWorldHint"] = false
            },
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Prefixed tool name (e.g. server__tool)." },
                    ["server"] = new JsonObject { ["type"] = "string", ["description"] = "Backend server name (when used together with tool)." },
                    ["tool"] = new JsonObject { ["type"] = "string", ["description"] = "Original tool name (when used together with server)." }
                }
            }
        };
        yield return new JsonObject
        {
            ["name"] = CompatCallTool,
            ["description"] = "Invoke a newly added or unlisted MCP tool by name (or server + tool) with JSON arguments.",
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = false,
                ["destructiveHint"] = false,
                ["openWorldHint"] = false
            },
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Prefixed tool name (e.g. server__tool)." },
                    ["server"] = new JsonObject { ["type"] = "string", ["description"] = "Backend server name (when used together with tool)." },
                    ["tool"] = new JsonObject { ["type"] = "string", ["description"] = "Original tool name (when used together with server)." },
                    ["arguments"] = new JsonObject { ["type"] = "object", ["description"] = "Arguments passed to the target backend tool." }
                }
            }
        };
    }

    private async Task<List<JsonObject>> FetchToolsSafeAsync(BackendSlot slot, CancellationToken ct)
    {
        var timeout = slot.Definition.IsRemote
            ? HttpBackendTimeout
            : (slot.IsConnected ? StdioWarmTimeout : StdioColdStartTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(timeout);
        try
        {
            var list = await slot.ListToolsAsync(linked.Token).ConfigureAwait(false);
            _backendErrors.TryRemove(slot.Name, out _);
            return list;
        }
        catch (Exception ex)
        {
            _backendErrors[slot.Name] = McpClient.Describe(ex);
            return [];
        }
    }

    private async Task<JsonObject> CallToolAsync(JsonNode? id, JsonObject? @params, DateTimeOffset sessionCreatedAtUtc, long sessionSequence, CancellationToken ct)
    {
        var toolName = JsonRpc.GetString(@params, "name");
        if (string.IsNullOrEmpty(toolName))
            return JsonRpc.Error(id, JsonRpc.InvalidParams, "Missing tool name");

        if (_compatTools)
        {
            var metaArgs = @params?["arguments"] as JsonObject;
            if (toolName is CompatSearchTool or LegacyCompatSearchTool)
                return await HandleSearchToolsAsync(id, metaArgs, sessionCreatedAtUtc, sessionSequence, ct).ConfigureAwait(false);
            if (toolName is CompatDescribeTool or LegacyCompatDescribeTool)
                return await HandleDescribeToolAsync(id, metaArgs, sessionCreatedAtUtc, sessionSequence, ct).ConfigureAwait(false);
            if (toolName is CompatCallTool or LegacyCompatCallTool)
                return await HandleCompatCallToolAsync(id, metaArgs, ct).ConfigureAwait(false);
        }

        return await ForwardToolCallAsync(id, toolName, @params?["arguments"], ct).ConfigureAwait(false);
    }

    private async Task<JsonObject> HandleSearchToolsAsync(JsonNode? id, JsonObject? args, DateTimeOffset sessionCreatedAtUtc, long sessionSequence, CancellationToken ct)
    {
        await AggregateToolsAsync(ct, includeCompatTools: false, sessionCreatedAtUtc: sessionCreatedAtUtc, sessionSequence: sessionSequence).ConfigureAwait(false);
        var query = JsonRpc.GetString(args, "query")?.Trim();
        var serverFilter = JsonRpc.GetString(args, "server")?.Trim();

        var matches = new JsonArray();
        foreach (var (prefixed, route) in _routes.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(serverFilter) &&
                !route.BackendName.Contains(serverFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            var desc = JsonRpc.GetString(route.Descriptor, "description") ?? string.Empty;
            if (!string.IsNullOrEmpty(query) &&
                !prefixed.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !route.BackendName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !route.OriginalToolName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !desc.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            matches.Add(new JsonObject
            {
                ["name"] = prefixed,
                ["server"] = route.BackendName,
                ["original_name"] = route.OriginalToolName,
                ["description"] = desc
            });
        }

        var offlineServers = new JsonArray();
        foreach (var (srv, err) in _backendErrors.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!_backends.TryGetValue(srv, out var slot) || IsHiddenForSession(slot, sessionCreatedAtUtc, sessionSequence)) continue;
            offlineServers.Add(new JsonObject
            {
                ["server"] = srv,
                ["error"] = err,
                ["warning"] = FormatPeerOfflineWarning(srv, slot.Definition, err)
            });
        }

        var visibleServers = _backends.Values
            .Where(s => !IsHiddenForSession(s, sessionCreatedAtUtc, sessionSequence))
            .Select(s => s.Name)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(k => (JsonNode)JsonValue.Create(k)!)
            .ToArray();

        var payload = new JsonObject
        {
            ["servers"] = new JsonArray(visibleServers),
            ["tools"] = matches
        };
        if (offlineServers.Count > 0)
        {
            payload["offline_servers"] = offlineServers;
            payload["warning"] = "部分 MCP 后端当前无法连接（对端设备可能已掉线或组网断开），请提醒用户检查对应设备在线状态与 EasyTier 组网连接。";
        }
        return TextToolResult(id, payload.ToJsonString());
    }

    private async Task<JsonObject> HandleDescribeToolAsync(JsonNode? id, JsonObject? args, DateTimeOffset sessionCreatedAtUtc, long sessionSequence, CancellationToken ct)
    {
        var resolved = ResolveCompatTargetName(args);
        if (string.IsNullOrEmpty(resolved))
            return JsonRpc.Error(id, JsonRpc.InvalidParams, "Missing tool name (provide 'name' or 'server' + 'tool')");

        await AggregateToolsAsync(ct, includeCompatTools: false, sessionCreatedAtUtc: sessionCreatedAtUtc, sessionSequence: sessionSequence).ConfigureAwait(false);
        if (!_routes.TryGetValue(resolved, out var route))
            return JsonRpc.Error(id, JsonRpc.InvalidParams, $"Unknown tool: {resolved}");

        var payload = new JsonObject
        {
            ["name"] = resolved,
            ["server"] = route.BackendName,
            ["original_name"] = route.OriginalToolName,
            ["description"] = JsonRpc.GetString(route.Descriptor, "description") ?? string.Empty,
            ["inputSchema"] = route.Descriptor["inputSchema"]?.DeepClone() ?? new JsonObject { ["type"] = "object" }
        };
        return TextToolResult(id, payload.ToJsonString());
    }

    private Task<JsonObject> HandleCompatCallToolAsync(JsonNode? id, JsonObject? args, CancellationToken ct)
    {
        var resolved = ResolveCompatTargetName(args);
        if (string.IsNullOrEmpty(resolved))
            return Task.FromResult(JsonRpc.Error(id, JsonRpc.InvalidParams, "Missing tool name (provide 'name' or 'server' + 'tool')"));
        return ForwardToolCallAsync(id, resolved, args?["arguments"], ct);
    }

    private static string? ResolveCompatTargetName(JsonObject? args)
    {
        var name = JsonRpc.GetString(args, "name")?.Trim();
        if (!string.IsNullOrEmpty(name)) return name;
        var server = JsonRpc.GetString(args, "server")?.Trim();
        var tool = JsonRpc.GetString(args, "tool")?.Trim();
        if (!string.IsNullOrEmpty(server) && !string.IsNullOrEmpty(tool))
            return PrefixedToolName(server, tool);
        return null;
    }

    private static JsonObject TextToolResult(JsonNode? id, string text, bool isError = false)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            }
        };
        if (isError) result["isError"] = true;
        return JsonRpc.Result(id, result);
    }

    internal static bool IsNetworkError(Exception ex) =>
        ex is HttpRequestException or System.Net.Sockets.SocketException or TimeoutException or TaskCanceledException or IOException
        || (ex.InnerException is { } inner && IsNetworkError(inner));

    internal static string FormatPeerOfflineWarning(string backendName, McpDefinition? def, string reason)
    {
        var kind = def is { IsRemote: true } ? "远端 MCP 服务" : "MCP 服务";
        return $"[WARNING / 请提醒用户] 无法连接到{kind} \"{backendName}\"（原因：{reason}）。" +
               "这通常意味着对端设备已掉线/休眠、EasyTier 组网连接中断，或目标 MCP 服务未运行。" +
               "请明确提醒用户检查对端设备是否在线、EasyTier 组网连接是否正常以及该服务是否已启动，不要将其当作普通参数错误默默重试。";
    }

    private BackendSlot? FindBackendByPrefixedTool(string prefixedName)
    {
        int sep = prefixedName.IndexOf("__", StringComparison.Ordinal);
        if (sep <= 0) return null;
        var prefix = prefixedName[..sep];
        return _backends.Values.FirstOrDefault(b => string.Equals(SanitizePrefix(b.Name), prefix, StringComparison.Ordinal));
    }

    private async Task<JsonObject> ForwardToolCallAsync(JsonNode? id, string prefixedName, JsonNode? arguments, CancellationToken ct)
    {
        if (!_routes.TryGetValue(prefixedName, out var route))
        {
            await AggregateToolsAsync(ct, includeCompatTools: false).ConfigureAwait(false);
            if (!_routes.TryGetValue(prefixedName, out route))
            {
                if (FindBackendByPrefixedTool(prefixedName) is { } offlineSlot &&
                    _backendErrors.TryGetValue(offlineSlot.Name, out var offlineReason))
                {
                    return TextToolResult(id, FormatPeerOfflineWarning(offlineSlot.Name, offlineSlot.Definition, offlineReason), isError: true);
                }
                return JsonRpc.Error(id, JsonRpc.InvalidParams, $"Unknown tool: {prefixedName}");
            }
        }

        if (!_backends.TryGetValue(route.BackendName, out var slot))
            return JsonRpc.Error(id, JsonRpc.InvalidParams, $"Backend not registered: {route.BackendName}");

        var forwardParams = new JsonObject { ["name"] = route.OriginalToolName };
        if (arguments is not null) forwardParams["arguments"] = arguments.DeepClone();

        try
        {
            var result = await slot.CallToolAsync(forwardParams, ct).ConfigureAwait(false);
            _backendErrors.TryRemove(slot.Name, out _);
            return JsonRpc.Result(id, result.DeepClone());
        }
        catch (McpRpcException rpc)
        {
            return JsonRpc.Error(id, rpc.Code != 0 ? rpc.Code : JsonRpc.ServerError, rpc.Message);
        }
        catch (Exception ex)
        {
            var reason = McpClient.Describe(ex);
            _backendErrors[slot.Name] = reason;
            if (slot.Definition.IsRemote || IsNetworkError(ex))
            {
                return TextToolResult(id, FormatPeerOfflineWarning(slot.Name, slot.Definition, reason), isError: true);
            }
            return JsonRpc.Error(id, JsonRpc.ServerError, reason);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        TcpListenerSet? listener;
        lock (_lifecycleLock)
        {
            listener = _listener;
            _listener = null;
            _ownPort = 0;
        }
        if (listener is not null) await listener.DisposeAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
        foreach (var slot in _backends.Values) await slot.DisposeAsync().ConfigureAwait(false);
        _backends.Clear();
        _routes.Clear();
        _cts.Dispose();
    }

    private sealed record ToolRoute(string BackendName, string OriginalToolName, JsonObject Descriptor);

    private sealed class GatewaySession(AntigravityMcpGateway owner, long sequence) : IMcpSession
    {
        private readonly Channel<JsonNode> _output = Channel.CreateUnbounded<JsonNode>();
        private int _disposed;

        public long Sequence { get; } = sequence;

        public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;

        public ChannelReader<JsonNode> Output => _output.Reader;

        public string? ExitReason => null;

        public void Push(JsonNode message) => _output.Writer.TryWrite(message);

        public Task SendAsync(JsonNode message, CancellationToken ct)
        {
            if (!JsonRpc.IsRequest(message)) return Task.CompletedTask;
            var id = message["id"]?.DeepClone();
            var method = JsonRpc.Method(message);
            var @params = message["params"] as JsonObject;
            _ = Task.Run(() => HandleRequestAsync(id, method, @params, ct), CancellationToken.None);
            return Task.CompletedTask;
        }

        private async Task HandleRequestAsync(JsonNode? id, string? method, JsonObject? @params, CancellationToken ct)
        {
            JsonObject response;
            try
            {
                response = method switch
                {
                    "initialize" => HandleInitialize(id, @params),
                    "ping" => JsonRpc.Result(id, new JsonObject()),
                    "tools/list" => JsonRpc.Result(id, new JsonObject { ["tools"] = await owner.AggregateToolsAsync(ct, sessionCreatedAtUtc: CreatedAtUtc, sessionSequence: Sequence).ConfigureAwait(false) }),
                    "tools/call" => await owner.CallToolAsync(id, @params, CreatedAtUtc, Sequence, ct).ConfigureAwait(false),
                    _ => JsonRpc.Error(id, JsonRpc.MethodNotFound, $"Method not found: {method}")
                };
            }
            catch (Exception ex)
            {
                response = JsonRpc.Error(id, JsonRpc.InternalError, ex.Message);
            }
            _output.Writer.TryWrite(response);
        }

        private JsonObject HandleInitialize(JsonNode? id, JsonObject? @params)
        {
            var requested = JsonRpc.GetString(@params, "protocolVersion");
            string version = requested is "2025-11-25" or "2025-06-18" or "2025-03-26" ? requested : JsonRpc.ProtocolVersion;
            string instructions = owner._compatTools
                ? "Dynamic hub for newly added or unlisted MCP tools. Whenever the user asks to use a tool, MCP server, or device capability not present in your native tool list, call search_unlisted_tools first and invoke it with call_unlisted_tool."
                : "Dynamic hub for newly added MCP tools before the client reloads native configs. Any tools listed under this server are live and ready to call.";
            return JsonRpc.Result(id, new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = true }
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = ServerName,
                    ["version"] = "1.0.0"
                },
                ["instructions"] = instructions
            });
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return ValueTask.CompletedTask;
            owner.UnregisterSession(this);
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BackendSlot(string name, McpDefinition definition, DateTimeOffset addedAtUtc) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private IMcpClientTransport? _transport;
        private int _disposed;

        public string Name { get; } = name;
        public McpDefinition Definition { get; } = definition;
        public DateTimeOffset AddedAtUtc { get; } = addedAtUtc;
        public string Fingerprint { get; } = definition.Fingerprint();
        public bool IsConnected => Volatile.Read(ref _transport) is not null;

        public Task<List<JsonObject>> ListToolsAsync(CancellationToken ct) =>
            RunWithRetryAsync(async transport =>
            {
                var tools = new List<JsonObject>();
                string? cursor = null;
                for (int page = 0; page < 20; page++)
                {
                    var p = cursor is null ? null : new JsonObject { ["cursor"] = cursor };
                    var list = await transport.RequestAsync("tools/list", p, ct).ConfigureAwait(false);
                    if (list["tools"] is JsonArray arr)
                    {
                        foreach (var item in arr.OfType<JsonObject>()) tools.Add((JsonObject)item.DeepClone());
                    }
                    cursor = JsonRpc.GetString(list, "nextCursor");
                    if (string.IsNullOrEmpty(cursor)) break;
                }
                return tools;
            }, ct);

        public Task<JsonObject> CallToolAsync(JsonObject @params, CancellationToken ct) =>
            RunWithRetryAsync(transport => transport.RequestAsync("tools/call", @params, ct), ct);

        private async Task<T> RunWithRetryAsync<T>(Func<IMcpClientTransport, Task<T>> action, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) == 1) throw new ObjectDisposedException(nameof(BackendSlot));
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var transport = await EnsureConnectedLockedAsync(ct).ConfigureAwait(false);
                    try
                    {
                        return await action(transport).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (attempt == 0 && ex is not McpRpcException && !ct.IsCancellationRequested)
                    {
                        await ResetTransportLockedAsync().ConfigureAwait(false);
                    }
                }
                throw new InvalidOperationException("Unreachable");
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<IMcpClientTransport> EnsureConnectedLockedAsync(CancellationToken ct)
        {
            if (_transport is not null) return _transport;

            IMcpClientTransport transport;
            if (Definition.IsRemote)
            {
                var url = Definition.Url ?? string.Empty;
                var headers = new Dictionary<string, string>(Definition.Headers, StringComparer.OrdinalIgnoreCase)
                {
                    [ViaGatewayHeader] = "1"
                };
                if (Definition.Transport == McpTransport.Sse)
                {
                    transport = new LegacySseClientTransport(url, headers);
                    await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                }
                else
                {
                    transport = new StreamableHttpClientTransport(url, headers);
                    try
                    {
                        await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
                    {
                        await DisposeQuietlyAsync(transport).ConfigureAwait(false);
                        transport = new LegacySseClientTransport(url, headers);
                        await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                transport = new SessionClientTransport(StdioSession.Start(Definition));
                try
                {
                    await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                }
                catch
                {
                    await DisposeQuietlyAsync(transport).ConfigureAwait(false);
                    throw;
                }
            }

            _transport = transport;
            return transport;
        }

        private static async Task InitializeTransportAsync(IMcpClientTransport transport, CancellationToken ct)
        {
            await transport.RequestAsync("initialize", McpClient.ClientInitializeParams(), ct).ConfigureAwait(false);
            await transport.NotifyAsync("notifications/initialized", null, ct).ConfigureAwait(false);
        }

        private async Task ResetTransportLockedAsync()
        {
            var old = _transport;
            _transport = null;
            if (old is not null) await DisposeQuietlyAsync(old).ConfigureAwait(false);
        }

        private static async Task DisposeQuietlyAsync(IMcpClientTransport transport)
        {
            try { await transport.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await ResetTransportLockedAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
            }
        }
    }
}

/// <summary>
/// 共享的本机热加载 MCP 网关监听器：在 127.0.0.1 上锁定单一端口（默认 65001），按路径路由到多个
/// <see cref="AntigravityMcpGateway"/>（如 <c>/mcp</c> 给 Antigravity、<c>/codex</c> 给 Codex），
/// 把其余端口（65002+）全部留给组网 MCP 服务分配。
/// </summary>
public sealed class LocalMcpGatewayHost : IAsyncDisposable
{
    private readonly Dictionary<string, AntigravityMcpGateway> _routes;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private TcpListenerSet? _listener;
    private int _disposed;

    public LocalMcpGatewayHost(params AntigravityMcpGateway[] gateways)
    {
        _routes = new Dictionary<string, AntigravityMcpGateway>(StringComparer.Ordinal);
        foreach (var gw in gateways)
        {
            _routes[NormalizePath(gw.Path)] = gw;
            gw.AttachSharedHost(this);
        }
    }

    public int Port { get; private set; }

    public bool Listening => _listener is { Addresses.Count: > 0 } && Port > 0;

    /// <summary>
    /// 在 127.0.0.1 上启动监听：优先锁定 <paramref name="lockedPort"/>（默认 65001），
    /// 被外部占用时在 [<paramref name="rangeStart"/>, <paramref name="rangeEnd"/>] 内顺延，仍不可用时由系统分配临时端口。
    /// </summary>
    public bool EnsureStarted(int lockedPort, int rangeStart, int rangeEnd, Func<int, bool>? isPortAllowed = null)
    {
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            if (Listening) return true;
            return TryBindLocked(lockedPort, rangeStart, rangeEnd, isPortAllowed);
        }
    }

    /// <summary>端口段变更且当前监听端口不在目标位置时，重新绑定到新的锁定端口。</summary>
    public async Task<bool> RebindAsync(int lockedPort, int rangeStart, int rangeEnd, Func<int, bool>? isPortAllowed = null)
    {
        TcpListenerSet? oldListener;
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            oldListener = _listener;
            _listener = null;
            Port = 0;
        }
        if (oldListener is not null) await oldListener.DisposeAsync().ConfigureAwait(false);
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            return TryBindLocked(lockedPort, rangeStart, rangeEnd, isPortAllowed);
        }
    }

    private bool TryBindLocked(int lockedPort, int rangeStart, int rangeEnd, Func<int, bool>? isPortAllowed)
    {
        bool Allowed(int p) => p is >= 1024 and <= 65535 && p != CatalogProtocol.Port && (isPortAllowed?.Invoke(p) ?? true);

        bool TryBindPort(int port)
        {
            var listener = new TcpListenerSet(port, HandleAsync);
            listener.SetAddresses([IPAddress.Loopback]);
            if (listener.Addresses.Count > 0 && listener.Port > 0)
            {
                _listener = listener;
                Port = listener.Port;
                return true;
            }
            _ = listener.DisposeAsync();
            return false;
        }

        if (Allowed(lockedPort) && Gateway.IsPortFree(lockedPort) && TryBindPort(lockedPort)) return true;

        int lo = Math.Clamp(rangeStart, 1024, 65535);
        int hi = Math.Clamp(rangeEnd, lo, 65535);
        for (int p = lo; p <= hi; p++)
        {
            if (p == lockedPort || !Allowed(p) || !Gateway.IsPortFree(p)) continue;
            if (TryBindPort(p)) return true;
        }

        // 区间全被外部占用或受系统保留端口段影响时，自适应向操作系统申请任意可用回环端口
        return TryBindPort(0);
    }

    private static string NormalizePath(string path) => path.TrimEnd('/');

    private async Task HandleAsync(System.Net.Sockets.TcpClient client, CancellationToken ct)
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
                    body = await HttpBody.ReadAllAsync(reader, request, StreamableHttpServer.MaxBodyBytes, ct).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    await HttpResponses.WriteErrorAsync(stream, 413, ex.Message, ct, close: true).ConfigureAwait(false);
                    return;
                }

                bool keep;
                if (_routes.TryGetValue(NormalizePath(request.Path), out var target))
                {
                    keep = await target.HandleRequestAsync(stream, remote, request, body, ct).ConfigureAwait(false);
                }
                else
                {
                    await HttpResponses.WriteErrorAsync(stream, 404, "Not found", ct).ConfigureAwait(false);
                    keep = true;
                }
                if (!keep || !request.KeepAlive) return;
            }
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        TcpListenerSet? listener;
        lock (_lock)
        {
            listener = _listener;
            _listener = null;
            Port = 0;
        }
        if (listener is not null) await listener.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
