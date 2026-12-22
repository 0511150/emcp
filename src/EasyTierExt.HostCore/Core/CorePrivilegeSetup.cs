using System.Diagnostics;
using System.Net.Sockets;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

// ---------------- Linux：一次性 setcap ----------------

public enum LinuxSetcapAction
{
    /// <summary>不需要（root，或核心已带文件能力）。</summary>
    NotNeeded,

    /// <summary>用户关闭了“免重复授权”。</summary>
    Disabled,

    /// <summary>缺少 setcap 或 pkexec。</summary>
    MissingTools,

    /// <summary>核心所在文件系统以 nosuid 挂载：文件能力不生效。</summary>
    NosuidMount,

    /// <summary>可以执行 setcap。</summary>
    Grant
}

public sealed record LinuxSetcapDecision(LinuxSetcapAction Action, string Message);

/// <summary>Linux 上对核心执行 setcap 所需环境的探测结果。</summary>
public sealed record LinuxCoreProbe(bool IsRoot, bool HasCapability, string? SetcapPath, string? PkexecPath, bool IsNosuid)
{
    /// <summary>探测当前系统。setcap 只在系统固定目录查找（以 root 执行，绝不取用户可控的 PATH）。</summary>
    public static LinuxCoreProbe Detect(string coreExePath) => new(
        IsRoot: PlatformInfo.IsPrivilegedProcess,
        HasCapability: OperatingSystem.IsLinux() && CoreNative.HasFileCapabilities(coreExePath),
        SetcapPath: CoreHelperLaunchers.FindExecutable("setcap", LinuxCorePrivilege.SetcapLocations, string.Empty),
        PkexecPath: CoreHelperLaunchers.FindExecutable("pkexec", PkexecCoreHelperLauncher.KnownLocations),
        IsNosuid: OperatingSystem.IsLinux() && CoreNative.IsOnNosuidMount(coreExePath));
}

public static class LinuxCorePrivilege
{
    public const string Capabilities = "cap_net_admin,cap_net_raw+ep";

    /// <summary>setcap 的系统固定位置（以 root 执行，不查 PATH）。</summary>
    public static readonly IReadOnlyList<string> SetcapLocations = ["/usr/sbin/setcap", "/sbin/setcap", "/usr/bin/setcap", "/bin/setcap"];

    /// <summary>是否应当对核心执行 setcap（纯函数）。</summary>
    public static LinuxSetcapDecision Decide(bool isRoot, bool hasCap, string? setcapPath, string? pkexecPath, bool isNosuid, bool persistentEnabled)
    {
        if (isRoot)
        {
            return new(LinuxSetcapAction.NotNeeded, Tr("已是 root，无需授予文件能力。", "Already running as root. No file capabilities needed."));
        }
        if (hasCap)
        {
            return new(LinuxSetcapAction.NotNeeded, Tr("核心已带 cap_net_admin 文件能力，无需授权。", "The core already has the cap_net_admin file capability. No authorization needed."));
        }
        if (!persistentEnabled)
        {
            return new(LinuxSetcapAction.Disabled, Tr("未启用免重复授权，每次启动将经特权助手授权。", "Remember admin authorization is off. Each start will ask for authorization through the privileged helper."));
        }
        if (setcapPath is null || pkexecPath is null)
        {
            var missing = setcapPath is null ? Tr("setcap（libcap 工具）", "setcap (libcap tools)") : Tr("pkexec（polkit）", "pkexec (polkit)");
            return new(LinuxSetcapAction.MissingTools, Tr($"找不到 {missing}，无法一次性授权，将经特权助手授权。", $"{missing} not found, so one-time authorization isn't possible. Authorization will go through the privileged helper."));
        }
        if (isNosuid)
        {
            return new(LinuxSetcapAction.NosuidMount, Tr("核心所在目录以 nosuid 挂载，文件能力不会生效，将经特权助手授权。可把程序装到普通磁盘位置（如 ~/.local/opt）。",
                "The core's folder is mounted nosuid, so file capabilities won't work. Authorization will go through the privileged helper. You can install the app in a normal disk location (such as ~/.local/opt)."));
        }
        return new(LinuxSetcapAction.Grant, Tr("需要一次性授权核心创建虚拟网卡。", "The core needs one-time authorization to create the virtual network adapter."));
    }

    /// <summary><c>pkexec &lt;setcap&gt; cap_net_admin,cap_net_raw+ep &lt;核心&gt;</c> 的参数（不含 pkexec 本身）。</summary>
    public static IReadOnlyList<string> BuildSetcapArguments(string setcapPath, string coreExePath) => [setcapPath, Capabilities, coreExePath];

