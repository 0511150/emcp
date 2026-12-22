namespace EasyTierExt.Contracts.Models;

/// <summary>
/// 主程序与插件共用的数据目录规则（宿主与插件各自计算，必须一致）。
/// 主程序数据目录按平台：Windows <c>%AppData%\Easytier_With_Extension</c>；
/// Linux <c>$XDG_CONFIG_HOME/Easytier_With_Extension</c>（未设置、为空或不是绝对路径时为 <c>~/.config</c>）；
/// macOS <c>~/Library/Application Support/Easytier_With_Extension</c>。
/// 插件数据目录为 <c>&lt;主程序数据目录&gt;/plugins_data/&lt;pluginId&gt;</c>，宿主启动插件时以 <c>--data-dir</c> 传入。
/// 计算写成显式传入平台（RID）与环境值的纯函数，便于在任意系统上测试。
/// </summary>
public static class AppDataPaths
{
    /// <summary>数据目录名（三个平台相同）。</summary>
    public const string AppFolderName = "Easytier_With_Extension";

    /// <summary>插件数据目录的父目录名。</summary>
    public const string PluginsDataFolderName = "plugins_data";

    /// <summary>当前用户主目录：优先 $HOME，其次系统记录的用户目录。</summary>
    public static string GetHomeDirectory()
    {
        var home = Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrWhiteSpace(home) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : home;
    }

    /// <summary>
    /// XDG 配置目录：$XDG_CONFIG_HOME 为绝对路径时使用它，否则（未设置、为空或相对路径，按 XDG 规范视为无效）为 ~/.config。
    /// </summary>
    public static string ResolveXdgConfigHome(string? xdgConfigHome, string homeDirectory)
    {
        var xdg = xdgConfigHome?.Trim();
        return !string.IsNullOrEmpty(xdg) && (xdg.StartsWith('/') || Path.IsPathFullyQualified(xdg))
            ? xdg
            : Path.Combine(homeDirectory, ".config");
    }

    /// <summary>macOS：~/Library/Application Support。</summary>
    public static string GetMacApplicationSupport(string homeDirectory) =>
        Path.Combine(homeDirectory, "Library", "Application Support");

    /// <summary>按平台（RID）计算主程序数据目录。</summary>
    public static string ResolveRoot(string rid, string? windowsAppData, string? xdgConfigHome, string homeDirectory)
    {
        ArgumentNullException.ThrowIfNull(rid);
        string parent;
        if (PluginPlatforms.IsWindowsRid(rid))
        {
            parent = windowsAppData ?? string.Empty;
        }
        else if (rid.StartsWith("osx", StringComparison.OrdinalIgnoreCase))
        {
            parent = GetMacApplicationSupport(homeDirectory);
        }
        else
        {
            parent = ResolveXdgConfigHome(xdgConfigHome, homeDirectory);
        }
        return Path.Combine(parent, AppFolderName);
    }

    /// <summary>当前平台的主程序数据目录。</summary>
    public static string GetDefaultRoot() => ResolveRoot(
        PluginPlatforms.CurrentRid,
        OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) : null,
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
        GetHomeDirectory());

    /// <summary>主程序数据目录下某个插件的数据目录。</summary>
    public static string PluginDataDirectory(string root, string pluginId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(pluginId);
        return Path.Combine(root, PluginsDataFolderName, pluginId);
    }

    /// <summary>按平台（RID）计算插件数据目录（插件单独调试运行、未收到 <c>--data-dir</c> 时使用）。</summary>
    public static string ResolvePluginDataDirectory(string pluginId, string rid, string? windowsAppData, string? xdgConfigHome, string homeDirectory) =>
        PluginDataDirectory(ResolveRoot(rid, windowsAppData, xdgConfigHome, homeDirectory), pluginId);
}
