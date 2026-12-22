using System.Diagnostics;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Mcp;

/// <summary>
/// 启动子进程：按 PATH（Windows 加 PATHEXT）解析命令，参数数组直接传给程序、不经 shell；
/// Windows 上的 .cmd / .bat（npx、npm 等）经 <c>cmd.exe /d /s /c</c> 运行（与 CC Switch 相同）。
/// 从桌面启动时 PATH 往往缺少常用目录（Homebrew、~/.local/bin、bun、cargo 等），查找时一并搜索，并补进子进程的 PATH。
/// </summary>
public static class ProcessLauncher
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>常见的工具目录（不存在的忽略）。</summary>
    public static IReadOnlyList<string> ExtraSearchDirectories()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            dirs.AddRange([Path.Combine(appData, "npm"), Path.Combine(pf, "nodejs"), Path.Combine(home, ".bun", "bin"),
                Path.Combine(home, ".cargo", "bin"), Path.Combine(home, ".local", "bin"), Path.Combine(local, "Microsoft", "WinGet", "Links"),
                Path.Combine(home, "scoop", "shims"), Path.Combine(home, ".dotnet", "tools")]);
        }
        else
        {
            dirs.AddRange(["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin", "/snap/bin", Path.Combine(home, ".local", "bin"),
                Path.Combine(home, ".bun", "bin"), Path.Combine(home, ".cargo", "bin"), Path.Combine(home, ".npm-global", "bin"),
                Path.Combine(home, ".volta", "bin"), Path.Combine(home, ".dotnet", "tools")]);
        }
        return dirs.Where(Directory.Exists).ToList();
    }

    /// <summary>PATH 中的目录加上 <see cref="ExtraSearchDirectories"/>（去重，保持顺序）。</summary>
    public static List<string> SearchDirectories(string? path = null)
    {
        path ??= Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var d in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Concat(ExtraSearchDirectories()))
        {
            var dir = d.Trim('"');
            if (dir.Length > 0 && seen.Add(dir)) list.Add(dir);
        }
        return list;
    }

    /// <summary>解析命令为完整路径；找不到时返回 null。</summary>
    public static string? Resolve(string command, string? cwd = null)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.Trim().Trim('"');
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [];

        IEnumerable<string> Candidates(string basePath)
        {
            if (!OperatingSystem.IsWindows())
            {
                yield return basePath;
                yield break;
            }
            if (Path.HasExtension(basePath)) yield return basePath;
            foreach (var e in exts) yield return basePath + e.ToLowerInvariant();
        }

        bool hasDir = command.Contains('/') || (OperatingSystem.IsWindows() && command.Contains('\\'));
        if (Path.IsPathRooted(command) || hasDir)
        {
            var full = Path.IsPathRooted(command) ? command : Path.GetFullPath(command, cwd ?? Environment.CurrentDirectory);
            return Candidates(full).FirstOrDefault(IsExecutableFile);
        }
        foreach (var dir in SearchDirectories())
        {
            foreach (var candidate in Candidates(Path.Combine(dir, command)))
            {
                if (IsExecutableFile(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 生成启动信息（重定向三个标准流、无窗口、UTF-8）。命令找不到时抛出 <see cref="FileNotFoundException"/>。
    /// </summary>
    public static ProcessStartInfo Create(string command, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, string? cwd)
    {
        var workDir = !string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd) ? cwd : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var resolved = Resolve(command, workDir) ?? throw new FileNotFoundException(Tr($"找不到命令 {command}", $"Command not found: {command}"));
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            StandardInputEncoding = Utf8NoBom,
            WorkingDirectory = workDir
        };
        string ext = Path.GetExtension(resolved).ToLowerInvariant();
        if (OperatingSystem.IsWindows() && ext is ".cmd" or ".bat")
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comspec ? comspec : "cmd.exe";
            var line = new StringBuilder();
            line.Append(QuoteForCmd(resolved));
            foreach (var a in args) line.Append(' ').Append(QuoteForCmd(a));
            psi.Arguments = "/d /s /c \"" + line + "\"";
        }
        else
        {
            psi.FileName = resolved;
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        // 子进程的 PATH 补上常用目录（npx 等需要再找 node）
        psi.Environment["PATH"] = string.Join(Path.PathSeparator, SearchDirectories(psi.Environment.TryGetValue("PATH", out var p) ? p : null));
        if (env is not null)
        {
            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        }
        return psi;
    }

    /// <summary>cmd 命令行中的一个参数：含空格或特殊字符时加双引号，内部双引号按 MSVCRT 规则转义。</summary>
    public static string QuoteForCmd(string arg)
    {
        if (arg.Length > 0 && arg.All(c => !char.IsWhiteSpace(c) && c is not ('"' or '&' or '|' or '<' or '>' or '^' or '(' or ')' or '%' or '!' or ',' or ';' or '='))) return arg;
        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                sb.Append('\\', backslashes).Append(c);
            }
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    /// <summary>结束进程及其子进程（忽略错误）。</summary>
    public static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }
}
