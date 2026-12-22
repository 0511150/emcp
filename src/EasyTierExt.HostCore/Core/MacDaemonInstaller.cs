using System.Diagnostics;
using System.Security;
using System.Text;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>常驻助手版本比较与版本不符的异常。</summary>
public static class CoreDaemonVersion
{
    public static bool IsSame(string? installed, string? expected) =>
        string.Equals(installed?.Trim(), expected?.Trim(), StringComparison.Ordinal);
}

public sealed class CoreDaemonVersionMismatchException(string installedVersion, string expectedVersion)
    : InvalidOperationException(Tr($"常驻特权助手版本（{installedVersion}）与客户端（{expectedVersion}）不一致，需要重新安装。",
        $"The persistent privileged helper version ({installedVersion}) doesn't match the app ({expectedVersion}). It needs to be reinstalled."))
{
    public string InstalledVersion { get; } = installedVersion;
    public string ExpectedVersion { get; } = expectedVersion;
}

/// <summary>一次提权设置（setcap / 安装 / 卸载）的结果；<see cref="Message"/> 为中文说明，可直接写入日志或界面。</summary>
public sealed record CorePrivilegeSetupResult(bool Success, string Message);

/// <summary>
/// macOS 常驻特权助手（LaunchDaemon）的安装 / 卸载。脚本与 plist 都由纯函数生成，经 osascript
/// <c>do shell script … with administrator privileges</c> 以 root 执行（一次管理员授权）。
/// 安全约束：守护进程只执行 root 专属目录 <see cref="CoreDaemonPaths.InstallDirectory"/> 里的副本（含核心），
/// 安装时复制整个程序目录、改属主为 root:wheel、去掉组 / 其他用户写权限并删除所有符号链接。
/// </summary>
public static class MacDaemonInstaller
{
    public static string AdminPrompt => Tr("EasyTier with Extension 需要安装常驻的管理员助手（之后启动不再询问密码）", "EasyTier with Extension needs to install a persistent admin helper (you won't be asked for the password on later starts)");

