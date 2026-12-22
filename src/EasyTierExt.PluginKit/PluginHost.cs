using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 宿主通知的处理函数。只需设置用到的；没有设置的通知忽略。<c>event.shutdown</c> 由 <see cref="PluginHost"/> 自己处理（结束 <see cref="PluginHost.Exited"/>）。
/// 宿主新增通知时在这里加一项，所有插件都能使用；还没有对应项的通知交给 <see cref="Other"/>。
/// </summary>
public sealed class PluginHostEvents
{
    public Func<EventNetworksChangedParams, Task>? NetworksChanged { get; init; }
    public Func<EventPeersUpdatedParams, Task>? PeersUpdated { get; init; }
    public Func<EventDiscoveryUpdatedParams, Task>? DiscoveryUpdated { get; init; }
    public Func<EventUiActionParams, Task>? UiAction { get; init; }
    public Func<EventPageOpenedParams, Task>? PageOpened { get; init; }
    public Func<EventViewportChangedParams, Task>? ViewportChanged { get; init; }
    public Func<EventViewportInputParams, Task>? ViewportInput { get; init; }
    public Func<EventViewportPopoutChangedParams, Task>? ViewportPopoutChanged { get; init; }

    /// <summary>用户点了通知上的按钮（<see cref="PluginHost.NotifyAsync(string, IReadOnlyList{UiNotifyAction}, string?, string, int?)"/>）。</summary>
    public Func<EventNotifyActionParams, Task>? NotifyAction { get; init; }

    /// <summary>以上没有覆盖的通知（方法名与原始参数）。</summary>
    public Func<string, JsonElement?, Task>? Other { get; init; }

    /// <summary>只处理发给 <paramref name="menuId"/> 页面的界面操作。</summary>
    public static Func<EventUiActionParams, Task> ForMenu(string menuId, Func<EventUiActionParams, Task> handler) =>
        ev => ev.MenuId == menuId ? handler(ev) : Task.CompletedTask;
}

/// <summary>
/// 插件与宿主的连接：连接管道、<c>plugin.hello</c> 握手、按类型分发宿主通知，并封装常用请求。
/// 宿主断开或发来 <c>event.shutdown</c> 时 <see cref="Exited"/> 完成，插件随后清理并退出。
/// 先构造（可以先保存到静态字段，供通知处理函数使用），再 <see cref="ConnectAsync"/>。
/// </summary>
public sealed class PluginHost : IAsyncDisposable, IGatewayRegistrar
{
    /// <summary>连接宿主管道的超时。</summary>
    public const int ConnectTimeoutMs = 5000;

    private readonly PluginHostEvents _events;
    private readonly IReadOnlyCollection<string>? _orderedNotifications;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private System.IO.Pipes.NamedPipeClientStream? _pipe;
    private JsonRpcPipeConnection? _ipc;

    /// <param name="launch">启动参数。</param>
    /// <param name="events">宿主通知的处理函数。</param>
    /// <param name="orderedNotifications">需要按到达顺序逐条处理的通知方法（见 <see cref="JsonRpcPipeConnection.Start"/>）。</param>
    public PluginHost(PluginLaunchArgs launch, PluginHostEvents events, IReadOnlyCollection<string>? orderedNotifications = null)
    {
        Launch = launch ?? throw new ArgumentNullException(nameof(launch));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _orderedNotifications = orderedNotifications;
    }

    public PluginLaunchArgs Launch { get; }

    /// <summary>底层 JSON-RPC 连接（<see cref="ConnectAsync"/> 之后可用），用于本类没有封装的请求。</summary>
    public JsonRpcPipeConnection Ipc => _ipc ?? throw new InvalidOperationException(Tr("尚未连接宿主", "Not connected to the host yet"));

    public bool IsConnected => _ipc is not null;

    /// <summary>宿主断开或要求退出时完成。</summary>
    public Task Exited => _exited.Task;

    /// <summary>结束 <see cref="Exited"/>（插件主动退出）。</summary>
    public void RequestExit() => _exited.TrySetResult();

