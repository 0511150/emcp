using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Plugins;

/// <summary>PluginManager 回调主窗口的接口（由界面层实现，回调可能来自任意线程）。</summary>
public interface IHostUiBridge
{
    void OnPluginMenusChanged();
    void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema);
    void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values);
    void OnPluginNavigateRequested(string pluginId, string menuId);
    Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId);

    /// <summary>ui.getViewportHost 带插件能用的嵌入方式（<see cref="UiGetViewportHostParams.Modes"/>，可能为 null）。</summary>
    Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId, IReadOnlyList<string>? modes) =>
        GetViewportHostAsync(pluginId, menuId);

    /// <summary>shared_texture 模式：插件登记了画面纹理（ui.attachViewportTexture，参数已校验）。导入失败时应抛出异常。</summary>
    Task AttachViewportTextureAsync(string pluginId, UiAttachViewportTextureParams texture) =>
        Task.FromException(new NotSupportedException(Tr("当前宿主不支持 shared_texture viewport。", "This host doesn't support shared_texture viewports.")));

    /// <summary>shared_memory 模式：插件登记了 viewport 帧文件（ui.attachViewportSurface）。文件无效时应抛出异常。</summary>
    Task AttachViewportSurfaceAsync(string pluginId, string menuId, string path) =>
        Task.FromException(new NotSupportedException(Tr("当前宿主不支持 shared_memory viewport。", "This host doesn't support shared_memory viewports.")));

    /// <summary>shared_memory 模式：插件写好了一帧（ui.viewportFrame 通知）。</summary>
    void OnViewportFrame(string pluginId, string menuId, UiViewportFrameParams frame)
    {
    }

    /// <summary>
    /// ui.setViewportPopout：把 viewport 画面弹出到独立窗口（<paramref name="poppedOut"/> = true）或收回到页面，返回处理后的实际状态。
    /// <paramref name="title"/> 已由 PluginManager 清洗（去掉控制字符、截断），可能为 null。该菜单没有 viewport 槽位时应抛出异常。
    /// </summary>
    Task<bool> SetViewportPopoutAsync(string pluginId, string menuId, bool poppedOut, string? title) =>
        Task.FromException<bool>(new NotSupportedException(Tr("当前宿主不支持把画面弹出到独立窗口。", "This host can't pop the view out into a separate window.")));

    /// <summary>shared_memory 模式：插件更新了 viewport 光标（ui.viewportCursor 通知，参数已校验）。</summary>
    void OnViewportCursor(string pluginId, UiViewportCursorParams cursor)
    {
    }

    /// <summary>宿主支持的通用扩展能力（<see cref="HostFeatures"/>），随 plugin.hello 的结果发给插件；缺省为都不支持。</summary>
    IReadOnlyList<string> HostFeatureList => [];

    /// <summary>
    /// ui.pickFiles：弹出“打开文件”对话框，返回所选文件的本地路径，取消时返回空数组。
    /// <paramref name="title"/> 已由 PluginManager 清洗，可能为 null。插件页面未显示或已有对话框打开时应抛出异常。
    /// </summary>
    Task<string[]> PickFilesAsync(string pluginId, string menuId, string? title, bool allowMultiple) =>
        Task.FromException<string[]>(new NotSupportedException(Tr("当前宿主不支持选择文件。", "This host doesn't support choosing files.")));

    /// <summary>ui.pickFolder：弹出“选择文件夹”对话框，返回本地路径，取消时返回 null。约定同 <see cref="PickFilesAsync"/>。</summary>
    Task<string?> PickFolderAsync(string pluginId, string menuId, string? title) =>
        Task.FromException<string?>(new NotSupportedException(Tr("当前宿主不支持选择文件夹。", "This host doesn't support choosing folders.")));

    /// <summary>
    /// ui.openPath：用默认程序打开文件 / 文件夹（<paramref name="reveal"/> = false）或在文件管理器中显示，返回是否改为“在文件管理器中显示”。
    /// <paramref name="path"/> 已由 PluginManager 校验为不含控制字符的绝对路径。插件页面未显示或路径不存在时应抛出异常；
    /// 可执行文件、脚本、快捷方式等不得直接打开（改为在文件管理器中显示）。
    /// </summary>
    Task<bool> OpenPathAsync(string pluginId, string menuId, string path, bool reveal) =>
        Task.FromException<bool>(new NotSupportedException(Tr("当前宿主不支持打开文件。", "This host doesn't support opening files.")));

    /// <summary>
    /// ui.notify：在主窗口顶栏显示一行临时通知（“插件名 · 文本”），不论当前显示哪个页面；新通知替换旧通知。
    /// 参数已由 PluginManager 校验：<paramref name="text"/> 为不含换行 / 控制字符的一行（不超过 120 字），
    /// <paramref name="severity"/> 为 <see cref="UiNotifySeverities"/> 之一，<paramref name="durationMs"/> 已夹在 1.5–10 秒。
    /// 只有在 <see cref="HostFeatureList"/> 声明了 <see cref="HostFeatures.Notify"/> 时才会被调用；可能来自任意线程。
    /// </summary>
    void ShowPluginNotification(string pluginId, string pluginName, string text, string severity, int durationMs) =>
        throw new NotSupportedException(Tr("当前宿主不支持通知。", "This host doesn't support notifications."));

    /// <summary>插件已停止或退出（可能被调用多次）：界面层应关闭该插件的独立窗口等资源，不必再通知插件。</summary>
    void OnPluginStopped(string pluginId)
    {
    }

    /// <summary>带按钮的通知（<see cref="HostFeatures.NotifyActions"/>）：点击按钮后调用 <paramref name="onAction"/>（按钮 id）。缺省忽略按钮。</summary>
    void ShowPluginNotification(string pluginId, string pluginName, string text, string severity, int durationMs,
        IReadOnlyList<UiNotifyAction> actions, Action<string> onAction) =>
        ShowPluginNotification(pluginId, pluginName, text, severity, durationMs);

    /// <summary>上传 / 替换插件的图片资源（<see cref="HostFeatures.Assets"/>，参数已校验）。</summary>
    void PutAssets(string pluginId, IReadOnlyList<(string Id, byte[] Data)> assets) =>
        throw new NotSupportedException(Tr("当前宿主不支持图片资源。", "This host doesn't support image assets."));

    /// <summary>删除插件的图片资源；<paramref name="ids"/> 为 null 时删除全部。</summary>
    void RemoveAssets(string pluginId, IReadOnlyList<string>? ids)
    {
    }

    /// <summary>在显示器上显示插件的标签（<see cref="HostFeatures.ScreenLabels"/>，参数已校验），替换该插件之前的标签；列表为空时清除。</summary>
    void ShowScreenLabels(string pluginId, IReadOnlyList<UiScreenLabel> labels, int durationMs) =>
        throw new NotSupportedException(Tr("当前宿主不支持屏幕标签。", "This host doesn't support screen labels."));
}
