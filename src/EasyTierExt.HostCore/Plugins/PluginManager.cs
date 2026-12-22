using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Plugins;

public sealed class PluginManager : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly string _dataRootDirectory;
    private readonly EasyTierExt.HostCore.Platform.IChildProcessGuard _jobObject;
    private readonly Func<List<HostNetworkStatus>> _networksProvider;
    private readonly Func<string?, List<HostPeerInfo>> _peersProvider;
    private readonly DiscoveryService _discovery;
    private readonly IHostUiBridge _uiBridge;
    private readonly PortGateway? _gateway;

    private readonly ConcurrentDictionary<string, InstalledPluginInfo> _installed = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ActivePluginRuntime> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _expectedTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _externalTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lifecycleGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastFailure = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _desiredRunning = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _resumeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private Task? _pipeAcceptLoop;
    private Task? _resumeWatchLoop;
    private bool _disposed;

    public PluginManager(
        EasyTierExt.HostCore.Platform.IChildProcessGuard jobObject,
        Func<List<HostNetworkStatus>> networksProvider,
        Func<string?, List<HostPeerInfo>> peersProvider,
        DiscoveryService discovery,
        IHostUiBridge uiBridge,
        string? pipeNameOverride = null,
        string? dataRootDirectory = null,
        PortGateway? gateway = null)
    {
        _gateway = gateway;
        _jobObject = jobObject;
        _networksProvider = networksProvider;
        _peersProvider = peersProvider;
        _discovery = discovery;
        _uiBridge = uiBridge;
        // Linux / macOS 上名称带随机后缀（见 PipeEndpoint.CreateHostPipeName），Windows 与 1.x 相同
        _pipeName = pipeNameOverride ?? PipeEndpoint.CreateHostPipeName(Environment.ProcessId, OperatingSystem.IsWindows());
        _dataRootDirectory = dataRootDirectory ?? EasyTierExt.HostCore.Configuration.ClientConfigStore.GetDefaultAppDataRoot();

        _discovery.DiscoveryUpdated += OnDiscoveryUpdated;
    }

    /// <summary>
    /// 启动插件进程之前调用（参数为入口可执行文件完整路径与插件名称），例如 Windows 上先添加防火墙放行规则，
    /// 避免插件第一次监听时弹出系统防火墙提示。失败不影响启动。
    /// </summary>
    public Func<string, string, Task>? BeforeLaunchProgram { get; set; }

    /// <summary>
    /// 共享 .NET 运行时插件的宿主启动器路径（缺省为当前主程序 <see cref="Environment.ProcessPath"/>；测试可指定已发布主程序或 <c>dotnet</c>）。
    /// </summary>
    public string? HostRunnerExecutable { get; set; }

    /// <summary>传给插件的 <c>--pipe</c> 参数（所有平台都是 <c>\\.\pipe\&lt;name&gt;</c>，见 <see cref="PipeEndpoint"/>）。</summary>
    public string PipeFullName => PipeEndpoint.ToArgument(_pipeName);

    public void StartServer()
    {
        if (_pipeAcceptLoop is not null) return;
        var initialServer = CreateServerPipeInstance();
        _pipeAcceptLoop = Task.Run(() => AcceptPipeClientsLoopAsync(initialServer));
        _resumeWatchLoop = Task.Run(WatchSystemResumeLoopAsync);
    }

    /// <summary>
    /// Linux / macOS 上 NamedPipe 是临时目录里的 Unix Domain Socket：加 CurrentUserOnly，
    /// 套接字文件仅本人可访问，并拒绝其他用户的连接。Windows 保持 1.x 的选项。
    /// </summary>
    private NamedPipeServerStream CreateServerPipeInstance()
    {
        var options = PipeOptions.Asynchronous;
        if (!OperatingSystem.IsWindows())
        {
            options |= PipeOptions.CurrentUserOnly;
        }
        return new(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options);
    }

    public void SetInstalledPlugins(IEnumerable<InstalledPluginInfo> plugins)
    {
        _installed.Clear();
        foreach (var p in plugins)
        {
            p.Running = _running.ContainsKey(p.Manifest.Id);
            _installed[p.Manifest.Id] = p;
        }
        _uiBridge.OnPluginMenusChanged();
    }

    public IReadOnlyList<InstalledPluginInfo> GetInstalledPlugins()
    {
        foreach (var p in _installed.Values)
        {
            p.Running = _running.ContainsKey(p.Manifest.Id);
        }
        return [.. _installed.Values.OrderBy(x => x.Manifest.Name, StringComparer.Ordinal)];
    }

    public IReadOnlyList<(string PluginId, PluginMenuSpec Menu)> GetActivePluginMenus()
    {
        var menus = new List<(string, PluginMenuSpec)>();
        foreach (var plugin in _installed.Values.Where(x => x.Enabled).OrderBy(x => x.Manifest.Name, StringComparer.Ordinal))
        {
            foreach (var menu in plugin.Manifest.Menus)
            {
                menus.Add((plugin.Manifest.Id, menu));
            }
        }
        return menus;
    }

    public UiPageSchema? GetMenuSchema(string pluginId, string menuId)
    {
        if (_running.TryGetValue(pluginId, out var rt) && rt.Schemas.TryGetValue(menuId, out var schema))
        {
            return schema;
        }
        return null;
    }

    public Dictionary<string, JsonElement>? GetMenuValues(string pluginId, string menuId)
    {
        if (_running.TryGetValue(pluginId, out var rt) && rt.Values.TryGetValue(menuId, out var vals))
        {
            lock (vals)
            {
                return new Dictionary<string, JsonElement>(vals, vals.Comparer);
            }
        }
        return null;
    }

    /// <summary>插件最近一次意外退出或启动失败的原因（再次启动成功或手动停止后清除）；插件页面在插件未运行时显示。</summary>
    public string? GetLastFailure(string pluginId) => _lastFailure.TryGetValue(pluginId, out var reason) ? reason : null;

    /// <summary>插件本次运行了多久；未运行时为 null（页面据此判断插件是否迟迟没有发来界面）。</summary>
    public TimeSpan? GetRunningDuration(string pluginId) =>
        _running.TryGetValue(pluginId, out var rt) ? DateTime.UtcNow - rt.StartedAtUtc : null;

    public async Task StartPluginAsync(string pluginId)
    {
        var gate = _lifecycleGates.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 启动前清除上次的原因：插件启动即崩溃时，退出事件可能先于本方法返回记下原因，不能在启动成功后再清除
            if (!_running.ContainsKey(pluginId)) _lastFailure.TryRemove(pluginId, out _);
            try
            {
                await StartPluginCoreAsync(pluginId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _lastFailure[pluginId] = Tr($"启动失败：{ex.Message}", $"Failed to start: {ex.Message}");
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>退出代码的说明：.NET 未处理异常（0xE0434352）等以十六进制显示。</summary>
    internal static string DescribeExit(int exitCode) =>
        exitCode == 0 ? Tr("插件已退出", "Plugin exited") : Tr($"插件已退出（退出代码 0x{exitCode:X8}）", $"Plugin exited (exit code 0x{exitCode:X8})");

    private static bool IsDotnetMuxer(string executablePath) =>
        string.Equals(Path.GetFileNameWithoutExtension(executablePath), "dotnet", StringComparison.OrdinalIgnoreCase);

    private async Task StartPluginCoreAsync(string pluginId)
    {
        if (!_installed.TryGetValue(pluginId, out var info))
        {
            throw new KeyNotFoundException(Tr($"插件 {pluginId} 未安装。", $"Plugin {pluginId} is not installed."));
        }

        if (_running.ContainsKey(pluginId))
        {
            return;
        }

        var rid = PlatformInfo.Rid;
        if (!PluginPlatforms.Supports(info.Manifest.Platforms, rid))
        {
            var declared = PluginPlatforms.DescribeDeclared(info.Manifest.Platforms);
            throw new PlatformNotSupportedException(Tr($"插件“{info.Manifest.Name}”暂不支持当前平台（{rid}），插件声明支持：{declared}。", $"Plugin \"{info.Manifest.Name}\" doesn't support this platform ({rid}) yet. Supported: {declared}."));
        }

        // entry 是文件名，可写 X.exe（非 Windows 启动 X）或框架依赖插件的 X.dll
        var entryPath = PluginEntryResolver.ResolveFullPath(info.DirectoryPath, info.Manifest.Entry, rid);
        if (!File.Exists(entryPath))
        {
            throw new FileNotFoundException(Tr($"插件入口程序不存在: {entryPath}", $"Plugin entry program not found: {entryPath}"));
        }

        bool useHostDotnet = PluginRuntimes.UsesHostDotnet(info.Manifest.Runtime, info.Manifest.Entry);
        string launchExecutable;
        if (useHostDotnet)
        {
            launchExecutable = !string.IsNullOrWhiteSpace(HostRunnerExecutable)
                ? HostRunnerExecutable
                : Environment.ProcessPath
                    ?? throw new InvalidOperationException(Tr("无法确定主程序路径以启动插件。", "Can't determine host executable path to start the plugin."));
        }
        else
        {
            launchExecutable = entryPath;
            try
            {
                PlatformInfo.EnsureExecutable(entryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 不是本人所有的文件无法修改权限；若确实缺少可执行位，下面的 Process.Start 会给出明确错误
            }
        }

        if (BeforeLaunchProgram is { } beforeLaunch)
        {
            try
            {
                await beforeLaunch(launchExecutable, info.Manifest.Name).ConfigureAwait(false);
            }
            catch
            {
                // 例如防火墙规则添加失败：插件照常启动
            }
        }

        var token = Guid.NewGuid().ToString("N");
        _externalTokens.TryRemove(pluginId, out _);
        _expectedTokens[pluginId] = token;

        var psi = new ProcessStartInfo
        {
            FileName = launchExecutable,
            WorkingDirectory = info.DirectoryPath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // 界面语言（3.0.3 起）：插件按它显示中文或 English
        psi.Environment[EasyTierExt.Contracts.Localization.Lang.EnvVar] = EasyTierExt.Contracts.Localization.Lang.Current;
        var pluginDataDir = AppDataPaths.PluginDataDirectory(_dataRootDirectory, pluginId);
        Directory.CreateDirectory(pluginDataDir);

        if (useHostDotnet)
        {
            if (IsDotnetMuxer(launchExecutable))
            {
                psi.ArgumentList.Add(entryPath);
            }
            else
            {
                psi.ArgumentList.Add(PluginRuntimes.RunPluginArg);
                psi.ArgumentList.Add(entryPath);
                psi.ArgumentList.Add("--");
            }
        }

        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(PipeFullName);
        psi.ArgumentList.Add("--plugin-id");
        psi.ArgumentList.Add(pluginId);
        psi.ArgumentList.Add("--token");
        psi.ArgumentList.Add(token);
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(pluginDataDir);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException(Tr($"无法启动插件 {pluginId}", $"Can't start plugin {pluginId}"));
        _jobObject.AssignProcess(proc);

        var runtime = new ActivePluginRuntime(pluginId, proc);
        _running[pluginId] = runtime;
        _desiredRunning[pluginId] = 0;
        info.Running = true;

        void HandleProcessExited()
        {
            // 只移除本次启动的运行时：插件已被停止（或停止后又重新启动）时旧进程的退出事件不能影响新实例
            if (!_running.TryRemove(new KeyValuePair<string, ActivePluginRuntime>(pluginId, runtime)))
            {
                return;
            }
            int exitCode = 0;
            try { exitCode = proc.ExitCode; } catch { }
            try { proc.Dispose(); } catch { }
            _lastFailure[pluginId] = DescribeExit(exitCode);
            _discovery.UnregisterPlugin(pluginId);
            _gateway?.UnregisterPlugin(pluginId);
            if (_installed.TryGetValue(pluginId, out var p))
            {
                p.Running = false;
            }
            NotifyPluginStopped(pluginId);
        }

        proc.Exited += (_, _) => HandleProcessExited();
        proc.EnableRaisingEvents = true;
        if (proc.HasExited)
        {
            HandleProcessExited();
        }

        _uiBridge.OnPluginMenusChanged();
        await Task.CompletedTask;
    }

    public async Task StopPluginAsync(string pluginId)
    {
        var gate = _lifecycleGates.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopPluginCoreAsync(pluginId).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>在同一生命周期锁内先停止再启动插件，确保重启原子进行、不与其他启停操作交错。</summary>
    public async Task RestartPluginAsync(string pluginId)
    {
        var gate = _lifecycleGates.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopPluginCoreAsync(pluginId).ConfigureAwait(false);
            _lastFailure.TryRemove(pluginId, out _);
            try
            {
                await StartPluginCoreAsync(pluginId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _lastFailure[pluginId] = Tr($"启动失败：{ex.Message}", $"Failed to start: {ex.Message}");
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task StopPluginCoreAsync(string pluginId)
    {
        _desiredRunning.TryRemove(pluginId, out _);
        _lastFailure.TryRemove(pluginId, out _);
        _expectedTokens.TryRemove(pluginId, out _);
        _externalTokens.TryRemove(pluginId, out _);
        _discovery.UnregisterPlugin(pluginId);
        _gateway?.UnregisterPlugin(pluginId);

        if (_running.TryRemove(pluginId, out var rt))
        {
            if (rt.Connection is not null)
            {
                try
                {
                    await rt.Connection.SendNotificationAsync(IpcMethods.EventShutdown);
                }
                catch
                {
                }
            }

            if (rt.Process is not null)
            {
                if (!rt.Process.HasExited)
                {
                    try
                    {
                        await rt.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(1500));
                    }
                    catch
                    {
                    }

                    if (!rt.Process.HasExited)
                    {
                        try { rt.Process.Kill(entireProcessTree: true); } catch { }
                        // 等进程真正退出、释放文件后再返回：随后的更新 / 卸载要替换或删除插件目录（否则报“拒绝访问 clrjit.dll”）
                        try { await rt.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                    }
                }
                try { rt.Process.Dispose(); } catch { }
            }

            if (rt.Connection is not null)
            {
                await rt.Connection.DisposeAsync();
            }
        }

        if (_installed.TryGetValue(pluginId, out var info))
        {
            info.Running = false;
        }
        NotifyPluginStopped(pluginId);
        _uiBridge.OnPluginMenusChanged();
    }

    /// <summary>通知界面层插件已停止（关闭它的独立窗口等）；界面层的异常不影响停止流程。</summary>
    private void NotifyPluginStopped(string pluginId)
    {
        try
        {
            _uiBridge.OnPluginStopped(pluginId);
        }
        catch
        {
        }
    }

    public void RegisterExpectedTokenForExternalClient(string pluginId, string token)
    {
        _externalTokens[pluginId] = 0;
        _expectedTokens[pluginId] = token;
    }

    private async Task SendPluginNotificationSafeAsync(string pluginId, string method, object @params)
    {
        if (_running.TryGetValue(pluginId, out var rt) && rt.Connection is { } conn)
        {
            try
            {
                await conn.SendNotificationAsync(method, @params).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or OperationCanceledException)
            {
            }
        }
    }

    public Task SendUiActionAsync(string pluginId, EventUiActionParams action) =>
        SendPluginNotificationSafeAsync(pluginId, IpcMethods.EventUiAction, action);

    public async Task SendPageOpenedAsync(string pluginId, string menuId)
    {
        if (_running.TryGetValue(pluginId, out var rt) && rt.Connection is not null)
        {
            try
            {
                await rt.Connection.SendNotificationAsync(IpcMethods.EventPageOpened, new EventPageOpenedParams { MenuId = menuId });
            }
            catch
            {
            }
        }
    }

    public Task SendViewportChangedAsync(string pluginId, EventViewportChangedParams vp) =>
        SendPluginNotificationSafeAsync(pluginId, IpcMethods.EventViewportChanged, vp);

    /// <summary>shared_memory 模式：把 viewport 上的键鼠输入转发给插件（event.viewportInput）。</summary>
    public Task SendViewportInputAsync(string pluginId, EventViewportInputParams input) =>
        SendPluginNotificationSafeAsync(pluginId, IpcMethods.EventViewportInput, input);

    /// <summary>viewport 画面弹出 / 收回的状态变化（event.viewportPopoutChanged）。</summary>
    public Task SendViewportPopoutChangedAsync(string pluginId, string menuId, bool poppedOut) =>
        SendPluginNotificationSafeAsync(
            pluginId,
            IpcMethods.EventViewportPopoutChanged,
            new EventViewportPopoutChangedParams { MenuId = menuId, PoppedOut = poppedOut });

    private async Task BroadcastNotificationAsync(string method, object payload)
    {
        var connections = _running.Values
            .Select(rt => rt.Connection)
            .Where(c => c is not null)
            .Cast<JsonRpcPipeConnection>()
            .ToList();
        if (connections.Count == 0)
        {
            return;
        }

        var rawLine = JsonSerializer.Serialize(
            new { jsonrpc = "2.0", method, @params = payload },
            IpcJsonContext.Options);

        await Task.WhenAll(connections.Select(async conn =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var sendTask = conn.SendRawLineAsync(rawLine, cts.Token);
                var done = await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                if (done == sendTask)
                {
                    await sendTask.ConfigureAwait(false);
                }
                else
                {
                    // 避免未观察到的异常；不取消已开始写入的管道，防止系统休眠唤醒瞬间误杀健康管道
                    _ = sendTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch
            {
            }
        })).ConfigureAwait(false);
    }

    public Task BroadcastNetworksChangedAsync(List<HostNetworkStatus> networks) =>
        BroadcastNotificationAsync(IpcMethods.EventNetworksChanged, new EventNetworksChangedParams { Networks = networks });

    public Task BroadcastPeersUpdatedAsync(string networkId, List<HostPeerInfo> peers) =>
        BroadcastNotificationAsync(IpcMethods.EventPeersUpdated, new EventPeersUpdatedParams { NetworkId = networkId, Peers = peers });

    private void OnDiscoveryUpdated(string pluginId, List<ServicePeerInfo> peers)
    {
        _ = SendPluginNotificationSafeAsync(
            pluginId,
            IpcMethods.EventDiscoveryUpdated,
            new EventDiscoveryUpdatedParams { ServicePeers = peers });
    }

    private async Task AcceptPipeClientsLoopAsync(NamedPipeServerStream? server)
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                server ??= CreateServerPipeInstance();
                await server.WaitForConnectionAsync(_cts.Token);
                var connectedStream = server;
                server = CreateServerPipeInstance();
                _ = Task.Run(() => HandlePipeClientAsync(connectedStream));
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                server = null;
                break;
            }
            catch
            {
                server?.Dispose();
                server = null;
                await Task.Delay(200);
            }
        }
        server?.Dispose();
    }

    private async Task HandlePipeClientAsync(NamedPipeServerStream stream)
    {
        var conn = new JsonRpcPipeConnection(stream);
        string? authenticatedPluginId = null;

        conn.Disconnected += () =>
        {
            if (authenticatedPluginId is { } disconnectedId &&
                _running.TryGetValue(disconnectedId, out var rt) &&
                ReferenceEquals(rt.Connection, conn))
            {
                rt.Connection = null;
                if (rt.Process is null)
                {
                    _running.TryRemove(new KeyValuePair<string, ActivePluginRuntime>(disconnectedId, rt));
                }
                // 插件断开后不能再接收转发：注销它在网关与发现服务登记的服务
                _discovery.UnregisterPlugin(disconnectedId);
                _gateway?.UnregisterPlugin(disconnectedId);
                // 管道断开后插件无法再更新画面（插件随后也会自行退出）：关闭它的独立窗口
                NotifyPluginStopped(disconnectedId);
            }
            stream.Dispose();
        };

        conn.Start(async (method, @params) =>
        {
            if (method == IpcMethods.PluginHello)
            {
                var hello = @params?.Deserialize<PluginHelloParams>(IpcJsonContext.Options)
                    ?? throw new ArgumentException(Tr("无效的握手参数。", "Invalid handshake parameters."));

                if (!_expectedTokens.TryGetValue(hello.PluginId, out var expected) ||
                    !string.Equals(expected, hello.Token, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException(Tr("插件握手 Token 无效。", "Invalid plugin handshake token."));
                }

                ActivePluginRuntime rt;
                if (_running.TryGetValue(hello.PluginId, out var existingRt))
                {
                    rt = existingRt;
                }
                else if (_externalTokens.ContainsKey(hello.PluginId))
                {
                    rt = _running.GetOrAdd(hello.PluginId, id => new ActivePluginRuntime(id, null));
                }
                else
                {
                    throw new UnauthorizedAccessException(Tr("插件未处于运行状态。", "Plugin is not running."));
                }

                authenticatedPluginId = hello.PluginId;
                rt.Connection = conn;
                if (!_running.TryGetValue(hello.PluginId, out var currentRt) || !ReferenceEquals(currentRt, rt))
                {
                    rt.Connection = null;
                    throw new UnauthorizedAccessException(Tr("插件已停止。", "Plugin has stopped."));
                }
                return new PluginHelloResult
                {
                    HostVersion = Update.ClientUpdateService.GetCurrentVersion(),
                    UiFeatures = [.. EasyTierExt.Contracts.Models.UiFeatures.All],
                    // 宿主外壳能力（选择文件 / 文件夹），由界面层决定；测试替身等不支持时不返回
                    Features = BuildHostFeatures()
                };
            }

            if (authenticatedPluginId is null)
            {
                throw new UnauthorizedAccessException(Tr("请先完成 plugin.hello 握手。", "Complete the plugin.hello handshake first."));
            }

            switch (method)
            {
                case IpcMethods.HostGetNetworks:
                    return _networksProvider();

                case IpcMethods.HostGetPeers:
                {
                    var req = @params?.Deserialize<GetPeersParams>(IpcJsonContext.Options);
                    return _peersProvider(req?.NetworkId);
                }

                case IpcMethods.DiscoveryRegister:
                {
                    var req = @params?.Deserialize<DiscoveryRegisterParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少注册参数。", "Missing registration parameters."));
                    _discovery.RegisterService(authenticatedPluginId, req.Port, req.Proto, req.Meta, req.NetworkIds);
                    return new { ok = true };
                }

                case IpcMethods.DiscoveryUpdateMeta:
                {
                    var req = @params?.Deserialize<DiscoveryUpdateMetaParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少元数据参数。", "Missing metadata parameters."));
                    _discovery.UpdateMeta(authenticatedPluginId, req.Meta, req.NetworkIds);
                    return new { ok = true };
                }

                case IpcMethods.DiscoveryGetServicePeers:
                {
                    var req = @params?.Deserialize<GetPeersParams>(IpcJsonContext.Options);
                    return _discovery.GetServicePeers(authenticatedPluginId, req?.NetworkId);
                }

                case IpcMethods.UiSetSchema:
                {
                    var req = @params?.Deserialize<UiSetSchemaParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少 Schema 参数。", "Missing schema parameters."));
                    if (_running.TryGetValue(authenticatedPluginId, out var rt))
                    {
                        rt.Schemas.TryGetValue(req.MenuId, out var prevSchema);
                        if (rt.Values.TryGetValue(req.MenuId, out var dict))
                        {
                            lock (dict)
                            {
                                PruneSchemaValues(prevSchema, req.Schema, dict);
                            }
                        }
                        rt.Schemas[req.MenuId] = req.Schema;
                    }
                    _uiBridge.OnPluginSchemaUpdated(authenticatedPluginId, req.MenuId, req.Schema);
                    return new { ok = true };
                }

                case IpcMethods.UiUpdateValues:
                {
                    var req = @params?.Deserialize<UiUpdateValuesParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少 Values 参数。", "Missing values parameters."));
                    if (_running.TryGetValue(authenticatedPluginId, out var rt))
                    {
                        var dict = rt.Values.GetOrAdd(req.MenuId, _ => new Dictionary<string, JsonElement>());
                        lock (dict)
                        {
                            foreach (var (k, v) in req.Values)
                            {
                                dict[k] = v.Clone();
                            }
                        }
                    }
                    _uiBridge.OnPluginValuesUpdated(authenticatedPluginId, req.MenuId, req.Values);
                    return new { ok = true };
                }

                case IpcMethods.UiNavigateTo:
                {
                    var req = @params?.Deserialize<UiNavigateToParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少目标菜单参数。", "Missing target menu parameters."));
                    // 只能跳转到本插件清单声明的菜单（其他菜单没有页面，跳过去只会显示空白页）
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    _uiBridge.OnPluginNavigateRequested(authenticatedPluginId, req.MenuId);
                    return new { ok = true };
                }

                case IpcMethods.UiGetViewportHost:
                {
                    var req = @params?.Deserialize<UiGetViewportHostParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少菜单 ID。", "Missing menu ID."));
                    // 与 attachViewportSurface 一致：只为本插件声明的菜单创建槽位（hwnd 模式下是原生子窗口）
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    var modes = req.Modes?.Where(m => !string.IsNullOrWhiteSpace(m)).Take(8).ToArray();
                    return await _uiBridge.GetViewportHostAsync(authenticatedPluginId, req.MenuId, modes);
                }

                case IpcMethods.UiAttachViewportTexture:
                {
                    var req = @params?.Deserialize<UiAttachViewportTextureParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少 viewport 共享纹理参数。", "Missing viewport shared texture parameters."));
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    if (req.Handle == 0 || req.TextureId <= 0 ||
                        req.Width is <= 0 or > MaxViewportTextureSize || req.Height is <= 0 or > MaxViewportTextureSize)
                    {
                        throw new ArgumentException(Tr("viewport 共享纹理参数无效。", "Invalid viewport shared texture parameters."));
                    }
                    await _uiBridge.AttachViewportTextureAsync(authenticatedPluginId, req);
                    return new { ok = true };
                }

                case IpcMethods.UiAttachViewportSurface:
                {
                    var req = @params?.Deserialize<UiAttachViewportSurfaceParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少 viewport 共享内存参数。", "Missing viewport shared memory parameters."));
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    var path = ValidateViewportSurfacePath(req.Path);
                    await _uiBridge.AttachViewportSurfaceAsync(authenticatedPluginId, req.MenuId, path);
                    return new { ok = true };
                }

                case IpcMethods.UiSetViewportPopout:
                {
                    var req = @params?.Deserialize<UiSetViewportPopoutParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少独立窗口参数。", "Missing pop-out window parameters."));
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    var title = SanitizeViewportPopoutTitle(req.Title);
                    bool poppedOut = await _uiBridge.SetViewportPopoutAsync(authenticatedPluginId, req.MenuId, req.PoppedOut, title);
                    return new UiSetViewportPopoutResult { PoppedOut = poppedOut };
                }

                case IpcMethods.UiPickFiles:
                {
                    var req = @params?.Deserialize<UiPickFilesParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少选择文件参数。", "Missing choose-file parameters."));
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    var paths = await _uiBridge.PickFilesAsync(authenticatedPluginId, req.MenuId, SanitizeViewportPopoutTitle(req.Title), req.AllowMultiple);
                    return new UiPickFilesResult { Paths = paths };
                }

                case IpcMethods.UiPickFolder:
                {
                    var req = @params?.Deserialize<UiPickFolderParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少选择文件夹参数。", "Missing choose-folder parameters."));
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    var path = await _uiBridge.PickFolderAsync(authenticatedPluginId, req.MenuId, SanitizeViewportPopoutTitle(req.Title));
                    return new UiPickFolderResult { Path = path };
                }

                case IpcMethods.UiOpenPath:
                {
                    var req = @params?.Deserialize<UiOpenPathParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少打开路径参数。", "Missing open-path parameters."));
                    if (!PluginOwnsMenu(authenticatedPluginId, req.MenuId))
                    {
                        throw new ArgumentException(Tr($"菜单 {req.MenuId} 不属于插件 {authenticatedPluginId}。", $"Menu {req.MenuId} doesn't belong to plugin {authenticatedPluginId}."));
                    }
                    var path = ValidateOpenPath(req.Path);
                    bool revealed = await _uiBridge.OpenPathAsync(authenticatedPluginId, req.MenuId, path, req.Reveal);
                    return new UiOpenPathResult { Revealed = revealed };
                }

                case IpcMethods.UiNotify:
                {
                    var req = @params?.Deserialize<UiNotifyParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少通知参数。", "Missing notification parameters."));
                    if (!_uiBridge.HostFeatureList.Contains(HostFeatures.Notify))
                    {
                        throw new NotSupportedException(Tr("当前宿主不支持通知。", "This host doesn't support notifications."));
                    }
                    var text = SanitizeNotifyText(req.Text) ?? throw new ArgumentException(Tr("通知文本不能为空。", "Notification text must not be empty."));
                    var severity = UiNotifySeverities.Normalize(req.Severity);
                    int durationMs = UiNotifyParams.ResolveDurationMs(severity, req.DurationMs);
                    var name = _installed.TryGetValue(authenticatedPluginId, out var owner) && !string.IsNullOrWhiteSpace(owner.Manifest.Name)
                        ? SanitizeViewportPopoutTitle(owner.Manifest.Name) ?? authenticatedPluginId
                        : authenticatedPluginId;
                    var actions = SanitizeNotifyActions(req.Actions);
                    if (actions.Count > 0 && _uiBridge.HostFeatureList.Contains(HostFeatures.NotifyActions))
                    {
                        durationMs = Math.Max(durationMs, UiNotifyParams.ActionMinDurationMs);
                        string? notifyId = SanitizeNotifyText(req.Id);
                        _uiBridge.ShowPluginNotification(authenticatedPluginId, name, text, severity, durationMs, actions,
                            actionId => _ = SendNotifyActionAsync(authenticatedPluginId, notifyId, actionId));
                    }
                    else
                    {
                        _uiBridge.ShowPluginNotification(authenticatedPluginId, name, text, severity, durationMs);
                    }
                    return new { ok = true };
                }

                case IpcMethods.UiPutAssets:
                {
                    var req = @params?.Deserialize<UiPutAssetsParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少资源参数。", "Missing asset parameters."));
                    if (!_uiBridge.HostFeatureList.Contains(HostFeatures.Assets))
                    {
                        throw new NotSupportedException(Tr("当前宿主不支持图片资源。", "This host doesn't support image assets."));
                    }
                    var decoded = new List<(string Id, byte[] Data)>();
                    foreach (var asset in req.Assets)
                    {
                        if (!UiAsset.IsValidId(asset.Id)) throw new ArgumentException(Tr($"资源 id 无效：{asset.Id}", $"Invalid asset id: {asset.Id}"));
                        byte[] data;
                        try
                        {
                            data = Convert.FromBase64String(asset.DataBase64 ?? string.Empty);
                        }
                        catch (FormatException)
                        {
                            throw new ArgumentException(Tr($"资源 {asset.Id} 不是有效的 base64。", $"Asset {asset.Id} is not valid base64."));
                        }
                        if (data.Length == 0 || data.Length > UiPutAssetsParams.MaxAssetBytes)
                        {
                            throw new ArgumentException(Tr($"资源 {asset.Id} 为空或超过 {UiPutAssetsParams.MaxAssetBytes / 1024 / 1024} MB。", $"Asset {asset.Id} is empty or larger than {UiPutAssetsParams.MaxAssetBytes / 1024 / 1024} MB."));
                        }
                        decoded.Add((asset.Id, data));
                    }
                    _uiBridge.PutAssets(authenticatedPluginId, decoded);
                    return new { ok = true };
                }

                case IpcMethods.UiRemoveAssets:
                {
                    var req = @params?.Deserialize<UiRemoveAssetsParams>(IpcJsonContext.Options) ?? new UiRemoveAssetsParams();
                    if (!_uiBridge.HostFeatureList.Contains(HostFeatures.Assets))
                    {
                        throw new NotSupportedException(Tr("当前宿主不支持图片资源。", "This host doesn't support image assets."));
                    }
                    _uiBridge.RemoveAssets(authenticatedPluginId, req.Ids?.Where(UiAsset.IsValidId).ToList());
                    return new { ok = true };
                }

                case IpcMethods.UiShowScreenLabels:
                {
                    var req = @params?.Deserialize<UiShowScreenLabelsParams>(IpcJsonContext.Options) ?? new UiShowScreenLabelsParams();
                    if (!_uiBridge.HostFeatureList.Contains(HostFeatures.ScreenLabels))
                    {
                        throw new NotSupportedException(Tr("当前宿主不支持屏幕标签。", "This host doesn't support screen labels."));
                    }
                    var labels = SanitizeScreenLabels(req.Labels);
                    int duration = Math.Clamp(req.DurationMs ?? 2500, 500, UiShowScreenLabelsParams.MaxDurationMs);
                    _uiBridge.ShowScreenLabels(authenticatedPluginId, labels, duration);
                    return new { ok = true };
                }

                case IpcMethods.GatewayRegister:
                {
                    var gateway = _gateway ?? throw new NotSupportedException(Tr("当前宿主没有统一端口网关。", "This host has no unified port gateway."));
                    var req = @params?.Deserialize<GatewayRegisterParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少网关登记参数。", "Missing gateway registration parameters."));
                    return gateway.Register(authenticatedPluginId, req);
                }

                case IpcMethods.GatewayUnregister:
                {
                    var req = @params?.Deserialize<GatewayUnregisterParams>(IpcJsonContext.Options)
                        ?? throw new ArgumentException(Tr("缺少网关注销参数。", "Missing gateway unregistration parameters."));
                    _gateway?.Unregister(authenticatedPluginId, req.Service, req.Kind is "tcp" or "udp" ? req.Kind : null);
                    return new { ok = true };
                }

                default:
                    throw new MissingMethodException(Tr($"未知的 IPC 方法: {method}", $"Unknown IPC method: {method}"));
            }
        },
        notificationHandler: (method, @params) =>
        {
            // 通知没有响应：未握手、参数非法或菜单不属于该插件时直接忽略
            if (authenticatedPluginId is not { } pluginId)
            {
                return Task.CompletedTask;
            }

            switch (method)
            {
                case IpcMethods.UiViewportFrame:
                {
                    var frame = TryDeserialize<UiViewportFrameParams>(@params);
                    if (frame is not null && IsValidViewportFrame(frame) && PluginOwnsMenu(pluginId, frame.MenuId))
                    {
                        _uiBridge.OnViewportFrame(pluginId, frame.MenuId, frame);
                    }
                    break;
                }

                case IpcMethods.UiViewportCursor:
                {
                    var cursor = TryDeserialize<UiViewportCursorParams>(@params);
                    if (cursor is not null && IsValidViewportCursor(cursor) && PluginOwnsMenu(pluginId, cursor.MenuId))
                    {
                        _uiBridge.OnViewportCursor(pluginId, cursor);
                    }
                    break;
                }
            }
            return Task.CompletedTask;
        },
        // 帧与光标通知“以最后一条为准”，且光标只在变化时发送：按到达顺序处理，避免旧状态覆盖新状态
        orderedNotifications: OrderedPluginNotifications);
    }

    /// <summary>plugin.hello 应答的 features：界面层的能力，加上有网关时的 <see cref="HostFeatures.PortGateway"/>。</summary>
    private string[]? BuildHostFeatures()
    {
        var list = new List<string>(_uiBridge.HostFeatureList);
        if (_gateway is not null) list.Add(HostFeatures.PortGateway);
        return list.Count > 0 ? [.. list] : null;
    }

    private static readonly string[] OrderedPluginNotifications = [IpcMethods.UiViewportFrame, IpcMethods.UiViewportCursor];

    private static T? TryDeserialize<T>(JsonElement? element) where T : class
    {
        try
        {
            return element?.Deserialize<T>(IpcJsonContext.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>菜单是否由该插件的清单声明。</summary>
    private bool PluginOwnsMenu(string pluginId, string? menuId) =>
        !string.IsNullOrWhiteSpace(menuId) &&
        _installed.TryGetValue(pluginId, out var info) &&
        info.Manifest.Menus.Any(m => string.Equals(m.Id, menuId, StringComparison.Ordinal));

    /// <summary>ui.viewportFrame 参数的基本校验（槽位、序号与尺寸）。</summary>
    /// <summary>shared_texture 纹理的最大边长（D3D11 特性级别 11 的上限）。</summary>
    public const int MaxViewportTextureSize = 16384;

    public static bool IsValidViewportFrame(UiViewportFrameParams frame) =>
        !string.IsNullOrWhiteSpace(frame.MenuId) &&
        frame.Slot >= 0 && frame.Slot < ViewportSharedBuffer.SlotCount &&
        frame.Seq > 0 &&
        frame.Width > 0 && frame.Height > 0;

    /// <summary>
    /// ui.viewportCursor 参数校验：模式合法、坐标为有限值、shape_id ≥ 0；附带形状时宽高 1–256、热点在位图范围内、
    /// PNG（base64）非空且不超过 512 KB。不合法的通知整条忽略。
    /// </summary>
    public static bool IsValidViewportCursor(UiViewportCursorParams cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor.MenuId) ||
            !ViewportCursorModes.IsValid(cursor.Mode) ||
            !double.IsFinite(cursor.X) || !double.IsFinite(cursor.Y) ||
            cursor.ShapeId < 0)
        {
            return false;
        }
        if (cursor.Shape is not { } shape)
        {
            return true;
        }
        return shape.Width is >= 1 and <= ViewportCursorShape.MaxSize &&
               shape.Height is >= 1 and <= ViewportCursorShape.MaxSize &&
               shape.HotspotX >= 0 && shape.HotspotX < shape.Width &&
               shape.HotspotY >= 0 && shape.HotspotY < shape.Height &&
               !string.IsNullOrEmpty(shape.Png) &&
               shape.Png.Length <= ViewportCursorShape.MaxPngBase64Length;
    }

    /// <summary>
    /// ui.setViewportPopout 的标题：去掉控制字符（含双向文本控制符）、首尾空白，截断到 120 字（不拆开代理对）；
    /// 结果为空时返回 null（宿主使用默认标题）。
    /// </summary>
    public static string? SanitizeViewportPopoutTitle(string? title)
    {
        if (string.IsNullOrEmpty(title))
        {
            return null;
        }

        var builder = new System.Text.StringBuilder(Math.Min(title.Length, UiSetViewportPopoutParams.MaxTitleLength * 2));
        foreach (char c in title)
        {
            if (char.IsControl(c) || IsBidiControl(c))
            {
                // 换行、制表符等换成空格，其余控制字符直接去掉
                if (c is '\r' or '\n' or '\t')
                {
                    builder.Append(' ');
                }
                continue;
            }
            builder.Append(c);
        }

        var text = builder.ToString().Trim();
        if (text.Length > UiSetViewportPopoutParams.MaxTitleLength)
        {
            int length = UiSetViewportPopoutParams.MaxTitleLength;
            if (char.IsHighSurrogate(text[length - 1]))
            {
                length--;
            }
            text = text[..length].TrimEnd();
        }
        return text.Length == 0 ? null : text;
    }

    /// <summary>通知按钮：去掉 id 或文字为空的，文字按通知文本规则清理并截到 12 个字符，最多 <see cref="UiNotifyParams.MaxActions"/> 个。</summary>
    public static List<UiNotifyAction> SanitizeNotifyActions(List<UiNotifyAction>? actions)
    {
        var result = new List<UiNotifyAction>();
        if (actions is null) return result;
        foreach (var a in actions)
        {
            if (result.Count >= UiNotifyParams.MaxActions) break;
            var label = SanitizeNotifyText(a.Label);
            if (string.IsNullOrWhiteSpace(a.Id) || a.Id.Length > 64 || label is null) continue;
            if (label.Length > 12) label = label[..12];
            result.Add(new UiNotifyAction { Id = a.Id, Label = label });
        }
        return result;
    }

    /// <summary>屏幕标签：文字为空的去掉，文字截到 24 个字符、副标题 48 个，尺寸非正的矩形视为未给出，最多 <see cref="UiShowScreenLabelsParams.MaxLabels"/> 个。</summary>
    public static List<UiScreenLabel> SanitizeScreenLabels(List<UiScreenLabel>? labels)
    {
        var result = new List<UiScreenLabel>();
        if (labels is null) return result;
        foreach (var l in labels)
        {
            if (result.Count >= UiShowScreenLabelsParams.MaxLabels) break;
            var text = SanitizeNotifyText(l.Text);
            if (text is null) continue;
            bool hasRect = l is { X: not null, Y: not null, W: > 0, H: > 0 };
            var sub = SanitizeNotifyText(l.Subtitle);
            result.Add(new UiScreenLabel
            {
                Text = text.Length > 24 ? text[..24] : text,
                Subtitle = sub is { Length: > 48 } ? sub[..48] : sub,
                X = hasRect ? l.X : null,
                Y = hasRect ? l.Y : null,
                W = hasRect ? l.W : null,
                H = hasRect ? l.H : null,
                Display = l.Display is >= 0 and < 64 ? l.Display : null
            });
        }
        return result;
    }

    /// <summary>通知按钮被点击：通知插件（插件已退出时忽略）。</summary>
    public async Task SendNotifyActionAsync(string pluginId, string? notifyId, string actionId)
    {
        if (_running.TryGetValue(pluginId, out var rt) && rt.Connection is not null)
        {
            try
            {
                await rt.Connection.SendNotificationAsync(IpcMethods.EventNotifyAction, new EventNotifyActionParams { NotifyId = notifyId, Action = actionId });
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// ui.notify 的文本：换行、制表符换成空格，其余控制字符与双向文本控制符去掉，连续空白合并为一个，去掉首尾空白；
    /// 超过 <see cref="UiNotifyParams.MaxTextLength"/> 字时截断并以“…”结尾（不拆开代理对）。结果为空时返回 null。
    /// </summary>
    public static string? SanitizeNotifyText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var builder = new System.Text.StringBuilder(Math.Min(text.Length, UiNotifyParams.MaxTextLength * 2));
        bool pendingSpace = false;
        foreach (char c in text)
        {
            if (char.IsControl(c) || IsBidiControl(c) || char.IsWhiteSpace(c))
            {
                // 空白（含换行、制表符）合并为一个空格；其余控制字符直接去掉
                if (char.IsWhiteSpace(c))
                {
                    pendingSpace = builder.Length > 0;
                }
                continue;
            }
            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(c);
        }

        var result = builder.ToString();
        if (result.Length > UiNotifyParams.MaxTextLength)
        {
            int length = UiNotifyParams.MaxTextLength - 1;
            if (char.IsHighSurrogate(result[length - 1]))
            {
                length--;
            }
            result = result[..length].TrimEnd() + "…";
        }
        return result.Length == 0 ? null : result;
    }

    /// <summary>双向文本控制符：LRE..RLO（U+202A–U+202E）、LRI..PDI（U+2066–U+2069）、LRM / RLM、阿拉伯字母标记（U+061C）。</summary>
    private static bool IsBidiControl(char c) =>
        c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩' or '‎' or '‏' or '؜';

    /// <summary>
    /// ui.attachViewportSurface 的 path：必须是绝对路径、指向已存在的普通文件（不能是目录、符号链接或设备 / 管道），
    /// 且至少有共享内存文件头大小。返回规范化后的完整路径。
    /// </summary>
    public static string ValidateViewportSurfacePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException(Tr("viewport 共享内存文件路径必须是绝对路径。", "The viewport shared memory file path must be absolute."));
        }
        var fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        // 设备、管道与套接字的长度为 0；以文件头大小为下限，同时避免宿主打开 FIFO 时阻塞
        if (!info.Exists ||
            info.LinkTarget is not null ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            info.Length < ViewportSharedBuffer.HeaderSize)
        {
            throw new ArgumentException(Tr($"viewport 共享内存文件不存在或不是普通文件：{fullPath}", $"The viewport shared memory file doesn't exist or isn't a regular file: {fullPath}"));
        }
        return fullPath;
    }

    /// <summary>
    /// ui.openPath 的 path：本地绝对路径，不含控制字符，不超过 <see cref="UiOpenPathParams.MaxPathLength"/> 字；
    /// Windows 上拒绝 UNC 网络路径与 <c>\\?\</c> / <c>\\.\</c> 设备路径（避免向网络主机发起认证或打开设备），且必须是已存在的文件或文件夹。
    /// 返回规范化后的完整路径。
    /// </summary>
    public static string ValidateOpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > UiOpenPathParams.MaxPathLength || path.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException(Tr("路径必须是本地绝对路径。", "The path must be a local absolute path."));
        }
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) && OperatingSystem.IsWindows())
        {
            throw new ArgumentException(Tr("不支持打开网络路径或设备路径。", "Network paths and device paths can't be opened."));
        }
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            throw new ArgumentException(Tr("文件或文件夹不存在（可能已被移动或删除）。", "The file or folder doesn't exist (it may have been moved or deleted)."));
        }
        return fullPath;
    }

    private static void PruneSchemaValues(UiPageSchema? prevSchema, UiPageSchema newSchema, Dictionary<string, JsonElement> dict)
    {
        static IEnumerable<UiItem> EnumerateItems(UiPageSchema? schema)
        {
            if (schema?.Sections is null) yield break;
            foreach (var s in schema.Sections)
            {
                if (s.HeaderItems is not null)
                {
                    foreach (var item in s.HeaderItems) yield return item;
                }
                if (s.Items is not null)
                {
                    foreach (var item in s.Items) yield return item;
                }
            }
        }

        static string? RawJson(JsonElement? el) =>
            el is { ValueKind: not JsonValueKind.Undefined } v ? v.GetRawText() : null;

        static bool StaticTemplateEqual(UiItem a, UiItem b) =>
            string.Equals(RawJson(a.Value), RawJson(b.Value), StringComparison.Ordinal) &&
            string.Equals(a.Label, b.Label, StringComparison.Ordinal) &&
            a.Disabled == b.Disabled &&
            a.Danger == b.Danger &&
            string.Equals(a.Style, b.Style, StringComparison.Ordinal);

        var validItemKeys = new HashSet<string>(StringComparer.Ordinal);
        var validSectionIds = new HashSet<string>(StringComparer.Ordinal);
        var newItems = new List<UiItem>();
        if (newSchema.Sections is not null)
        {
            foreach (var s in newSchema.Sections)
            {
                if (!string.IsNullOrEmpty(s.Id)) validSectionIds.Add(s.Id);
            }
        }
        foreach (var item in EnumerateItems(newSchema))
        {
            if (!string.IsNullOrEmpty(item.Key))
            {
                validItemKeys.Add(item.Key);
                newItems.Add(item);
            }
        }

        Dictionary<string, UiItem>? prevItems = null;
        Dictionary<string, UiSection>? prevSections = null;
        if (prevSchema is not null)
        {
            prevItems = new Dictionary<string, UiItem>(StringComparer.Ordinal);
            foreach (var item in EnumerateItems(prevSchema))
            {
                if (!string.IsNullOrEmpty(item.Key)) prevItems[item.Key] = item;
            }
            if (prevSchema.Sections is not null)
            {
                prevSections = new Dictionary<string, UiSection>(StringComparer.Ordinal);
                foreach (var s in prevSchema.Sections)
                {
                    if (!string.IsNullOrEmpty(s.Id)) prevSections[s.Id] = s;
                }
            }
        }

        bool IsValidSectionScopedKey(string key)
        {
            foreach (var sid in validSectionIds)
            {
                if (key == UiTabsKey.Prefix + sid ||
                    key == "collapsed:" + sid ||
                    key.StartsWith("tab_badge:" + sid + ":", StringComparison.Ordinal) ||
                    key == UiVisibility.Prefix + sid)
                {
                    return true;
                }
            }
            foreach (var itemKey in validItemKeys)
            {
                if (key == UiVisibility.Prefix + itemKey)
                {
                    return true;
                }
            }
            return false;
        }

        foreach (var key in dict.Keys.ToList())
        {
            if (!validItemKeys.Contains(key) && !IsValidSectionScopedKey(key))
            {
                dict.Remove(key);
            }
        }

        foreach (var item in newItems)
        {
            if (prevItems is null || !prevItems.TryGetValue(item.Key, out var oldItem) || !StaticTemplateEqual(item, oldItem))
            {
                dict.Remove(item.Key);
            }
            if (prevItems is null || !prevItems.TryGetValue(item.Key, out var oldItemForVis) || item.Hidden != oldItemForVis.Hidden)
            {
                dict.Remove(UiVisibility.Key(item.Key));
            }
        }

        if (newSchema.Sections is not null)
        {
            foreach (var section in newSchema.Sections)
            {
                if (string.IsNullOrEmpty(section.Id)) continue;
                UiSection? prevSection = null;
                prevSections?.TryGetValue(section.Id, out prevSection);
                if (!string.IsNullOrEmpty(section.ActiveTab) &&
                    (prevSection is null || !string.Equals(prevSection.ActiveTab, section.ActiveTab, StringComparison.Ordinal)))
                {
                    dict.Remove(UiTabsKey.Key(section.Id));
                }
                if (prevSection is null || section.Hidden != prevSection.Hidden)
                {
                    dict.Remove(UiVisibility.Key(section.Id));
                }
            }
        }
    }

    /// <summary>
    /// 跨平台系统休眠/睡眠唤醒检测：每 5 秒检查一次墙钟跳变，若单次等待期间墙钟前进超过 20 秒，
    /// 判定为系统刚从休眠/睡眠唤醒；等待 2 秒让系统与进程解冻后自动恢复意外退出或失联的插件。
    /// </summary>
    private async Task WatchSystemResumeLoopAsync()
    {
        var lastTickUtc = DateTime.UtcNow;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var nowUtc = DateTime.UtcNow;
            var elapsed = nowUtc - lastTickUtc;
            lastTickUtc = nowUtc;

            if (elapsed > TimeSpan.FromSeconds(20))
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false);
                    await RecoverPluginsAfterResumeAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }
                lastTickUtc = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// 系统从休眠/睡眠唤醒后恢复意外退出或管道已断开的已启用插件（用户主动停止的插件不会重启）。
    /// </summary>
    public async Task RecoverPluginsAfterResumeAsync()
    {
        if (_disposed || _cts.IsCancellationRequested) return;
        if (!await _resumeGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var toRecover = new List<string>();
            foreach (var pluginId in _desiredRunning.Keys.ToList())
            {
                if (!_installed.TryGetValue(pluginId, out var info) || !info.Enabled)
                {
                    _desiredRunning.TryRemove(pluginId, out _);
                    continue;
                }
                if (!_running.TryGetValue(pluginId, out var rt))
                {
                    toRecover.Add(pluginId);
                    continue;
                }
                bool processExited = false;
                try { processExited = rt.Process is { HasExited: true }; } catch { processExited = true; }
                bool staleDisconnected = rt.Connection is null && DateTime.UtcNow - rt.StartedAtUtc > TimeSpan.FromSeconds(10);
                if (processExited || staleDisconnected)
                {
                    toRecover.Add(pluginId);
                }
            }

            if (toRecover.Count == 0) return;

            using var throttle = new SemaphoreSlim(4, 4);
            await Task.WhenAll(toRecover.Select(async pluginId =>
            {
                await throttle.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    if (_running.ContainsKey(pluginId))
                    {
                        await StopPluginAsync(pluginId).ConfigureAwait(false);
                    }
                    if (!_disposed && !_cts.IsCancellationRequested &&
                        _installed.TryGetValue(pluginId, out var info) && info.Enabled)
                    {
                        _desiredRunning[pluginId] = 0;
                        await StartPluginAsync(pluginId).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
                finally
                {
                    throttle.Release();
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            _resumeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _discovery.DiscoveryUpdated -= OnDiscoveryUpdated;
        _cts.Cancel();

        await Task.WhenAll(_running.Keys.ToList().Select(StopPluginAsync)).ConfigureAwait(false);

        if (_pipeAcceptLoop is not null)
        {
            try { await _pipeAcceptLoop.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
        if (_resumeWatchLoop is not null)
        {
            try { await _resumeWatchLoop.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
        _resumeGate.Dispose();
        _cts.Dispose();
    }

    private sealed class ActivePluginRuntime(string pluginId, Process? process)
    {
        public string PluginId { get; } = pluginId;
        public Process? Process { get; } = process;
        public DateTime StartedAtUtc { get; } = DateTime.UtcNow;
        public JsonRpcPipeConnection? Connection { get; set; }
        public ConcurrentDictionary<string, UiPageSchema> Schemas { get; } = new();
        public ConcurrentDictionary<string, Dictionary<string, JsonElement>> Values { get; } = new();
    }
}