    /// <summary><c>pkexec &lt;setcap&gt; -r &lt;核心&gt;</c> 的参数。</summary>
    public static IReadOnlyList<string> BuildSetcapRemoveArguments(string setcapPath, string coreExePath) => [setcapPath, "-r", coreExePath];

    /// <summary>探测环境后按 <see cref="Decide"/> 的结果授权；成功后核心带文件能力，之后的启动不再弹窗（直到核心被更新替换）。</summary>
    public static Task<CorePrivilegeSetupResult> TryGrantCoreCapabilityAsync(string coreExePath, CancellationToken ct = default) =>
        TryGrantCoreCapabilityAsync(coreExePath, LinuxCoreProbe.Detect(coreExePath), persistentEnabled: true,
            CoreHelperLaunchers.RunLauncherAsync, () => OperatingSystem.IsLinux() && CoreNative.HasFileCapabilities(coreExePath), ct);

    /// <summary>同上，环境探测、进程运行与授权后复查均可注入（测试用）。</summary>
    public static async Task<CorePrivilegeSetupResult> TryGrantCoreCapabilityAsync(string coreExePath, LinuxCoreProbe probe, bool persistentEnabled,
        Func<ProcessStartInfo, CancellationToken, Task<CoreHelperLaunchResult>> runner, Func<bool> hasCapabilityNow, CancellationToken ct)
    {
        var decision = Decide(probe.IsRoot, probe.HasCapability, probe.SetcapPath, probe.PkexecPath, probe.IsNosuid, persistentEnabled);
        if (decision.Action == LinuxSetcapAction.NotNeeded)
        {
            return new CorePrivilegeSetupResult(true, decision.Message);
        }
        if (decision.Action != LinuxSetcapAction.Grant)
        {
            return new CorePrivilegeSetupResult(false, decision.Message);
        }
        if (!File.Exists(coreExePath))
        {
            return new CorePrivilegeSetupResult(false, Tr($"找不到核心程序：{coreExePath}", $"Core program not found: {coreExePath}"));
        }
        if (CoreHelperValidation.IsLink(new FileInfo(coreExePath)))
        {
            // setcap 会跟随符号链接，可能把能力授给链接指向的其他程序
            return new CorePrivilegeSetupResult(false, Tr("核心程序是符号链接，拒绝对其执行 setcap。", "The core program is a symbolic link, so setcap won't be run on it."));
        }

        var psi = new ProcessStartInfo { FileName = probe.PkexecPath! };
        foreach (var arg in BuildSetcapArguments(probe.SetcapPath!, coreExePath))
        {
            psi.ArgumentList.Add(arg);
        }
        CoreHelperLaunchResult result;
        try
        {
            result = await runner(psi, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CorePrivilegeSetupResult(false, Tr($"无法启动 pkexec：{ex.Message}", $"Can't start pkexec: {ex.Message}"));
        }

        if (result.ExitCode == PkexecCoreHelperLauncher.ExitDismissed)
        {
            return new CorePrivilegeSetupResult(false, Tr("已取消管理员授权，未授予文件能力。", "Admin authorization was canceled. File capabilities were not granted."));
        }
        if (result.ExitCode != 0)
        {
            return new CorePrivilegeSetupResult(false, CoreHelperLaunchers.AppendDetail(Tr($"setcap 授权失败（pkexec 返回 {result.ExitCode}）。", $"setcap authorization failed (pkexec returned {result.ExitCode})."), result.ErrorOutput));
        }
        return hasCapabilityNow()
            ? new CorePrivilegeSetupResult(true, Tr("已授予核心网络管理文件能力，之后启动不再询问管理员密码（更新客户端后会再询问一次）。", "The core now has the network admin file capability. You won't be asked for the admin password on start (you'll be asked once more after an app update)."))
            : new CorePrivilegeSetupResult(false, Tr("setcap 已执行但文件能力没有生效（文件系统可能不支持扩展属性），将经特权助手授权。", "setcap ran but the file capability didn't take effect (the file system may not support extended attributes). Authorization will go through the privileged helper."));
    }

    /// <summary>撤销文件能力：<c>pkexec setcap -r &lt;核心&gt;</c>。</summary>
    public static async Task<CorePrivilegeSetupResult> RevokeCoreCapabilityAsync(string coreExePath, CancellationToken ct = default,
        Func<ProcessStartInfo, CancellationToken, Task<CoreHelperLaunchResult>>? runner = null)
    {
        var setcap = CoreHelperLaunchers.FindExecutable("setcap", SetcapLocations, string.Empty);
        var pkexec = CoreHelperLaunchers.FindExecutable("pkexec", PkexecCoreHelperLauncher.KnownLocations);
        if (setcap is null || pkexec is null)
        {
            return new CorePrivilegeSetupResult(false, Tr("找不到 setcap 或 pkexec，请手动执行：sudo setcap -r ", "setcap or pkexec not found. Run this manually: sudo setcap -r ") + CoreHelperLaunchers.ShellQuote(coreExePath));
        }
        var psi = new ProcessStartInfo { FileName = pkexec };
        foreach (var arg in BuildSetcapRemoveArguments(setcap, coreExePath))
        {
            psi.ArgumentList.Add(arg);
        }
        try
        {
            var result = await (runner ?? CoreHelperLaunchers.RunLauncherAsync)(psi, ct).ConfigureAwait(false);
            return result.ExitCode == 0
                ? new CorePrivilegeSetupResult(true, Tr("已撤销核心的文件能力，之后启动将经特权助手授权。", "The core's file capability was removed. Future starts will ask for authorization through the privileged helper."))
                : new CorePrivilegeSetupResult(false, CoreHelperLaunchers.AppendDetail(Tr($"撤销失败（pkexec 返回 {result.ExitCode}）。", $"Removal failed (pkexec returned {result.ExitCode})."), result.ErrorOutput));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CorePrivilegeSetupResult(false, Tr($"撤销失败：{ex.Message}", $"Removal failed: {ex.Message}"));
        }
    }
}

// ---------------- macOS：常驻助手探测与决策 ----------------

public enum MacDaemonState
{
    NotInstalled,

