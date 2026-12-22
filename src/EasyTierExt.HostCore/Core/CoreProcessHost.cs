namespace EasyTierExt.HostCore.Core;

/// <summary>启动一个 easytier-core 实例所需的参数。</summary>
public sealed class CoreLaunchRequest
{
    public required string NetworkId { get; init; }

    /// <summary>运行时 TOML 配置文件的完整路径（由主程序写入数据目录）。</summary>
    public required string ConfigPath { get; init; }

    /// <summary>核心 RPC 监听端口（固定绑定 127.0.0.1）。</summary>
    public required int RpcPort { get; init; }

    /// <summary>TUN 网卡名；为 null 时不传 --dev-name（macOS 由系统分配 utunN）。</summary>
    public string? DevName { get; init; }

    /// <summary>
    /// 核心日志文件（stdout / stderr 直接写入，不经管道）。本机直接启动时使用；特权助手自己决定位置
    /// （root 专属目录），实际路径见 <see cref="ICoreProcess.LogPath"/>。为 null 时用临时目录。
    /// </summary>
    public string? LogPath { get; init; }

    /// <summary>核心输出的一行日志（从日志文件读取，第二个参数恒为 false）。可能在任意线程回调。</summary>
    public Action<string, bool>? OnOutput { get; init; }

    /// <summary>核心进程退出（参数为退出码，不是本进程的子进程时为 null）。可能在任意线程回调，且最多回调一次。</summary>
    public Action<int?>? OnExited { get; init; }
}

/// <summary>
/// 一个已启动的核心实例。核心以分离方式运行：主程序退出（更新后重启、崩溃）不影响它，
/// 下次启动的主程序按运行记录（<see cref="CoreRunRecord"/>）接管。
/// </summary>
public interface ICoreProcess
{
    int Id { get; }
    bool HasExited { get; }

    /// <summary>进程启动时间（<see cref="CoreProcessInspector.TryGetStartTime"/>），与 PID 一起识别进程；0 表示未知（不写运行记录）。</summary>
    long StartTime => 0;

    /// <summary>进程名（不含 .exe），与 PID、启动时间一起识别进程。</summary>
    string ProcessName => string.Empty;

    /// <summary>核心日志文件；为 null 表示没有。</summary>
    string? LogPath => null;

    /// <summary>结束核心进程（含子进程），最多等待 <paramref name="timeout"/>。</summary>
    Task StopAsync(TimeSpan timeout);

    /// <summary>不再监视、不再回调，进程继续运行（主程序为更新而退出）。</summary>
    void Detach()
    {
    }
}

/// <summary>
/// 负责以足够权限启动 easytier-core：
/// Windows 与已是 root 的 Unix 进程直接启动；普通权限的 Linux / macOS 经特权助手（pkexec / osascript 提权一次）启动。
/// 状态查询（easytier-cli 访问 127.0.0.1 RPC）与配置检查不需要特权，始终由主程序直接执行。
/// </summary>
public interface ICoreProcessHost : IAsyncDisposable
{
    string CoreExePath { get; }
    string CliExePath { get; }
    bool IsCoreAvailable { get; }

    /// <summary>启动方式说明，写入核心日志，例如“本机直接启动”或“特权助手（pkexec）”。</summary>
    string Description { get; }

    Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default);

    /// <summary>
    /// 提前准备启动环境：经特权助手启动时在此刻建立连接（弹出管理员授权），而不是等第一次启动网络。
    /// 默认空操作（直接启动 / 常驻助手可直连）。失败时抛出异常，之后启动网络仍会重新尝试。
    /// </summary>
    Task PrepareAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// 结束一个不归本次连接管理的分离核心（接管的、或特权助手已断开的）：必须先确认 PID、启动时间与进程名都相符。
    /// 默认在本进程内结束；经特权助手启动的 root 核心由助手结束（core.kill）。身份不符视为已退出。
    /// </summary>
    async Task KillDetachedAsync(CoreProcessIdentity identity, TimeSpan timeout) =>
        await CoreProcessInspector.KillAsync(identity, timeout).ConfigureAwait(false);

    /// <summary>之后的 <see cref="IAsyncDisposable.DisposeAsync"/> 不结束任何核心（更新后重启）。默认空操作。</summary>
    void KeepCoresOnDispose()
    {
    }
}

/// <summary><see cref="EasyTierManager.PrepareCoreHostAsync"/> 的结果：<see cref="Ready"/> 为 false 表示授权被拒绝或失败（应用继续可用）。</summary>
public sealed record CoreHostPrepareResult(bool Ready, string Message);
