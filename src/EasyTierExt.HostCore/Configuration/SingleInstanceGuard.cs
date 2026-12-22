using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>
/// 主程序单实例：同一数据目录（同一用户的同一份配置）只允许一个客户端运行，避免两个客户端同时管理同一批网络、
/// 抢同一个 TUN 网卡和端口。
/// 锁：数据目录 <c>run/client.lock</c> 以独占方式打开（Windows 为共享锁，Linux / macOS 为 flock），进程退出（含崩溃）时由系统释放。
/// 唤醒：持锁的实例监听本地管道，后启动的实例连上后发 <c>activate</c>，由前者显示主窗口，后者随即退出。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string ActivateMessage = "activate";
    public const string AlreadyRunningMessage = "EasyTier with Extension 已在运行（可从托盘 / 菜单栏图标打开主窗口）。";

    private readonly FileStream _lock;
    private readonly string _pipeName;
    private CancellationTokenSource? _listenCts;

    private SingleInstanceGuard(FileStream lockStream, string pipeName)
    {
        _lock = lockStream;
        _pipeName = pipeName;
    }

    public static string LockPath(string appDataRoot) => Path.Combine(appDataRoot, "run", "client.lock");

    /// <summary>按数据目录区分的管道名（不同用户、不同数据目录互不影响）。</summary>
    public static string PipeName(string appDataRoot)
    {
        var normalized = Path.GetFullPath(appDataRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows()) normalized = normalized.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "EasyTierWithExtension-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// 取得单实例锁；已被其他实例持有时在 <paramref name="wait"/> 内重试（用于更新后重启时等旧进程退出），仍拿不到返回 null。
    /// 锁文件无权访问（例如曾以 root 运行留下的文件）时抛出 <see cref="UnauthorizedAccessException"/>，调用方应放行启动。
    /// </summary>
    public static SingleInstanceGuard? TryAcquire(string appDataRoot, TimeSpan wait = default)
    {
        var path = LockPath(appDataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    fs.SetLength(0);
                    var pid = Encoding.ASCII.GetBytes(Environment.ProcessId.ToString());
                    fs.Write(pid);
                    fs.Flush();
                }
                catch
                {
                    // 写 PID 只为排查方便
                }
                return new SingleInstanceGuard(fs, PipeName(appDataRoot));
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline) return null;
                Thread.Sleep(200);
            }
        }
    }

    /// <summary>是否已有其他实例持锁（只探测，不保留锁）。</summary>
    public static bool IsHeldByAnother(string appDataRoot)
    {
        try
        {
            using var probe = TryAcquire(appDataRoot);
            return probe is null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>通知已运行的实例显示主窗口；对方没有响应时返回 false。</summary>
    public static bool TrySignalExisting(string appDataRoot, TimeSpan timeout)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName(appDataRoot), PipeDirection.Out);
            client.Connect((int)timeout.TotalMilliseconds);
            var bytes = Encoding.UTF8.GetBytes(ActivateMessage + "\n");
            client.Write(bytes);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>开始接受其他实例的唤醒请求（后台执行，<paramref name="onActivate"/> 在后台线程调用）。</summary>
    public void StartListening(Action onActivate)
    {
        if (_listenCts is not null) return;
        _listenCts = new CancellationTokenSource();
        var ct = _listenCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = CreateServer();
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var readTask = reader.ReadLineAsync(ct).AsTask();
                    var line = await readTask.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    if (string.Equals(line?.Trim(), ActivateMessage, StringComparison.Ordinal))
                    {
                        onActivate();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 单次连接出错（超时、对方断开、管道被占用）：稍后继续监听
                    try { await Task.Delay(500, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }, ct);
    }

    private NamedPipeServerStream CreateServer()
    {
        if (OperatingSystem.IsWindows())
        {
            // 以管理员运行时管道的默认 ACL 不允许未提权的同一用户写入：显式允许当前用户
            var security = new System.IO.Pipes.PipeSecurity();
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            if (user is not null)
            {
                security.AddAccessRule(new System.IO.Pipes.PipeAccessRule(user, System.IO.Pipes.PipeAccessRights.ReadWrite | System.IO.Pipes.PipeAccessRights.CreateNewInstance, System.Security.AccessControl.AccessControlType.Allow));
                return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            }
        }
        return new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    public void Dispose()
    {
        try { _listenCts?.Cancel(); } catch { }
        _lock.Dispose();
    }
}