    /// <summary>已安装（有 plist）但连接不上，或 socket 存在却无应答。</summary>
    Unreachable,

    /// <summary>已安装且版本与客户端一致。</summary>
    Ready,

    VersionMismatch
}

public enum MacDaemonAction
{
    /// <summary>什么也不做（继续用一次性助手）。</summary>
    None,

    /// <summary>直接使用已安装的常驻助手。</summary>
    UseExisting,

    Install,

    /// <summary>版本不符或失效：重新安装（同样是一次授权）。</summary>
    Reinstall
}

public sealed record DaemonProbeResult(MacDaemonState State, string? InstalledVersion);

public static class MacDaemonPlan
{
    /// <summary>
    /// 启动时对常驻助手该做什么（纯函数）。root 运行时不需要；已就绪就直接用（即使用户关了开关也不静默卸载）；
    /// 开关打开且（未安装 / 版本不符 / 失效）时安装 / 重装，前提是有 osascript 且能找到可复制的程序目录。
    /// </summary>
    public static MacDaemonAction Decide(bool isRoot, bool persistentEnabled, MacDaemonState state, bool osascriptExists, bool canInstallFromHere)
    {
        if (isRoot)
        {
            return MacDaemonAction.None;
        }
        if (state == MacDaemonState.Ready)
        {
            return MacDaemonAction.UseExisting;
        }
        if (!persistentEnabled || !osascriptExists || !canInstallFromHere)
        {
            return MacDaemonAction.None;
        }
        return state == MacDaemonState.NotInstalled ? MacDaemonAction.Install : MacDaemonAction.Reinstall;
    }

