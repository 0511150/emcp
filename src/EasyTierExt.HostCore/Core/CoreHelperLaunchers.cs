using System.Diagnostics;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>要以管理员权限启动的助手命令：可执行文件、参数（含 --core-helper）与核心路径（用于错误提示）。</summary>
public sealed record CoreHelperLaunchInfo(string ExecutablePath, IReadOnlyList<string> Arguments, string CoreExePath);

/// <summary>提权启动器（pkexec / osascript）进程的结束结果。</summary>
public sealed record CoreHelperLaunchResult(int ExitCode, string ErrorOutput);

/// <summary>以管理员权限启动特权助手。</summary>
public interface ICoreHelperLauncher
{
    /// <summary>显示在启动方式说明中，例如 pkexec。</summary>
    string Name { get; }

    /// <summary>
    /// 为 true 时启动器在助手启动后即退出（osascript 把助手放到后台），退出码 0 表示仍应等待助手连接；
    /// 为 false 时启动器与助手同生命周期（pkexec 直接 exec 助手），在助手连接前退出即为失败。
    /// </summary>
    bool HelperOutlivesLauncher { get; }

    /// <summary>
    /// 启动提权流程。返回的任务在启动器进程结束时完成；<paramref name="ct"/> 取消时结束启动器并抛出 <see cref="OperationCanceledException"/>。
    /// 无法启动启动器时抛出含中文说明的异常。
    /// </summary>
    Task<CoreHelperLaunchResult> LaunchAsync(CoreHelperLaunchInfo info, CancellationToken ct);

    /// <summary>启动器在助手连接前失败时给用户看的说明。</summary>
    string DescribeFailure(CoreHelperLaunchResult result);
}

public static class CoreHelperLaunchers
{
    public const string PkexecName = "pkexec";
    public const string OsascriptName = "osascript";
    public const string OsascriptPath = "/usr/bin/osascript";
    public static string MacPrompt => Tr("EasyTier with Extension 需要管理员权限来创建虚拟网卡", "EasyTier with Extension needs admin rights to create the virtual network adapter");
    public static string UserCanceledMessage => Tr("已取消管理员授权，网络未启动。", "Admin authorization was canceled. The network was not started.");

    /// <summary>Linux（及其他 Unix）用 pkexec，macOS 用 osascript。</summary>
    public static ICoreHelperLauncher CreateForCurrentPlatform() =>
        OperatingSystem.IsMacOS() ? new OsascriptCoreHelperLauncher() : new PkexecCoreHelperLauncher();

