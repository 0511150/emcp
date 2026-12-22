using System.Diagnostics;
using System.Text;
using McpShare.Mcp;

namespace McpShare.Cli;

/// <summary>一次命令行调用的结果。</summary>
public sealed record CliResult(int ExitCode, string Stdout, string Stderr, bool TimedOut, bool Truncated, long DurationMs);

/// <summary>运行命令行工具：参数数组不经 shell，标准输入为给定文本或立即关闭，超时结束整个进程树，输出截断。</summary>
public static class CliRunner
{
    public const int MaxOutputChars = 200_000;

    public static async Task<CliResult> RunAsync(string path, IReadOnlyList<string> args, string? cwd, string? stdin, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env, CancellationToken ct)
    {
        var allEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CI"] = "1",
            ["NO_COLOR"] = "1",
            ["TERM"] = "dumb",
            ["FORCE_COLOR"] = "0"
        };
        if (env is not null)
        {
            foreach (var kv in env) allEnv[kv.Key] = kv.Value;
        }
        var psi = ProcessLauncher.Create(path, args, allEnv, cwd);
        using var process = new Process { StartInfo = psi };
        var sw = Stopwatch.StartNew();
        process.Start();

        var stdout = new BoundedText(MaxOutputChars);
        var stderr = new BoundedText(MaxOutputChars);
        var readOut = PumpAsync(process.StandardOutput, stdout);
        var readErr = PumpAsync(process.StandardError, stderr);
        try
        {
            if (!string.IsNullOrEmpty(stdin)) await process.StandardInput.WriteAsync(stdin.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch
        {
            // 进程可能不读标准输入就退出了
        }

        bool timedOut = false;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                // CancellationTokenSource.CancelAfter 上限为 uint.MaxValue - 1 毫秒（约 49.7 天）
                var clamped = timeout.TotalMilliseconds > int.MaxValue ? TimeSpan.FromMilliseconds(int.MaxValue) : timeout;
                cts.CancelAfter(clamped);
            }
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = !ct.IsCancellationRequested;
                ProcessLauncher.KillTree(process);
                if (!timedOut) throw;
            }
        }
        try
        {
            await Task.WhenAll(readOut, readErr).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 子进程的子进程仍持有输出管道：不再等待
        }
        int code = process.HasExited ? process.ExitCode : -1;
        return new CliResult(code, stdout.ToString(), stderr.ToString(), timedOut, stdout.Truncated || stderr.Truncated, sw.ElapsedMilliseconds);
    }

    private static async Task PumpAsync(StreamReader reader, BoundedText target)
    {
        var buf = new char[4096];
        try
        {
            while (true)
            {
                int n = await reader.ReadAsync(buf).ConfigureAwait(false);
                if (n == 0) return;
                target.Append(buf.AsSpan(0, n));
            }
        }
        catch
        {
        }
    }

    /// <summary>只保留开头的若干字符。</summary>
    private sealed class BoundedText(int max)
    {
        private readonly StringBuilder _sb = new();
        public bool Truncated { get; private set; }

        public void Append(ReadOnlySpan<char> text)
        {
            lock (_sb)
            {
                int room = max - _sb.Length;
                if (room <= 0)
                {
                    Truncated |= text.Length > 0;
                    return;
                }
                if (text.Length > room)
                {
                    _sb.Append(text[..room]);
                    Truncated = true;
                }
                else
                {
                    _sb.Append(text);
                }
            }
        }

        public override string ToString()
        {
            lock (_sb) return _sb.ToString();
        }
    }
}
