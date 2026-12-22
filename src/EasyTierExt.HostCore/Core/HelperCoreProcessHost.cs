using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 普通权限的 Linux / macOS 主程序经特权助手启动核心（界面侧）。
/// 首次 <see cref="StartAsync"/> 时在 <c>&lt;数据目录&gt;/run/core-helper.sock</c> 监听 Unix Domain Socket，写入 0600 令牌文件，
/// 用 pkexec / osascript 以管理员权限启动 <c>&lt;主程序&gt; --core-helper ...</c>，等待助手连接并校验令牌；
/// 之后经 JSON-RPC 请求助手以分离方式启动 / 停止核心：核心输出写入助手创建的日志文件（本端读取），助手报告退出。
/// 助手断开（或退出）时核心继续运行：各实例改为按 PID + 启动时间轮询是否退出（退出码未知），结束它们时重新连接助手并发送 core.kill。
/// 正常释放时发送 helper.shutdown（助手结束它启动的全部核心）；<see cref="KeepCoresOnDispose"/> 之后只断开连接，核心继续运行。
/// </summary>
public sealed partial class HelperCoreProcessHost : ICoreProcessHost
{
    public static readonly TimeSpan DefaultAuthorizationTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StartRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShutdownRequestTimeout = TimeSpan.FromSeconds(5);

    private readonly string _dataRoot;
    private readonly ICoreHelperLauncher _launcher;
    private readonly TimeSpan _authorizationTimeout;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private HelperSession? _session;
    private Task<HelperSession>? _connecting;
    private bool _disposed;

