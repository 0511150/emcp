using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpShare.Model;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Mcp;

/// <summary>一个 stdio MCP 服务器进程：每行一条 JSON-RPC 消息。</summary>
public sealed class StdioSession : IMcpSession
{
    private const int StderrLines = 30;

    private readonly Process _process;
    private readonly Channel<JsonNode> _output = Channel.CreateUnbounded<JsonNode>(new UnboundedChannelOptions { SingleWriter = true });
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Queue<string> _stderr = new();
    private int _disposed;

    private StdioSession(Process process) => _process = process;

    public ChannelReader<JsonNode> Output => _output.Reader;

    public string? ExitReason { get; private set; }

    public int ProcessId => _process.Id;

    /// <summary>最后几行 stderr（诊断用）。</summary>
    public string RecentStderr
    {
        get { lock (_stderr) return string.Join('\n', _stderr); }
    }

    public static StdioSession Start(McpDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Command)) throw new InvalidOperationException(Tr("没有设置命令", "No command is set"));
        var psi = ProcessLauncher.Create(definition.Command, definition.Args, definition.Env, definition.Cwd);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException(Tr("进程未能启动", "The process failed to start"));
        var session = new StdioSession(process);
        _ = Task.Run(session.ReadStdoutAsync);
        _ = Task.Run(session.ReadStderrAsync);
        return session;
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            var reader = _process.StandardOutput;
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0 || line[0] is not ('{' or '[')) continue; // 不是 JSON 的输出（日志）忽略
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (node is JsonObject) _output.Writer.TryWrite(node);
                else if (node is JsonArray arr)
                {
                    foreach (var item in arr.OfType<JsonObject>()) _output.Writer.TryWrite(item.DeepClone());
                }
            }
        }
        catch
        {
        }
        try
        {
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
        if (Volatile.Read(ref _disposed) == 0)
        {
            string code = _process.HasExited ? _process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?";
            var tail = RecentStderr;
            ExitReason = Tr($"MCP 服务器进程已退出（退出码 {code}）", $"The MCP server process exited (exit code {code})") + (tail.Length > 0 ? Tr("：", ": ") + LastLine(tail) : string.Empty);
        }
        _output.Writer.TryComplete();
    }

    private static string LastLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var last = lines.Length > 0 ? lines[^1] : string.Empty;
        return last.Length > 160 ? last[..160] + "…" : last;
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            var reader = _process.StandardError;
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (_stderr)
                {
                    if (_stderr.Count >= StderrLines) _stderr.Dequeue();
                    _stderr.Enqueue(line);
                }
            }
        }
        catch
        {
        }
    }

    public async Task SendAsync(JsonNode message, CancellationToken ct)
    {
        var line = message.ToJsonString();
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process.HasExited) throw new IOException(ExitReason ?? Tr("MCP 服务器进程已退出", "The MCP server process has exited"));
            await _process.StandardInput.WriteAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.WriteAsync("\n".AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        // 先关闭 stdin，给服务器一点时间自行退出（规范建议），再结束进程树
        try { _process.StandardInput.Close(); } catch { }
        try
        {
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
        ProcessLauncher.KillTree(_process);
        _output.Writer.TryComplete();
        _process.Dispose();
    }
}

/// <summary>按 stdio 定义为每个会话启动一个进程。</summary>
public sealed class StdioBackend(Func<McpDefinition> definition) : IMcpBackend
{
    public Task<IMcpSession> StartSessionAsync(McpCaller caller, CancellationToken ct) =>
        Task.FromResult<IMcpSession>(StdioSession.Start(definition()));
}
