using System.Net.Sockets;
using EasyTierExt.HostCore.Platform;

namespace EasyTierExt.HostCore.Core;

/// <summary>macOS 常驻特权助手（LaunchDaemon）使用的固定路径与名称。</summary>
public static class CoreDaemonPaths
{
    public const string Label = "com.easytier-ext.corehelper";
    public const string HelperToolsRoot = "/Library/PrivilegedHelperTools";
    public const string LaunchDaemonsDirectory = "/Library/LaunchDaemons";
    public const string SocketDirectory = "/var/run/" + Label;
    public const string LogPath = "/var/log/" + Label + ".log";

    /// <summary>安装目录（root:wheel，用户不可写）：整份 Contents/MacOS 的副本，含 EasyTierClient 与 core/。</summary>
    public const string InstallDirectory = HelperToolsRoot + "/" + Label;

    public const string PlistPath = LaunchDaemonsDirectory + "/" + Label + ".plist";

    public static string GetSocketPath(uint uid, string socketDirectory = SocketDirectory) =>
        Path.Combine(socketDirectory, uid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".sock");

    /// <summary>安装目录里的主程序（守护进程可执行文件）。</summary>
    public static string GetInstalledExecutable(string installDirectory = InstallDirectory) =>
        Path.Combine(installDirectory, PlatformInfo.ClientExecutableName);
}

/// <summary>守护进程命令行：<c>--core-daemon --uid &lt;uid&gt; --version &lt;版本&gt;</c>。</summary>
public sealed record CoreDaemonArguments(uint Uid, string Version)
{
    public const string DaemonArg = "--core-daemon";
    public const string UidArg = "--uid";
    public const string VersionArg = "--version";

    public static bool TryParse(IReadOnlyList<string> args, out CoreDaemonArguments? parsed, out string error)
    {
        parsed = null;
        string? uidText = null, version = null;
        int i = 0;
        if (args.Count > 0 && string.Equals(args[0], DaemonArg, StringComparison.Ordinal))
        {
            i = 1;
        }
        for (; i < args.Count; i++)
        {
            var name = args[i];
            if (i + 1 >= args.Count)
            {
                error = $"参数 {name} 缺少取值";
                return false;
            }
            var value = args[++i];
            switch (name)
            {
                case UidArg: uidText = value; break;
                case VersionArg: version = value; break;
                default:
                    error = $"未知参数：{name}";
                    return false;
            }
        }
        if (string.IsNullOrWhiteSpace(uidText) || string.IsNullOrWhiteSpace(version))
        {
            error = "缺少必需参数（--uid、--version）";
            return false;
        }
        if (!uint.TryParse(uidText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var uid))
        {
            error = $"uid 无效：{uidText}";
            return false;
        }
        parsed = new CoreDaemonArguments(uid, version.Trim());
        error = string.Empty;
        return true;
    }

    /// <summary>写入 LaunchDaemon plist 的 ProgramArguments（含可执行文件）。</summary>
    public static IReadOnlyList<string> BuildProgramArguments(string executablePath, uint uid, string version) =>
    [
        executablePath, DaemonArg, UidArg, uid.ToString(System.Globalization.CultureInfo.InvariantCulture), VersionArg, version
    ];
}

/// <summary>守护进程对连接对端的身份判断。</summary>
public static class PeerUidPolicy
{
    /// <summary>只接受配置的用户（<paramref name="allowedUid"/>）与 root；读取不到对端 uid（null）一律拒绝。</summary>
    public static bool IsAllowed(uint? peerUid, uint allowedUid) => peerUid is { } uid && (uid == 0 || uid == allowedUid);
}

/// <summary>守护进程执行的核心必须位于 root 专属的安装目录：路径在受信任目录下、沿途无符号链接、无组 / 其他用户可写位。</summary>
public static class CoreDaemonSecurity
{
    /// <summary>返回 null 表示通过；<paramref name="trustedRoot"/> 为 null 时不检查（测试）。</summary>
    public static string? ValidateExecutableLocation(string executablePath, string? trustedRoot)
    {
        if (trustedRoot is null)
        {
            return null;
        }
        var root = CoreHelperValidation.NormalizeDirectory(trustedRoot);
        var full = Path.GetFullPath(executablePath);
        var rootWithSep = root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootWithSep, comparison))
        {
            return $"核心程序不在受信任目录 {root} 下：{executablePath}";
        }

        FileSystemInfo info = new FileInfo(full);
        while (true)
        {
            if (!info.Exists)
            {
                return $"找不到核心程序：{full}";
            }
            if (CoreHelperValidation.IsLink(info))
            {
                return $"受信任目录内不允许符号链接：{info.FullName}";
            }
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(info.FullName);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                {
                    return $"{info.FullName} 对其他用户可写，拒绝以 root 执行";
                }
            }
            if (CoreHelperValidation.PathEquals(CoreHelperValidation.NormalizeDirectory(info.FullName), root))
            {
                return null;
            }
            var parent = Path.GetDirectoryName(info.FullName);
            if (parent is null)
            {
                return "核心程序路径无效";
            }
            info = new DirectoryInfo(parent);
        }
    }
}

/// <summary>守护进程的可注入部分（测试用）；默认值即正式运行时的行为。</summary>
public sealed class CoreDaemonOptions
{
    public string SocketDirectory { get; init; } = CoreDaemonPaths.SocketDirectory;

    /// <summary>读取对端 uid；返回 null 的连接被拒绝。默认用 getpeereid / SO_PEERCRED。</summary>
    public Func<Socket, uint?> GetPeerUid { get; init; } = DefaultGetPeerUid;

