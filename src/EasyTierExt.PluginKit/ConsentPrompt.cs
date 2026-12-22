using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 对端请求（配对、测速等）在插件页面上等待本机用户同意。同一时间只有一个待确认请求，其余直接拒绝。
/// 流程：登记请求 → 重建页面（显示同意 / 拒绝按钮）并跳到插件页面（主程序支持全局浮层时不跳转，直接在当前页面弹出）→ 每秒刷新倒计时文字 →
/// 用户点按钮（<see cref="Answer"/>）、请求方取消（如超时）或插件退出（<see cref="Cancel"/>）时结束 → 再次重建页面。
/// 超时由请求方的 <see cref="CancellationToken"/> 负责，本类只显示剩余秒数。
/// </summary>
public sealed class ConsentPrompt<TRequest> where TRequest : class
{
    private readonly object _gate;
    private readonly Func<Task> _rebuildPage;
    private readonly Func<Task> _showPage;
    private readonly Func<string, Task> _showStatus;
    private readonly Func<TRequest, int, string> _statusText;
    private Pending? _current;

    /// <param name="rebuildPage">重建页面（页面根据 <see cref="Current"/> 决定是否显示同意 / 拒绝按钮）。</param>
    /// <param name="showPage">跳到插件页面。</param>
    /// <param name="showStatus">更新倒计时文字。</param>
    /// <param name="statusText">由请求与剩余秒数生成倒计时文字。</param>
    /// <param name="gate">登记请求时持有的锁。插件用同一把锁保护“是否允许接受新请求”的状态时传入。</param>
    public ConsentPrompt(Func<Task> rebuildPage, Func<Task> showPage, Func<string, Task> showStatus, Func<TRequest, int, string> statusText, object? gate = null)
    {
        _rebuildPage = rebuildPage ?? throw new ArgumentNullException(nameof(rebuildPage));
        _showPage = showPage ?? throw new ArgumentNullException(nameof(showPage));
        _showStatus = showStatus ?? throw new ArgumentNullException(nameof(showStatus));
        _statusText = statusText ?? throw new ArgumentNullException(nameof(statusText));
        _gate = gate ?? new object();
    }

    /// <summary>当前等待确认的请求；没有时为 null。</summary>
    public TRequest? Current => Volatile.Read(ref _current)?.Request;

    public bool IsPending => Volatile.Read(ref _current) is not null;

    /// <summary>
    /// 请用户确认。已有待确认请求或 <paramref name="canAsk"/>（在 <c>gate</c> 锁内调用）返回 false 时立即拒绝。
    /// <paramref name="answered"/> 只在请求确实显示给用户后、页面收起确认区之前调用（参数为是否同意）。
    /// </summary>
    public async Task<bool> AskAsync(TRequest request, TimeSpan timeout, CancellationToken ct, Func<bool>? canAsk = null, Action<bool>? answered = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pending = new Pending(request, DateTime.UtcNow + timeout);
        lock (_gate)
        {
            if (_current is not null || (canAsk is not null && !canAsk())) return false;
            _current = pending;
        }

        using var reg = ct.Register(() => pending.Tcs.TrySetResult(false));
        try
        {
            await Quietly.RunAsync(_rebuildPage).ConfigureAwait(false);
            await Quietly.RunAsync(_showPage).ConfigureAwait(false);
            _ = CountdownAsync(pending);
            bool accepted = await pending.Tcs.Task.ConfigureAwait(false);
            answered?.Invoke(accepted);
            return accepted;
        }
        finally
        {
            lock (_gate) _current = null;
            await Quietly.RunAsync(_rebuildPage).ConfigureAwait(false);
        }
    }

    /// <summary>用户点了同意 / 拒绝。</summary>
    public void Answer(bool accept) => Volatile.Read(ref _current)?.Tcs.TrySetResult(accept);

    /// <summary>拒绝当前请求（插件退出时）。</summary>
    public void Cancel() => Answer(false);

    /// <summary>页面上倒计时文字、同意与拒绝按钮的键。</summary>
    public const string StatusKey = "consent_status";
    public const string AcceptKey = "btn_accept";
    public const string RejectKey = "btn_reject";

    /// <summary>确认区（浮层）的分组 id。</summary>
    public const string SectionId = "consent";

    /// <summary>处理页面按钮：是同意 / 拒绝按钮时返回 true。</summary>
    public bool TryHandleAction(string key) => TryHandleAction(key, null);

    /// <summary>
    /// 处理页面按钮与浮层关闭：同意 / 拒绝按钮，或确认浮层被点外面 / Esc 关闭（主程序 2.0.6 起，视为拒绝，对方可重新发起）时返回 true。
    /// </summary>
    public bool TryHandleAction(string key, string? action)
    {
        switch (key)
        {
            case AcceptKey: Answer(true); return true;
            case RejectKey: Answer(false); return true;
            case SectionId when action == UiOverlay.DismissAction: Answer(false); return true;
            default: return false;
        }
    }

    /// <summary>
    /// 确认区（倒计时文字 + 同意 / 拒绝按钮）；没有待确认请求时为 null。
    /// 主程序 2.0.6 起为页面中央的浮层，不推动页面内容（点外面视为拒绝）；且为全局浮层（<see cref="UiSection.Global"/>），
    /// 用户在其他页面时也弹出，插件不必跳转页面（showPage 在主程序支持 <see cref="UiFeatures.GlobalOverlay"/> 时应为空操作）。旧主程序显示在页面顶部。
    /// “同意”在左、绿色（<see cref="UiItemStyles.Success"/>，旧宿主忽略样式显示为普通按钮），“拒绝”在右、红色。
    /// </summary>
    public UiSection? BuildSection(string title, string? statusLabel = null)
    {
        if (StatusText() is not { } text) return null;
        return new UiSection
        {
            Id = SectionId,
            Title = title,
            Compact = true,
            Overlay = string.Empty,
            Global = true,
            Items =
            [
                new UiItem { Key = StatusKey, Type = "status", Label = statusLabel ?? Tr("请求", "Request"), Value = UiValues.Json(text) },
                new UiItem { Key = AcceptKey, Type = "button", Label = Tr("同意", "Accept"), Style = UiItemStyles.Success },
                new UiItem { Key = RejectKey, Type = "button", Label = Tr("拒绝", "Decline"), Danger = true, Style = UiItemStyles.Danger }
            ]
        };
    }

    /// <summary>当前请求的倒计时文字；没有待确认请求时为 null。</summary>
    public string? StatusText() => Volatile.Read(ref _current) is { } p ? _statusText(p.Request, p.SecondsLeft) : null;

    private async Task CountdownAsync(Pending pending)
    {
        while (!pending.Tcs.Task.IsCompleted)
        {
            await Quietly.RunAsync(() => _showStatus(_statusText(pending.Request, pending.SecondsLeft))).ConfigureAwait(false);
            await Task.WhenAny(pending.Tcs.Task, Task.Delay(1000)).ConfigureAwait(false);
        }
    }

    private sealed class Pending(TRequest request, DateTime deadline)
    {
        public TRequest Request { get; } = request;
        public TaskCompletionSource<bool> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SecondsLeft => Math.Max(0, (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds));
    }
}
