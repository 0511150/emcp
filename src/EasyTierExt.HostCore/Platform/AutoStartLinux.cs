using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// Linux 登录自启：XDG Autostart 规范的 .desktop 文件
/// （<c>$XDG_CONFIG_HOME/autostart/easytier-with-extension.desktop</c>，缺省 <c>~/.config/autostart</c>）。
/// GNOME、KDE、Xfce 等桌面环境在用户登录后启动其中的程序。
/// </summary>
public static class LinuxAutoStart
{
    public const string DesktopEntryFileName = "easytier-with-extension.desktop";
    public const string ApplicationName = "EasyTier with Extension";
    private const string DesktopEntryGroup = "[Desktop Entry]";

    /// <summary>Exec 参数中需要整体加双引号的保留字符（Desktop Entry 规范 “The Exec key”）。</summary>
    private static readonly char[] ReservedExecChars =
        [' ', '\t', '\n', '\r', '"', '\'', '\\', '>', '<', '~', '|', '&', ';', '$', '*', '?', '#', '(', ')', '`'];

    public static string GetDefaultDirectory() => Path.Combine(UserDirectories.GetXdgConfigHome(), "autostart");

    public static string GetEntryPath(string? autostartDirectory = null) =>
        Path.Combine(autostartDirectory ?? GetDefaultDirectory(), DesktopEntryFileName);

    /// <summary>生成自启 .desktop 文件内容（Exec 为可执行文件加 --autostart）。</summary>
    public static string BuildDesktopEntry(string exePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(exePath);
        var exec = string.Join(' ', QuoteExecArgument(exePath), QuoteExecArgument(Configuration.AutoStartService.AutoStartArg));
        var workingDir = GetDirectoryName(exePath);

        var sb = new StringBuilder();
        sb.Append(DesktopEntryGroup).Append('\n');
        sb.Append("Type=Application\n");
        sb.Append("Version=1.0\n");
        sb.Append("Name=").Append(ApplicationName).Append('\n');
        sb.Append("Comment=登录后自动启动 ").Append(ApplicationName).Append('\n');
        sb.Append("Exec=").Append(exec).Append('\n');
        if (workingDir.Length > 0)
        {
            sb.Append("Path=").Append(EscapeStringValue(workingDir)).Append('\n');
        }
        sb.Append("Terminal=false\n");
        sb.Append("X-GNOME-Autostart-enabled=true\n");
        return sb.ToString();
    }

    /// <summary>
    /// 按 Desktop Entry 规范转义 Exec 中的一个参数：含保留字符时整体加双引号，引号内的 <c>" ` $ \</c> 前加反斜杠；
    /// 字面 % 写作 %%；最后再按 string 类型值的规则转义反斜杠与控制字符。
    /// </summary>
    public static string QuoteExecArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        string quoted;
        if (argument.Length == 0 || argument.IndexOfAny(ReservedExecChars) >= 0)
        {
            var sb = new StringBuilder(argument.Length + 8).Append('"');
            foreach (var c in argument)
            {
                if (c is '"' or '`' or '$' or '\\')
                {
                    sb.Append('\\');
                }
                sb.Append(c);
            }
            quoted = sb.Append('"').ToString();
        }
        else
        {
            quoted = argument;
        }
        return EscapeStringValue(quoted.Replace("%", "%%", StringComparison.Ordinal));
    }

    /// <summary>Desktop Entry 中 string 类型值的转义：<c>\\ \n \t \r</c>，开头的空格写作 <c>\s</c>。</summary>
    public static string EscapeStringValue(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        for (int i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\t': sb.Append(@"\t"); break;
                case '\r': sb.Append(@"\r"); break;
                case ' ' when i == 0: sb.Append(@"\s"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    public static string UnescapeStringValue(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            var c = value[i];
            char? mapped = c == '\\' && i + 1 < value.Length
                ? value[i + 1] switch
                {
                    's' => ' ',
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    '\\' => '\\',
                    _ => null
                }
                : null;
            if (mapped is { } m)
            {
                sb.Append(m);
                i++;
            }
            else
            {
                // 普通字符，或未定义的转义（原样保留反斜杠）
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>把 Exec 键的原始值拆成参数（与 <see cref="QuoteExecArgument"/> 互逆）。</summary>
    public static IReadOnlyList<string> ParseExec(string rawExecValue)
    {
        var value = UnescapeStringValue(rawExecValue);
        var args = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;
        for (int i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (inQuotes)
            {
                if (c == '\\' && i + 1 < value.Length && value[i + 1] is '"' or '`' or '$' or '\\')
                {
                    current.Append(value[++i]);
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is ' ' or '\t')
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
                hasToken = true;
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }
        if (hasToken)
        {
            args.Add(current.ToString());
        }
        return [.. args.Select(a => a.Replace("%%", "%", StringComparison.Ordinal))];
    }

    /// <summary>读取 [Desktop Entry] 组中的键值（原始值，未做 string 反转义）。</summary>
    public static Dictionary<string, string> ReadDesktopEntryKeys(string content)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        bool inGroup = false;
        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            if (line.StartsWith('['))
            {
                inGroup = line == DesktopEntryGroup;
                continue;
            }
            if (!inGroup)
            {
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            var key = line[..eq].TrimEnd();
            var val = line[(eq + 1)..].TrimStart();
            result.TryAdd(key, val);
        }
        return result;
    }

    /// <summary>自启文件存在、未被桌面环境禁用，且 Exec 指向 <paramref name="exePath"/>。</summary>
    public static bool IsEnabled(string exePath, string? autostartDirectory = null)
    {
        var path = GetEntryPath(autostartDirectory);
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

        var keys = ReadDesktopEntryKeys(content);
        if (keys.TryGetValue("Hidden", out var hidden) && hidden.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (keys.TryGetValue("X-GNOME-Autostart-enabled", out var gnome) && gnome.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!keys.TryGetValue("Exec", out var exec))
        {
            return false;
        }
        var args = ParseExec(exec);
        return args.Count > 0 && string.Equals(args[0], exePath, StringComparison.Ordinal);
    }

    public static void Enable(string exePath, string? autostartDirectory = null)
    {
        var path = GetEntryPath(autostartDirectory);
        try
        {
            AtomicFile.WriteAllText(path, BuildDesktopEntry(exePath),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Tr($"写入开机自启文件失败（{path}）：{ex.Message}", $"Failed to write the start-at-login file ({path}): {ex.Message}"), ex);
        }
    }

    public static void Disable(string? autostartDirectory = null)
    {
        var path = GetEntryPath(autostartDirectory);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Tr($"删除开机自启文件失败（{path}）：{ex.Message}", $"Failed to delete the start-at-login file ({path}): {ex.Message}"), ex);
        }
    }

    /// <summary>按 Unix 路径规则取目录部分（在 Windows 上测试 Linux 路径时同样正确）。</summary>
    internal static string GetDirectoryName(string exePath)
    {
        int slash = exePath.LastIndexOf('/');
        if (slash < 0 && OperatingSystem.IsWindows())
        {
            slash = exePath.LastIndexOf('\\');
        }
        if (slash < 0)
        {
            return string.Empty;
        }
        return slash == 0 ? "/" : exePath[..slash];
    }
}
