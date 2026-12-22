using System.Security;
using System.Xml;
using System.Xml.Linq;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// macOS 登录自启：用户级 LaunchAgent（<c>~/Library/LaunchAgents/com.easytier.withextension.autostart.plist</c>），
/// 登录时由 launchd 以 RunAtLoad 启动一次。
/// </summary>
public static class MacAutoStart
{
    public const string Label = "com.easytier.withextension.autostart";
    public const string PlistFileName = Label + ".plist";

    public static string GetDefaultDirectory() => UserDirectories.GetMacLaunchAgents(UserDirectories.GetHomeDirectory());

    public static string GetPlistPath(string? launchAgentsDirectory = null) =>
        Path.Combine(launchAgentsDirectory ?? GetDefaultDirectory(), PlistFileName);

    /// <summary>
    /// 生成 LaunchAgent plist：ProgramArguments = [可执行文件, --autostart]，RunAtLoad，交互式进程。
    /// AbandonProcessGroup：主程序退出时 launchd 默认结束同一进程组的其余进程，
    /// 会把自动更新脚本（等待主程序退出后替换 .app 并重启）一起结束，因此关闭该行为；子进程由主程序自行托管。
    /// </summary>
    public static string BuildLaunchAgentPlist(string exePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(exePath);
        var exe = SecurityElement.Escape(exePath);
        var arg = SecurityElement.Escape(Configuration.AutoStartService.AutoStartArg);
        var label = SecurityElement.Escape(Label);
        var workingDir = LinuxAutoStart.GetDirectoryName(exePath);
        var workingDirXml = workingDir.Length > 0
            ? $"\n  <key>WorkingDirectory</key>\n  <string>{SecurityElement.Escape(workingDir)}</string>\n"
            : "\n";

        return $"""
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>{label}</string>
  <key>ProgramArguments</key>
  <array>
    <string>{exe}</string>
    <string>{arg}</string>
  </array>
  <key>RunAtLoad</key>
  <true/>
  <key>ProcessType</key>
  <string>Interactive</string>
  <key>AbandonProcessGroup</key>
  <true/>
  <key>LimitLoadToSessionType</key>
  <string>Aqua</string>{workingDirXml}</dict>
</plist>

""".ReplaceLineEndings("\n");
    }

    /// <summary>读取 plist 顶层 dict 中 ProgramArguments 的各项；不是有效 plist 时返回 null。</summary>
    public static IReadOnlyList<string>? ReadProgramArguments(string plistXml, out bool disabled)
    {
        disabled = false;
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(plistXml), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        var dict = doc.Root?.Element("dict");
        if (dict is null)
        {
            return null;
        }

        IReadOnlyList<string>? args = null;
        var children = dict.Elements().ToList();
        for (int i = 0; i + 1 < children.Count; i++)
        {
            if (children[i].Name != "key")
            {
                continue;
            }
            var value = children[i + 1];
            switch (children[i].Value)
            {
                case "ProgramArguments" when value.Name == "array":
                    args = [.. value.Elements("string").Select(e => e.Value)];
                    break;
                case "Program" when value.Name == "string" && args is null:
                    args = [value.Value];
                    break;
                case "Disabled":
                    disabled = value.Name == "true";
                    break;
            }
        }
        return args;
    }

    /// <summary>plist 存在、未禁用，且启动的程序是 <paramref name="exePath"/>。</summary>
    public static bool IsEnabled(string exePath, string? launchAgentsDirectory = null)
    {
        var path = GetPlistPath(launchAgentsDirectory);
        string content;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            content = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var args = ReadProgramArguments(content, out bool disabled);
        return !disabled && args is { Count: > 0 } && string.Equals(args[0], exePath, StringComparison.Ordinal);
    }

    public static void Enable(string exePath, string? launchAgentsDirectory = null)
    {
        var path = GetPlistPath(launchAgentsDirectory);
        try
        {
            // launchd 拒绝组 / 其他用户可写的 plist：固定为 0644
            AtomicFile.WriteAllText(path, BuildLaunchAgentPlist(exePath),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Tr($"写入登录启动项失败（{path}）：{ex.Message}", $"Failed to write the login item ({path}): {ex.Message}"), ex);
        }
    }

    /// <summary>
    /// 删除 plist。不调用 launchctl bootout：本次登录由 launchd 启动的主程序正是该任务的进程，卸载任务会把它一并结束。
    /// </summary>
    public static void Disable(string? launchAgentsDirectory = null)
    {
        var path = GetPlistPath(launchAgentsDirectory);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Tr($"删除登录启动项失败（{path}）：{ex.Message}", $"Failed to delete the login item ({path}): {ex.Message}"), ex);
        }
    }
}
