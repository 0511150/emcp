using System.Text.Json;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 需要用户处理的问题（缺少依赖、没有权限、系统不支持等）：不在页面上常驻，而是弹出为页面中央的浮层，
/// 带“知道了”按钮；用户关闭后本次运行不再显示，问题内容变化时再弹出。旧主程序显示在页面中，点“知道了”后隐藏。
/// 用法：<c>if (Issues.Show(section) is { } s) sections.Add(s);</c>，按钮处理里先调用 <see cref="TryHandleAction"/>（返回 true 时重建页面）。
/// </summary>
public sealed class NoticeOverlay
{
    private readonly object _gate = new();
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _shown = new(StringComparer.Ordinal);

    /// <summary>“知道了”按钮的 key：分组 id + 此后缀。</summary>
    public const string AckSuffix = "_ack";

    /// <summary>返回要提交的浮层分组；用户已关闭过同样内容时返回 null。</summary>
    public UiSection? Show(UiSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        string signature = section.Id + "\n" + JsonSerializer.Serialize(section.Items);
        lock (_gate)
        {
            if (_dismissed.Contains(signature)) return null;
            _shown[section.Id] = signature;
        }
        section.Overlay = string.Empty;
        section.Items = [.. section.Items, new UiItem { Key = section.Id + AckSuffix, Type = "button", Label = Tr("知道了", "Got it") }];
        return section;
    }

    /// <summary>浮层被关闭（点外面 / Esc / “知道了”）时记下并返回 true，插件随后重建页面。</summary>
    public bool TryHandleAction(string key, string? action)
    {
        string id = key.EndsWith(AckSuffix, StringComparison.Ordinal) ? key[..^AckSuffix.Length]
            : action == UiOverlay.DismissAction ? key
            : string.Empty;
        if (id.Length == 0) return false;
        lock (_gate)
        {
            if (!_shown.Remove(id, out var signature)) return false;
            _dismissed.Add(signature);
        }
        return true;
    }
}
