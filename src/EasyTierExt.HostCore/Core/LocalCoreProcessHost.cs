using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 以当前进程的权限直接启动 easytier-core：Windows（主程序以管理员运行）、已是 root 的 Unix 进程、
/// 以及核心带 cap_net_admin 文件能力的 Linux。核心以分离方式启动（<see cref="DetachedProcessLauncher"/>），
/// 不交给子进程托管，输出写入日志文件：主程序退出后核心继续运行，由下一次启动的主程序接管或结束。
/// </summary>
public sealed class LocalCoreProcessHost : ICoreProcessHost
{
    public static string DefaultDescription => Tr("本机直接启动", "started directly on this device");

    private readonly Func<DetachedLaunchSpec, StartedDetachedProcess> _launcher;

    /// <param name="launcher">分离启动进程的方式（测试注入）；默认 <see cref="DetachedProcessLauncher.Start"/>。</param>
    public LocalCoreProcessHost(string coreDirectory, string? description = null, Func<DetachedLaunchSpec, StartedDetachedProcess>? launcher = null)
    {
        ArgumentNullException.ThrowIfNull(coreDirectory);
        CoreDirectory = coreDirectory;
        CoreExePath = Path.Combine(coreDirectory, PlatformInfo.CoreExeName);
        CliExePath = Path.Combine(coreDirectory, PlatformInfo.CliExeName);
        Description = string.IsNullOrWhiteSpace(description) ? DefaultDescription : description;
        _launcher = launcher ?? DetachedProcessLauncher.Start;
    }

    public string CoreDirectory { get; }
    public string CoreExePath { get; }
    public string CliExePath { get; }
    public bool IsCoreAvailable => File.Exists(CoreExePath) && File.Exists(CliExePath);
    public string Description { get; }

    public Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        TryEnsureExecutable(CoreExePath);
        var logPath = request.LogPath ?? Path.Combine(Path.GetTempPath(), "easytier-ext-cores", request.NetworkId + CoreRunFiles.LogExtension);
        CoreRunFiles.PrepareLogFile(logPath);
        var started = _launcher(CreateLaunchSpec(CoreExePath, request.ConfigPath, request.RpcPort, request.DevName, logPath));
        var monitor = started.Process is not null ? CoreExitMonitor.WaitHandle : CoreExitMonitor.PollIdentity;
        var core = new DetachedCoreProcess(started.Identity, logPath, request.OnOutput, request.OnExited, monitor, started.Process).Begin();
        return Task.FromResult<ICoreProcess>(core);
    }

    /// <summary>核心命令行（与 2.0 之前的 EasyTierManager 一致）：<c>-c &lt;配置&gt; -r 127.0.0.1:&lt;端口&gt; [--dev-name &lt;名称&gt;] --disable-env-parsing</c>。</summary>
    public static IReadOnlyList<string> BuildArguments(string configPath, int rpcPort, string? devName)
    {
        var args = new List<string>
        {
            "-c",
            configPath,
            "-r",
            $"127.0.0.1:{rpcPort}"
        };
        if (!string.IsNullOrEmpty(devName))
        {
            args.Add("--dev-name");
            args.Add(devName);
        }
        // 密钥等取值可能包含 $，不做环境变量展开
        args.Add("--disable-env-parsing");
        return args;
    }

    /// <summary>分离启动核心的参数：工作目录为核心目录，stdout / stderr 追加写入 <paramref name="logPath"/>。</summary>
    public static DetachedLaunchSpec CreateLaunchSpec(string coreExePath, string configPath, int rpcPort, string? devName, string logPath) =>
        new(coreExePath, BuildArguments(configPath, rpcPort, devName), Path.GetDirectoryName(coreExePath)!, logPath);

    internal static void TryEnsureExecutable(string path)
    {
        try
        {
            PlatformInfo.EnsureExecutable(path);
        }
        catch
        {
            // 没有权限修改（例如安装在只读目录）时交给后续启动报错
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
