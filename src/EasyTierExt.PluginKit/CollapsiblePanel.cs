using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 页面上可以收起的一块区域（例如配对型插件的“设备”表：配对后长期使用，平时只需要顶部一行状态）。
/// 由插件自己用一个按钮切换并重新提交 schema，不依赖宿主的新特性，旧主程序上同样可用。
/// 用法：顶部状态栏放 <see cref="ToggleButton"/>；<see cref="TryHandleAction"/> 返回 true 时重建页面；
/// <see cref="Expanded"/> 为 true 时才把该区域加入 schema。
/// </summary>
public sealed class CollapsiblePanel
{
    private readonly string _expandLabel;
    private readonly string _collapseLabel;
    private volatile bool _expanded;

    /// <param name="toggleKey">切换按钮的键。</param>
    /// <param name="expanded">初始是否展开。</param>
    /// <param name="expandLabel">收起时按钮文字。</param>
    /// <param name="collapseLabel">展开时按钮文字。</param>
    public CollapsiblePanel(string toggleKey, bool expanded = false, string? expandLabel = null, string? collapseLabel = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(toggleKey);
        ToggleKey = toggleKey;
        _expanded = expanded;
        _expandLabel = expandLabel ?? Tr("管理设备", "Manage devices");
        _collapseLabel = collapseLabel ?? Tr("收起设备", "Hide devices");
    }

    public string ToggleKey { get; }

    public bool Expanded => _expanded;

    /// <summary>展开或收起。返回是否有变化（有变化时插件应重建页面）。</summary>
    public bool SetExpanded(bool expanded)
    {
        if (_expanded == expanded) return false;
        _expanded = expanded;
        return true;
    }

    /// <summary>是切换按钮时切换状态并返回 true（插件随后重建页面）。</summary>
    public bool TryHandleAction(string key)
    {
        if (key != ToggleKey) return false;
        _expanded = !_expanded;
        return true;
    }

    /// <summary>当前状态对应的按钮文字。</summary>
    public string ToggleLabel => _expanded ? _collapseLabel : _expandLabel;

    /// <summary>
    /// 放在顶部状态栏（compact section）里的切换按钮。<paramref name="keepLabel"/> 为 true（面板是浮层，主程序支持 <c>overlay</c>）时
    /// 文字始终是展开文字（如“管理设备”）：浮层点外面就关闭，不需要“收起”，按钮宽度也不会变化。
    /// </summary>
    public UiItem ToggleButton(bool keepLabel = false) => new() { Key = ToggleKey, Type = "button", Label = keepLabel ? _expandLabel : ToggleLabel };

    /// <summary>图标形式的切换按钮（主程序 <c>ui_features</c> 含 <c>section_header</c> 时可用）：悬停显示当前按钮文字。</summary>
    public UiItem ToggleIconButton(string icon, bool keepLabel = false) => new() { Key = ToggleKey, Type = "icon_button", Icon = icon, Label = keepLabel ? _expandLabel : ToggleLabel };
}
