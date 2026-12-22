using EasyTierExt.Contracts.Ipc;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 插件的临时反馈（操作结果、对方动作、成功 / 失败提示）：宿主支持 <c>ui.notify</c> 时弹出顶栏通知，不再占用页面；
/// 旧宿主（或通知请求失败）时交给插件原来的页面内显示（降级）。用法：
/// <code>
/// _notices = new PluginNotifier(host, (text, severity) => SetLegacyActivity(text, severity));
/// _notices.Show("已开始下载 项目资料.zip");
/// </code>
/// 页面上不要放永久的提示分组：持续性的问题（缺少依赖、系统不支持等）也在进入页面时用它提示一次，需要用户操作的用浮层分组（<c>overlay</c>）。
/// </summary>
public sealed class PluginNotifier
{
    private readonly Func<bool> _canNotify;
    private readonly Func<string, string, Task<bool>> _notify;
    private readonly Action<string, string> _fallback;

    /// <param name="canNotify">宿主当前是否支持通知（通常为 <see cref="PluginHost.CanNotify"/>）。</param>
    /// <param name="notify">发送通知（文本、级别），失败时返回 false。</param>
    /// <param name="fallback">降级显示（文本、级别）：插件原来的页面内显示方式。</param>
    public PluginNotifier(Func<bool> canNotify, Func<string, string, Task<bool>> notify, Action<string, string> fallback)
    {
        _canNotify = canNotify ?? throw new ArgumentNullException(nameof(canNotify));
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
    }

    /// <summary>经 <paramref name="host"/> 发送通知（<see cref="PluginHost.NotifyAsync"/>），不支持时调用 <paramref name="fallback"/>。</summary>
    public PluginNotifier(PluginHost host, Action<string, string> fallback)
        : this(() => host.CanNotify, (text, severity) => host.NotifyAsync(text, severity), fallback)
    {
        ArgumentNullException.ThrowIfNull(host);
    }

    /// <summary>宿主是否支持通知（为 false 时 <see cref="Show"/> 直接走降级显示）。插件据此决定页面上是否保留原来的提示位置。</summary>
    public bool Enabled
    {
        get
        {
            try
            {
                return _canNotify();
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 显示一条临时反馈。宿主支持时发送通知并返回 true（请求失败时再补走降级显示）；否则立即调用降级显示并返回 false。
    /// </summary>
    /// <param name="severity"><see cref="UiNotifySeverities"/>：info / success / warning / error。</param>
    public bool Show(string text, string severity = UiNotifySeverities.Info)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!Enabled)
        {
            _fallback(text, severity);
            return false;
        }
        _ = SendAsync(text, severity);
        return true;
    }

    private async Task SendAsync(string text, string severity)
    {
        bool sent;
        try
        {
            sent = await _notify(text, severity).ConfigureAwait(false);
        }
        catch (Exception)
        {
            sent = false;
        }
        if (!sent)
        {
            try
            {
                _fallback(text, severity);
            }
            catch (Exception)
            {
                // 降级显示失败不影响插件
            }
        }
    }
}