    /// <summary>由是否有 plist、是否连上、版本是否一致得出状态（纯函数）。</summary>
    public static MacDaemonState Classify(bool plistExists, bool socketExists, string? reportedVersion, string expectedVersion)
    {
        if (reportedVersion is not null)
        {
            return CoreDaemonVersion.IsSame(reportedVersion, expectedVersion) ? MacDaemonState.Ready : MacDaemonState.VersionMismatch;
        }
        return plistExists || socketExists ? MacDaemonState.Unreachable : MacDaemonState.NotInstalled;
    }
}

/// <summary>主程序侧对常驻助手的一次性探测（连接 + daemon.hello）。</summary>
public static class CoreDaemonClient
{
    /// <summary>连接 <paramref name="socketPath"/> 并取得守护进程版本；连不上或无应答返回 null。</summary>
    public static async Task<string?> TryGetVersionAsync(string socketPath, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!File.Exists(socketPath))
        {
            return null;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            await using var connection = new JsonRpcPipeConnection(stream);
            connection.Start((_, _) => throw new InvalidOperationException("不支持的请求"), (_, _) => Task.CompletedTask);
            var hello = await connection.SendRequestAsync<DaemonHelloResult>(CoreHelperProtocol.DaemonHello, null, cts.Token).ConfigureAwait(false);
            return hello?.Ok == true ? hello.Version : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

// ---------------- 对 App 的门面 ----------------

/// <summary>启动时的提权准备结果。</summary>
/// <param name="Mode">准备之后核心的启动方式（Local：直接 / 已授权；Daemon：常驻助手；Helper：仍需经一次性助手，授权在 PrepareCoreHostAsync 时弹出）。</param>
/// <param name="PromptedUser">本次是否弹出过管理员授权。</param>
/// <param name="PersistentInstalled">“免重复授权”是否已生效（Linux 核心带文件能力 / macOS 常驻助手已就绪）。</param>
/// <param name="Message">中文说明，可写入日志或界面。</param>
public sealed record CorePrivilegePrepareResult(CoreLaunchMode Mode, bool PromptedUser, bool PersistentInstalled, string Message);

/// <summary>
/// 启动时的提权准备与“免重复授权”管理：
/// Linux 对核心做一次性 setcap；macOS 安装常驻特权助手（LaunchDaemon）。
/// 推荐调用顺序：<see cref="PrepareAtStartupAsync"/> → 创建 <see cref="EasyTierManager"/> → <see cref="EasyTierManager.PrepareCoreHostAsync"/>。
/// </summary>
public static class CorePrivilegeSetup
{
    /// <summary>常驻助手握手版本：与客户端版本一致才复用，否则重装。</summary>
    public static string CurrentAppVersion => ClientUpdateService.GetCurrentVersion();

    /// <summary>当前平台是否支持“免重复授权”（Linux / macOS）。</summary>
    public static bool IsPersistentSupported => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    /// <summary>“免重复授权”当前是否已生效：Linux 核心带文件能力；macOS 已安装常驻助手（有 LaunchDaemon plist）。</summary>
    public static bool IsPersistentInstalled(string coreDirectory)
    {
        if (OperatingSystem.IsLinux())
        {
            return CoreNative.HasFileCapabilities(Path.Combine(coreDirectory, PlatformInfo.CoreExeName));
        }
        return OperatingSystem.IsMacOS() && MacDaemonInstaller.IsInstalled();
    }

    /// <summary>撤销“免重复授权”（会弹出一次管理员授权）：Linux <c>pkexec setcap -r</c>；macOS bootout 并删除安装文件。</summary>
    public static async Task<CorePrivilegeSetupResult> UninstallPersistentAsync(string coreDirectory, CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux())
        {
            return await LinuxCorePrivilege.RevokeCoreCapabilityAsync(Path.Combine(coreDirectory, PlatformInfo.CoreExeName), ct).ConfigureAwait(false);
        }
        if (OperatingSystem.IsMacOS())
        {
            return await MacDaemonInstaller.UninstallDetailedAsync(ct).ConfigureAwait(false);
        }
        return new CorePrivilegeSetupResult(true, Tr("当前平台无需撤销。", "Nothing to remove on this platform."));
    }

    /// <summary>
    /// 启动时调用（在创建 <see cref="EasyTierManager"/> 之前）。Windows、root、环境变量强制 local / helper 时不做任何事。
    /// Linux 且 <paramref name="persistentEnabled"/>：核心缺文件能力时 pkexec setcap 一次；macOS 且 <paramref name="persistentEnabled"/>：
    /// 常驻助手缺失 / 版本不符时安装（一次授权）。用户拒绝或失败时不抛异常，结果里说明原因，之后按原有方式（一次性助手）启动。
    /// </summary>
    public static async Task<CorePrivilegePrepareResult> PrepareAtStartupAsync(bool persistentEnabled, string coreDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(coreDirectory);
        var coreExePath = Path.Combine(coreDirectory, PlatformInfo.CoreExeName);
        var modeOverride = Environment.GetEnvironmentVariable(CoreProcessHosts.ModeEnvironmentVariable);
        var prompted = false;
        var message = string.Empty;

        if (OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(modeOverride) && !PlatformInfo.IsPrivilegedProcess)
        {
            var probe = LinuxCoreProbe.Detect(coreExePath);
            var decision = LinuxCorePrivilege.Decide(probe.IsRoot, probe.HasCapability, probe.SetcapPath, probe.PkexecPath, probe.IsNosuid, persistentEnabled);
            message = decision.Message;
            if (decision.Action == LinuxSetcapAction.Grant)
            {
                prompted = true;
                message = (await LinuxCorePrivilege.TryGrantCoreCapabilityAsync(coreExePath, ct).ConfigureAwait(false)).Message;
            }
        }
        else if (OperatingSystem.IsMacOS() && string.IsNullOrWhiteSpace(modeOverride) && !PlatformInfo.IsPrivilegedProcess)
        {
            (prompted, message) = await PrepareMacAsync(persistentEnabled, ct).ConfigureAwait(false);
        }

        var mode = DetectCurrentMode(coreExePath);
        var persistentNow = mode.Mode != CoreLaunchMode.Helper && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !PlatformInfo.IsPrivilegedProcess;
        if (message.Length == 0)
        {
            message = mode.Description;
        }
        return new CorePrivilegePrepareResult(mode.Mode, prompted, persistentNow, message);
    }

    /// <summary>按当前真实环境得出启动方式（与 <see cref="CoreProcessHosts.CreateForCurrentPlatform"/> 一致）。</summary>
    public static CoreLaunchDecision DetectCurrentMode(string coreExePath)
    {
        var daemonSocket = OperatingSystem.IsMacOS() ? CoreDaemonPaths.GetSocketPath(CoreNative.GetUid()) : null;
        return CoreProcessHosts.Decide(
            OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), PlatformInfo.IsPrivilegedProcess,
            () => OperatingSystem.IsLinux() && CoreNative.HasFileCapabilities(coreExePath),
            Environment.GetEnvironmentVariable(CoreProcessHosts.ModeEnvironmentVariable),
            () => daemonSocket is not null && File.Exists(daemonSocket));
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task<(bool Prompted, string Message)> PrepareMacAsync(bool persistentEnabled, CancellationToken ct)
    {
        var uid = CoreNative.GetUid();
        var socketPath = CoreDaemonPaths.GetSocketPath(uid);
        var version = CurrentAppVersion;

        async Task<DaemonProbeResult> ProbeAsync()
        {
            var reported = await CoreDaemonClient.TryGetVersionAsync(socketPath, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            return new DaemonProbeResult(
                MacDaemonPlan.Classify(MacDaemonInstaller.IsInstalled(), File.Exists(socketPath), reported, version), reported);
        }

        var probe = await ProbeAsync().ConfigureAwait(false);
        var sourceDirectory = MacDaemonInstaller.ResolveSourceDirectory(Environment.ProcessPath);
        // 本进程已经是安装目录里的副本时不能“自己覆盖自己”
        var canInstall = sourceDirectory is not null &&
                         !CoreHelperValidation.PathEquals(CoreHelperValidation.NormalizeDirectory(sourceDirectory), CoreDaemonPaths.InstallDirectory);
        var action = MacDaemonPlan.Decide(false, persistentEnabled, probe.State, File.Exists(CoreHelperLaunchers.OsascriptPath), canInstall);

        switch (action)
        {
            case MacDaemonAction.UseExisting:
                return (false, Tr("已使用常驻特权助手，无需授权。", "Using the persistent privileged helper. No authorization needed."));
            case MacDaemonAction.None:
                return (false, persistentEnabled
                    ? Tr("无法安装常驻特权助手（需要从 .app 包里的 EasyTierClient 运行），将经特权助手授权。", "Can't install the persistent privileged helper (the app must run as EasyTierClient inside the .app bundle). Authorization will go through the privileged helper.")
                    : Tr("未启用免重复授权，将经特权助手授权。", "Remember admin authorization is off. Authorization will go through the privileged helper."));
        }

        var install = await MacDaemonInstaller.InstallAsync(sourceDirectory!, uid, version, ct).ConfigureAwait(false);
        if (!install.Success)
        {
            return (true, install.Message + Tr(" 将经特权助手授权。", " Authorization will go through the privileged helper."));
        }
        // launchd 拉起守护进程需要片刻：等待 socket 出现且握手版本一致
        for (int i = 0; i < 20; i++)
        {
            probe = await ProbeAsync().ConfigureAwait(false);
            if (probe.State == MacDaemonState.Ready)
            {
                return (true, install.Message);
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return (true, Tr("常驻特权助手已安装但暂时连不上（可查看 " + CoreDaemonPaths.LogPath + "），将经特权助手授权。",
            "The persistent privileged helper is installed but can't be reached yet (see " + CoreDaemonPaths.LogPath + "). Authorization will go through the privileged helper."));
    }
}
