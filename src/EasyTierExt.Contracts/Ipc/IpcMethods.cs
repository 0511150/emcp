namespace EasyTierExt.Contracts.Ipc;

public static class IpcMethods
{
    // Plugin -> Host Requests
    public const string PluginHello = "plugin.hello";
    public const string HostGetNetworks = "host.getNetworks";
    public const string HostGetPeers = "host.getPeers";
    public const string DiscoveryRegister = "discovery.register";
    public const string DiscoveryUpdateMeta = "discovery.updateMeta";
    public const string DiscoveryGetServicePeers = "discovery.getServicePeers";
    public const string UiSetSchema = "ui.setSchema";
    public const string UiUpdateValues = "ui.updateValues";
    public const string UiNavigateTo = "ui.navigateTo";
    public const string UiGetViewportHost = "ui.getViewportHost";
    /// <summary>shared_memory 模式：插件登记共享内存帧文件（主程序 2.0.0 起）。</summary>
    public const string UiAttachViewportSurface = "ui.attachViewportSurface";
    /// <summary>shared_texture 模式：插件登记跨进程 D3D11 共享纹理（主程序 2.2.0 起，Windows）。</summary>
    public const string UiAttachViewportTexture = "ui.attachViewportTexture";
    /// <summary>把 viewport 画面弹出到独立窗口或收回到页面（宿主 features 含 <c>popout</c> 时可用）。</summary>
    public const string UiSetViewportPopout = "ui.setViewportPopout";
    /// <summary>由宿主弹出系统“打开文件”对话框，返回所选文件的本地路径（plugin.hello 的 features 含 <c>pick_files</c> 时可用，主程序 2.0.1 起）。</summary>
    public const string UiPickFiles = "ui.pickFiles";
    /// <summary>由宿主弹出系统“选择文件夹”对话框，返回所选文件夹的本地路径（features 含 <c>pick_folder</c> 时可用，主程序 2.0.1 起）。</summary>
    public const string UiPickFolder = "ui.pickFolder";
    /// <summary>
    /// 由宿主用系统默认程序打开本地文件 / 文件夹，或在文件管理器中显示（features 含 <c>open_path</c> 时可用）。
    /// 可执行文件、脚本、快捷方式等不会被直接打开，宿主改为在文件管理器中显示。
    /// </summary>
    public const string UiOpenPath = "ui.openPath";
    /// <summary>
    /// 在主窗口顶栏弹出一行临时通知（features 含 <c>notify</c> 时可用，主程序 2.0.3 起）：
    /// 浮在顶栏上、不改变布局，不论当前显示哪个页面都会显示，几秒后自动消失。
    /// </summary>
    public const string UiNotify = "ui.notify";
    /// <summary>上传 / 替换图片资源（features 含 <c>assets</c>，主程序 2.1.0 起），界面里用 <c>asset:&lt;id&gt;</c> 引用。</summary>
    public const string UiPutAssets = "ui.putAssets";
    /// <summary>删除图片资源（features 含 <c>assets</c>）。</summary>
    public const string UiRemoveAssets = "ui.removeAssets";
    /// <summary>在本机显示器上显示大号标签（features 含 <c>screen_labels</c>，主程序 2.1.0 起）。</summary>
    public const string UiShowScreenLabels = "ui.showScreenLabels";
    /// <summary>把服务名接到插件的本机回环端口，经统一端口 65000 收发（features 含 <c>port_gateway</c> 时可用，主程序 3.0.0 起）。</summary>
    public const string GatewayRegister = "gateway.register";
    /// <summary>注销 <see cref="GatewayRegister"/> 登记的服务名。</summary>
    public const string GatewayUnregister = "gateway.unregister";

    // Plugin -> Host Notifications
    /// <summary>shared_memory / shared_texture 模式：一帧已写入共享内存或共享纹理（主程序 2.0.0 起；通知，无需响应）。</summary>
    public const string UiViewportFrame = "ui.viewportFrame";
    /// <summary>shared_memory 模式：viewport 上的光标模式、位置与形状（宿主 features 含 <c>cursor</c> 时可用；通知，无需响应）。</summary>
    public const string UiViewportCursor = "ui.viewportCursor";

    // Host -> Plugin Notifications
    public const string EventNetworksChanged = "event.networksChanged";
    public const string EventPeersUpdated = "event.peersUpdated";
    public const string EventDiscoveryUpdated = "event.discoveryUpdated";
    public const string EventUiAction = "event.uiAction";
    public const string EventViewportChanged = "event.viewportChanged";
    /// <summary>shared_memory 模式：viewport 上的键鼠输入（主程序 2.0.0 起）。</summary>
    public const string EventViewportInput = "event.viewportInput";
    /// <summary>viewport 画面弹出 / 收回的状态变化（每次变化都发送，插件按幂等处理）。</summary>
    public const string EventViewportPopoutChanged = "event.viewportPopoutChanged";
    /// <summary>用户每次从侧栏进入插件页面时发送（1.4.1 起）。</summary>
    public const string EventPageOpened = "event.pageOpened";
    public const string EventShutdown = "event.shutdown";
    /// <summary>用户点击了 <c>ui.notify</c> 通知上的按钮（主程序 2.1.0 起）。</summary>
    public const string EventNotifyAction = "event.notifyAction";
}
