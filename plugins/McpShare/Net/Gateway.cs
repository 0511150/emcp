using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using EasyTierExt.PluginKit;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Net;

/// <summary>网关需要插件提供的判断与数据。</summary>
public interface IGatewayHost
{
    /// <summary>某个请求能否使用某个发布服务（可能等待本机用户同意）。</summary>
    Task<AccessDecision> AuthorizeAsync(LocalService service, IPEndPoint remote, string? key, CancellationToken ct);

    McpCaller DescribeCaller(IPEndPoint remote);

    CatalogDocument BuildCatalog(IPEndPoint remote, string? claimedId, string claimedName, string? key);

    /// <summary>对方请求配对（可能等待本机用户同意）。</summary>
    Task<CatalogReply> PairAsync(IPEndPoint remote, string? claimedId, string claimedName, CatalogPairBody body, CancellationToken ct);

    /// <summary>对方取消配对。</summary>
    CatalogReply Unpair(IPEndPoint remote, string? claimedId, string? key);

    /// <summary>CLI 服务对应的工具（每次会话启动时读取）。</summary>
    CliTarget CliTargetFor(LocalService service);

    void OnCliCall(CliCallRecord record);

    /// <summary>Windows 上管理员 shell 的助手（没有开启管理员权限时为 null）。</summary>
    ElevatedShell? ElevatedShell => null;

    /// <summary>转发 HTTP 服务时附加的 Authorization（本机已登录该 MCP 时为 <c>Bearer …</c>，否则 null）。</summary>
    string? UpstreamAuthorization(LocalService service) => null;

    /// <summary>检测到不经本地热加载网关的原生直连 MCP 请求时回调（用于推进原生重载水位线）。</summary>
    void OnNativeRequest(LocalService service, IPEndPoint remote) { }
}

/// <summary>发布状态。</summary>
/// <param name="Loopback">Full Shell Access 是否在 127.0.0.1 上监听（本机的 AI 应用经它使用，1.7.0 起）；其他服务为 false。</param>
public sealed record ExposureStatus(bool Running, bool Direct, string? Error, int Sessions, IReadOnlyList<McpCaller> Callers, bool Loopback = false);

/// <summary>
/// 网关：目录与各发布服务的监听。发布服务在虚拟 IP 上监听，其他设备直接访问 <c>虚拟 IP:端口</c>（带配对密钥）；
/// 目录在主程序有统一端口网关时经网关接入（服务名 <see cref="CatalogProtocol.GatewayService"/>），否则在虚拟 IP 上监听 65000。
/// 只负责监听与转发，访问判断交给 <see cref="IGatewayHost"/>。
/// </summary>
public sealed class Gateway : IAsyncDisposable
{
    private readonly IGatewayHost _host;
    private readonly object _lock = new();
    private readonly Dictionary<string, Exposure> _exposures = new(StringComparer.Ordinal);
    private readonly TcpListenerSet _catalog;
    private readonly CancellationTokenSource _cts = new();
    private IReadOnlyList<IPAddress> _addresses = [];
    private bool _catalogPending;
    private GatewayTcpListener? _catalogGateway;
    private string? _catalogGatewayError;

    /// <param name="deferCatalog">先不监听目录，等 <see cref="StartCatalogAsync"/> 决定经网关还是直接监听（插件启动时用，免得抢在主程序网关之前占用 65000）。</param>
    public Gateway(IGatewayHost host, int catalogPort = CatalogProtocol.Port, bool deferCatalog = false)
    {
        _host = host;
        _catalog = new TcpListenerSet(catalogPort, HandleCatalogAsync);
        _catalogPending = deferCatalog;
    }

    /// <summary>目录是否经主程序网关接入。</summary>
    public bool CatalogViaGateway => _catalogGateway is not null;

    public string? CatalogError => _catalogGateway is not null ? null : _catalogGatewayError ?? _catalog.LastError;

