using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 一个分离运行的核心进程的身份：PID + 进程启动时间（防 PID 复用）+ 进程名（不含 .exe）。
/// <see cref="StartTime"/> 是平台相关的不透明值（见 <see cref="CoreProcessInspector.TryGetStartTime"/>），为 0 表示未知。
/// </summary>
public readonly record struct CoreProcessIdentity(int Pid, long StartTime, string ProcessName)
{
    public bool IsKnown => Pid > 0 && StartTime != 0 && !string.IsNullOrEmpty(ProcessName);
}

/// <summary>
/// 查询任意进程（不要求是本进程的子进程）的启动时间与进程名，判断它是否仍是记录中的那个核心。
/// <list type="bullet">
/// <item>Windows：GetProcessTimes 的创建时间（FILETIME，UTC）；进程名取系统进程表里的映像名（创建时确定，程序文件之后被改名也不变）。</item>
/// <item>Linux：/proc/&lt;pid&gt;/stat 第 22 项 starttime（开机后的时钟滴答数，精确且不随 exec 变化）；进程名取 /proc/&lt;pid&gt;/comm（最多 15 字节）。</item>
/// <item>macOS：sysctl KERN_PROC_PID 的 p_starttime（秒，任意用户的进程都能读取），失败时退回 <c>ps -o lstart=</c>；进程名取 p_comm / <c>ps -o comm=</c>。</item>
/// </list>
/// </summary>
public static partial class CoreProcessInspector
{
    /// <summary>Linux /proc/&lt;pid&gt;/comm 的最大长度（TASK_COMM_LEN - 1）。</summary>
    public const int LinuxCommLength = 15;

