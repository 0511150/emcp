using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

public enum CoreLaunchMode
{
    /// <summary>主程序直接启动核心。</summary>
    Local,

    /// <summary>经特权助手（pkexec / osascript 提权一次）启动核心。</summary>
    Helper,

    /// <summary>经 macOS 常驻特权助手（LaunchDaemon）启动核心，无需再次授权。</summary>
    Daemon
}

/// <summary>启动方式的选择结果与说明（说明写入核心日志）。</summary>
public sealed record CoreLaunchDecision(CoreLaunchMode Mode, string Description);

/// <summary>按平台与权限选择 <see cref="ICoreProcessHost"/>。</summary>
public static class CoreProcessHosts
{
    /// <summary>环境变量：<c>local</c> 强制直接启动，<c>helper</c> 强制经特权助手启动（仅 Linux / macOS 生效）。</summary>
    public const string ModeEnvironmentVariable = "EASYTIER_EXT_CORE_MODE";

    public static string DaemonDescription => Tr("常驻特权助手（launchd）", "persistent privileged helper (launchd)");

    /// <summary>
    /// Windows → 直接启动；Unix 且已是 root → 直接启动；Linux 且 easytier-core 带文件能力（security.capability）→ 直接启动；
    /// macOS 且常驻特权助手可用 → 经常驻助手；其余 → 一次性特权助手。可用 <see cref="ModeEnvironmentVariable"/> 覆盖。
    /// </summary>
    public static ICoreProcessHost CreateForCurrentPlatform(string coreDirectory, string dataRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(coreDirectory);
        ArgumentNullException.ThrowIfNull(dataRootDirectory);

        var coreExePath = Path.Combine(coreDirectory, PlatformInfo.CoreExeName);
        var daemonSocket = OperatingSystem.IsMacOS() ? CoreDaemonPaths.GetSocketPath(CoreNative.GetUid()) : null;
        var decision = Decide(
            isWindows: OperatingSystem.IsWindows(),
            isLinux: OperatingSystem.IsLinux(),
            isPrivileged: PlatformInfo.IsPrivilegedProcess,
            coreHasFileCapability: () => OperatingSystem.IsLinux() && CoreNative.HasFileCapabilities(coreExePath),
            modeOverride: Environment.GetEnvironmentVariable(ModeEnvironmentVariable),
            daemonAvailable: () => daemonSocket is not null && File.Exists(daemonSocket));

        return decision.Mode switch
        {
            CoreLaunchMode.Local => new LocalCoreProcessHost(coreDirectory, decision.Description),
            CoreLaunchMode.Daemon => new HelperCoreProcessHost(coreDirectory, dataRootDirectory, CoreHelperLaunchers.CreateForCurrentPlatform(),
                daemonSocketPath: daemonSocket, expectedDaemonVersion: CorePrivilegeSetup.CurrentAppVersion),
            _ => new HelperCoreProcessHost(coreDirectory, dataRootDirectory, CoreHelperLaunchers.CreateForCurrentPlatform())
        };
    }

    /// <summary>选择启动方式（纯函数，平台与权限显式传入）。<paramref name="daemonAvailable"/> 仅 macOS 使用。</summary>
    public static CoreLaunchDecision Decide(bool isWindows, bool isLinux, bool isPrivileged, Func<bool> coreHasFileCapability, string? modeOverride,
        Func<bool>? daemonAvailable = null)
    {
        ArgumentNullException.ThrowIfNull(coreHasFileCapability);
        if (isWindows)
        {
            // Windows 由清单 requireAdministrator 提权，行为与 2.0 之前一致
            return new CoreLaunchDecision(CoreLaunchMode.Local, LocalCoreProcessHost.DefaultDescription);
        }

        var helper = new CoreLaunchDecision(CoreLaunchMode.Helper, HelperDescription(isLinux ? CoreHelperLaunchers.PkexecName : CoreHelperLaunchers.OsascriptName));
        switch (modeOverride?.Trim().ToLowerInvariant())
        {
            case "local":
                return new CoreLaunchDecision(CoreLaunchMode.Local, Tr($"{LocalCoreProcessHost.DefaultDescription}（{ModeEnvironmentVariable}=local）", $"{LocalCoreProcessHost.DefaultDescription} ({ModeEnvironmentVariable}=local)"));
            case "helper":
                return helper;
        }

        if (isPrivileged)
        {
            return new CoreLaunchDecision(CoreLaunchMode.Local, Tr($"{LocalCoreProcessHost.DefaultDescription}（root）", $"{LocalCoreProcessHost.DefaultDescription} (root)"));
        }
        if (isLinux && coreHasFileCapability())
        {
            return new CoreLaunchDecision(CoreLaunchMode.Local, Tr($"{LocalCoreProcessHost.DefaultDescription}（核心带 cap_net_admin 文件能力）", $"{LocalCoreProcessHost.DefaultDescription} (core has the cap_net_admin file capability)"));
        }
        if (!isLinux && daemonAvailable?.Invoke() == true)
        {
            return new CoreLaunchDecision(CoreLaunchMode.Daemon, DaemonDescription);
        }
        return helper;
    }

    internal static string HelperDescription(string launcherName) => Tr($"特权助手（{launcherName}）", $"privileged helper ({launcherName})");
}
