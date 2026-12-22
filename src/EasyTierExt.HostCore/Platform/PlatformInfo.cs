using EasyTierExt.Contracts.Models;

namespace EasyTierExt.HostCore.Platform;

/// <summary>当前运行平台的常量与文件命名约定。</summary>
public static class PlatformInfo
{
    public const string ClientExecutableBaseName = "EasyTierClient";

    /// <summary>当前平台标识：win-x64 / win-arm64 / linux-x64 / linux-arm64 / osx-x64 / osx-arm64（按进程架构，Windows on ARM 上的 x64 仿真进程为 win-x64）。</summary>
    public static string Rid => PluginPlatforms.CurrentRid;

    /// <summary>
    /// 客户端更新包按优先级可选的平台。一般只有 <see cref="Rid"/>；Windows on ARM 上以 x64 仿真运行的客户端
    /// （例如从只有 x64 版的 1.x 升级上来）先取 win-arm64 包，更新后换成原生 ARM64 版，Release 没有 ARM64 包时仍取 win-x64 包。
    /// </summary>
    public static IReadOnlyList<string> ClientUpdateRids { get; } =
        ComputeClientUpdateRids(Rid, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);

    /// <summary><see cref="ClientUpdateRids"/> 的纯函数版本：<paramref name="processRid"/> 为进程平台，<paramref name="osArchitecture"/> 为操作系统架构。</summary>
    public static IReadOnlyList<string> ComputeClientUpdateRids(string processRid, System.Runtime.InteropServices.Architecture osArchitecture)
    {
        ArgumentNullException.ThrowIfNull(processRid);
        var rid = processRid.Trim();
        return osArchitecture == System.Runtime.InteropServices.Architecture.Arm64 &&
               string.Equals(rid, PluginPlatforms.WinX64, StringComparison.OrdinalIgnoreCase)
            ? [PluginPlatforms.WinArm64, PluginPlatforms.WinX64]
            : [rid];
    }

    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool IsLinux => OperatingSystem.IsLinux();
    public static bool IsMacOS => OperatingSystem.IsMacOS();

    /// <summary>可执行文件后缀：Windows 为 .exe，其余为空。</summary>
    public static string ExecutableSuffix => IsWindows ? ".exe" : string.Empty;

    public static string CoreExeName => "easytier-core" + ExecutableSuffix;
    public static string CliExeName => "easytier-cli" + ExecutableSuffix;
    public static string ClientExecutableName => ClientExecutableBaseName + ExecutableSuffix;

    /// <summary>当前进程是否具备管理员 / root 权限。</summary>
    public static bool IsPrivilegedProcess => Environment.IsPrivilegedProcess;

    /// <summary>非 Windows 平台给文件补上可执行位（解压的 zip 不带 Unix 权限）；Windows 上无操作。</summary>
    public static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return;
        }
        var mode = File.GetUnixFileMode(path);
        var wanted = mode
            | UnixFileMode.UserRead | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        if (wanted != mode)
        {
            File.SetUnixFileMode(path, wanted);
        }
    }

    /// <summary>
    /// macOS：程序位于 <c>X.app/Contents/MacOS/</c> 时返回 <c>X.app</c> 的完整路径，否则返回 null。
    /// </summary>
    public static string? GetMacAppBundleRoot(string baseDirectory)
    {
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        var macOsDir = new DirectoryInfo(dir);
        if (!string.Equals(macOsDir.Name, "MacOS", StringComparison.Ordinal))
        {
            return null;
        }
        var contents = macOsDir.Parent;
        if (contents is null || !string.Equals(contents.Name, "Contents", StringComparison.Ordinal))
        {
            return null;
        }
        var bundle = contents.Parent;
        if (bundle is null || !bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return bundle.FullName;
    }
}