    /// <summary>连接宿主并握手。</summary>
    public async Task ConnectAsync()
    {
        if (_ipc is not null) throw new InvalidOperationException(Tr("已经连接宿主", "Already connected to the host"));
        // Linux / macOS 上带 CurrentUserOnly：只连接属于当前用户的宿主套接字（见 PipeEndpoint.ClientOptions）
        _pipe = PipeEndpoint.CreateClient(Launch.PipeName);
        await _pipe.ConnectAsync(ConnectTimeoutMs).ConfigureAwait(false);

        var ipc = new JsonRpcPipeConnection(_pipe);
        ipc.Disconnected += RequestExit;
        _ipc = ipc;
        ipc.Start(requestHandler: null, notificationHandler: DispatchAsync, orderedNotifications: _orderedNotifications);

        var hello = await ipc.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams
        {
            PluginId = Launch.PluginId,
            Token = Launch.Token
        }).ConfigureAwait(false);
        _hostFeatures = hello?.Features ?? [];
        _uiFeatures = hello?.UiFeatures ?? [];
    }

    private string[] _hostFeatures = [];
    private string[] _uiFeatures = [];

    /// <summary>
    /// 宿主界面渲染器是否支持某项扩展能力（<see cref="UiFeatures"/>，来自 <c>plugin.hello</c> 应答的 <c>ui_features</c>）。
    /// 旧宿主不返回，视为都不支持。
    /// </summary>
    public bool HasUiFeature(string feature) => Array.IndexOf(_uiFeatures, feature) >= 0;

    /// <summary>
    /// 宿主是否支持某项通用扩展能力（<see cref="HostFeatures"/>，来自 <c>plugin.hello</c> 应答的 <c>features</c>）。
    /// 旧宿主不返回，视为都不支持；插件按它决定是否降级，不要按版本号猜测。
    /// </summary>
    public bool HasHostFeature(string feature) => Array.IndexOf(_hostFeatures, feature) >= 0;

    /// <summary>
    /// 请宿主弹出“打开文件”对话框（需要 <see cref="HostFeatures.PickFiles"/>），返回所选文件的本地路径，取消时为空。
    /// 只能在 <paramref name="menuId"/> 页面正在显示时调用（通常是用户点了按钮之后），否则宿主返回错误。
    /// </summary>
    public async Task<string[]> PickFilesAsync(string menuId, string? title = null, bool allowMultiple = true)
    {
        var result = await Ipc.SendRequestAsync<UiPickFilesResult>(IpcMethods.UiPickFiles, new UiPickFilesParams
        {
            MenuId = menuId,
            Title = title,
            AllowMultiple = allowMultiple
        }).ConfigureAwait(false);
        return result?.Paths ?? [];
    }

    /// <summary>请宿主弹出“选择文件夹”对话框（需要 <see cref="HostFeatures.PickFolder"/>），取消时返回 null。约定同 <see cref="PickFilesAsync"/>。</summary>
    public async Task<string?> PickFolderAsync(string menuId, string? title = null)
    {
        var result = await Ipc.SendRequestAsync<UiPickFolderResult>(IpcMethods.UiPickFolder, new UiPickFolderParams
        {
            MenuId = menuId,
            Title = title
        }).ConfigureAwait(false);
        return result?.Path;
    }

    /// <summary>
    /// 请宿主用默认程序打开文件 / 文件夹（<paramref name="reveal"/> = false），或在文件管理器中显示（需要 <see cref="HostFeatures.OpenPath"/>）。
    /// 返回宿主是否改为“在文件管理器中显示”（可执行文件、脚本等不直接打开）。约定同 <see cref="PickFilesAsync"/>：只能在页面显示时调用；
    /// 只应传插件自己管理的路径（如下载目录、分享列表里的文件）。
    /// </summary>
    public async Task<bool> OpenPathAsync(string menuId, string path, bool reveal = false)
    {
        var result = await Ipc.SendRequestAsync<UiOpenPathResult>(IpcMethods.UiOpenPath, new UiOpenPathParams
        {
            MenuId = menuId,
            Path = path,
            Reveal = reveal
        }).ConfigureAwait(false);
        return result?.Revealed ?? false;
    }

    /// <summary>宿主是否支持 <c>ui.notify</c>（<see cref="HostFeatures.Notify"/>）：支持时临时反馈改用顶栏通知，不再占用页面。</summary>
    public bool CanNotify => _ipc is not null && HasHostFeature(HostFeatures.Notify);

    /// <summary>
    /// 在主窗口顶栏弹出一行临时通知（<c>ui.notify</c>，宿主自动加上插件名称）。文本要精简：一行、建议不超过 20 个汉字，
    /// 不带时间戳与句号，不重复插件名（见插件开发规范“通知”一节）。
    /// 宿主不支持（<see cref="CanNotify"/> 为 false）、未连接或请求失败时返回 false，插件应改用原来的页面内显示（降级）。
    /// </summary>
    /// <param name="severity"><see cref="UiNotifySeverities"/>：info / success / warning / error。</param>
    /// <param name="durationMs">显示时长，缺省 4 秒（error 6 秒），宿主夹在 1.5–10 秒之间。</param>
    public async Task<bool> NotifyAsync(string text, string severity = UiNotifySeverities.Info, int? durationMs = null)
    {
        if (!CanNotify || string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            await Ipc.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams
            {
                Text = text,
                Severity = severity == UiNotifySeverities.Info ? null : severity,
                DurationMs = durationMs
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 带按钮的顶栏通知（需要 <see cref="HostFeatures.NotifyActions"/>，如“收到文件 [打开] [忽略]”）：用户点按钮后宿主发来
    /// <c>event.notifyAction</c>（<see cref="PluginHostEvents.NotifyAction"/>，带 <paramref name="notifyId"/> 与按钮 id）。最多 2 个按钮，至少显示 6 秒。
    /// 宿主不支持按钮时退回普通通知（不带按钮）；连普通通知也不支持时返回 false。
    /// </summary>
    public async Task<bool> NotifyAsync(string text, IReadOnlyList<UiNotifyAction> actions, string? notifyId = null,
        string severity = UiNotifySeverities.Info, int? durationMs = null)
    {
        if (!HasHostFeature(HostFeatures.NotifyActions) || actions.Count == 0) return await NotifyAsync(text, severity, durationMs).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            await Ipc.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams
            {
                Text = text,
                Severity = severity == UiNotifySeverities.Info ? null : severity,
                DurationMs = durationMs,
                Actions = actions.ToList(),
                Id = notifyId
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>宿主是否支持图片资源（<see cref="HostFeatures.Assets"/>）：支持时图片上传一次，界面里用 <c>asset:id</c>（<see cref="UiAssetRef"/>）引用。</summary>
    public bool CanUseAssets => _ipc is not null && HasHostFeature(HostFeatures.Assets);

    /// <summary>
    /// 上传或替换图片资源（PNG / JPEG 等，每张不超过 4 MB）；之后在 <c>image</c>、<c>tile_grid</c>、<c>card_list</c>、<c>canvas</c> 等图片字段写
    /// <see cref="UiAssetRef.Of"/> 引用。重新上传同 id 时所有引用处自动刷新。宿主不支持或请求失败时返回 false，插件应改为直接发 base64。
    /// </summary>
    public async Task<bool> PutAssetsAsync(IEnumerable<(string Id, byte[] Data)> assets)
    {
        if (!CanUseAssets) return false;
        var list = assets.Select(a => new UiAsset { Id = a.Id, DataBase64 = Convert.ToBase64String(a.Data) }).ToList();
        if (list.Count == 0) return true;
        try
        {
            await Ipc.SendRequestAsync<object>(IpcMethods.UiPutAssets, new UiPutAssetsParams { Assets = list }).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>删除图片资源；<paramref name="ids"/> 为 null 时删除本插件的全部资源。插件退出时宿主自动清理。</summary>
    public async Task RemoveAssetsAsync(IReadOnlyList<string>? ids = null)
    {
        if (!CanUseAssets) return;
        try
        {
            await Ipc.SendRequestAsync<object>(IpcMethods.UiRemoveAssets, new UiRemoveAssetsParams { Ids = ids?.ToList() }).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>宿主是否能在显示器上显示标签（<see cref="HostFeatures.ScreenLabels"/>，如“识别显示器”）。</summary>
    public bool CanShowScreenLabels => _ipc is not null && HasHostFeature(HostFeatures.ScreenLabels);

    /// <summary>
    /// 在本机显示器上显示大号标签（替换本插件之前的标签，到时自动关闭；空列表为立即关闭）。每个标签按 <see cref="UiScreenLabel.Display"/>
    /// （显示器序号）或像素矩形（X/Y/W/H，虚拟桌面坐标）定位。宿主不支持或请求失败时返回 false，插件可改用自己的实现。
    /// </summary>
    public async Task<bool> ShowScreenLabelsAsync(IReadOnlyList<UiScreenLabel> labels, int? durationMs = null)
    {
        if (!CanShowScreenLabels) return false;
        try
        {
            await Ipc.SendRequestAsync<object>(IpcMethods.UiShowScreenLabels, new UiShowScreenLabelsParams
            {
                Labels = labels.ToList(),
                DurationMs = durationMs
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------- 请求 ----------------

    public async Task<List<HostNetworkStatus>> GetNetworksAsync() =>
        await Ipc.SendRequestAsync<List<HostNetworkStatus>>(IpcMethods.HostGetNetworks).ConfigureAwait(false) ?? [];

    public async Task<List<ServicePeerInfo>> GetServicePeersAsync() =>
        await Ipc.SendRequestAsync<List<ServicePeerInfo>>(IpcMethods.DiscoveryGetServicePeers).ConfigureAwait(false) ?? [];

    /// <summary>在发现服务中登记本插件的服务端口；<paramref name="meta"/> 随发现结果发给其他节点（见 <see cref="ServicePeerMeta"/>）。</summary>
    public Task RegisterDiscoveryAsync(int port, object meta, string proto = "tcp") =>
        Ipc.SendRequestAsync<object>(IpcMethods.DiscoveryRegister, new DiscoveryRegisterParams
        {
            Port = port,
            Proto = proto,
            Meta = AsElement(meta)
        });

    /// <summary>更新发现元数据；<paramref name="networkIds"/> 为 null 时更新所有网络。</summary>
    public Task UpdateDiscoveryMetaAsync(object meta, List<string>? networkIds = null) =>
        Ipc.SendRequestAsync<object>(IpcMethods.DiscoveryUpdateMeta, new DiscoveryUpdateMetaParams
        {
            Meta = AsElement(meta),
            NetworkIds = networkIds
        });

    /// <summary>宿主是否有统一端口网关（<see cref="HostFeatures.PortGateway"/>，主程序 3.0.0 起）。没有时插件只用旧端口。</summary>
    public bool SupportsGateway => _ipc is not null && HasHostFeature(HostFeatures.PortGateway);

    /// <summary>
    /// 把服务名接到本机回环端口（<c>gateway.register</c>）。一般不直接调用，改用 <see cref="GatewayTcpListener"/> / <see cref="GatewayUdpChannel"/>。
    /// </summary>
    public async Task<GatewayRegisterResult> RegisterGatewayAsync(string service, int tcpPort, int udpPort) =>
        await Ipc.SendRequestAsync<GatewayRegisterResult>(IpcMethods.GatewayRegister, new GatewayRegisterParams
        {
            Service = service,
            TcpPort = tcpPort,
            UdpPort = udpPort
        }).ConfigureAwait(false) ?? throw new InvalidOperationException(Tr("宿主没有返回网关登记结果。", "The host didn't return a gateway registration result."));

    /// <summary>注销服务名（<paramref name="kind"/> 为 tcp / udp 时只注销该部分）；未连接或宿主出错时忽略。</summary>
    public async Task UnregisterGatewayAsync(string service, string? kind = null)
    {
        if (_ipc is null) return;
        try
        {
            await _ipc.SendRequestAsync<object>(IpcMethods.GatewayUnregister, new GatewayUnregisterParams { Service = service, Kind = kind }).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    public Task SetSchemaAsync(string menuId, UiPageSchema schema) =>
        Ipc.SendRequestAsync<object>(IpcMethods.UiSetSchema, new UiSetSchemaParams { MenuId = menuId, Schema = schema });

    /// <summary>更新页面上的值（键为界面项的 key，值按 JSON 序列化）。未连接或没有值时不发送。</summary>
    public async Task UpdateValuesAsync(string menuId, IReadOnlyDictionary<string, object?> values)
    {
        if (_ipc is null || values.Count == 0) return;
        await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = menuId,
            Values = values.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value))
        }).ConfigureAwait(false);
    }

    public Task NavigateToAsync(string menuId) =>
        Ipc.SendRequestAsync<object>(IpcMethods.UiNavigateTo, new UiNavigateToParams { MenuId = menuId });

    // ---------------- 通知分发 ----------------

    private Task DispatchAsync(string method, JsonElement? @params)
    {
        if (method == IpcMethods.EventShutdown)
        {
            RequestExit();
            return Task.CompletedTask;
        }
        return method switch
        {
            IpcMethods.EventNetworksChanged => Invoke(_events.NetworksChanged, @params),
            IpcMethods.EventPeersUpdated => Invoke(_events.PeersUpdated, @params),
            IpcMethods.EventDiscoveryUpdated => Invoke(_events.DiscoveryUpdated, @params),
            IpcMethods.EventUiAction => Invoke(_events.UiAction, @params),
            IpcMethods.EventPageOpened => Invoke(_events.PageOpened, @params),
            IpcMethods.EventViewportChanged => Invoke(_events.ViewportChanged, @params),
            IpcMethods.EventViewportInput => Invoke(_events.ViewportInput, @params),
            IpcMethods.EventViewportPopoutChanged => Invoke(_events.ViewportPopoutChanged, @params),
            IpcMethods.EventNotifyAction => Invoke(_events.NotifyAction, @params),
            _ => _events.Other?.Invoke(method, @params) ?? Task.CompletedTask
        };
    }

    private static Task Invoke<T>(Func<T, Task>? handler, JsonElement? @params) where T : class
    {
        if (handler is null || @params is null) return Task.CompletedTask;
        var ev = @params.Value.Deserialize<T>(IpcJsonContext.Options);
        return ev is null ? Task.CompletedTask : handler(ev);
    }

    private static JsonElement AsElement(object meta) =>
        meta is JsonElement e ? e : JsonSerializer.SerializeToElement(meta);

    public async ValueTask DisposeAsync()
    {
        if (_ipc is not null) await _ipc.DisposeAsync().ConfigureAwait(false);
        if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false);
    }
}
