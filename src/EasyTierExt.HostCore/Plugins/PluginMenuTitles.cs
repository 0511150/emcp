using EasyTierExt.Contracts.Models;

namespace EasyTierExt.HostCore.Plugins;

/// <summary>侧栏与页面标题上插件菜单的显示名称：只显示一个名字，不用“插件名 - 菜单名”的形式。</summary>
public static class PluginMenuTitles
{
    /// <summary>
    /// 插件只有一个菜单时显示插件名称（manifest name）；有多个菜单时显示菜单标题，
    /// 旧清单的标题带“插件名 - ”前缀时去掉前缀。
    /// </summary>
    public static string Display(PluginManifest manifest, PluginMenuSpec menu)
    {
        // 界面为 English 时用清单的 name_en / title_en（3.0.3 起，没有时用中文）
        var zhName = manifest.Name?.Trim() ?? string.Empty;
        var name = manifest.DisplayName?.Trim() ?? string.Empty;
        var title = menu.DisplayTitle?.Trim() ?? string.Empty;
        if (manifest.Menus.Count <= 1 && name.Length > 0)
        {
            return name;
        }
        if (zhName.Length > 0 && title.StartsWith($"{zhName} - ", StringComparison.Ordinal)) name = zhName;
        var prefix = $"{name} - ";
        if (name.Length > 0 && title.StartsWith(prefix, StringComparison.Ordinal) && title.Length > prefix.Length)
        {
            title = title[prefix.Length..].Trim();
        }
        if (title.Length > 0) return title;
        if (name.Length > 0) return name;
        return menu.Id;
    }
}
