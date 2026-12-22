using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// 操作系统种类。按平台分支的纯函数显式接收该参数，便于在 Windows 上测试三个平台的行为；
/// 运行时取 <see cref="HostOsInfo.Current"/>。
/// </summary>
public enum HostOs
{
    Windows,
    Linux,
    MacOS
}

public static class HostOsInfo
{
    /// <summary>当前进程所在的操作系统（Windows / Linux 以外一律按 macOS 处理）。</summary>
    public static HostOs Current { get; } =
        OperatingSystem.IsWindows() ? HostOs.Windows
        : OperatingSystem.IsLinux() ? HostOs.Linux
        : HostOs.MacOS;

    /// <summary>由平台标识（win-x64 / win-arm64 / linux-x64 / linux-arm64 / osx-x64 / osx-arm64）得到操作系统种类。</summary>
    public static HostOs FromRid(string rid)
    {
        ArgumentNullException.ThrowIfNull(rid);
        var r = rid.Trim();
        if (PluginPlatforms.IsWindowsRid(r))
        {
            return HostOs.Windows;
        }
        if (r.StartsWith("osx", StringComparison.OrdinalIgnoreCase) || r.StartsWith("macos", StringComparison.OrdinalIgnoreCase))
        {
            return HostOs.MacOS;
        }
        if (r.StartsWith("linux", StringComparison.OrdinalIgnoreCase))
        {
            return HostOs.Linux;
        }
        throw new ArgumentException(Tr($"无法识别的平台标识：{rid}", $"Unknown platform identifier: {rid}"), nameof(rid));
    }
}