    /// <summary>
    /// 计算助手的启动命令：通常为主程序自身（<paramref name="processPath"/>）；
    /// 以 <c>dotnet xxx.dll</c> 方式运行时把入口程序集路径放在参数最前面。
    /// </summary>
    public static (string ExecutablePath, IReadOnlyList<string> Arguments) ResolveHelperCommand(
        string processPath, string? entryAssemblyPath, IReadOnlyList<string> helperArguments)
    {
        var args = new List<string>();
        var name = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(entryAssemblyPath) &&
            entryAssemblyPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            args.Add(Path.GetFullPath(entryAssemblyPath));
        }
        args.AddRange(helperArguments);
        return (processPath, args);
    }

    /// <summary>POSIX shell 单引号转义：<c>a'b</c> → <c>'a'\''b'</c>。</summary>
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>AppleScript 字符串字面量（含两侧双引号），转义反斜杠与双引号。</summary>
    public static string AppleScriptQuote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// macOS 以 root 运行助手时使用的环境：<c>/usr/bin/env -i</c> 清空调用方的环境变量（DYLD_*、DOTNET_* 等不会进入 root 进程），
    /// 只保留 do shell script 默认的 PATH。
    /// </summary>
    public const string MacCleanEnvironmentPrefix = "/usr/bin/env -i PATH=/usr/bin:/bin:/usr/sbin:/sbin";

    /// <summary>macOS 以 root 执行的 shell 命令：清空环境后在后台运行助手并丢弃输出，使 do shell script 立即返回。</summary>
    public static string BuildMacShellCommand(CoreHelperLaunchInfo info)
    {
        var sb = new StringBuilder(MacCleanEnvironmentPrefix).Append(' ').Append(ShellQuote(info.ExecutablePath));
        foreach (var arg in info.Arguments)
        {
            sb.Append(' ').Append(ShellQuote(arg));
        }
        sb.Append(" >/dev/null 2>&1 &");
        return sb.ToString();
    }

    /// <summary><c>osascript -e</c> 的脚本：<c>do shell script "…" with administrator privileges with prompt "…"</c>。</summary>
    public static string BuildAppleScript(CoreHelperLaunchInfo info) =>
        $"do shell script {AppleScriptQuote(BuildMacShellCommand(info))} with administrator privileges with prompt {AppleScriptQuote(MacPrompt)}";

    /// <summary>
    /// 查找可执行文件：先按顺序检查 <paramref name="knownLocations"/>（系统固定位置），都不存在时才查 PATH。
    /// 提权程序（pkexec）不能优先取 PATH：同一用户的程序可以在 ~/.local/bin 等排在前面的目录放一个假的 pkexec 骗取管理员密码。
    /// </summary>
    public static string? FindExecutable(string name, IEnumerable<string> knownLocations) =>
        FindExecutable(name, knownLocations, Environment.GetEnvironmentVariable("PATH"));

    /// <summary>同上，PATH 显式传入（测试用）。</summary>
    public static string? FindExecutable(string name, IEnumerable<string> knownLocations, string? pathVariable)
    {
        var candidates = new List<string>(knownLocations);
        foreach (var dir in (pathVariable ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Path.IsPathFullyQualified(dir))
            {
                candidates.Add(Path.Combine(dir, name));
            }
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    internal static string NoPkexecMessage(string coreExePath) =>
        Tr("找不到 pkexec，无法以管理员权限启动 EasyTier 核心。可以安装 polkit（提供 pkexec）、以 sudo 运行本程序，" +
           $"或执行 sudo setcap cap_net_admin,cap_net_raw+ep {ShellQuote(coreExePath)} 后重启本程序。",
           "pkexec not found, so the EasyTier core can't be started with admin rights. Install polkit (provides pkexec), run this app with sudo, " +
           $"or run sudo setcap cap_net_admin,cap_net_raw+ep {ShellQuote(coreExePath)} and restart this app.");

    /// <summary>运行启动器进程，收集 stderr 末尾若干行；取消时结束启动器。</summary>
    internal static async Task<CoreHelperLaunchResult> RunLauncherAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Tr($"无法启动 {psi.FileName}", $"Can't start {psi.FileName}"));
        var errorLines = new Queue<string>();
        var errTask = CollectAsync(proc.StandardError, errorLines);
        var outTask = DrainAsync(proc.StandardOutput);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                // pkexec 授权后会 exec 为 root 助手，此时无权结束它；助手会在连接断开后自行退出
                proc.Kill();
            }
            catch
            {
            }
            throw;
        }
        try
        {
            await Task.WhenAll(errTask, outTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
        string errorText;
        lock (errorLines)
        {
            errorText = string.Join('\n', errorLines);
        }
        return new CoreHelperLaunchResult(proc.ExitCode, errorText);
    }

    private static async Task CollectAsync(StreamReader reader, Queue<string> lines)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Trim().Length == 0)
                {
                    continue;
                }
                lock (lines)
                {
                    lines.Enqueue(line.Trim());
                    while (lines.Count > 20)
                    {
                        lines.Dequeue();
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is not null)
            {
            }
        }
        catch
        {
        }
    }

    internal static string AppendDetail(string message, string detail)
    {
        detail = detail.Trim();
        if (detail.Length == 0)
        {
            return message;
        }
        if (detail.Length > 600)
        {
            detail = detail[^600..];
        }
        return $"{message}\n{detail}";
    }
}

/// <summary>Linux：<c>pkexec &lt;主程序&gt; --core-helper ...</c>。pkexec 授权后 exec 为助手，两者同生命周期。</summary>
public sealed class PkexecCoreHelperLauncher : ICoreHelperLauncher
{
    /// <summary>polkit：用户在授权对话框中取消。</summary>
    public const int ExitDismissed = 126;

    /// <summary>polkit：未获授权或没有认证代理。</summary>
    public const int ExitNotAuthorized = 127;

