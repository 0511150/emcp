using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// Linux / macOS 没有 Job Object：记录子进程，在以下时机结束整个进程树——
/// 释放（主程序正常退出）、<see cref="AppDomain.ProcessExit"/>、收到 SIGTERM / SIGINT / SIGHUP。
/// <para>
/// 给出 <c>stateDirectory</c> 时把子进程的 PID、启动时间与进程名原子写入其中的 <see cref="StateFileName"/>；
/// 主程序被 SIGKILL 或崩溃后，下次构造时结束上次遗留、仍在运行的子进程。只有进程名与启动时间都与记录一致才会结束，
/// 避免误杀复用了同一 PID 的其他进程；记录所属的主程序仍在运行（例如另一个实例）时不清理。
/// </para>
/// </summary>
public sealed class UnixChildProcessGuard : IChildProcessGuard
{
    public const string StateFileName = "children.json";

    /// <summary>比较启动时间的容差：Linux 由开机时间与时钟节拍换算，两次读取可能有毫秒级偏差。</summary>
    public static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly List<TrackedChild> _processes = [];
    private readonly string? _stateFilePath;
    private readonly int _ownerPid;
    private readonly DateTime _ownerStartTimeUtc;
    private readonly List<PosixSignalRegistration> _signalRegistrations = [];
    private bool _shuttingDown;
    private bool _disposed;

    /// <param name="stateDirectory">记录子进程的目录（主程序为数据目录下的 run）；为 null 时只在内存中托管。</param>
    public UnixChildProcessGuard(string? stateDirectory = null)
        : this(stateDirectory, registerSignalHandlers: !OperatingSystem.IsWindows())
    {
    }

    /// <param name="stateDirectory">同上。</param>
    /// <param name="registerSignalHandlers">是否注册 SIGTERM / SIGINT / SIGHUP 处理（测试时可关闭）。</param>
    public UnixChildProcessGuard(string? stateDirectory, bool registerSignalHandlers)
    {
        _ownerPid = Environment.ProcessId;
        _ownerStartTimeUtc = GetCurrentProcessStartTimeUtc();

        if (!string.IsNullOrWhiteSpace(stateDirectory))
        {
            try
            {
                CreatePrivateDirectory(stateDirectory);
                _stateFilePath = Path.Combine(stateDirectory, StateFileName);
                CleanupStaleChildren();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 状态目录不可用时退化为仅在内存中托管，不影响启动
                _stateFilePath = null;
            }
        }

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        if (registerSignalHandlers)
        {
            foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
            {
                try
                {
                    _signalRegistrations.Add(PosixSignalRegistration.Create(signal, OnSignal));
                }
                catch (Exception ex) when (ex is PlatformNotSupportedException or IOException)
                {
                }
            }
        }
    }

    /// <summary>记录文件的完整路径；未指定状态目录时为 null。</summary>
    public string? StateFilePath => _stateFilePath;