    /// <summary>
    /// 决定目录的接入方式：<paramref name="registrar"/> 不为 null（主程序有统一端口网关）时在网关登记 <see cref="CatalogProtocol.GatewayService"/>，
    /// 不在虚拟 IP 上监听（65000 属于主程序）；为 null（旧主程序）时直接在虚拟 IP 上监听目录端口。
    /// </summary>
    public async Task StartCatalogAsync(IGatewayRegistrar? registrar)
    {
        if (registrar is not null)
        {
            try
            {
                var listener = await GatewayTcpListener.StartAsync(registrar, CatalogProtocol.GatewayService).ConfigureAwait(false);
                _catalogGateway = listener;
                _catalogGatewayError = null;
                _ = Task.Run(() => CatalogGatewayLoopAsync(listener, _cts.Token));
            }
            catch (Exception ex)
            {
                _catalogGatewayError = Tr($"在主程序网关登记目录失败：{ex.Message}", $"Failed to register the catalog with the app gateway: {ex.Message}");
            }
        }
        lock (_lock)
        {
            _catalogPending = false;
            _catalog.SetAddresses(registrar is null ? _addresses : []);
        }
    }

    private async Task CatalogGatewayLoopAsync(GatewayTcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            GatewayTcpAccepted accepted;
            try
            {
                accepted = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    using (accepted.Client)
                    {
                        // 访问控制与配对用网关头里的真实对端地址，不是回环地址
                        await HandleCatalogAsync(accepted.Client, accepted.RemoteEndPoint, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            });
        }
    }

    public int CatalogPort => _catalog.Port;

    /// <summary>本机虚拟 IP 变化：目录与所有发布服务跟着换监听地址。</summary>
    public void SetAddresses(IReadOnlyList<IPAddress> addresses)
    {
        lock (_lock)
        {
            _addresses = addresses;
            if (!_catalogPending && _catalogGateway is null) _catalog.SetAddresses(addresses);
            foreach (var e in _exposures.Values) e.Apply(addresses);
        }
    }

    // ---------------- 发布 ----------------