    /// <summary>pkexec 的系统固定位置，优先于 PATH（/run/wrappers/bin 为 NixOS 的 setuid 包装）。</summary>
    public static readonly IReadOnlyList<string> KnownLocations = ["/usr/bin/pkexec", "/bin/pkexec", "/usr/sbin/pkexec", "/run/wrappers/bin/pkexec", "/usr/local/bin/pkexec"];

    public string Name => CoreHelperLaunchers.PkexecName;
    public bool HelperOutlivesLauncher => false;

    public Task<CoreHelperLaunchResult> LaunchAsync(CoreHelperLaunchInfo info, CancellationToken ct)
    {
        var pkexec = CoreHelperLaunchers.FindExecutable("pkexec", KnownLocations)
            ?? throw new InvalidOperationException(CoreHelperLaunchers.NoPkexecMessage(info.CoreExePath));
        var psi = new ProcessStartInfo { FileName = pkexec };
        psi.ArgumentList.Add(info.ExecutablePath);
        foreach (var arg in info.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }
        return CoreHelperLaunchers.RunLauncherAsync(psi, ct);
    }

    public string DescribeFailure(CoreHelperLaunchResult result)
    {
        if (result.ExitCode == ExitDismissed)
        {
            return CoreHelperLaunchers.UserCanceledMessage;
        }
        if (result.ExitCode == ExitNotAuthorized)
        {
            if (result.ErrorOutput.Contains("authentication agent", StringComparison.OrdinalIgnoreCase))
            {
                return CoreHelperLaunchers.AppendDetail(
                    Tr("未找到 polkit 认证代理，无法弹出管理员授权对话框。请在桌面会话中运行本程序，或改用 sudo 运行。",
                        "No polkit authentication agent found, so the admin authorization dialog can't be shown. Run this app in a desktop session, or run it with sudo."),
                    result.ErrorOutput);
            }
            return CoreHelperLaunchers.AppendDetail(Tr("未获得管理员授权（pkexec 返回 127），网络未启动。", "Admin authorization was not granted (pkexec returned 127). The network was not started."), result.ErrorOutput);
        }
        if (result.ExitCode == 0)
        {
            return CoreHelperLaunchers.AppendDetail(Tr("特权助手未连接到主程序就已退出。", "The privileged helper exited before connecting to the app."), result.ErrorOutput);
        }
        return CoreHelperLaunchers.AppendDetail(Tr($"特权助手启动失败（pkexec 返回 {result.ExitCode}）。", $"The privileged helper failed to start (pkexec returned {result.ExitCode})."), result.ErrorOutput);
    }
}

/// <summary>
/// macOS：<c>/usr/bin/osascript -e 'do shell script "&lt;命令&gt; &gt;/dev/null 2&gt;&amp;1 &amp;" with administrator privileges with prompt "…"'</c>。
/// 授权后助手在后台运行，osascript 随即退出。
/// </summary>
public sealed class OsascriptCoreHelperLauncher : ICoreHelperLauncher
{
    public string Name => CoreHelperLaunchers.OsascriptName;
    public bool HelperOutlivesLauncher => true;

    public Task<CoreHelperLaunchResult> LaunchAsync(CoreHelperLaunchInfo info, CancellationToken ct)
    {
        if (!File.Exists(CoreHelperLaunchers.OsascriptPath))
        {
            throw new InvalidOperationException(Tr($"找不到 {CoreHelperLaunchers.OsascriptPath}，无法以管理员权限启动 EasyTier 核心。", $"{CoreHelperLaunchers.OsascriptPath} not found, so the EasyTier core can't be started with admin rights."));
        }
        var psi = new ProcessStartInfo { FileName = CoreHelperLaunchers.OsascriptPath };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(CoreHelperLaunchers.BuildAppleScript(info));
        return CoreHelperLaunchers.RunLauncherAsync(psi, ct);
    }

    public string DescribeFailure(CoreHelperLaunchResult result)
    {
        if (result.ErrorOutput.Contains("(-128)", StringComparison.Ordinal) ||
            result.ErrorOutput.Contains("User canceled", StringComparison.OrdinalIgnoreCase))
        {
            return CoreHelperLaunchers.UserCanceledMessage;
        }
        return CoreHelperLaunchers.AppendDetail(Tr($"获取管理员权限失败（osascript 返回 {result.ExitCode}）。", $"Failed to get admin rights (osascript returned {result.ExitCode})."), result.ErrorOutput);
    }
}