    /// <param name="daemonSocketPath">非 null 时优先连接 macOS 常驻特权助手（LaunchDaemon）的 socket，无需提权；连接失败时退回一次性助手。</param>
    /// <param name="expectedDaemonVersion">常驻助手必须报告的版本；不一致视为连接失败。</param>
    public HelperCoreProcessHost(string coreDirectory, string dataRootDirectory, ICoreHelperLauncher? launcher = null, TimeSpan? authorizationTimeout = null,
        string? daemonSocketPath = null, string? expectedDaemonVersion = null)
    {
        ArgumentNullException.ThrowIfNull(coreDirectory);
        ArgumentNullException.ThrowIfNull(dataRootDirectory);
        CoreExePath = Path.Combine(coreDirectory, PlatformInfo.CoreExeName);
        CliExePath = Path.Combine(coreDirectory, PlatformInfo.CliExeName);
        _dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRootDirectory));
        _launcher = launcher ?? CoreHelperLaunchers.CreateForCurrentPlatform();
        _authorizationTimeout = authorizationTimeout ?? DefaultAuthorizationTimeout;
        _daemonSocketPath = daemonSocketPath;
        _expectedDaemonVersion = expectedDaemonVersion;
        _description = daemonSocketPath is null
            ? CoreProcessHosts.HelperDescription(_launcher.Name)
            : CoreProcessHosts.DaemonDescription;
    }

    private readonly string? _daemonSocketPath;
    private readonly string? _expectedDaemonVersion;
    private string _description;
    private string? _daemonFailure;

    public string CoreExePath { get; }
    public string CliExePath { get; }
    public bool IsCoreAvailable => File.Exists(CoreExePath) && File.Exists(CliExePath);
    public string Description => Volatile.Read(ref _description);

    /// <summary>最近一次连接常驻助手失败的原因（随后退回了一次性助手）；没有失败时为 null。</summary>
    public string? DaemonFailure => Volatile.Read(ref _daemonFailure);

    /// <summary>下一次连接会弹出管理员授权（未连接，且不是可直接连上的常驻助手）。</summary>
    public bool RequiresElevationPrompt => !IsConnected && (_daemonSocketPath is null || DaemonFailure is not null);

    /// <summary>
    /// 提前建立助手连接（必要时此刻弹出管理员授权），使网络启动时不再等待授权。
    /// 授权被拒绝或失败时抛出异常；之后启动网络仍会重新尝试。
    /// </summary>
    public async Task PrepareAsync(CancellationToken ct = default) =>
        await GetSessionAsync(ct).ConfigureAwait(false);

    /// <summary>已与助手建立并通过鉴权的连接；为 false 时下一次启动会请求管理员授权。</summary>
    public bool IsConnected
    {
        get
        {
            lock (_sync)
            {
                return _session is { IsAlive: true };
            }
        }
    }

    public async Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = await GetSessionAsync(ct).ConfigureAwait(false);
        return await session.StartCoreAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>经助手（必要时重新连接、弹出授权）按 PID + 启动时间结束核心（core.kill）。</summary>
    public async Task KillDetachedAsync(CoreProcessIdentity identity, TimeSpan timeout)
    {
        if (!CoreProcessInspector.Matches(identity))
        {
            return;
        }
        var session = await GetSessionAsync(CancellationToken.None).ConfigureAwait(false);
        await session.KillCoreAsync(identity, timeout).ConfigureAwait(false);
    }

    private volatile bool _keepCoresOnDispose;

    /// <summary>之后释放时不发送 helper.shutdown，只断开连接：助手退出，核心继续运行（更新后重启）。</summary>
    public void KeepCoresOnDispose() => _keepCoresOnDispose = true;

    public async ValueTask DisposeAsync()
    {
        HelperSession? session;
        Task<HelperSession>? connecting;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            session = _session;
            _session = null;
            connecting = _connecting;
        }

        _disposeCts.Cancel();
        if (connecting is not null)
        {
            try
            {
                // 连接成功时 ConnectAndPublishAsync 发现已释放会自行关闭会话
                await connecting.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (session is not null)
        {
            await session.CloseAsync(sendShutdown: !_keepCoresOnDispose).ConfigureAwait(false);
        }
    }

    /// <summary>并发调用共享同一次提权与连接；失败后下一次调用重新尝试。</summary>
    private async Task<HelperSession> GetSessionAsync(CancellationToken ct)
    {
        Task<HelperSession> task;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is { IsAlive: true } alive)
            {
                return alive;
            }
            _connecting ??= Task.Run(ConnectAndPublishAsync);
            task = _connecting;
        }
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<HelperSession> ConnectAndPublishAsync()
    {
        try
        {
            var session = await ConnectAsync(_disposeCts.Token).ConfigureAwait(false);
            bool disposed;
            lock (_sync)
            {
                disposed = _disposed;
                if (!disposed)
                {
                    _session = session;
                }
            }
            if (disposed)
            {
                await session.CloseAsync(sendShutdown: true).ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(HelperCoreProcessHost));
            }
            return session;
        }
        finally
        {
            lock (_sync)
            {
                _connecting = null;
            }
        }
    }

    private void OnSessionEnded(HelperSession session)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_session, session))
            {
                _session = null;
            }
        }
    }

    /// <summary>连接常驻特权助手：不弹授权；版本与 <see cref="_expectedDaemonVersion"/> 不一致时抛出 <see cref="CoreDaemonVersionMismatchException"/>。</summary>
    private async Task<HelperSession> ConnectDaemonAsync(string socketPath, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(HelloTimeout);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), connectCts.Token).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        var session = new HelperSession(this, socket, [], null, new CancellationTokenSource(), null, null);
        try
        {
            await session.AuthenticateAsDaemonAsync(_expectedDaemonVersion, HelloTimeout, ct).ConfigureAwait(false);
        }
        catch
        {
            await session.CloseAsync(sendShutdown: false).ConfigureAwait(false);
            throw;
        }
        return session;
    }

    private async Task<HelperSession> ConnectAsync(CancellationToken ct)
    {
        if (_daemonSocketPath is not null)
        {
            try
            {
                var daemonSession = await ConnectDaemonAsync(_daemonSocketPath, ct).ConfigureAwait(false);
                Volatile.Write(ref _daemonFailure, null);
                Volatile.Write(ref _description, CoreProcessHosts.DaemonDescription);
                return daemonSession;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 常驻助手没有安装 / 没在运行 / 版本过旧：退回一次性助手（会弹出授权）
                Volatile.Write(ref _daemonFailure, ex.Message);
                Volatile.Write(ref _description, CoreProcessHosts.HelperDescription(_launcher.Name));
            }
        }

        var runDir = CoreHelperProtocol.GetRunDirectory(_dataRoot);
        CorePrivateFiles.CreateDirectory(runDir, enforceMode: true);

        string? fallbackDir = null;
        var socketPath = CoreHelperProtocol.GetPreferredSocketPath(_dataRoot);
        if (socketPath is null)
        {
            fallbackDir = CreateFallbackSocketDirectory();
            socketPath = Path.Combine(fallbackDir, CoreHelperProtocol.SocketFileName);
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(CoreHelperProtocol.TokenBytes));
        var tokenPath = Path.Combine(runDir, CoreHelperProtocol.BuildTokenFileName(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))));
        var launchCts = new CancellationTokenSource();
        Task<CoreHelperLaunchResult>? launcherTask = null;
        Socket accepted;
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            CorePrivateFiles.TryDelete(socketPath);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(1);
            CorePrivateFiles.WriteAllText(tokenPath, token);

            var processPath = Environment.ProcessPath
                ?? throw new InvalidOperationException(Tr("无法确定主程序路径，不能启动特权助手。", "Can't find the app's path, so the privileged helper can't be started."));
            var helperArgs = CoreHelperProtocol.BuildHelperArguments(socketPath, tokenPath, Environment.ProcessId, _dataRoot);
            var (exe, args) = CoreHelperLaunchers.ResolveHelperCommand(processPath, Environment.GetCommandLineArgs().FirstOrDefault(), helperArgs);
            launcherTask = _launcher.LaunchAsync(new CoreHelperLaunchInfo(exe, args, CoreExePath), launchCts.Token);
            accepted = await WaitForHelperAsync(listener, launcherTask, ct).ConfigureAwait(false);
        }
        catch
        {
            launchCts.Cancel();
            ObserveQuietly(launcherTask);
            CorePrivateFiles.TryDelete(tokenPath);
            if (fallbackDir is not null)
            {
                CorePrivateFiles.TryDeleteDirectory(fallbackDir);
            }
            throw;
        }
        finally
        {
            // 只接受一个连接：此后不再需要监听
            listener.Dispose();
            CorePrivateFiles.TryDelete(socketPath);
        }

        var session = new HelperSession(this, accepted, Encoding.UTF8.GetBytes(token), launcherTask, launchCts, tokenPath, fallbackDir);
        try
        {
            await session.AuthenticateAsync(HelloTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.CloseAsync(sendShutdown: false).ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                throw;
            }
            // 助手在鉴权前退出时附上它的错误输出（pkexec 下助手的 stderr 由启动器收集）
            if (launcherTask is { IsCompletedSuccessfully: true } && launcherTask.Result.ErrorOutput.Length > 0)
            {
                throw new InvalidOperationException(CoreHelperLaunchers.AppendDetail(ex.Message, launcherTask.Result.ErrorOutput), ex);
            }
            throw;
        }
        // 助手读取后已删除令牌文件，这里再确认一次
        CorePrivateFiles.TryDelete(tokenPath);
        return session;
    }

    /// <summary>等待助手连接：最多 <see cref="_authorizationTimeout"/>（用户输入密码）；启动器先失败（取消授权等）时报错。</summary>
    private async Task<Socket> WaitForHelperAsync(Socket listener, Task<CoreHelperLaunchResult> launcherTask, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_authorizationTimeout);
        var acceptTask = listener.AcceptAsync(timeoutCts.Token).AsTask();
        ObserveQuietly(acceptTask);
        Task? watchLauncher = launcherTask;
        try
        {
            while (true)
            {
                var done = watchLauncher is null
                    ? await Task.WhenAny(acceptTask).ConfigureAwait(false)
                    : await Task.WhenAny(acceptTask, watchLauncher).ConfigureAwait(false);
                if (done == acceptTask)
                {
                    try
                    {
                        return await acceptTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException(Tr($"等待管理员授权超时（{(int)_authorizationTimeout.TotalSeconds} 秒），网络未启动。", $"Timed out waiting for admin authorization ({(int)_authorizationTimeout.TotalSeconds} seconds). The network was not started."));
                    }
                }

                CoreHelperLaunchResult result;
                try
                {
                    result = await launcherTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not InvalidOperationException)
                {
                    throw new InvalidOperationException(Tr($"无法启动特权助手：{ex.Message}", $"Can't start the privileged helper: {ex.Message}"), ex);
                }
                if (result.ExitCode == 0 && _launcher.HelperOutlivesLauncher)
                {
                    // osascript 已把助手放到后台：继续等待连接
                    watchLauncher = null;
                    continue;
                }
                throw new InvalidOperationException(_launcher.DescribeFailure(result));
            }
        }
        finally
        {
            timeoutCts.Cancel();
        }
    }

    private static string CreateFallbackSocketDirectory()
    {
        var root = CoreHelperProtocol.GetFallbackSocketRoot();
        uint uid = OperatingSystem.IsWindows() ? 0u : CoreNative.GetUid();
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var dir = Path.Combine(root, CoreHelperProtocol.BuildFallbackDirectoryName(uid, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))));
            if (Directory.Exists(dir) || File.Exists(dir))
            {
                continue;
            }
            CorePrivateFiles.CreateDirectory(dir, enforceMode: true);
            if (CoreHelperValidation.IsLink(new DirectoryInfo(dir)))
            {
                continue;
            }
            return dir;
        }
        throw new IOException(Tr("无法创建特权助手的通信目录。", "Can't create the privileged helper's communication folder."));
    }

    private static void ObserveQuietly(Task? task) =>
        task?.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    [GeneratedRegex(@"^IPC Error -?\d+: (.*)$", RegexOptions.Singleline)]
    private static partial Regex IpcErrorRegex();

    /// <summary>把 JSON-RPC 层的异常换成给用户看的中文说明。</summary>
    internal static Exception TranslateError(Exception ex) => ex switch
    {
        TimeoutException => new InvalidOperationException(Tr("特权助手无响应，请重试。", "The privileged helper isn't responding. Try again."), ex),
        IOException or ObjectDisposedException or SocketException => new InvalidOperationException(Tr("与特权助手的连接已断开，请重试。", "The connection to the privileged helper was lost. Try again."), ex),
        InvalidOperationException ioe when IpcErrorRegex().Match(ioe.Message) is { Success: true } m =>
            new InvalidOperationException(m.Groups[1].Value, ex),
        _ => ex
    };

    /// <summary>一次提权得到的助手连接。</summary>
    private sealed class HelperSession
    {
        private readonly HelperCoreProcessHost _owner;
        private readonly Socket _socket;
        private readonly NetworkStream _stream;
        private readonly JsonRpcPipeConnection _connection;
        private readonly byte[] _token;
        private readonly Task<CoreHelperLaunchResult>? _launcherTask;
        private readonly CancellationTokenSource _launchCts;
        private readonly string? _tokenPath;
        private readonly string? _fallbackDirectory;
        private readonly TaskCompletionSource<int> _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // JsonRpcPipeConnection 为每条通知单独 Task.Run：按 seq 恢复顺序后交给单个分发循环
        private readonly Channel<Action> _dispatch = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
        private readonly object _orderLock = new();
        private readonly SortedDictionary<long, Action> _outOfOrder = [];
        private long _nextSeq = 1;

        private readonly object _registryLock = new();
        private readonly Dictionary<int, (string NetworkId, DetachedCoreProcess Process)> _byPid = [];
        private readonly HashSet<string> _starting = new(StringComparer.Ordinal);
        private bool _failed;

        private Task? _dispatchLoop;
        private volatile bool _authenticated;
        private int _alive = 1;
        private int _closed;

        public HelperSession(HelperCoreProcessHost owner, Socket socket, byte[] token, Task<CoreHelperLaunchResult>? launcherTask,
            CancellationTokenSource launchCts, string? tokenPath, string? fallbackDirectory)
        {
            _owner = owner;
            _socket = socket;
            _stream = new NetworkStream(socket, ownsSocket: false);
            _connection = new JsonRpcPipeConnection(_stream);
            _token = token;
            _launcherTask = launcherTask;
            _launchCts = launchCts;
            _tokenPath = tokenPath;
            _fallbackDirectory = fallbackDirectory;
        }

        public bool IsAlive => _authenticated && Volatile.Read(ref _alive) == 1;

        public async Task AuthenticateAsync(TimeSpan timeout, CancellationToken ct)
        {
            _connection.Disconnected += OnDisconnected;
            _dispatchLoop = Task.Run(DispatchLoopAsync);
            _connection.Start(HandleRequestAsync, HandleNotificationAsync);
            try
            {
                await _hello.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException(Tr("特权助手未在规定时间内完成鉴权，已断开连接。", "The privileged helper didn't finish authentication in time and was disconnected."));
            }
        }

        /// <summary>
        /// 常驻助手的握手：主程序是客户端，发 <c>daemon.hello</c> 取得版本；对端身份由守护进程按 uid 校验，这里没有令牌。
        /// </summary>
        public async Task AuthenticateAsDaemonAsync(string? expectedVersion, TimeSpan timeout, CancellationToken ct)
        {
            _connection.Disconnected += OnDisconnected;
            _dispatchLoop = Task.Run(DispatchLoopAsync);
            _connection.Start(HandleRequestAsync, HandleNotificationAsync);
            DaemonHelloResult? hello;
            try
            {
                hello = await _connection.SendRequestAsync<DaemonHelloResult>(CoreHelperProtocol.DaemonHello, null, ct)
                    .WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException(Tr("常驻特权助手未在规定时间内应答。", "The persistent privileged helper didn't respond in time."));
            }
            if (hello?.Ok != true)
            {
                throw new InvalidOperationException(Tr("常驻特权助手拒绝了连接。", "The persistent privileged helper refused the connection."));
            }
            if (expectedVersion is not null && !CoreDaemonVersion.IsSame(hello.Version, expectedVersion))
            {
                throw new CoreDaemonVersionMismatchException(hello.Version, expectedVersion);
            }
            _authenticated = true;
            _hello.TrySetResult(0);
        }

        /// <summary>读取配置文件内容（主程序自己写的文件）；不存在、过大或读取失败时返回 null，由助手按路径校验并给出说明。</summary>
        private static string? TryReadConfigText(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > CoreHelperValidation.MaxConfigTextLength)
                {
                    return null;
                }
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public async Task<ICoreProcess> StartCoreAsync(CoreLaunchRequest request, CancellationToken ct)
        {
            lock (_registryLock)
            {
                if (!IsAlive || _failed)
                {
                    throw new InvalidOperationException(Tr("与特权助手的连接已断开，请重试。", "The connection to the privileged helper was lost. Try again."));
                }
                if (!_starting.Add(request.NetworkId))
                {
                    throw new InvalidOperationException(Tr($"网络 {request.NetworkId} 正在启动", $"Network {request.NetworkId} is starting"));
                }
            }

            CoreStartResult? result;
            try
            {
                var configPath = Path.GetFullPath(request.ConfigPath);
                result = await _connection.SendRequestAsync<CoreStartResult>(CoreHelperProtocol.CoreStart, new CoreStartParams
                {
                    NetworkId = request.NetworkId,
                    // 助手只接受绝对路径，并在规范化后比较
                    ConfigPath = configPath,
                    // 同时发送配置内容：以 root 运行的助手把它写入私有目录交给核心，不让核心按用户目录里的路径读取
                    ConfigText = TryReadConfigText(configPath),
                    RpcPort = request.RpcPort,
                    DevName = string.IsNullOrEmpty(request.DevName) ? null : request.DevName
                }, ct).WaitAsync(StartRequestTimeout, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (_registryLock)
                {
                    _starting.Remove(request.NetworkId);
                }
                if (ex is OperationCanceledException)
                {
                    // 助手可能已经启动了核心：尽力停止，避免留下无人管理的实例
                    _ = StopAfterCancelAsync(request.NetworkId);
                    throw;
                }
                throw TranslateError(ex);
            }

            var identity = new CoreProcessIdentity(result?.Pid ?? 0, result?.StartTime ?? 0,
                string.IsNullOrEmpty(result?.ProcessName) ? CoreProcessInspector.ProcessNameOf(_owner.CoreExePath) : result.ProcessName);
            var session = this;
            var proc = new DetachedCoreProcess(identity, result?.LogPath, request.OnOutput, request.OnExited, CoreExitMonitor.External,
                stop: (p, timeout) => session.IsAlive && !session._failed
                    ? session.StopCoreAsync(request.NetworkId, timeout)
                    : _owner.KillDetachedAsync(p.Identity, timeout));
            bool sessionFailed;
            lock (_registryLock)
            {
                _starting.Remove(request.NetworkId);
                sessionFailed = _failed;
                if (!sessionFailed && identity.Pid > 0)
                {
                    _byPid[identity.Pid] = (request.NetworkId, proc);
                }
            }
            proc.Begin();
            if (sessionFailed)
            {
                // 启动成功的应答到达后连接随即断开：核心继续运行，改为轮询
                proc.BeginPollingIdentity();
            }
            return proc;
        }

        public async Task StopCoreAsync(string networkId, TimeSpan timeout)
        {
            if (!IsAlive)
            {
                return;
            }
            var timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 0, 30000);
            try
            {
                await _connection.SendRequestAsync<HelperOkResult>(CoreHelperProtocol.CoreStop, new CoreStopParams
                {
                    NetworkId = networkId,
                    TimeoutMs = timeoutMs
                }).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs) + TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw TranslateError(ex);
            }
        }

        /// <summary>请求助手按 PID + 启动时间结束核心（core.kill）。</summary>
        public async Task KillCoreAsync(CoreProcessIdentity identity, TimeSpan timeout)
        {
            var timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 0, 30000);
            try
            {
                await _connection.SendRequestAsync<CoreKillResult>(CoreHelperProtocol.CoreKill, new CoreKillParams
                {
                    Pid = identity.Pid,
                    StartTime = identity.StartTime,
                    TimeoutMs = timeoutMs
                }).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs) + TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw TranslateError(ex);
            }
        }

        private async Task StopAfterCancelAsync(string networkId)
        {
            try
            {
                await StopCoreAsync(networkId, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        public async Task CloseAsync(bool sendShutdown)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }
            if (sendShutdown && IsAlive)
            {
                try
                {
                    await _connection.SendRequestAsync<HelperOkResult>(CoreHelperProtocol.HelperShutdown)
                        .WaitAsync(ShutdownRequestTimeout).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            MarkEnded();
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { await _connection.DisposeAsync().ConfigureAwait(false); } catch { }
            try { _stream.Dispose(); } catch { }
            try { _socket.Dispose(); } catch { }
            if (_dispatchLoop is not null)
            {
                try
                {
                    await _dispatchLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (_launcherTask is not null)
            {
                try
                {
                    // pkexec 与助手同生命周期，助手退出后随之结束
                    await _launcherTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch
                {
                    _launchCts.Cancel();
                    ObserveQuietly(_launcherTask);
                }
            }
            if (_tokenPath is not null)
            {
                CorePrivateFiles.TryDelete(_tokenPath);
            }
            if (_fallbackDirectory is not null)
            {
                CorePrivateFiles.TryDeleteDirectory(_fallbackDirectory);
            }
        }

        private void OnDisconnected()
        {
            if (MarkEnded())
            {
                _ = Task.Run(() => CloseAsync(sendShutdown: false));
            }
        }

        /// <summary>标记会话结束：剩余实例在已排队的通知之后统一回调退出（-1）。返回是否由本次调用标记。</summary>
        private bool MarkEnded()
        {
            if (Interlocked.Exchange(ref _alive, 0) == 0)
            {
                return false;
            }
            _hello.TrySetException(new InvalidOperationException(Tr("特权助手在完成鉴权前断开了连接。", "The privileged helper disconnected before finishing authentication.")));
            _owner.OnSessionEnded(this);
            if (!_dispatch.Writer.TryWrite(FailAll))
            {
                FailAll();
            }
            _dispatch.Writer.TryComplete();
            return true;
        }

        /// <summary>连接已断开：核心继续运行，各实例改为按 PID + 启动时间轮询是否退出（启动时间未知的旧版助手视为已退出）。</summary>
        private void FailAll()
        {
            List<DetachedCoreProcess> running;
            lock (_registryLock)
            {
                _failed = true;
                running = [.. _byPid.Values.Select(v => v.Process)];
                _byPid.Clear();
                // 启动中的实例由 StartCoreAsync 根据应答或异常收尾
            }
            foreach (var proc in running)
            {
                proc.BeginPollingIdentity();
            }
        }

        private async Task DispatchLoopAsync()
        {
            await foreach (var action in _dispatch.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    action();
                }
                catch
                {
                }
            }
        }

        private Task<object?> HandleRequestAsync(string method, JsonElement? @params)
        {
            if (!string.Equals(method, CoreHelperProtocol.HelperHello, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(Tr($"不支持的请求：{method}", $"Unsupported request: {method}"));
            }
            if (_hello.Task.IsCompleted)
            {
                throw new InvalidOperationException(Tr("重复的鉴权请求", "Duplicate authentication request"));
            }

            HelperHelloParams hello;
            try
            {
                hello = CoreHelperProtocol.ParseParams<HelperHelloParams>(@params);
            }
            catch (InvalidOperationException)
            {
                hello = new HelperHelloParams();
            }
            var provided = Encoding.UTF8.GetBytes(hello.Token ?? string.Empty);
            if (!CryptographicOperations.FixedTimeEquals(provided, _token))
            {
                _hello.TrySetException(new InvalidOperationException(Tr("特权助手鉴权失败：令牌不匹配，已断开连接。", "Privileged helper authentication failed: the token doesn't match. Disconnected.")));
                throw new InvalidOperationException(Tr("令牌无效", "Invalid token"));
            }
            _authenticated = true;
            _hello.TrySetResult(hello.Pid);
            return Task.FromResult<object?>(new HelperOkResult { Ok = true });
        }

        private Task HandleNotificationAsync(string method, JsonElement? @params)
        {
            if (!_authenticated)
            {
                return Task.CompletedTask;
            }
            try
            {
                switch (method)
                {
                    case CoreHelperProtocol.CoreOutput:
                    {
                        var n = CoreHelperProtocol.ParseParams<CoreOutputNotification>(@params);
                        Enqueue(n.Seq, () => RouteOutput(n));
                        break;
                    }
                    case CoreHelperProtocol.CoreExited:
                    {
                        var n = CoreHelperProtocol.ParseParams<CoreExitedNotification>(@params);
                        Enqueue(n.Seq, () => RouteExited(n));
                        break;
                    }
                }
            }
            catch (InvalidOperationException)
            {
            }
            return Task.CompletedTask;
        }

        private void Enqueue(long seq, Action action)
        {
            lock (_orderLock)
            {
                if (seq <= 0)
                {
                    _dispatch.Writer.TryWrite(action);
                    return;
                }
                if (seq < _nextSeq)
                {
                    return;
                }
                _outOfOrder[seq] = action;
                if (_outOfOrder.Count > 1024)
                {
                    // 理论上不会缺号；万一缺失也不能让后续通知永远等待
                    _nextSeq = _outOfOrder.Keys.First();
                }
                while (_outOfOrder.Remove(_nextSeq, out var next))
                {
                    _dispatch.Writer.TryWrite(next);
                    _nextSeq++;
                }
            }
        }

        private DetachedCoreProcess? FindLocked(string networkId, int pid) =>
            pid > 0 && _byPid.TryGetValue(pid, out var entry) && string.Equals(entry.NetworkId, networkId, StringComparison.Ordinal)
                ? entry.Process
                : null;

        /// <summary>旧版助手经 core.output 转发的输出；新版助手的输出从日志文件读取。</summary>
        private void RouteOutput(CoreOutputNotification n)
        {
            DetachedCoreProcess? proc;
            lock (_registryLock)
            {
                proc = FindLocked(n.NetworkId, n.Pid);
            }
            proc?.DeliverOutput(n.Line);
        }

        private void RouteExited(CoreExitedNotification n)
        {
            DetachedCoreProcess? proc;
            lock (_registryLock)
            {
                proc = FindLocked(n.NetworkId, n.Pid);
                if (proc is not null)
                {
                    _byPid.Remove(n.Pid);
                }
            }
            proc?.ReportExit(n.ExitCode);
        }
    }
}
