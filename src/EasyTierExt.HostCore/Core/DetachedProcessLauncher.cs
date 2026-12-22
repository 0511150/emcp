using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>以分离方式启动的进程：可执行文件、参数、工作目录，stdout / stderr 追加写入 <see cref="LogPath"/>。</summary>
public sealed record DetachedLaunchSpec(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, string LogPath);

/// <summary>
/// 分离启动的结果。<see cref="Process"/> 为可等待退出、可取退出码的进程对象（启动者自己持有；退出码只有它能拿到），
/// 进程之后会比启动者活得更久，启动者退出后由下一次启动的主程序按 <see cref="Identity"/> 接管。
/// </summary>
public sealed record StartedDetachedProcess(CoreProcessIdentity Identity, Process? Process);

/// <summary>
/// 以“分离”方式启动核心：不放进主程序的 Job Object / 子进程托管，输出直接写日志文件、不经管道，
/// 主程序（或特权助手）退出、崩溃都不影响核心继续运行。
/// <list type="bullet">
/// <item>Windows：CreateProcessW，STARTUPINFOEX 只继承日志文件与 NUL 两个句柄（PROC_THREAD_ATTRIBUTE_HANDLE_LIST），
/// CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP，尽量 CREATE_BREAKAWAY_FROM_JOB（所在作业不允许脱离时去掉该标志重试）。</item>
/// <item>Linux / macOS：<c>/bin/sh -c 'trap "" HUP; log=$1; shift; exec "$@" &lt;/dev/null &gt;&gt;"$log" 2&gt;&amp;1' sh &lt;日志&gt; &lt;程序&gt; &lt;参数…&gt;</c>，
/// 参数不拼进 shell 字符串；exec 后 PID 不变，忽略 SIGHUP（终端关闭不影响核心）。</item>
/// </list>
/// </summary>
public static partial class DetachedProcessLauncher
{
    public const string UnixShell = "/bin/sh";

    /// <summary>Unix 包装脚本：日志路径与命令行都作为位置参数传入，不做任何拼接。</summary>
    public const string UnixWrapperScript = "trap '' HUP; log=$1; shift; exec \"$@\" </dev/null >>\"$log\" 2>&1";

    public static StartedDetachedProcess Start(DetachedLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return OperatingSystem.IsWindows() ? StartWindows(spec) : StartUnix(spec);
    }

    /// <summary>Unix：<c>/bin/sh</c> 的参数（纯函数）。</summary>
    public static IReadOnlyList<string> BuildUnixWrapperArguments(DetachedLaunchSpec spec)
    {
        var args = new List<string> { "-c", UnixWrapperScript, "sh", spec.LogPath, spec.FileName };
        args.AddRange(spec.Arguments);
        return args;
    }

    private static StartedDetachedProcess StartUnix(DetachedLaunchSpec spec)
    {
        var psi = new ProcessStartInfo(File.Exists(UnixShell) ? UnixShell : "sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = spec.WorkingDirectory
        };
        foreach (var arg in BuildUnixWrapperArguments(spec))
        {
            psi.ArgumentList.Add(arg);
        }
        var proc = Process.Start(psi) ?? throw new InvalidOperationException(Tr("无法启动核心进程", "Can't start the core process"));
        int pid = proc.Id;
        // exec 不改变 PID 与启动时间；此刻进程名可能还是 sh，记录的是最终的程序名
        long start = CoreProcessInspector.TryGetStartTime(pid) ?? 0;
        return new StartedDetachedProcess(new CoreProcessIdentity(pid, start, CoreProcessInspector.ProcessNameOf(spec.FileName)), proc);
    }

    // ---------------- Windows ----------------

    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 1;
    private static readonly nint ProcThreadAttributeHandleList = 0x00020002;
    private const int ErrorAccessDenied = 5;