    /// <summary>按当前设置同步发布：新增、删除、定义或端口变化时重建。</summary>
    public async Task SyncServicesAsync(IEnumerable<LocalService> published)
    {
        var stale = new List<Exposure>();
        lock (_lock)
        {
            var wanted = published.ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (var (id, e) in _exposures.ToList())
            {
                if (!wanted.TryGetValue(id, out var s) || Signature(s) != e.Signature)
                {
                    _exposures.Remove(id);
                    stale.Add(e);
                }
            }
            foreach (var s in wanted.Values.Where(s => !_exposures.ContainsKey(s.Id)))
            {
                var e = new Exposure(this, s, Signature(s));
                _exposures[s.Id] = e;
                e.Apply(_addresses);
            }
            foreach (var e in _exposures.Values) e.UpdateService(wanted[e.Service.Id]);
        }
        foreach (var e in stale) await e.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>重新判断 HTTP 服务是否已能直接从虚拟 IP 访问（原服务监听 0.0.0.0 时不转发）。</summary>
    public void RecheckDirect()
    {
        lock (_lock)
        {
            foreach (var e in _exposures.Values) e.Apply(_addresses);
        }
    }

    public ExposureStatus? StatusOf(string serviceId)
    {
        lock (_lock) return _exposures.TryGetValue(serviceId, out var e) ? e.Status() : null;
    }

    /// <summary>端口是否已被某个发布服务（或目录）使用。</summary>
    public bool IsPortUsed(int port, string? exceptServiceId = null)
    {
        lock (_lock)
        {
            return port == _catalog.Port || _exposures.Values.Any(e => e.Service.Id != exceptServiceId && e.Service.Port == port);
        }
    }

    private static string Signature(LocalService s) =>
        JsonSerializer.Serialize(new { s.Kind, s.Port, d = s.Definition.Fingerprint(), s.CliPath, s.CliCwd });

    /// <summary>本机是否有程序在通配地址（0.0.0.0 / ::）上监听该端口。</summary>
    public static bool IsWildcardListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(ep => ep.Port == port && (ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>本机某个端口是否空闲（所有地址上都没有监听）。</summary>
    public static bool IsPortFree(int port)
    {
        try
        {
            return !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep => ep.Port == port);
        }
        catch
        {
            return true;
        }
    }

    private sealed class Exposure : IAsyncDisposable
    {
        private readonly Gateway _owner;
        private readonly TcpListenerSet _listener;
        private readonly HttpProxy? _proxy;
        private readonly StreamableHttpServer? _server;
        private LocalService _service;
        private bool _direct;

        public Exposure(Gateway owner, LocalService service, string signature)
        {
            _owner = owner;
            _service = service;
            Signature = signature;
            var host = owner._host;
            switch (service.Kind)
            {
                case ServiceKind.Http:
                    _proxy = new HttpProxy(() => TargetOf(_service), async (remote, head, ct) =>
                        {
                            var decision = await host.AuthorizeAsync(_service, remote, head.Get(CatalogProtocol.KeyHeader), ct).ConfigureAwait(false);
                            if (decision.Allowed && head.Get(AntigravityMcpGateway.ViaGatewayHeader) is null)
                                host.OnNativeRequest(_service, remote);
                            return decision;
                        },
                        decorate: head =>
                        {
                            head.Remove(CatalogProtocol.KeyHeader);
                            head.Remove(AntigravityMcpGateway.ViaGatewayHeader);
                            // 本机登录过的 MCP：附上本机的令牌，组网设备不需要再登录
                            if (host.UpstreamAuthorization(_service) is { } auth) head.Set("Authorization", auth);
                        },
                        tls: () => Uri.TryCreate(_service.Definition.Url, UriKind.Absolute, out var u) && u.Scheme == "https");
                    _listener = new TcpListenerSet(service.Port, _proxy.HandleAsync);
                    break;
                case ServiceKind.Stdio:
                    _server = new StreamableHttpServer(new StdioBackend(() => _service.Definition), "/mcp", AuthorizeMcpAsync);
                    _listener = new TcpListenerSet(service.Port, _server.HandleAsync);
                    break;
                default:
                    _server = new StreamableHttpServer(new CliBackend(() => host.CliTargetFor(_service), host.OnCliCall, () => host.ElevatedShell), "/mcp", AuthorizeMcpAsync);
                    _listener = new TcpListenerSet(service.Port, _server.HandleAsync);
                    break;
            }
        }

        public string Signature { get; }
        public LocalService Service => _service;

        public void UpdateService(LocalService s) => _service = s;

        private async Task<(AccessDecision, McpCaller)> AuthorizeMcpAsync(IPEndPoint remote, HttpHead head, CancellationToken ct)
        {
            var decision = await _owner._host.AuthorizeAsync(_service, remote, head.Get(CatalogProtocol.KeyHeader), ct).ConfigureAwait(false);
            if (decision.Allowed && head.Get(AntigravityMcpGateway.ViaGatewayHeader) is null)
                _owner._host.OnNativeRequest(_service, remote);
            return (decision, _owner._host.DescribeCaller(remote));
        }

        public static (string, int)? TargetOf(LocalService s) =>
            Uri.TryCreate(s.Definition.Url, UriKind.Absolute, out var u) ? (u.Host, u.Port) : null;

        public void Apply(IReadOnlyList<IPAddress> addresses)
        {
            if (_service.Kind == ServiceKind.Http && TargetOf(_service) is var (_, port) && port == _service.Port && IsWildcardListening(port) &&
                _listener.Addresses.Count == 0)
            {
                // 原服务已在所有地址上监听：本来就能从虚拟 IP 访问，不再转发（此时访问控制不生效）
                _direct = true;
                _listener.SetAddresses([]);
                return;
            }
            _direct = false;
            // Full Shell Access 还在回环上监听：本机的 AI 应用经 127.0.0.1 使用（带本机密钥，见 McpShareApp.AuthorizeAsync）
            _listener.SetAddresses(_service.Kind == ServiceKind.Shell ? [.. addresses, IPAddress.Loopback] : addresses);
        }

        public ExposureStatus Status()
        {
            var bound = _listener.Addresses;
            // 组网里能否访问只看虚拟 IP（shell 另在 127.0.0.1 上监听，见 Loopback）
            bool running = _direct || bound.Any(a => _service.Kind != ServiceKind.Shell || !a.Equals(IPAddress.Loopback) || _owner._addresses.Contains(a));
            string? error = _direct ? null : _listener.LastError ?? (_owner._addresses.Count == 0 ? Tr("没有运行中的网络", "No network is running") : null);
            int sessions = _server?.SessionCount ?? _listener.ConnectionCount;
            return new ExposureStatus(running, _direct, error ?? _server?.LastError, sessions, _server?.Callers ?? [], bound.Contains(IPAddress.Loopback));
        }

        public async ValueTask DisposeAsync()
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
            if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ---------------- 目录 ----------------

    private Task HandleCatalogAsync(TcpClient client, CancellationToken ct) =>
        HandleCatalogAsync(client, client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0), ct);

    private async Task HandleCatalogAsync(TcpClient client, IPEndPoint remote, CancellationToken ct)
    {
        var stream = client.GetStream();
        var reader = new HttpReader(stream);
        while (!ct.IsCancellationRequested)
        {
            HttpHead? request;
            byte[] body;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // 按单次请求 30 秒空闲回收目录长连接，避免空置连接占用过久，同时不中断活跃复用连接
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    request = await reader.ReadHeadAsync(idle.Token).ConfigureAwait(false);
                    if (request is null) return;
                    body = await HttpBody.ReadAllAsync(reader, request, 64 * 1024, idle.Token).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    await HttpResponses.WriteErrorAsync(stream, 400, ex.Message, ct, close: true).ConfigureAwait(false);
                    return;
                }
            }
            string? claimedId = request.Get(CatalogProtocol.DeviceIdHeader) is { } id && CatalogProtocol.IsValidDeviceId(id) ? id : null;
            string claimedName = CatalogClient.DecodeName(request.Get(CatalogProtocol.DeviceNameHeader));
            string? key = request.Get(CatalogProtocol.KeyHeader);
            object? reply;
            int status = 200;
            try
            {
                reply = (request.Method, request.Path) switch
                {
                    ("GET", "/v1/catalog") => _host.BuildCatalog(remote, claimedId, claimedName, key),
                    ("POST", "/v1/pair") => await _host.PairAsync(remote, claimedId, claimedName,
                        JsonSerializer.Deserialize<CatalogPairBody>(body, McpJson.Options) ?? new CatalogPairBody(), ct).ConfigureAwait(false),
                    ("POST", "/v1/unpair") => _host.Unpair(remote, claimedId, key),
                    _ => null
                };
                if (reply is null) status = 404;
            }
            catch (JsonException)
            {
                reply = new CatalogReply { Ok = false, Message = Tr("请求格式错误", "Invalid request format") };
                status = 400;
            }
            var json = reply is null ? "{\"ok\":false,\"message\":\"not found\"}" : JsonSerializer.Serialize(reply, reply.GetType(), McpJson.Options);
            await HttpResponses.WriteJsonAsync(stream, status, json, ct).ConfigureAwait(false);
            if (!request.KeepAlive) return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Exposure> exposures;
        lock (_lock)
        {
            exposures = [.. _exposures.Values];
            _exposures.Clear();
        }
        _cts.Cancel();
        if (_catalogGateway is { } gw) await gw.DisposeAsync().ConfigureAwait(false);
        await _catalog.DisposeAsync().ConfigureAwait(false);
        foreach (var e in exposures) await e.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
