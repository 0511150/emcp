using System.Diagnostics;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary><see cref="DetachedCoreProcess"/> 判断进程退出的方式。</summary>
public enum CoreExitMonitor
{
    /// <summary>等待进程对象（本进程启动的子进程，或 Windows 上按 PID 打开的进程句柄），可以取得退出码。</summary>
    WaitHandle,

    /// <summary>轮询进程身份（PID + 启动时间 + 进程名），退出码未知。用于接管的核心与 Unix 上的非子进程。</summary>
    PollIdentity,

    /// <summary>由外部报告退出（特权助手的 core.exited）；连接断开后调用 <see cref="DetachedCoreProcess.BeginPollingIdentity"/> 改为轮询。</summary>
    External
}

/// <summary>
/// 一个分离运行的核心：输出从日志文件读取（<see cref="CoreLogTail"/>）并经 <c>onOutput</c> 回调（不区分 stdout / stderr），
/// 退出时先读完日志再回调一次 <c>onExited</c>（退出码未知时为 null）。回调串行执行，退出回调之后不再回调输出。
/// <see cref="Detach"/> 之后既不再回调，也不结束进程（主程序为更新而退出、核心继续运行）。
/// </summary>
public sealed class DetachedCoreProcess : ICoreProcess
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly Action<string, bool>? _onOutput;
    private readonly Action<int?>? _onExited;
    private readonly Func<DetachedCoreProcess, TimeSpan, Task>? _stop;
    private readonly Process? _process;
    private readonly CoreLogTail? _tail;
    private readonly bool _tailFromEnd;
    private readonly TimeSpan _pollInterval;
    private readonly object _callbackLock = new();
    private readonly CancellationTokenSource _monitorCts = new();
    private readonly TaskCompletionSource<int?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CoreExitMonitor _monitor;
    private int _exitStarted;
    private bool _exitNotified;
    private volatile bool _detached;

    /// <param name="identity">进程身份；StartTime 为 0（未知）时轮询方式立即视为已退出。</param>
    /// <param name="logPath">核心日志文件；为 null 时不读取输出。</param>
    /// <param name="stop">结束进程的方式；为 null 时在本进程内结束（有进程对象时结束进程树，否则按身份结束）。</param>
    /// <param name="process">可等待的进程对象（<see cref="CoreExitMonitor.WaitHandle"/> 时必须提供）。</param>
    /// <param name="tailFromEnd">为 true 时从日志末尾开始读取（接管已运行的核心，之前的内容用 <paramref name="replayLines"/> 回放）。</param>
    public DetachedCoreProcess(CoreProcessIdentity identity, string? logPath, Action<string, bool>? onOutput, Action<int?>? onExited,
        CoreExitMonitor monitor, Process? process = null, Func<DetachedCoreProcess, TimeSpan, Task>? stop = null,
        bool tailFromEnd = false, int replayLines = 0, TimeSpan? pollInterval = null)
    {
        if (monitor == CoreExitMonitor.WaitHandle && process is null)
        {
            throw new ArgumentException(Tr("等待退出需要进程对象", "Waiting for exit needs a process object"), nameof(process));
        }
        Identity = identity;
        LogPath = logPath;
        _onOutput = onOutput;
        _onExited = onExited;
        _monitor = monitor;
        _process = process;
        _stop = stop;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        ReplayLines = replayLines;
        if (logPath is not null)
        {
            _tailFromEnd = tailFromEnd;
            _tail = new CoreLogTail(logPath, line => EmitOutput(line), startAtEnd: tailFromEnd);
        }
    }

    public CoreProcessIdentity Identity { get; }
    public int Id => Identity.Pid;
    public long StartTime => Identity.StartTime;
    public string ProcessName => Identity.ProcessName;
    public string? LogPath { get; }
    private int ReplayLines { get; }

    public bool HasExited => Volatile.Read(ref _exitStarted) != 0 || _completion.Task.IsCompleted;

    /// <summary>退出回调完成后结束，结果为退出码（未知时为 null）。</summary>
    public Task<int?> Completion => _completion.Task;

    /// <summary>开始读取日志并监视退出。</summary>
    public DetachedCoreProcess Begin()
    {
        if (_tail is not null)
        {
            // 先在当前末尾打开日志（从末尾接着读时），再回放末尾几行：否则回放之后、后台第一次打开文件之前写入的行会丢失
            if (_tailFromEnd) _tail.Poll();
            if (ReplayLines > 0)
            {
                foreach (var line in CoreLogTail.ReadLastLines(_tail.Path, ReplayLines))
                {
                    EmitOutput(line);
                }
            }
            _tail.Start();
        }
        switch (_monitor)
        {
            case CoreExitMonitor.WaitHandle:
                _ = Task.Run(WaitForProcessAsync);
                break;
            case CoreExitMonitor.PollIdentity:
                _ = Task.Run(PollIdentityAsync);
                break;
        }
        return this;
    }

    /// <summary>外部报告的退出（特权助手的 core.exited）。</summary>
    public void ReportExit(int? exitCode) => _ = HandleExitAsync(exitCode);

    /// <summary>由外部报告改为轮询身份（与特权助手的连接断开，核心继续运行）。</summary>
    public void BeginPollingIdentity()
    {
        lock (_callbackLock)
        {
            if (_monitor != CoreExitMonitor.External)
            {
                return;
            }
            _monitor = CoreExitMonitor.PollIdentity;
        }
        _ = Task.Run(PollIdentityAsync);
    }

    /// <summary>旧版助手经 core.output 转发的输出（新版助手不再转发，输出从日志文件读取）。</summary>
    public void DeliverOutput(string line) => EmitOutput(line);

    /// <summary>不再监视、不再回调，进程继续运行。</summary>
    public void Detach()
    {
        _detached = true;
        _monitorCts.Cancel();
        if (_tail is not null)
        {
            _ = _tail.StopAsync(drain: false);
        }
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        if (!HasExited)
        {
            try
            {
                if (_stop is not null)
                {
                    await _stop(this, timeout).ConfigureAwait(false);
                }
                else if (_process is not null)
                {
                    try
                    {
                        if (!_process.HasExited)
                        {
                            _process.Kill(entireProcessTree: true);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
                else
                {
                    await CoreProcessInspector.KillAsync(Identity, timeout).ConfigureAwait(false);
                }
            }
            catch
            {
                // 结束失败（例如没有权限）：调用方按 HasExited 判断
            }
        }
        try
        {
            await _completion.Task.WaitAsync(timeout + _pollInterval + TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private async Task WaitForProcessAsync()
    {
        try
        {
            await _process!.WaitForExitAsync(_monitorCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
        }
        int? code = null;
        try
        {
            code = _process!.ExitCode;
        }
        catch
        {
        }
        await HandleExitAsync(code).ConfigureAwait(false);
    }

    private async Task PollIdentityAsync()
    {
        var token = _monitorCts.Token;
        while (!token.IsCancellationRequested)
        {
            if (!CoreProcessInspector.Matches(Identity))
            {
                await HandleExitAsync(null).ConfigureAwait(false);
                return;
            }
            try
            {
                await Task.Delay(_pollInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task HandleExitAsync(int? code)
    {
        if (_detached || Interlocked.Exchange(ref _exitStarted, 1) != 0)
        {
            return;
        }
        _monitorCts.Cancel();
        if (_tail is not null)
        {
            // 先读完退出前写入的日志
            await _tail.StopAsync(drain: true).ConfigureAwait(false);
        }
        lock (_callbackLock)
        {
            if (!_exitNotified && !_detached)
            {
                _exitNotified = true;
                try
                {
                    _onExited?.Invoke(code);
                }
                catch
                {
                }
            }
        }
        _completion.TrySetResult(code);
        try
        {
            _process?.Dispose();
        }
        catch
        {
        }
    }

    private void EmitOutput(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }
        lock (_callbackLock)
        {
            if (_exitNotified || _detached)
            {
                return;
            }
            try
            {
                _onOutput?.Invoke(line, false);
            }
            catch
            {
            }
        }
    }
}