    /// <summary>每个连接使用的服务选项模板（核心路径、进程启动器等）；<see cref="CoreHelperServerOptions.DaemonVersion"/> 等由守护进程覆盖。</summary>
    public CoreHelperServerOptions ServerOptions { get; init; } = new();

    /// <summary>非 null 时，核心必须位于该目录下且不可被其他用户改写（见 <see cref="CoreDaemonSecurity"/>）。</summary>
    public string? TrustedExecutableRoot { get; init; } = CoreDaemonPaths.InstallDirectory;

    /// <summary>Unix 上给 socket 目录设 0755、socket 设 0600 并 chown 给用户（测试时关闭）。</summary>
    public bool ApplyUnixOwnership { get; init; } = !OperatingSystem.IsWindows();

    public int MaxConcurrentConnections { get; init; } = 8;

    private static uint? DefaultGetPeerUid(Socket socket) =>
        OperatingSystem.IsWindows() ? null : CoreNative.GetPeerUid(socket);
}

/// <summary>
/// macOS 常驻特权助手（LaunchDaemon，root）：在固定的 root 专属目录监听 <c>&lt;uid&gt;.sock</c>，
/// 只接受对端 uid 等于配置用户（或 root）的连接；每个连接由 <see cref="CoreHelperServer.ServeAsync"/> 提供与特权助手相同的
/// core.start / core.stop / core.kill / core.exited 服务。核心以分离方式运行：只有 helper.shutdown（主程序正常退出）结束该连接启动的核心，
/// 连接断开、守护进程退出或重装都不影响已运行的核心。
/// </summary>
public sealed class CoreDaemon
{
    public const int ExitOk = 0;
    public const int ExitInvalidArguments = 1;
    public const int ExitUntrustedCore = 4;
    public const int ExitListenFailed = 5;

    private readonly CoreDaemonArguments _args;
    private readonly CoreDaemonOptions _options;

    public CoreDaemon(CoreDaemonArguments arguments, CoreDaemonOptions? options = null)
    {
        _args = arguments ?? throw new ArgumentNullException(nameof(arguments));
        _options = options ?? new CoreDaemonOptions();
    }

    public string SocketPath => CoreDaemonPaths.GetSocketPath(_args.Uid, _options.SocketDirectory);

    /// <summary>监听成功后触发（测试等待用）。</summary>
    public event Action? Listening;

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        if (CoreDaemonSecurity.ValidateExecutableLocation(_options.ServerOptions.CoreExePath, _options.TrustedExecutableRoot) is { } securityError)
        {
            WriteError(securityError);
            return ExitUntrustedCore;
        }

        Socket listener;
        try
        {
            listener = Listen();
        }
        catch (Exception ex)
        {
            WriteError($"无法监听 {SocketPath}：{ex.Message}");
            return ExitListenFailed;
        }

        var connections = new List<Task>();
        using var gate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentConnections));
        try
        {
            Listening?.Invoke();
            while (!ct.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    WriteError($"接受连接失败：{ex.Message}");
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }

                uint? peer = null;
                try
                {
                    peer = _options.GetPeerUid(client);
                }
                catch
                {
                }
                if (!PeerUidPolicy.IsAllowed(peer, _args.Uid))
                {
                    WriteError($"拒绝来自 uid {(peer?.ToString() ?? "未知")} 的连接");
                    try { client.Dispose(); } catch { }
                    continue;
                }
                if (!gate.Wait(0))
                {
                    WriteError("连接数已达上限，拒绝新连接");
                    try { client.Dispose(); } catch { }
                    continue;
                }

                var serverOptions = CreateServerOptions();
                var task = Task.Run(async () =>
                {
                    try
                    {
                        await new CoreHelperServer(serverOptions).ServeAsync(client, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        WriteError($"连接处理异常：{ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                });
                lock (connections)
                {
                    connections.RemoveAll(t => t.IsCompleted);
                    connections.Add(task);
                }
            }
        }
        finally
        {
            try { listener.Dispose(); } catch { }
            CorePrivateFiles.TryDelete(SocketPath);
            Task[] pending;
            lock (connections)
            {
                pending = [.. connections];
            }
            try
            {
                // 核心已分离运行：守护进程退出（重装、系统停止服务）不结束它们，下次连接时由主程序接管
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        return ExitOk;
    }

    private CoreHelperServerOptions CreateServerOptions()
    {
        var t = _options.ServerOptions;
        return new CoreHelperServerOptions
        {
            CoreExePath = t.CoreExePath,
            CoreProcessName = t.CoreProcessName,
            StartDetached = t.StartDetached,
            IsParentAlive = t.IsParentAlive,
            ParentCheckInterval = t.ParentCheckInterval,
            TargetRid = t.TargetRid,
            CoreLogRoot = t.CoreLogRoot,
            HelloTimeout = t.HelloTimeout,
            PrivateDirectoryRoot = t.PrivateDirectoryRoot,
            DaemonVersion = _args.Version,
            DaemonUid = _args.Uid
        };
    }

    private Socket Listen()
    {
        var dir = _options.SocketDirectory;
        Directory.CreateDirectory(dir);
        if (_options.ApplyUnixOwnership && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        var path = SocketPath;
        CorePrivateFiles.TryDelete(path);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            if (_options.ApplyUnixOwnership && !OperatingSystem.IsWindows())
            {
                // 绑定后立即收紧：属主改为配置的用户、权限 0600（目录本身只有 root 可写，其他用户本来也无法替换它）
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                CoreNative.TryChown(path, _args.Uid, uint.MaxValue);
            }
            listener.Listen(16);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private static void WriteError(string message)
    {
        try
        {
            Console.Error.WriteLine($"[core-daemon] {message}");
        }
        catch
        {
        }
    }
}
