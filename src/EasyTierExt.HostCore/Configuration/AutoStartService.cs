using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>
/// 登录后自动启动：
/// Windows 用计划任务（HighestAvailable，requireAdministrator 的程序登录后静默启动、不弹 UAC）；
/// Linux 用 XDG Autostart 的 .desktop 文件（见 <see cref="LinuxAutoStart"/>）；
/// macOS 用用户级 LaunchAgent（见 <see cref="MacAutoStart"/>）。
/// </summary>
public static class AutoStartService
{
    public const string TaskName = "EasyTierWithExtension_AutoStart";
    public const string AutoStartArg = "--autostart";

    /// <summary>Linux 自启文件名（位于 $XDG_CONFIG_HOME/autostart）。</summary>
    public const string DesktopEntryFileName = LinuxAutoStart.DesktopEntryFileName;

    /// <summary>macOS LaunchAgent 的 Label（文件位于 ~/Library/LaunchAgents/&lt;Label&gt;.plist）。</summary>
    public const string LaunchAgentLabel = MacAutoStart.Label;

    public static string BuildTaskXml(string exePath, string userId)
    {
        var workingDir = Path.GetDirectoryName(exePath) ?? string.Empty;
        var escapedExe = SecurityElement.Escape(exePath);
        var escapedDir = SecurityElement.Escape(workingDir);
        var escapedUser = SecurityElement.Escape(userId);

        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{escapedUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{escapedExe}</Command>
      <Arguments>{AutoStartArg}</Arguments>
      <WorkingDirectory>{escapedDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
    }

    /// <summary>Linux：XDG 自启 .desktop 文件内容（纯函数）。</summary>
    public static string BuildDesktopEntry(string exePath) => LinuxAutoStart.BuildDesktopEntry(exePath);

    /// <summary>macOS：LaunchAgent plist 内容（纯函数）。</summary>
    public static string BuildLaunchAgentPlist(string exePath) => MacAutoStart.BuildLaunchAgentPlist(exePath);

    /// <summary>当前平台的自启项是否已启用（Linux / macOS 还要求指向当前可执行文件）。</summary>
    public static bool IsEnabled()
    {
        if (OperatingSystem.IsWindows())
        {
            var (exitCode, _, _) = RunSchtasks(["/Query", "/TN", TaskName]);
            return exitCode == 0;
        }
        return IsEnabledFor(HostOsInfo.Current, ResolveExecutablePath(null));
    }

    public static void SetEnabled(bool enabled, string? exePath = null)
    {
        if (OperatingSystem.IsWindows())
        {
            SetWindowsTaskEnabled(enabled, exePath);
            return;
        }
        SetEnabledFor(HostOsInfo.Current, enabled, ResolveExecutablePath(exePath));
    }

    /// <summary>
    /// Linux / macOS：自启文件是否存在、未被禁用且指向 <paramref name="exePath"/>。
    /// <paramref name="directory"/> 覆盖自启目录（Linux 为 autostart 目录，macOS 为 LaunchAgents 目录），供测试使用。
    /// </summary>
    public static bool IsEnabledFor(HostOs os, string exePath, string? directory = null) => os switch
    {
        HostOs.Linux => LinuxAutoStart.IsEnabled(exePath, directory),
        HostOs.MacOS => MacAutoStart.IsEnabled(exePath, directory),
        _ => throw new PlatformNotSupportedException(Tr("Windows 的开机自启使用计划任务，请调用 IsEnabled()。", "Start at login on Windows uses a scheduled task. Call IsEnabled()."))
    };

    /// <summary>Linux / macOS：写入或删除自启文件；<paramref name="directory"/> 同 <see cref="IsEnabledFor"/>。</summary>
    public static void SetEnabledFor(HostOs os, bool enabled, string exePath, string? directory = null)
    {
        switch (os)
        {
            case HostOs.Linux:
                if (enabled) LinuxAutoStart.Enable(exePath, directory);
                else LinuxAutoStart.Disable(directory);
                break;
            case HostOs.MacOS:
                if (enabled) MacAutoStart.Enable(exePath, directory);
                else MacAutoStart.Disable(directory);
                break;
            default:
                throw new PlatformNotSupportedException(Tr("Windows 的开机自启使用计划任务，请调用 SetEnabled()。", "Start at login on Windows uses a scheduled task. Call SetEnabled()."));
        }
    }

    private static string ResolveExecutablePath(string? exePath) =>
        exePath
        ?? Environment.ProcessPath
        ?? Path.Combine(AppContext.BaseDirectory, PlatformInfo.ClientExecutableName);

    [SupportedOSPlatform("windows")]
    private static void SetWindowsTaskEnabled(bool enabled, string? exePath)
    {
        if (enabled)
        {
            var resolvedExe = ResolveExecutablePath(exePath);
            var userId = WindowsIdentity.GetCurrent().Name;
            var xml = BuildTaskXml(resolvedExe, userId);

            var tempXmlPath = Path.Combine(Path.GetTempPath(), $"easytier_autostart_{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);
                var (exitCode, stdout, stderr) = RunSchtasks(["/Create", "/TN", TaskName, "/XML", tempXmlPath, "/F"]);
                if (exitCode != 0)
                {
                    var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    throw new InvalidOperationException(Tr($"创建开机自启计划任务失败 (Exit={exitCode}): {detail.Trim()}", $"Failed to create the start-at-login scheduled task (Exit={exitCode}): {detail.Trim()}"));
                }
            }
            finally
            {
                try { if (File.Exists(tempXmlPath)) File.Delete(tempXmlPath); } catch { }
            }
        }
        else if (IsEnabled())
        {
            var (exitCode, stdout, stderr) = RunSchtasks(["/Delete", "/TN", TaskName, "/F"]);
            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                throw new InvalidOperationException(Tr($"删除开机自启计划任务失败 (Exit={exitCode}): {detail.Trim()}", $"Failed to delete the start-at-login scheduled task (Exit={exitCode}): {detail.Trim()}"));
            }
        }
    }

    internal static (int ExitCode, string StdOut, string StdErr) RunSchtasks(string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Tr("无法启动 schtasks.exe", "Can't start schtasks.exe"));
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        return (proc.ExitCode, stdout, stderr);
    }
}
