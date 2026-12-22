using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 特权助手入口：主程序可执行文件以 <c>--core-helper ...</c> 参数被提权启动时，
/// 不初始化界面，直接进入助手模式（见 Program.Main）。
/// </summary>
public static class CoreHelperEntry
{
    public const string HelperArg = "--core-helper";

    /// <summary>
    /// 是否应由本入口处理：<c>--core-helper</c>（pkexec / osascript 提权启动的一次性助手）
    /// 或 <c>--core-daemon</c>（macOS LaunchDaemon 常驻助手）。Program.Main 无需区分，直接调用 <see cref="Run"/>。
    /// </summary>
    public static bool IsHelperInvocation(string[] args) => IsOneShotHelperInvocation(args) || IsDaemonInvocation(args);

    public static bool IsOneShotHelperInvocation(string[] args) =>
        args.Length > 0 && string.Equals(args[0], HelperArg, StringComparison.Ordinal);

    public static bool IsDaemonInvocation(string[] args) =>
        args.Length > 0 && string.Equals(args[0], CoreDaemonArguments.DaemonArg, StringComparison.Ordinal);

    /// <summary>运行特权助手或常驻守护进程，返回进程退出码。</summary>
    public static int Run(string[] args)
    {
        try
        {
            return IsDaemonInvocation(args)
                ? RunDaemonAsync(args).GetAwaiter().GetResult()
                : RunAsync(args).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            WriteError(Tr($"特权助手异常退出：{ex.Message}", $"The privileged helper exited unexpectedly: {ex.Message}"));
            return CoreHelperServer.ExitInvalidArguments;
        }
    }

    /// <summary>解析 <c>--core-daemon --uid N --version V</c> 并运行常驻守护进程；SIGTERM 等信号时结束全部核心再退出。</summary>
    public static async Task<int> RunDaemonAsync(IReadOnlyList<string> args, CoreDaemonOptions? options = null, CancellationToken ct = default)
    {
        if (!CoreDaemonArguments.TryParse(args, out var parsed, out var error) || parsed is null)
        {
            WriteError(error);
            return CoreHelperServer.ExitInvalidArguments;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signals = RegisterTerminationSignals(cts);
        try
        {
            return await new CoreDaemon(parsed, options).RunAsync(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            foreach (var registration in signals)
            {
                registration.Dispose();
            }
        }
    }

    /// <summary>
    /// 解析并校验参数，读取后立即删除令牌文件，连接主程序并提供服务。
    /// <paramref name="options"/> 仅供测试注入（核心路径、进程启动器、父进程检查等）。
    /// </summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CoreHelperServerOptions? options = null, CancellationToken ct = default)
    {
        if (!CoreHelperArguments.TryParse(args, out var parsed, out var error) || parsed is null)
        {
            WriteError(error);
            return CoreHelperServer.ExitInvalidArguments;
        }
        if (CoreHelperValidation.ValidateSocketPath(parsed.SocketPath, parsed.DataRoot, CoreHelperProtocol.GetFallbackSocketRoot()) is { } socketError)
        {
            WriteError(socketError);
            return CoreHelperServer.ExitInvalidArguments;
        }
        if (CoreHelperValidation.ValidateTokenFilePath(parsed.TokenFilePath, parsed.DataRoot) is { } tokenPathError)
        {
            WriteError(tokenPathError);
            return CoreHelperServer.ExitInvalidArguments;
        }

        string token;
        try
        {
            token = ReadAndDeleteTokenFile(parsed.TokenFilePath);
        }
        catch (Exception ex)
        {
            WriteError(ex.Message);
            return CoreHelperServer.ExitConnectFailed;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signals = RegisterTerminationSignals(cts);
        try
        {
            return await new CoreHelperServer(parsed, token, options).RunAsync(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            foreach (var registration in signals)
            {
                registration.Dispose();
            }
        }
    }

    /// <summary>
    /// 读取令牌（必须是不超过 4 KB 的普通文件，不能是符号链接），读取后删除。
    /// 检查与打开之间路径可能被换掉（root 打开时会跟随符号链接）：最多只读 4 KB + 1 字节，
    /// 且内容必须是主程序生成的 64 位小写十六进制令牌（<see cref="CoreHelperValidation.IsValidToken"/>），否则拒绝，不会发往 socket。
    /// </summary>
    public static string ReadAndDeleteTokenFile(string path)
    {
        var info = new FileInfo(path);
        bool isLink = CoreHelperValidation.IsLink(info);
        try
        {
            if (isLink || !info.Exists)
            {
                throw new InvalidOperationException(Tr($"令牌文件无效：{path}", $"Invalid token file: {path}"));
            }
            if (info.Length == 0 || info.Length > CoreHelperValidation.MaxTokenFileBytes)
            {
                throw new InvalidOperationException(Tr($"令牌文件无效：{path}", $"Invalid token file: {path}"));
            }
            var buffer = new byte[CoreHelperValidation.MaxTokenFileBytes + 1];
            int read = 0;
            using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                while (read < buffer.Length)
                {
                    int n = RandomAccess.Read(handle, buffer.AsSpan(read), read);
                    if (n <= 0)
                    {
                        break;
                    }
                    read += n;
                }
            }
            if (read == 0 || read > CoreHelperValidation.MaxTokenFileBytes)
            {
                throw new InvalidOperationException(Tr($"令牌文件无效：{path}", $"Invalid token file: {path}"));
            }
            var token = System.Text.Encoding.UTF8.GetString(buffer, 0, read).Trim();
            if (!CoreHelperValidation.IsValidToken(token))
            {
                throw new InvalidOperationException(Tr($"令牌文件无效：{path}", $"Invalid token file: {path}"));
            }
            return token;
        }
        finally
        {
            if (!isLink)
            {
                CorePrivateFiles.TryDelete(path);
            }
        }
    }

    /// <summary>Unix：SIGTERM / SIGINT / SIGHUP 时结束全部核心再退出（而不是被直接终止留下 root 核心）。</summary>
    private static List<PosixSignalRegistration> RegisterTerminationSignals(CancellationTokenSource cts)
    {
        var registrations = new List<PosixSignalRegistration>();
        if (OperatingSystem.IsWindows())
        {
            return registrations;
        }
        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
        {
            try
            {
                registrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }));
            }
            catch
            {
            }
        }
        return registrations;
    }

    private static void WriteError(string message)
    {
        try
        {
            Console.Error.WriteLine($"[core-helper] {message}");
        }
        catch
        {
        }
    }
}
