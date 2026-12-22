using EasyTierExt.Contracts.Models;

namespace EasyTierExt.HostCore.Platform;

/// <summary>Linux / macOS 的用户目录约定（XDG Base Directory、~/Library）。规则与插件共用，见 <see cref="AppDataPaths"/>。</summary>
public static class UserDirectories
{
    /// <summary>当前用户主目录：优先 $HOME，其次系统记录的用户目录。</summary>
    public static string GetHomeDirectory() => AppDataPaths.GetHomeDirectory();

    /// <summary>
    /// XDG 配置目录：$XDG_CONFIG_HOME 为绝对路径时使用它，否则（未设置、为空或相对路径，按 XDG 规范视为无效）为 ~/.config。
    /// </summary>
    public static string ResolveXdgConfigHome(string? xdgConfigHome, string homeDirectory) =>
        AppDataPaths.ResolveXdgConfigHome(xdgConfigHome, homeDirectory);

    public static string GetXdgConfigHome() =>
        ResolveXdgConfigHome(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"), GetHomeDirectory());

    /// <summary>macOS：~/Library/Application Support。</summary>
    public static string GetMacApplicationSupport(string homeDirectory) => AppDataPaths.GetMacApplicationSupport(homeDirectory);

    /// <summary>macOS：~/Library/LaunchAgents。</summary>
    public static string GetMacLaunchAgents(string homeDirectory) =>
        Path.Combine(homeDirectory, "Library", "LaunchAgents");
}