    public void AssignProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        lock (_lock)
        {
            if (_disposed || _shuttingDown)
            {
                TryKill(new TrackedChild(process, TryCreateRecord(process)));
                return;
            }
            _processes.RemoveAll(IsGone);
            _processes.Add(new TrackedChild(process, TryCreateRecord(process)));
            PersistLocked();
        }
    }

    /// <summary>当前托管中、仍在运行的子进程 PID（调试与测试用）。</summary>
    public IReadOnlyList<int> GetTrackedProcessIds()
    {
        lock (_lock)
        {
            return [.. _processes.Where(t => !IsGone(t)).Select(t => t.Record?.Pid ?? SafePid(t.Process)).Where(pid => pid > 0)];
        }
    }

    public void Dispose()
    {
        List<TrackedChild> snapshot;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            snapshot = [.. _processes];
            _processes.Clear();
        }

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        foreach (var reg in _signalRegistrations)
        {
            try { reg.Dispose(); } catch { }
        }
        _signalRegistrations.Clear();

        foreach (var child in snapshot)
        {
            TryKill(child);
        }

        lock (_lock)
        {
            PersistLocked();
        }
    }

    private void OnProcessExit(object? sender, EventArgs e) => KillAllForShutdown();

    /// <summary>不取消信号的默认处理：结束子进程后进程照常退出。</summary>
    private void OnSignal(PosixSignalContext context) => KillAllForShutdown();

    private void KillAllForShutdown()
    {
        List<TrackedChild> snapshot;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _shuttingDown = true;
            snapshot = [.. _processes];
            _processes.Clear();
        }
        foreach (var child in snapshot)
        {
            TryKill(child);
        }
        lock (_lock)
        {
            try { PersistLocked(); } catch { }
        }
    }

    // ---------------- 状态文件 ----------------

    /// <summary>结束上次异常退出遗留的子进程（记录所属的主程序已不在运行，且子进程的名称与启动时间都匹配）。</summary>
    private void CleanupStaleChildren()
    {
        if (_stateFilePath is null)
        {
            return;
        }
        var state = ReadState(_stateFilePath);
        if (state.Children.Count == 0)
        {
            return;
        }

        var keep = new List<ChildProcessRecord>();
        foreach (var record in state.Children)
        {
            if (IsOwnerAlive(record))
            {
                keep.Add(record);
                continue;
            }
            if (record.Pid > 0 && record.Pid != _ownerPid)
            {
                using var stale = OpenMatchingProcess(record.Pid, record.StartTimeUtc, record.Name);
                if (stale is not null)
                {
                    try { stale.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        WriteState(_stateFilePath, keep);
    }

    private void PersistLocked()
    {
        if (_stateFilePath is null)
        {
            return;
        }
        try
        {
            // 保留其他仍在运行的实例写入的记录，替换本进程的记录
            var records = ReadState(_stateFilePath).Children
                .Where(r => !IsOwnedByThisProcess(r) && IsOwnerAlive(r))
                .ToList();
            records.AddRange(_processes.Where(t => t.Record is not null && !IsGone(t)).Select(t => t.Record!));
            WriteState(_stateFilePath, records);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static ChildProcessState ReadState(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new ChildProcessState();
            }
            return JsonSerializer.Deserialize<ChildProcessState>(File.ReadAllText(path), JsonOptions) ?? new ChildProcessState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ChildProcessState();
        }
    }

    private static void WriteState(string path, List<ChildProcessRecord> records)
    {
        if (records.Count == 0)
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return;
        }
        var json = JsonSerializer.Serialize(new ChildProcessState { Children = records }, JsonOptions);
        AtomicFile.WriteAllText(path, json, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private ChildProcessRecord? TryCreateRecord(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return null;
            }
            return new ChildProcessRecord
            {
                Pid = process.Id,
                StartTimeUtc = process.StartTime.ToUniversalTime(),
                Name = process.ProcessName,
                OwnerPid = _ownerPid,
                OwnerStartTimeUtc = _ownerStartTimeUtc
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private bool IsOwnedByThisProcess(ChildProcessRecord record) =>
        record.OwnerPid == _ownerPid && IsSameStartTime(record.OwnerStartTimeUtc, _ownerStartTimeUtc);

    private bool IsOwnerAlive(ChildProcessRecord record)
    {
        if (IsOwnedByThisProcess(record))
        {
            return true;
        }
        if (record.OwnerPid <= 0 || record.OwnerPid == _ownerPid)
        {
            // 同一 PID 但启动时间不同：是本进程之前复用了该 PID 的旧实例，已退出
            return false;
        }
        using var owner = OpenMatchingProcess(record.OwnerPid, record.OwnerStartTimeUtc, name: null);
        return owner is not null;
    }

    /// <summary>PID 对应的进程仍在运行，且启动时间（及给出的进程名）与记录一致时返回它，否则返回 null。</summary>
    private static Process? OpenMatchingProcess(int pid, DateTime startTimeUtc, string? name)
    {
        Process? p = null;
        try
        {
            p = Process.GetProcessById(pid);
            if (p.HasExited)
            {
                p.Dispose();
                return null;
            }
            if (name is not null && !string.Equals(p.ProcessName, name, StringComparison.Ordinal))
            {
                p.Dispose();
                return null;
            }
            if (!IsSameStartTime(p.StartTime.ToUniversalTime(), startTimeUtc))
            {
                p.Dispose();
                return null;
            }
            return p;
        }
        catch
        {
            p?.Dispose();
            return null;
        }
    }

    private static bool IsSameStartTime(DateTime a, DateTime b) =>
        a != default && b != default && (a.ToUniversalTime() - b.ToUniversalTime()).Duration() <= StartTimeTolerance;

    private static DateTime GetCurrentProcessStartTimeUtc()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return self.StartTime.ToUniversalTime();
        }
        catch
        {
            return default;
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ---------------- 结束进程 ----------------

    /// <summary>子进程已退出（Process 对象已被调用方释放时按记录判断）。</summary>
    private static bool IsGone(TrackedChild child)
    {
        try
        {
            return child.Process.HasExited;
        }
        catch (InvalidOperationException)
        {
            if (child.Record is null)
            {
                return true;
            }
            using var p = OpenMatchingProcess(child.Record.Pid, child.Record.StartTimeUtc, child.Record.Name);
            return p is null;
        }
        catch
        {
            return true;
        }
    }

    private static void TryKill(TrackedChild child)
    {
        try
        {
            if (!child.Process.HasExited)
            {
                child.Process.Kill(entireProcessTree: true);
            }
            return;
        }
        catch (InvalidOperationException)
        {
            // Process 对象已被调用方释放：按记录的 PID（名称与启动时间一致时）结束
        }
        catch
        {
            return;
        }

        if (child.Record is { } record)
        {
            using var p = OpenMatchingProcess(record.Pid, record.StartTimeUtc, record.Name);
            try { p?.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static int SafePid(Process p)
    {
        try { return p.Id; } catch { return 0; }
    }

    private sealed record TrackedChild(Process Process, ChildProcessRecord? Record);

    /// <summary><see cref="StateFileName"/> 的内容。</summary>
    public sealed class ChildProcessState
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("children")]
        public List<ChildProcessRecord> Children { get; set; } = [];
    }

    /// <summary>一条子进程记录：子进程与所属主程序各自的 PID 与启动时间（UTC）。</summary>
    public sealed class ChildProcessRecord
    {
        [JsonPropertyName("pid")]
        public int Pid { get; set; }

        [JsonPropertyName("start_time_utc")]
        public DateTime StartTimeUtc { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("owner_pid")]
        public int OwnerPid { get; set; }

        [JsonPropertyName("owner_start_time_utc")]
        public DateTime OwnerStartTimeUtc { get; set; }
    }
}
