using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>Windows 启动时如何取得管理员权限（<see cref="ElevatedLaunchService.Decide"/> 的结果）。</summary>
public enum StartupElevation
{
    /// <summary>已经是管理员：照常启动。</summary>
    Continue,

    /// <summary>经“免 UAC 启动”计划任务以最高权限重新启动本程序（不弹 UAC），当前进程退出。</summary>
    RunTask,

    /// <summary>以 runas 重新启动本程序（弹一次 UAC），当前进程退出。</summary>
    RunAs,

    /// <summary>已经提权重启过一次仍不是管理员（例如普通用户的计划任务拿不到管理员令牌）：提示后退出，避免反复重启。</summary>
    Fail
}

/// <summary>
/// Windows 提权：程序清单为 asInvoker，启动后立即（界面初始化之前）取得管理员权限。
/// 第一次以 runas 弹一次 UAC；以管理员身份运行后登记一个按需运行、最高权限的计划任务 <see cref="TaskName"/>，
/// 之后普通启动直接经计划任务重启为管理员，不再弹 UAC（设置里可关闭，关闭时删除该任务）。
/// 计划任务只能运行登记时的这个程序路径；程序换了位置时重新弹一次 UAC 并更新任务。
/// </summary>
public static class ElevatedLaunchService
{
    public const string TaskName = "EasyTierWithExtension_Launch";

    /// <summary>经计划任务或 runas 重启时附加的参数：带着它仍不是管理员时不再重启（<see cref="StartupElevation.Fail"/>）。</summary>
    public const string ElevatedLaunchArg = "--elevated-launch";

    public const string NeedAdminMessage =
        "EasyTier with Extension 需要管理员权限才能创建虚拟网卡与启动组网核心。\n请在弹出的“用户账户控制”窗口中选择“是”，或右键程序选择“以管理员身份运行”。";

    /// <summary>
    /// 启动时的提权决定（纯函数）。<paramref name="otherArgs"/> 为除 <see cref="ElevatedLaunchArg"/> 外的其他参数：
    /// 计划任务不能传参数，带其他参数时用 runas。
    /// </summary>
    public static StartupElevation Decide(bool isElevated, bool relaunched, bool hasOtherArgs, bool taskMatchesThisExe)
    {
        if (isElevated) return StartupElevation.Continue;
        if (relaunched) return StartupElevation.Fail;
        return taskMatchesThisExe && !hasOtherArgs ? StartupElevation.RunTask : StartupElevation.RunAs;
    }

    [SupportedOSPlatform("windows")]
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>“免 UAC 启动”计划任务：没有触发器（只按需运行）、最高权限、交互式令牌。</summary>
    public static string BuildTaskXml(string exePath, string userId)
    {
        var workingDir = Path.GetDirectoryName(exePath) ?? string.Empty;
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>EasyTier with Extension：以管理员身份启动，不弹出 UAC（可在程序设置中关闭）</Description>
  </RegistrationInfo>
  <Principals>
    <Principal id="Author">
      <UserId>{SecurityElement.Escape(userId)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{SecurityElement.Escape(exePath)}</Command>
      <Arguments>{ElevatedLaunchArg}</Arguments>
      <WorkingDirectory>{SecurityElement.Escape(workingDir)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
    }

    /// <summary>从 <c>schtasks /Query /XML</c> 的输出中取出要运行的程序路径；没有时返回 null（纯函数）。</summary>
    public static string? ParseTaskCommand(string? taskXml)
    {
        if (string.IsNullOrWhiteSpace(taskXml)) return null;
        var m = Regex.Match(taskXml, @"<Command>\s*(.*?)\s*</Command>", RegexOptions.Singleline);
        if (!m.Success) return null;
        string cmd = WebUnescape(m.Groups[1].Value).Trim().Trim('"');
        return cmd.Length == 0 ? null : cmd;
    }

    /// <summary>计划任务登记的程序是否就是 <paramref name="exePath"/>（忽略大小写与相对写法）。</summary>
    public static bool CommandMatches(string? taskCommand, string exePath)
    {
        if (string.IsNullOrWhiteSpace(taskCommand)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(taskCommand), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    public static bool TaskMatches(string exePath)
    {
        var (exit, stdout, _) = AutoStartService.RunSchtasks(["/Query", "/TN", TaskName, "/XML"]);
        return exit == 0 && CommandMatches(ParseTaskCommand(stdout), exePath);
    }

    [SupportedOSPlatform("windows")]
    public static bool TaskExists() => AutoStartService.RunSchtasks(["/Query", "/TN", TaskName]).ExitCode == 0;

    /// <summary>运行“免 UAC 启动”计划任务；成功返回 true。</summary>
    [SupportedOSPlatform("windows")]
    public static bool TryRunTask() => AutoStartService.RunSchtasks(["/Run", "/TN", TaskName]).ExitCode == 0;

    /// <summary>（需要管理员）登记或更新计划任务，使其指向 <paramref name="exePath"/>；已经一致时不做任何事。</summary>
    [SupportedOSPlatform("windows")]
    public static void EnsureTask(string exePath)
    {
        if (TaskMatches(exePath)) return;
        var userId = WindowsIdentity.GetCurrent().Name;
        var xmlPath = Path.Combine(Path.GetTempPath(), $"easytier_launch_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xmlPath, BuildTaskXml(exePath, userId), Encoding.Unicode);
            var (exit, stdout, stderr) = AutoStartService.RunSchtasks(["/Create", "/TN", TaskName, "/XML", xmlPath, "/F"]);
            if (exit != 0)
            {
                throw new InvalidOperationException(Tr($"登记免 UAC 启动计划任务失败 (Exit={exit}): {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}", $"Failed to register the no-UAC launch scheduled task (Exit={exit}): {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}"));
            }
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { }
        }
    }

    /// <summary>（需要管理员）删除计划任务；不存在时不做任何事。</summary>
    [SupportedOSPlatform("windows")]
    public static void RemoveTask()
    {
        if (!TaskExists()) return;
        var (exit, stdout, stderr) = AutoStartService.RunSchtasks(["/Delete", "/TN", TaskName, "/F"]);
        if (exit != 0)
        {
            throw new InvalidOperationException(Tr($"删除免 UAC 启动计划任务失败 (Exit={exit}): {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}", $"Failed to delete the no-UAC launch scheduled task (Exit={exit}): {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}"));
        }
    }

    /// <summary>以 runas 重新启动（弹 UAC）；用户取消或启动失败返回 false。</summary>
    [SupportedOSPlatform("windows")]
    public static bool RelaunchElevated(string exePath, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(ElevatedLaunchArg);
        try
        {
            using var proc = Process.Start(psi);
            return proc is not null;
        }
        catch (Win32Exception)
        {
            // ERROR_CANCELLED：用户在 UAC 窗口选了“否”
            return false;
        }
    }

    private static string WebUnescape(string s) =>
        s.Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
}