    /// <summary>进程启动时间（平台相关的不透明值）；进程不存在、已退出（含僵尸）或无法读取时返回 null。</summary>
    public static long? TryGetStartTime(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsStartTime(pid);
            }
            if (OperatingSystem.IsLinux())
            {
                var stat = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
                return ParseLinuxStatStartTime(stat, out var state) is { } ticks && state != 'Z' && state != 'X' ? ticks : null;
            }
            if (OperatingSystem.IsMacOS())
            {
                return MacStartTime(pid);
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>进程名（不含路径与 .exe）；读取失败时返回 null。</summary>
    public static string? TryGetProcessName(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/comm").TrimEnd('\n', '\r', ' ');
            }
            if (OperatingSystem.IsMacOS() && MacProcessName(pid) is { } macName)
            {
                return macName;
            }
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>进程是否仍是 <paramref name="identity"/> 记录的那个进程：存在、未退出、启动时间相同、进程名相符。启动时间未知时返回 false。</summary>
    public static bool Matches(CoreProcessIdentity identity) =>
        identity.IsKnown &&
        TryGetStartTime(identity.Pid) == identity.StartTime &&
        NameMatches(TryGetProcessName(identity.Pid), identity.ProcessName);

    /// <summary>
    /// 进程名比较（纯函数）：两侧都去掉路径、更新时改名留下的 <c>.old-*</c> 后缀与 <c>.exe</c>，不区分大小写；
    /// <paramref name="actual"/> 恰为 15 个字符时按 Linux comm 的截断比较前缀。
    /// </summary>
    public static bool NameMatches(string? actual, string? expected)
    {
        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }
        var a = NormalizeName(actual);
        var e = NormalizeName(expected);
        if (string.Equals(a, e, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return a.Length == LinuxCommLength && e.Length > LinuxCommLength &&
               string.Equals(a, e[..LinuxCommLength], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>可执行文件路径对应的进程名：文件名去掉 .exe。</summary>
    public static string ProcessNameOf(string exePath) => NormalizeName(exePath);

    private static string NormalizeName(string name)
    {
        var n = name.Trim().Replace('\\', '/');
        int slash = n.LastIndexOf('/');
        if (slash >= 0)
        {
            n = n[(slash + 1)..];
        }
        int old = n.IndexOf(".old-", StringComparison.OrdinalIgnoreCase);
        if (old > 0)
        {
            n = n[..old];
        }
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            n = n[..^4];
        }
        return n;
    }

    /// <summary>
    /// 解析 /proc/&lt;pid&gt;/stat（纯函数）：进程名在括号里且可能含空格，从最后一个 ')' 之后按空格切分；
    /// 返回第 22 项 starttime，<paramref name="state"/> 为第 3 项进程状态。格式不对时返回 null。
    /// </summary>
    public static long? ParseLinuxStatStartTime(string stat, out char state)
    {
        state = '?';
        int close = stat.LastIndexOf(')');
        if (close < 0 || close + 2 > stat.Length)
        {
            return null;
        }
        var fields = stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // fields[0] 是第 3 项（state），starttime 是第 22 项
        const int startIndex = 22 - 3;
        if (fields.Length <= startIndex || fields[0].Length != 1)
        {
            return null;
        }
        state = fields[0][0];
        return long.TryParse(fields[startIndex], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks > 0 ? ticks : null;
    }

    /// <summary>
    /// 结束 <paramref name="identity"/> 记录的进程（含子进程）：先确认身份相符，再结束并等待它消失，最多 <paramref name="timeout"/>。
    /// 进程已不在时返回 true；身份不符时不结束任何进程并返回 true（记录中的核心已经退出）；超时或无权结束时返回 false。
    /// </summary>
    public static async Task<bool> KillAsync(CoreProcessIdentity identity, TimeSpan timeout)
    {
        if (!Matches(identity))
        {
            return true;
        }
        Exception? error = null;
        try
        {
            using var p = Process.GetProcessById(identity.Pid);
            // 打开句柄后再确认一次，避免确认与结束之间 PID 被复用
            if (!Matches(identity))
            {
                return true;
            }
            p.Kill(entireProcessTree: true);
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!Matches(identity))
            {
                return true;
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        if (error is not null)
        {
            throw new InvalidOperationException(Tr($"无法结束核心进程（PID {identity.Pid}）：{error.Message}", $"Can't end the core process (PID {identity.Pid}): {error.Message}"), error);
        }
        return !Matches(identity);
    }

    // ---------------- Windows ----------------

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;

    [SupportedOSPlatform("windows")]
    private static long? WindowsStartTime(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, 0, (uint)pid);
        if (handle == 0)
        {
            return null;
        }
        try
        {
            if (GetExitCodeProcess(handle, out var code) == 0 || code != StillActive)
            {
                return null;
            }
            return GetProcessTimes(handle, out var creation, out _, out _, out _) != 0 && creation != 0 ? creation : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, int inheritHandle, uint pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetExitCodeProcess(nint process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int CloseHandle(nint handle);

    // ---------------- macOS ----------------

    // struct kinfo_proc（64 位）：kp_proc（struct extern_proc）位于开头，其第一个成员是 p_un 联合，
    // 联合里的 struct timeval p_starttime 位于偏移 0；p_stat（char）位于 36，p_pid（int）位于 40，p_comm[17] 位于 243
    private const int KinfoProcSize = 648;
    private const int OffsetStat = 36;
    private const int OffsetPid = 40;
    private const int OffsetComm = 243;
    private const byte SZomb = 5;

    [SupportedOSPlatform("macos")]
    private static unsafe bool TryReadKinfoProc(int pid, Span<byte> buffer)
    {
        int* mib = stackalloc int[4];
        mib[0] = 1;  // CTL_KERN
        mib[1] = 14; // KERN_PROC
        mib[2] = 1;  // KERN_PROC_PID
        mib[3] = pid;
        nuint size = (nuint)buffer.Length;
        fixed (byte* p = buffer)
        {
            if (MacSysctl(mib, 4, p, &size, null, 0) != 0 || size < OffsetComm + 16)
            {
                return false;
            }
        }
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buffer[OffsetPid..]) == pid;
    }

    [SupportedOSPlatform("macos")]
    private static long? MacStartTime(int pid)
    {
        try
        {
            Span<byte> buffer = stackalloc byte[KinfoProcSize + 64];
            if (TryReadKinfoProc(pid, buffer))
            {
                if (buffer[OffsetStat] == SZomb)
                {
                    return null;
                }
                long sec = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(buffer);
                if (sec > 0)
                {
                    return sec;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        // 退回 ps：lstart 是本地时间、精确到秒
        var text = RunPs(pid, "lstart=");
        if (text is not null && DateTime.TryParseExact(System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " "),
                "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
        {
            return new DateTimeOffset(local).ToUnixTimeSeconds();
        }
        return null;
    }

    [SupportedOSPlatform("macos")]
    private static string? MacProcessName(int pid)
    {
        try
        {
            Span<byte> buffer = stackalloc byte[KinfoProcSize + 64];
            if (TryReadKinfoProc(pid, buffer))
            {
                var comm = buffer.Slice(OffsetComm, 17);
                int nul = comm.IndexOf((byte)0);
                var name = System.Text.Encoding.UTF8.GetString(nul >= 0 ? comm[..nul] : comm);
                if (name.Length > 0)
                {
                    return name;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return RunPs(pid, "comm=") is { } path && path.Trim().Length > 0 ? Path.GetFileName(path.Trim()) : null;
    }

    private static string? RunPs(int pid, string format)
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/ps") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(format);
            psi.Environment["LC_ALL"] = "C";
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return p.ExitCode == 0 && output.Trim().Length > 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    [LibraryImport("libc", EntryPoint = "sysctl", SetLastError = true)]
    [SupportedOSPlatform("macos")]
    private static unsafe partial int MacSysctl(int* name, uint namelen, void* oldp, nuint* oldlenp, void* newp, nuint newlen);
}
