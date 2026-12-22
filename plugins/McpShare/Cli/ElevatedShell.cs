using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Cli;

/// <summary>
/// Windows 上的管理员 shell：插件本身以普通权限运行，开启“管理员权限”时启动一个经 UAC 确认的助手进程
/// （本程序 <c>--elevated-shell</c>），经命名管道把命令交给它执行。管道名与密钥随机生成，只通过命令行传给助手；
/// 助手在插件退出或管道断开后结束。
/// </summary>
public sealed class ElevatedShell : IAsyncDisposable
{
    public const string HelperArg = "--elevated-shell";

    private sealed record Request(int Id, string Path, List<string> Args, string? Cwd, string? Stdin, long TimeoutMs, bool Cancel = false);
    private sealed record Response(int Id, int ExitCode, string Stdout, string Stderr, bool TimedOut, bool Truncated, long DurationMs);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<int, TaskCompletionSource<CliResult>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private NamedPipeServerStream? _pipe;
    private StreamWriter? _writer;
    private Process? _helper;
    private int _nextId;

    public bool Running => _pipe is { IsConnected: true } && _helper is { HasExited: false };

    /// <summary>启动助手（会弹出 UAC 提示）；用户取消或超时返回原因，成功返回 null。</summary>
    public async Task<string?> StartAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return Tr("只在 Windows 上需要管理员助手", "The admin helper is only needed on Windows");
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Running) return null;
            await StopAsync().ConfigureAwait(false);
            string pipeName = "etmcp-shell-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Process? helper;
            try
            {
                var (exe, prefix) = EasyTierExt.PluginKit.PluginSelfLaunch.Resolve("McpShare");
                var allArgs = new List<string>(prefix) { HelperArg, pipeName, secret, Environment.ProcessId.ToString() };
                var argLine = string.Join(' ', allArgs.Select(EasyTierExt.PluginKit.PluginSelfLaunch.QuoteArgument));
                helper = Process.Start(new ProcessStartInfo(exe, argLine)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch (Win32Exception)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return Tr("已取消系统提示（UAC），管理员 shell 没有启动", "The system prompt (UAC) was canceled, so the admin shell didn't start");
            }
            if (helper is null)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return Tr("无法启动管理员助手", "Can't start the admin helper");
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                var connectTask = pipe.WaitForConnectionAsync(wait.Token);
                var exitTask = helper.WaitForExitAsync(wait.Token);
                var first = await Task.WhenAny(connectTask, exitTask).ConfigureAwait(false);
                if (first == exitTask && !connectTask.IsCompletedSuccessfully)
                {
                    throw new InvalidOperationException(Tr("管理员助手启动后意外退出", "The admin helper exited unexpectedly after starting"));
                }
                await connectTask.ConfigureAwait(false);
                var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                var hello = await reader.ReadLineAsync(wait.Token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hello ?? string.Empty), Encoding.ASCII.GetBytes(secret)))
                {
                    throw new InvalidOperationException(Tr("管理员助手校验失败", "Admin helper verification failed"));
                }
                _pipe = pipe;
                _helper = helper;
                _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                _ = Task.Run(() => ReadLoopAsync(reader));
                return null;
            }
            catch (Exception ex)
            {
                try { if (!helper.HasExited) helper.Kill(); } catch { }
                helper.Dispose();
                await pipe.DisposeAsync().ConfigureAwait(false);
                return ex is OperationCanceledException ? Tr("等待管理员助手超时", "Timed out waiting for the admin helper") : ex.Message;
            }
        }
        finally
        {
            _startGate.Release();
        }
    }

    private async Task ReadLoopAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                var r = JsonSerializer.Deserialize<Response>(line, Json);
                if (r is not null && _pending.TryRemove(r.Id, out var tcs))
                {
                    tcs.TrySetResult(new CliResult(r.ExitCode, r.Stdout, r.Stderr, r.TimedOut, r.Truncated, r.DurationMs));
                }
            }
        }
        catch
        {
        }
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs)) tcs.TrySetResult(new CliResult(-1, string.Empty, Tr("管理员 shell 已退出", "The admin shell has exited"), false, false, 0));
        }
    }

    public async Task<CliResult> RunAsync(string path, List<string> args, string? cwd, string? stdin, TimeSpan timeout, CancellationToken ct)
    {
        var writer = _writer ?? throw new InvalidOperationException(Tr("管理员 shell 没有运行", "The admin shell isn't running"));
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<CliResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        long timeoutMs = timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan ? 0 : (long)timeout.TotalMilliseconds;
        await SendAsync(writer, new Request(id, path, args, cwd, stdin, timeoutMs)).ConfigureAwait(false);
        using var reg = ct.Register(() =>
        {
            _ = SendAsync(writer, new Request(id, string.Empty, [], null, null, 0, Cancel: true));
            if (_pending.TryRemove(id, out var t)) t.TrySetCanceled(ct);
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task SendAsync(StreamWriter writer, Request request)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, Json)).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task StopAsync()
    {
        var pipe = _pipe;
        var helper = _helper;
        _pipe = null;
        _helper = null;
        _writer = null;
        if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false); // 助手读到管道关闭后退出
        if (helper is not null)
        {
            try { if (!helper.WaitForExit(2000)) helper.Kill(); } catch { }
            helper.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>助手进程（已提升）：连上插件的管道，发送密钥后逐条执行命令；管道断开或插件退出时结束。</summary>
    public static async Task<int> RunHelperAsync(string pipeName, string secret, int parentPid)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(30_000).ConfigureAwait(false);
        var reader = new StreamReader(pipe, new UTF8Encoding(false));
        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        var gate = new SemaphoreSlim(1, 1);
        await writer.WriteLineAsync(secret).ConfigureAwait(false);

        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                await parent.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            }
            catch
            {
            }
            stop.Cancel();
        });
        var running = new ConcurrentDictionary<int, CancellationTokenSource>();
        try
        {
            while (!stop.IsCancellationRequested && await reader.ReadLineAsync(stop.Token).ConfigureAwait(false) is { } line)
            {
                var req = JsonSerializer.Deserialize<Request>(line, Json);
                if (req is null) continue;
                if (req.Cancel)
                {
                    if (running.TryRemove(req.Id, out var c)) c.Cancel();
                    continue;
                }
                var cts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                running[req.Id] = cts;
                _ = Task.Run(async () =>
                {
                    Response resp;
                    try
                    {
                        var cmdTimeout = req.TimeoutMs <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(Math.Max(1000L, req.TimeoutMs));
                        var r = await CliRunner.RunAsync(req.Path, req.Args, req.Cwd, req.Stdin, cmdTimeout, null, cts.Token).ConfigureAwait(false);
                        resp = new Response(req.Id, r.ExitCode, r.Stdout, r.Stderr, r.TimedOut, r.Truncated, r.DurationMs);
                    }
                    catch (Exception ex)
                    {
                        resp = new Response(req.Id, -1, string.Empty, ex.Message, false, false, 0);
                    }
                    finally
                    {
                        running.TryRemove(req.Id, out _);
                        cts.Dispose();
                    }
                    await gate.WaitAsync().ConfigureAwait(false);
                    try { await writer.WriteLineAsync(JsonSerializer.Serialize(resp, Json)).ConfigureAwait(false); }
                    catch { }
                    finally { gate.Release(); }
                });
            }
        }
        catch
        {
        }
        foreach (var c in running.Values) c.Cancel();
        return 0;
    }
}