    [SupportedOSPlatform("windows")]
    private static unsafe StartedDetachedProcess StartWindows(DetachedLaunchSpec spec)
    {
        using var log = File.OpenHandle(spec.LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var nul = File.OpenHandle("NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        nint logHandle = log.DangerousGetHandle();
        nint nulHandle = nul.DangerousGetHandle();
        // 只有列入 HANDLE_LIST 的句柄会被继承；列入前必须可继承
        if (SetHandleInformation(logHandle, HandleFlagInherit, HandleFlagInherit) == 0 ||
            SetHandleInformation(nulHandle, HandleFlagInherit, HandleFlagInherit) == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), Tr("无法准备核心日志文件句柄", "Can't prepare the core log file handle"));
        }

        nuint attrSize = 0;
        InitializeProcThreadAttributeList(null, 1, 0, &attrSize);
        var attrList = Marshal.AllocHGlobal((nint)attrSize);
        var handles = stackalloc nint[2] { logHandle, nulHandle };
        bool attrInitialized = false;
        try
        {
            if (InitializeProcThreadAttributeList((void*)attrList, 1, 0, &attrSize) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), Tr("无法初始化进程属性", "Can't initialize process attributes"));
            }
            attrInitialized = true;
            if (UpdateProcThreadAttribute((void*)attrList, 0, ProcThreadAttributeHandleList, handles, (nuint)(2 * sizeof(nint)), null, null) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), Tr("无法设置继承句柄列表", "Can't set the inherited handle list"));
            }

            var si = new STARTUPINFOEXW();
            si.StartupInfo.cb = sizeof(STARTUPINFOEXW);
            si.StartupInfo.dwFlags = StartfUseStdHandles;
            si.StartupInfo.hStdInput = nulHandle;
            si.StartupInfo.hStdOutput = logHandle;
            si.StartupInfo.hStdError = logHandle;
            si.lpAttributeList = attrList;

            var commandLine = BuildWindowsCommandLine(spec.FileName, spec.Arguments);
            uint flags = ExtendedStartupInfoPresent | CreateNoWindow | CreateNewProcessGroup | CreateUnicodeEnvironment;
            PROCESS_INFORMATION pi;
            if (!TryCreate(commandLine, flags | CreateBreakawayFromJob, spec.WorkingDirectory, &si, out pi, out int error))
            {
                // 所在作业不允许脱离（未设 JOB_OBJECT_LIMIT_BREAKAWAY_OK）时 CreateProcess 返回拒绝访问：不带该标志重试
                if (error != ErrorAccessDenied ||
                    !TryCreate(commandLine, flags, spec.WorkingDirectory, &si, out pi, out error))
                {
                    throw new Win32Exception(error, Tr($"无法启动核心进程：{new Win32Exception(error).Message}", $"Can't start the core process: {new Win32Exception(error).Message}"));
                }
            }

            try
            {
                long start = GetProcessTimes(pi.hProcess, out var creation, out _, out _, out _) != 0 ? creation : 0;
                Process? process = null;
                try
                {
                    // 持有创建得到的句柄期间取进程对象并立即打开它自己的句柄，PID 不可能被复用
                    process = Process.GetProcessById(pi.dwProcessId);
                    _ = process.SafeHandle;
                }
                catch
                {
                    process?.Dispose();
                    process = null;
                }
                return new StartedDetachedProcess(
                    new CoreProcessIdentity(pi.dwProcessId, start, CoreProcessInspector.ProcessNameOf(spec.FileName)), process);
            }
            finally
            {
                CoreProcessInspector.CloseHandle(pi.hThread);
                CoreProcessInspector.CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            if (attrInitialized)
            {
                DeleteProcThreadAttributeList((void*)attrList);
            }
            Marshal.FreeHGlobal(attrList);
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe bool TryCreate(string commandLine, uint flags, string workingDirectory, STARTUPINFOEXW* si, out PROCESS_INFORMATION pi, out int error)
    {
        // lpCommandLine 必须可写
        var buffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, buffer, 0, commandLine.Length);
        PROCESS_INFORMATION info;
        int ok;
        fixed (char* cmd = buffer)
        fixed (char* cwd = workingDirectory)
        {
            ok = CreateProcessW(null, cmd, 0, 0, 1, flags, 0, cwd, si, &info);
        }
        error = ok != 0 ? 0 : Marshal.GetLastPInvokeError();
        pi = info;
        return ok != 0;
    }

    /// <summary>按 Windows C 运行时的规则拼接命令行（与 ProcessStartInfo.ArgumentList 相同），程序路径总是加引号。</summary>
    public static string BuildWindowsCommandLine(string fileName, IEnumerable<string> arguments)
    {
        var sb = new StringBuilder();
        sb.Append('"').Append(fileName).Append('"');
        foreach (var arg in arguments)
        {
            sb.Append(' ');
            AppendArgument(sb, arg);
        }
        return sb.ToString();
    }

    private static void AppendArgument(StringBuilder sb, string arg)
    {
        if (arg.Length != 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            sb.Append(arg);
            return;
        }
        sb.Append('"');
        int i = 0;
        while (i < arg.Length)
        {
            int backslashes = 0;
            while (i < arg.Length && arg[i] == '\\')
            {
                backslashes++;
                i++;
            }
            if (i == arg.Length)
            {
                sb.Append('\\', backslashes * 2);
                break;
            }
            if (arg[i] == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                sb.Append('\\', backslashes).Append(arg[i]);
            }
            i++;
        }
        sb.Append('"');
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public int cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int InitializeProcThreadAttributeList(void* list, int count, int flags, nuint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int UpdateProcThreadAttribute(void* list, uint flags, nint attribute, void* value, nuint size, void* previous, nuint* returnSize);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial void DeleteProcThreadAttributeList(void* list);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int CreateProcessW(string? applicationName, char* commandLine, nint processAttributes, nint threadAttributes,
        int inheritHandles, uint creationFlags, nint environment, char* currentDirectory, STARTUPINFOEXW* startupInfo, PROCESS_INFORMATION* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);
}