    /// <summary>生成 LaunchDaemon plist（单行 XML，参数做 XML 转义）。</summary>
    public static string BuildPlist(string executablePath, uint uid, string version)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.Append("<plist version=\"1.0\"><dict>");
        sb.Append("<key>Label</key><string>").Append(SecurityElement.Escape(CoreDaemonPaths.Label)).Append("</string>");
        sb.Append("<key>ProgramArguments</key><array>");
        foreach (var arg in CoreDaemonArguments.BuildProgramArguments(executablePath, uid, version))
        {
            sb.Append("<string>").Append(SecurityElement.Escape(arg)).Append("</string>");
        }
        sb.Append("</array>");
        sb.Append("<key>RunAtLoad</key><true/>");
        sb.Append("<key>KeepAlive</key><true/>");
        // 守护进程退出（重装、停止服务）时 launchd 默认结束同一进程组的全部进程：核心以分离方式运行，必须保留
        sb.Append("<key>AbandonProcessGroup</key><true/>");
        sb.Append("<key>StandardErrorPath</key><string>").Append(SecurityElement.Escape(CoreDaemonPaths.LogPath)).Append("</string>");
        sb.Append("</dict></plist>");
        return sb.ToString();
    }

    /// <summary>
    /// 以 root 执行的安装脚本（单行，命令用绝对路径，所有路径做单引号转义）：
    /// 卸载旧版 → 复制程序目录到暂存目录 → 删符号链接、清隔离属性 → root:wheel 且去掉 go-w → 校验可执行文件 → 原子换入 →
    /// 写 plist → launchctl bootstrap（失败退回 load -w）。
    /// </summary>
    public static string BuildInstallScript(string sourceDirectory, uint uid, string version)
    {
        var q = (string s) => CoreHelperLaunchers.ShellQuote(s);
        var dest = CoreDaemonPaths.InstallDirectory;
        var stage = dest + ".new";
        var plist = CoreDaemonPaths.PlistPath;
        var installedExe = CoreDaemonPaths.GetInstalledExecutable(stage);
        var installedCore = Path.Combine(stage, "core", PlatformInfo.CoreExeName).Replace('\\', '/');
        var plistXml = BuildPlist(CoreDaemonPaths.GetInstalledExecutable(dest).Replace('\\', '/'), uid, version);

        var steps = new List<string>
        {
            "set -e",
            $"/bin/launchctl bootout system/{CoreDaemonPaths.Label} >/dev/null 2>&1 || /bin/launchctl unload {q(plist)} >/dev/null 2>&1 || true",
            $"/bin/mkdir -p {q(CoreDaemonPaths.HelperToolsRoot)}",
            $"/bin/rm -rf {q(stage)}",
            $"/usr/bin/ditto {q(sourceDirectory)} {q(stage)}",
            $"/usr/bin/find {q(stage)} -type l -exec /bin/rm -f {{}} +",
            $"/usr/bin/xattr -cr {q(stage)} >/dev/null 2>&1 || true",
            $"/usr/sbin/chown -R root:wheel {q(stage)}",
            $"/bin/chmod -R go-w {q(stage)}",
            $"/bin/chmod 755 {q(stage)}",
            $"[ -f {q(installedExe.Replace('\\', '/'))} ] && [ -x {q(installedExe.Replace('\\', '/'))} ] && [ -f {q(installedCore)} ] && [ -x {q(installedCore)} ] || {{ echo '{Tr("程序目录缺少 EasyTierClient 或 core/easytier-core", "The app folder is missing EasyTierClient or core/easytier-core")}' >&2; exit 1; }}",
            $"/bin/rm -rf {q(dest)}",
            $"/bin/mv {q(stage)} {q(dest)}",
            $"/usr/bin/printf '%s\\n' {q(plistXml)} > {q(plist)}",
            $"/usr/sbin/chown root:wheel {q(plist)}",
            $"/bin/chmod 644 {q(plist)}",
            $"/bin/launchctl bootstrap system {q(plist)} || /bin/launchctl load -w {q(plist)}"
        };
        return string.Join("; ", steps);
    }

    /// <summary>以 root 执行的卸载脚本：bootout（失败退回 unload）、删除 plist、安装目录、socket 目录与日志。</summary>
    public static string BuildUninstallScript()
    {
        var q = (string s) => CoreHelperLaunchers.ShellQuote(s);
        return string.Join("; ",
        [
            $"/bin/launchctl bootout system/{CoreDaemonPaths.Label} >/dev/null 2>&1 || /bin/launchctl unload -w {q(CoreDaemonPaths.PlistPath)} >/dev/null 2>&1 || true",
            $"/bin/rm -f {q(CoreDaemonPaths.PlistPath)}",
            $"/bin/rm -rf {q(CoreDaemonPaths.InstallDirectory)}",
            $"/bin/rm -rf {q(CoreDaemonPaths.SocketDirectory)}",
            $"/bin/rm -f {q(CoreDaemonPaths.LogPath)}"
        ]);
    }

    /// <summary><c>osascript -e</c> 的脚本：以管理员权限执行 <paramref name="shellScript"/>。</summary>
    public static string BuildAdminAppleScript(string shellScript, string? prompt = null) =>
        $"do shell script {CoreHelperLaunchers.AppleScriptQuote(shellScript)} with administrator privileges with prompt {CoreHelperLaunchers.AppleScriptQuote(prompt ?? AdminPrompt)}";

    /// <summary>
    /// 要复制进安装目录的程序目录：主程序必须是名为 EasyTierClient 的可执行文件（不是 <c>dotnet xxx.dll</c>），
    /// 且同目录下有 core/easytier-core；否则返回 null（不能安装常驻助手）。
    /// </summary>
    public static string? ResolveSourceDirectory(string? processPath, Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrEmpty(processPath))
        {
            return null;
        }
        fileExists ??= File.Exists;
        if (!string.Equals(Path.GetFileNameWithoutExtension(processPath), PlatformInfo.ClientExecutableBaseName, StringComparison.Ordinal))
        {
            return null;
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(processPath));
        return dir is not null && fileExists(Path.Combine(dir, "core", PlatformInfo.CoreExeName)) ? dir : null;
    }

    public static bool IsInstalled(Func<string, bool>? fileExists = null) => (fileExists ?? File.Exists)(CoreDaemonPaths.PlistPath);

    /// <summary>安装（或升级）常驻助手：一次管理员授权。</summary>
    public static Task<CorePrivilegeSetupResult> InstallAsync(string sourceDirectory, uint uid, string version, CancellationToken ct = default,
        Func<ProcessStartInfo, CancellationToken, Task<CoreHelperLaunchResult>>? runner = null) =>
        RunAdminScriptAsync(BuildInstallScript(sourceDirectory, uid, version),
            Tr("已安装常驻特权助手，之后启动不再询问管理员密码。", "The persistent privileged helper is installed. You won't be asked for the admin password on later starts."),
            "安装常驻特权助手", "install", ct, runner);

    /// <summary>卸载常驻助手：一次管理员授权。</summary>
    public static Task<CorePrivilegeSetupResult> UninstallDetailedAsync(CancellationToken ct = default,
        Func<ProcessStartInfo, CancellationToken, Task<CoreHelperLaunchResult>>? runner = null) =>
        RunAdminScriptAsync(BuildUninstallScript(), Tr("已卸载常驻特权助手。", "The persistent privileged helper is uninstalled."), "卸载常驻特权助手", "uninstall", ct, runner);

    /// <summary>卸载常驻助手；成功返回 true（供界面开关调用）。</summary>
    public static async Task<bool> UninstallMacDaemonAsync(CancellationToken ct = default) =>
        (await UninstallDetailedAsync(ct).ConfigureAwait(false)).Success;

    private static async Task<CorePrivilegeSetupResult> RunAdminScriptAsync(string shellScript, string successMessage, string what, string verbEn,
        CancellationToken ct, Func<ProcessStartInfo, CancellationToken, Task<CoreHelperLaunchResult>>? runner)
    {
        runner ??= CoreHelperLaunchers.RunLauncherAsync;
        var psi = new ProcessStartInfo { FileName = CoreHelperLaunchers.OsascriptPath };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(BuildAdminAppleScript(shellScript));
        try
        {
            var result = await runner(psi, ct).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                return new CorePrivilegeSetupResult(true, successMessage);
            }
            if (result.ErrorOutput.Contains("(-128)", StringComparison.Ordinal) ||
                result.ErrorOutput.Contains("User canceled", StringComparison.OrdinalIgnoreCase))
            {
                return new CorePrivilegeSetupResult(false, Tr($"已取消管理员授权，未{what}。", $"Admin authorization was canceled. The persistent privileged helper was not {verbEn}ed."));
            }
            return new CorePrivilegeSetupResult(false, CoreHelperLaunchers.AppendDetail(Tr($"{what}失败（osascript 返回 {result.ExitCode}）。", $"Failed to {verbEn} the persistent privileged helper (osascript returned {result.ExitCode})."), result.ErrorOutput));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CorePrivilegeSetupResult(false, Tr($"{what}失败：{ex.Message}", $"Failed to {verbEn} the persistent privileged helper: {ex.Message}"));
        }
    }
}
