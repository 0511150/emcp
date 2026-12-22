using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

public sealed class EasyTierManager : IAsyncDisposable
{
    private readonly string _coreDir;
    private readonly string _dataRoot;
    private readonly string _coreExePath;
    private readonly string _cliExePath;
    private readonly string _runtimeConfigDir;
    private readonly string _coresDir;
    private readonly IChildProcessGuard _jobObject;
    private ICoreProcessHost _coreHost;
    private readonly List<ICoreProcessHost> _retiredCoreHosts = [];
    private readonly bool _ownsCoreHost;
    private readonly ConcurrentDictionary<string, RunningInstance> _instances = new();
    private readonly ConcurrentDictionary<string, Queue<string>> _logs = new();
    private readonly object _portLock = new();
    private int _nextRpcPort = 15890;
    private bool _disposed;
    private volatile bool _keepCoresOnDispose;

    public event Action<List<HostNetworkStatus>>? NetworksChanged;
    public event Action<string, List<HostPeerInfo>>? PeersUpdated;
    public event Action<string, string>? LogAppended;

    /// <summary>核心不是因为用户停止而退出（配置错误、端口被占、崩溃、特权助手断开等）。在核心回调线程上触发。</summary>
    public event Action<UnexpectedCoreExit>? CoreExitedUnexpectedly;

    /// <param name="baseDirectory">程序目录（核心默认位于其下的 core 目录）。</param>
    /// <param name="jobObject">托管由主程序直接启动的短命子进程（配置检查）。核心以分离方式启动，不交给它托管。</param>
    /// <param name="coreDirOverride">核心目录（测试用）。</param>
    /// <param name="dataRootDirectory">数据目录：运行时配置写入其下的 config/networks，特权助手的 socket 位于其下的 run，
    /// 核心的运行记录与日志位于其下的 run/cores。</param>
    /// <param name="coreHost">启动核心的方式；为 null 时按平台与权限选择（<see cref="CoreProcessHosts.CreateForCurrentPlatform"/>），并随本对象释放。</param>
    public EasyTierManager(
        string baseDirectory,
        IChildProcessGuard jobObject,
        string? coreDirOverride = null,
        string? dataRootDirectory = null,
        ICoreProcessHost? coreHost = null)
    {
        var coreDir = coreDirOverride ?? Path.Combine(baseDirectory, "core");
        var dataRoot = dataRootDirectory ?? baseDirectory;
        _coreDir = coreDir;
        _dataRoot = dataRoot;
        _runtimeConfigDir = Path.Combine(dataRoot, "config", "networks");
        _coresDir = CoreRunFiles.GetDirectory(dataRoot);
        _jobObject = jobObject;
        _ownsCoreHost = coreHost is null;
        _coreHost = coreHost ?? CoreProcessHosts.CreateForCurrentPlatform(coreDir, dataRoot);
        _coreExePath = _coreHost.CoreExePath;
        _cliExePath = _coreHost.CliExePath;
    }

    public bool IsCoreAvailable => _coreHost.IsCoreAvailable;

    /// <summary>核心的启动方式，例如“本机直接启动”或“特权助手（pkexec）”。</summary>
    public string CoreLaunchDescription => _coreHost.Description;

    /// <summary>
    /// 在更换核心或调整文件能力后重新评估平台启动方式（如 Linux 从特权助手切换到带 cap_net_admin 的直接启动，或反向切换）。
    /// 若当前已有运行中的网络且旧 host 为已连接的特权助手，保留旧 host 至释放时再处理，避免误杀仍在运行的分离核心。
    /// </summary>
    public void RefreshCoreProcessHost()
    {
        _currentCoreVersion = null;
        if (!_ownsCoreHost || _disposed) return;

        var oldHost = _coreHost;
        var newHost = CoreProcessHosts.CreateForCurrentPlatform(_coreDir, _dataRoot);
        if (newHost.GetType() == oldHost.GetType() &&
            string.Equals(newHost.Description, oldHost.Description, StringComparison.Ordinal))
        {
            _ = DisposeHostQuietlyAsync(newHost);
            return;
        }

        _coreHost = newHost;
        bool hasActiveHelper = oldHost is HelperCoreProcessHost { IsConnected: true } &&
                               _instances.Values.Any(i => i.IsRunning);
        if (hasActiveHelper)
        {
            _retiredCoreHosts.Add(oldHost);
        }
        else
        {
            _ = DisposeHostQuietlyAsync(oldHost);
        }
    }

    private static async Task DisposeHostQuietlyAsync(ICoreProcessHost host)
    {
        try { await host.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// 启动时调用：提前让核心启动环境就绪。经特权助手启动时此刻就弹出管理员授权（而不是等第一次启动网络）；
    /// 直接启动与常驻助手可直连的情况几乎是空操作。授权被拒绝或失败不会抛异常，返回的 <see cref="CoreHostPrepareResult.Message"/>
    /// 说明原因，之后启动网络仍会重新尝试授权。
    /// </summary>
    public async Task<CoreHostPrepareResult> PrepareCoreHostAsync(CancellationToken ct = default)
    {
        try
        {
            await _coreHost.PrepareAsync(ct).ConfigureAwait(false);
            var note = _coreHost is HelperCoreProcessHost { DaemonFailure: { } failure }
                ? Tr($"常驻特权助手不可用（{failure}），已改用{_coreHost.Description}。", $"The persistent privileged helper is unavailable ({failure}). Using {_coreHost.Description} instead.")
                : Tr($"核心启动方式：{_coreHost.Description}。", $"Core launch method: {_coreHost.Description}.");
            return new CoreHostPrepareResult(true, note);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CoreHostPrepareResult(false, Tr($"未能获得管理员权限：{ex.Message}（启动网络时会再次询问）", $"Couldn't get admin rights: {ex.Message} (you'll be asked again when a network starts)"));
        }
    }

    public IReadOnlyList<string> GetLogs(string networkId)
    {
        if (!_logs.TryGetValue(networkId, out var q))
        {
            return [];
        }
        lock (q)
        {
            return [.. q];
        }
    }

    public void ClearLogs(string networkId)
    {
        if (_logs.TryGetValue(networkId, out var q))
        {
            lock (q)
            {
                q.Clear();
            }
        }
    }

    public List<HostNetworkStatus> GetNetworkStatuses(IEnumerable<NetworkProfile> profiles)
    {
        var list = new List<HostNetworkStatus>();
        foreach (var profile in profiles)
        {
            bool udpFec = IsProfileUdpFecEnabled(profile);
            if (_instances.TryGetValue(profile.NetworkId, out var inst) && inst.IsRunning)
            {
                var status = inst.ToStatus();
                status.Trusted = profile.TrustNetwork;
                status.UdpFec = udpFec;
                list.Add(status);
            }
            else
            {
                list.Add(new HostNetworkStatus
                {
                    NetworkId = profile.NetworkId,
                    NetworkName = profile.NetworkName,
                    DisplayName = profile.DisplayName,
                    Running = false,
                    Hostname = profile.Hostname,
                    Trusted = profile.TrustNetwork,
                    UdpFec = udpFec
                });
            }
        }
        return list;
    }

    private static bool IsProfileUdpFecEnabled(NetworkProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ConfigToml)) return false;
        try { return NetworkConfigToml.Read(profile.ConfigToml).Fec; }
        catch (FormatException) { return false; }
    }

    /// <summary>网络设置（如“完全信任该网络”）变化后立即向订阅者推送最新的网络列表。</summary>
    public void NotifyNetworksChanged(IEnumerable<NetworkProfile> profiles) =>
        NetworksChanged?.Invoke(GetNetworkStatuses(profiles));

    public List<HostPeerInfo> GetPeers(string? networkId = null, bool includeSelf = false)
    {
        var result = new List<HostPeerInfo>();
        if (!string.IsNullOrWhiteSpace(networkId))
        {
            if (_instances.TryGetValue(networkId, out var inst))
            {
                result.AddRange(inst.GetPeersSnapshot().Where(p => includeSelf || !p.IsSelf));
            }
            return includeSelf ? [.. result.OrderByDescending(p => p.IsSelf)] : result;
        }

        foreach (var inst in _instances.Values)
        {
            result.AddRange(inst.GetPeersSnapshot().Where(p => includeSelf || !p.IsSelf));
        }
        return includeSelf ? [.. result.OrderByDescending(p => p.IsSelf)] : result;
    }

    public async Task StartNetworkAsync(NetworkProfile profile, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        if (!IsCoreAvailable)
        {
            throw new FileNotFoundException(Tr($"找不到核心程序: {_coreExePath}", $"Core program not found: {_coreExePath}"));
        }

        NetworkConfigToml.EnsureGenerated(profile);
        try
        {
            NetworkConfigToml.ValidateForStart(profile.ConfigToml);
        }
        catch (FormatException ex)
        {
            AppendLog(profile.NetworkId, Tr($"[Host] 未启动：{ex.Message}", $"[Host] Not started: {ex.Message}"));
            throw new InvalidOperationException(ex.Message, ex);
        }
        ThrowIfConflicts(profile);

        if (!await StopNetworkAsync(profile.NetworkId, allProfilesProvider))
        {
            // 旧核心还在运行：再启动一个会抢同一张网卡 / 端口
            throw new InvalidOperationException(Tr("该网络之前的核心进程没能结束，请先断开后再连接。", "The previous core process of this network couldn't be ended. Disconnect it first, then connect again."));
        }

        // 状态查询始终由主程序直接执行 easytier-cli
        LocalCoreProcessHost.TryEnsureExecutable(_cliExePath);
        var rpcPort = AllocateFreeTcpPort();
        var devName = NetworkConfigToml.ResolveRuntimeDeviceName(
            profile.ConfigToml,
            [.. _instances.Values.Select(i => i.DevName).OfType<string>()]);
        var configPath = WriteRuntimeConfig(profile.NetworkId,
            await CompatibleRuntimeTomlAsync(NetworkConfigToml.PrepareRuntimeToml(profile.ConfigToml, devName), profile.NetworkId));

        var networkId = profile.NetworkId;
        var inst = new RunningInstance(profile, rpcPort, devName, new CancellationTokenSource());

        if (_coreHost is HelperCoreProcessHost { RequiresElevationPrompt: true })
        {
            AppendLog(networkId, Tr($"[Host] 正在通过{_coreHost.Description}请求管理员授权以启动核心…", $"[Host] Requesting admin authorization through {_coreHost.Description} to start the core..."));
        }

        ICoreProcess core;
        try
        {
            // 输出与退出回调先暂存，等“启动实例”日志写入后再按顺序处理
            core = await _coreHost.StartAsync(new CoreLaunchRequest
            {
                NetworkId = networkId,
                ConfigPath = configPath,
                RpcPort = rpcPort,
                DevName = devName,
                LogPath = CoreRunFiles.GetLogPath(_coresDir, networkId),
                OnOutput = (line, isError) => inst.Post(() => AppendLog(networkId, isError ? $"[ERR] {line}" : line)),
                OnExited = exitCode => inst.Post(() => OnCoreExited(inst, exitCode, allProfilesProvider))
            });
        }
        catch (Exception ex)
        {
            inst.CancelPolling();
            inst.Cts.Dispose();
            DeleteRuntimeConfig(networkId);
            AppendLog(networkId, Tr($"[Host] 启动实例失败：{ex.Message}", $"[Host] Failed to start instance: {ex.Message}"));
            throw;
        }

        inst.Core = core;
        _instances[networkId] = inst;
        TryWriteRunRecord(inst, core, configPath);

        AppendLog(networkId, FormatStartLogLine(profile.DisplayName, devName, rpcPort, core.Id, _coreHost.Description, OperatingSystem.IsWindows()));
        inst.OpenGate();

        _ = Task.Run(() => PollLoopAsync(inst, allProfilesProvider));
        NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
    }

    /// <summary>
    /// 与正在运行的其他网络冲突（虚拟 IP、网段、监听端口）时不启动：记日志并抛出 <see cref="NetworkStartConflictException"/>。
    /// 正在运行的同一网络保持不动，配置也不改，由用户决定怎么改。
    /// </summary>
    private void ThrowIfConflicts(NetworkProfile profile)
    {
        var running = _instances.Values
            .Where(i => i.Profile.NetworkId != profile.NetworkId && i.IsRunning)
            .Select(i => new NetworkStartConflicts.RunningNetwork(i.Profile.DisplayName, i.StartedConfigToml, i.Cidr));
        var conflicts = NetworkStartConflicts.Find(profile.ConfigToml, running);
        if (conflicts.Count == 0) return;
        foreach (var c in conflicts) AppendLog(profile.NetworkId, Tr($"[Host] 未启动：{c}", $"[Host] Not started: {c}"));
        throw new NetworkStartConflictException(profile.DisplayName, conflicts);
    }

    /// <summary>
    /// 核心启动成功时写入日志的一行。Windows 与 2.0 之前的文字一致（核心总是本机直接启动）；
    /// Linux / macOS 另外注明启动方式（直接启动 / 特权助手），网卡由系统分配时写“系统分配”。
    /// </summary>
    public static string FormatStartLogLine(string displayName, string? devName, int rpcPort, int pid, string launchDescription, bool isWindows) =>
        isWindows
            ? Tr($"[Host] 启动实例 {displayName} (网卡 {devName ?? "系统分配"}, RPC 127.0.0.1:{rpcPort}, PID={pid})",
                $"[Host] Started instance {displayName} (adapter {devName ?? "system-assigned"}, RPC 127.0.0.1:{rpcPort}, PID={pid})")
            : Tr($"[Host] 启动实例 {displayName} (网卡 {devName ?? "系统分配"}, RPC 127.0.0.1:{rpcPort}, PID={pid}, 启动方式 {launchDescription})",
                $"[Host] Started instance {displayName} (adapter {devName ?? "system-assigned"}, RPC 127.0.0.1:{rpcPort}, PID={pid}, launch method {launchDescription})");

    private void OnCoreExited(RunningInstance inst, int? exitCode, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        var networkId = inst.Profile.NetworkId;
        AppendLog(networkId, exitCode is { } code ? Tr($"[Host] 核心进程已退出 (Code={code})", $"[Host] Core process exited (Code={code})") : Tr("[Host] 核心进程已退出（退出码未知）", "[Host] Core process exited (exit code unknown)"));
        inst.CancelPolling();
        // 只移除本实例：同一网络可能已经重新启动。移除成功说明不是用户停止的（停止时先移除实例）
        bool unexpected = _instances.TryRemove(new KeyValuePair<string, RunningInstance>(networkId, inst));
        if (unexpected)
        {
            DeleteRuntimeConfig(networkId);
            CoreRunFiles.Delete(_coresDir, networkId);
        }
        NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
        PeersUpdated?.Invoke(networkId, []);
        if (unexpected && !_disposed)
        {
            var recent = GetLogs(networkId).TakeLast(UnexpectedExitLogLines + 1).SkipLast(1).ToList();
            var uptime = DateTime.UtcNow - inst.StartTimeUtc;
            if (uptime < TimeSpan.Zero) uptime = TimeSpan.Zero;
            CoreExitedUnexpectedly?.Invoke(new UnexpectedCoreExit(networkId, inst.Profile.DisplayName, exitCode, recent, uptime));
        }
    }

    /// <summary><see cref="UnexpectedCoreExit.RecentLogs"/> 的行数。</summary>
    public const int UnexpectedExitLogLines = 8;

    /// <summary>
    /// 停止网络。返回 false 表示核心进程没能结束（例如拒绝了管理员授权）：此时重新接管它，界面仍显示为运行中，可以再次停止。
    /// </summary>
    public async Task<bool> StopNetworkAsync(string networkId, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        // 核心只在启动时读取该文件，停止后不把密钥留在磁盘上
        DeleteRuntimeConfig(networkId);
        if (!_instances.TryRemove(networkId, out var inst))
        {
            return true;
        }

        inst.CancelPolling();
        bool stillRunning = false;
        try
        {
            if (inst.Core is { HasExited: false } core)
            {
                await core.StopAsync(TimeSpan.FromSeconds(3));
                stillRunning = !core.HasExited;
            }
        }
        catch
        {
            stillRunning = inst.Core is { HasExited: false };
        }
        finally
        {
            inst.Cts.Dispose();
        }

        if (stillRunning)
        {
            // 没能结束（例如拒绝了管理员授权）：保留运行记录并立即重新接管，界面如实显示仍在运行、可以再次停止
            inst.Core?.Detach();
            if (ReadoptAfterFailedStop(networkId, allProfilesProvider))
            {
                AppendLog(networkId, Tr("[Host] 未能结束核心进程，它仍在运行，可以再次断开", "[Host] Couldn't end the core process. It's still running; you can disconnect again"));
            }
            else
            {
                AppendLog(networkId, Tr("[Host] 未能结束核心进程，它仍在运行；重新启动本程序后可以再次停止", "[Host] Couldn't end the core process. It's still running; restart this app to try stopping it again"));
            }
            NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
            return false;
        }
        else
        {
            CoreRunFiles.Delete(_coresDir, networkId);
        }
        AppendLog(networkId, Tr("[Host] 实例已停止", "[Host] Instance stopped"));
        NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
        PeersUpdated?.Invoke(networkId, []);
        return true;
    }

    /// <summary>停止失败、核心仍在运行：按它的运行记录重新接管（与启动时接管相同）。没有记录或身份对不上时返回 false。</summary>
    private bool ReadoptAfterFailedStop(string networkId, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        try
        {
            var record = CoreRunFiles.TryRead(CoreRunFiles.GetRecordPath(_coresDir, networkId));
            var profile = allProfilesProvider().FirstOrDefault(p => p.NetworkId == networkId);
            if (record is null || profile is null || _instances.ContainsKey(networkId)) return false;
            var decision = CoreAdoption.Decide(record, CoreProcessInspector.Matches(record.Identity), profile, alreadyRunning: false, CurrentCoreVersion);
            if (decision.Action != CoreAdoptAction.Adopt) return false;
            AdoptOne(record, profile, decision, allProfilesProvider);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task PollLoopAsync(RunningInstance inst, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        var token = inst.Token;
        while (!token.IsCancellationRequested && inst.IsRunning)
        {
            try
            {
                var nodeJson = await RunCliJsonAsync(inst.RpcPort, ["node", "info"], token);
                var peersJson = await RunCliJsonAsync(inst.RpcPort, ["peer", "list"], token);

                bool networkChanged = false;
                if (!string.IsNullOrWhiteSpace(nodeJson))
                {
                    var nodeInfo = JsonSerializer.Deserialize<CliNodeInfoDto>(nodeJson);
                    if (nodeInfo is not null)
                    {
                        var cidr = nodeInfo.Ipv4Addr ?? string.Empty;
                        var ipv4 = cidr.Contains('/') ? cidr.Split('/')[0] : cidr;
                        var host = string.IsNullOrWhiteSpace(nodeInfo.Hostname) ? inst.Profile.Hostname : nodeInfo.Hostname;
                        if (inst.Ipv4 != ipv4 || inst.Cidr != cidr || inst.Hostname != host)
                        {
                            inst.Ipv4 = ipv4;
                            inst.Cidr = cidr;
                            inst.Hostname = host;
                            networkChanged = true;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(peersJson))
                {
                    var rawPeers = JsonSerializer.Deserialize<List<CliPeerDto>>(peersJson) ?? [];
                    var parsedPeers = new List<HostPeerInfo>();
                    foreach (var p in rawPeers)
                    {
                        bool isSelf = string.Equals(p.Cost, "Local", StringComparison.OrdinalIgnoreCase);

                        var peerIpv4 = (p.Ipv4 ?? string.Empty).Split('/')[0];
                        if (isSelf && string.IsNullOrWhiteSpace(peerIpv4))
                        {
                            peerIpv4 = inst.Ipv4;
                        }

                        var hostName = string.IsNullOrWhiteSpace(p.Hostname)
                            ? (isSelf ? inst.Hostname : "-")
                            : p.Hostname;

                        var routeType = isSelf
                            ? "local"
                            : ((p.Cost ?? string.Empty).Contains("p2p", StringComparison.OrdinalIgnoreCase) ? "p2p" : "relay");

                        parsedPeers.Add(new HostPeerInfo
                        {
                            NetworkId = inst.Profile.NetworkId,
                            NetworkName = inst.Profile.Label,
                            PeerId = p.Id ?? string.Empty,
                            Hostname = hostName,
                            Ipv4 = peerIpv4,
                            RouteType = routeType,
                            LatencyMs = p.LatMs ?? "-",
                            LossRate = p.LossRate ?? "-",
                            NatType = p.NatType ?? "-",
                            TunnelProto = p.TunnelProto ?? "-",
                            RxBytes = p.RxBytes ?? "-",
                            TxBytes = p.TxBytes ?? "-",
                            IsSelf = isSelf
                        });
                    }

                    if (!parsedPeers.Any(x => x.IsSelf))
                    {
                        parsedPeers.Insert(0, new HostPeerInfo
                        {
                            NetworkId = inst.Profile.NetworkId,
                            NetworkName = inst.Profile.Label,
                            Hostname = inst.Hostname,
                            Ipv4 = inst.Ipv4,
                            RouteType = "local",
                            IsSelf = true
                        });
                    }

                    if (inst.UpdatePeers(parsedPeers, out bool peerCountChanged))
                    {
                        if (peerCountChanged)
                        {
                            networkChanged = true;
                        }
                        PeersUpdated?.Invoke(inst.Profile.NetworkId, parsedPeers.Where(x => !x.IsSelf).ToList());
                    }
                }

                if (networkChanged)
                {
                    NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }

            try
            {
                await Task.Delay(2000, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<string?> RunCliJsonAsync(int rpcPort, string[] subArgs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _cliExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add($"127.0.0.1:{rpcPort}");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("json");
        foreach (var arg in subArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(3000);
        var output = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        await proc.WaitForExitAsync(timeoutCts.Token);
        return proc.ExitCode == 0 ? output : null;
    }

    /// <summary>写入运行时配置：按平台调整网卡名（见 <see cref="NetworkConfigToml.PrepareRuntimeToml"/>），Unix 上文件权限为 0600。</summary>
    private string WriteRuntimeConfig(string networkId, string runtimeToml)
    {
        CorePrivateFiles.CreateDirectory(_runtimeConfigDir, enforceMode: false);
        var path = Path.Combine(_runtimeConfigDir, $"{networkId}.toml");
        CorePrivateFiles.WriteAllText(path, runtimeToml);
        return path;
    }

    /// <summary>
    /// EasyTier 2.7.1 新增配置项（DHCP 网段、UDP FEC、禁止中转数据、优先节点中转）在旧核心上不被识别时，
    /// 运行时自动剥离并记日志，免得旧核心因此启动失败。
    /// </summary>
    private async Task<string> CompatibleRuntimeTomlAsync(string toml, string networkId)
    {
        if (!NetworkConfigToml.HasV271Features(toml)) return toml;
        try
        {
            if (await CoreCheckErrorAsync(toml) is null) return toml;
            var fallback = NetworkConfigToml.WithoutV271Features(toml);
            if (await CoreCheckErrorAsync(fallback) is not null) return toml;
            AppendLog(networkId, Tr("[Host] 当前核心不支持部分 2.7.1 新特性（如 DHCP 网段 / UDP FEC），本次已自动忽略这些选项启动", "[Host] This core doesn't support some 2.7.1 features (such as custom DHCP range / UDP FEC); starting without them this time"));
            return fallback;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return toml;
        }
    }

    private void DeleteRuntimeConfig(string networkId)
    {
        try { File.Delete(Path.Combine(_runtimeConfigDir, $"{networkId}.toml")); } catch { }
    }

    /// <summary>由核心检查配置语法（不需要特权，始终由主程序直接执行）；核心缺失时跳过。</summary>
    public async Task<bool> CheckConfigAsync(string toml) => await CheckConfigErrorAsync(toml) is null;

    /// <summary>由核心检查配置；通过时返回 null，否则返回核心输出的错误说明（没有输出时为通用说明）。</summary>
    /// <remarks>旧核心不认 2.7.1 新项，但启动时会自动忽略，所以只因这些项不通过的配置视为可用。</remarks>
    public async Task<string?> CheckConfigErrorAsync(string toml)
    {
        if (await CoreCheckErrorAsync(toml) is not { } error) return null;
        if (NetworkConfigToml.HasV271Features(toml) &&
            await CoreCheckErrorAsync(NetworkConfigToml.WithoutV271Features(toml)) is null) return null;
        return error;
    }

    private async Task<string?> CoreCheckErrorAsync(string toml)
    {
        if (!IsCoreAvailable) return null;

        CorePrivateFiles.CreateDirectory(_runtimeConfigDir, enforceMode: false);
        var path = Path.Combine(_runtimeConfigDir, $"check-{Guid.NewGuid():N}.tmp");
        try
        {
            await CorePrivateFiles.WriteAllTextAsync(path, toml);
            LocalCoreProcessHost.TryEnsureExecutable(_coreExePath);
            var psi = new ProcessStartInfo
            {
                FileName = _coreExePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(path);
            psi.ArgumentList.Add("--disable-env-parsing");
            psi.ArgumentList.Add("--check-config");

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Tr("无法启动核心检查配置", "Can't start the core to check the config"));
            _jobObject.AssignProcess(proc);
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            try
            {
                await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                proc.Kill(entireProcessTree: true);
                throw new TimeoutException(Tr("核心检查配置超时", "The core config check timed out"));
            }
            if (proc.ExitCode == 0) return null;
            string output = ((await stderr) + "\n" + (await stdout)).Replace(path, "config").Trim();
            return output.Length > 0 ? output : Tr("EasyTier 核心无法解析该配置", "The EasyTier core can't parse this config");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>没有虚拟 IP 的远端节点（公共/中继服务器）不在节点列表中展示。</summary>
    public static bool IsVisiblePeer(HostPeerInfo peer) =>
        peer.IsSelf || (!string.IsNullOrWhiteSpace(peer.Ipv4) && peer.Ipv4 is not ("-" or "0.0.0.0"));

    private int AllocateFreeTcpPort()
    {
        lock (_portLock)
        {
            for (int i = 0; i < 200; i++)
            {
                int candidate = _nextRpcPort++;
                if (_nextRpcPort > 19000) _nextRpcPort = 15890;
                try
                {
                    using var listener = new TcpListener(IPAddress.Loopback, candidate);
                    listener.Start();
                    listener.Stop();
                    return candidate;
                }
                catch
                {
                }
            }
            return 0;
        }
    }

    private void AppendLog(string networkId, string line)
    {
        var q = _logs.GetOrAdd(networkId, _ => new Queue<string>());
        var formatted = $"[{DateTime.Now:HH:mm:ss}] {line}";
        lock (q)
        {
            q.Enqueue(formatted);
            while (q.Count > 400)
            {
                q.Dequeue();
            }
        }
        LogAppended?.Invoke(networkId, formatted);
    }

    /// <summary>
    /// 之后的 <see cref="DisposeAsync"/> 不停止网络：核心继续运行，运行记录与运行时配置保留，由下次启动的主程序接管。
    /// 只用于“更新后重启”；托盘“退出”与正常关闭照旧停止全部网络。
    /// </summary>
    public void KeepCoresRunningOnDispose()
    {
        _keepCoresOnDispose = true;
        _coreHost.KeepCoresOnDispose();
        foreach (var retired in _retiredCoreHosts)
        {
            retired.KeepCoresOnDispose();
        }
    }

    /// <summary>该网络的核心是否正在运行（含接管的核心）。</summary>
    public bool IsNetworkRunning(string networkId) => _instances.TryGetValue(networkId, out var inst) && inst.IsRunning;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_keepCoresOnDispose)
        {
            foreach (var inst in _instances.Values.ToList())
            {
                inst.CancelPolling();
                inst.Core?.Detach();
            }
            _instances.Clear();
        }
        else
        {
            foreach (var id in _instances.Keys.ToList())
            {
                await StopNetworkAsync(id, () => []);
            }
        }
        if (_ownsCoreHost)
        {
            await _coreHost.DisposeAsync();
            foreach (var retired in _retiredCoreHosts)
            {
                await DisposeHostQuietlyAsync(retired);
            }
            _retiredCoreHosts.Clear();
        }
    }

    // ---------------- 分离运行的核心：运行记录与接管 ----------------

    /// <summary>接管时从日志文件末尾回放的行数。</summary>
    public const int AdoptReplayLines = 100;

    private void TryWriteRunRecord(RunningInstance inst, ICoreProcess core, string configPath)
    {
        if (core.StartTime == 0 || core.Id <= 0 || string.IsNullOrEmpty(core.ProcessName))
        {
            // 身份未知（旧版助手、测试替身）：不写记录，主程序退出后也无法接管
            return;
        }
        try
        {
            CoreRunFiles.Write(_coresDir, new CoreRunRecord
            {
                NetworkId = inst.Profile.NetworkId,
                Pid = core.Id,
                StartTime = core.StartTime,
                ProcessName = core.ProcessName,
                CoreExePath = _coreExePath,
                CoreVersion = CurrentCoreVersion,
                RpcPort = inst.RpcPort,
                DevName = inst.DevName,
                ConfigPath = configPath,
                ConfigToml = inst.StartedConfigToml,
                ConfigSha256 = CoreRunFiles.Sha256Hex(inst.StartedConfigToml),
                LogPath = core.LogPath,
                LaunchMode = _coreHost.Description,
                ClientVersion = Update.ClientUpdateService.GetCurrentVersion(),
                StartedAtUtc = inst.StartTimeUtc
            });
        }
        catch (Exception ex)
        {
            AppendLog(inst.Profile.NetworkId, Tr($"[Host] 写入运行记录失败（本程序退出后将无法接管该核心）：{ex.Message}", $"[Host] Failed to write the run record (this app won't be able to take over the core after it exits): {ex.Message}"));
        }
    }

    private string? _currentCoreVersion;

    /// <summary>当前包里核心程序文件的指纹（缓存）。</summary>
    private string? CurrentCoreVersion => _currentCoreVersion ??= CoreRunFiles.TryGetFileFingerprint(_coreExePath);

    /// <summary>
    /// 启动时调用：接管上次运行（更新前的主程序、崩溃的主程序）留下、仍在运行的核心。
    /// 读取 <c>run/cores/*.json</c> 记录，校验进程仍在且启动时间、进程名相符后建立“已接管”的实例：
    /// 回放日志文件末尾若干行并持续读取，状态照常经 easytier-cli 查询，退出按 PID + 启动时间轮询（退出码未知）。
    /// 记录无效或核心已退出时清理记录与运行时配置；对应网络已被删除时结束该核心。配置在运行期间被修改、或核心程序已更新时只写日志提示，不重启。
    /// 同时清理更新留下的、已不再被占用的旧核心文件（<c>*.old-*</c>）。任何失败都不会抛出。
    /// </summary>
    public async Task<CoreAdoptionReport> AdoptRunningCoresAsync(Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        var adopted = new List<string>();
        var notes = new List<string>();
        try
        {
            if (Path.GetDirectoryName(_coreExePath) is { Length: > 0 } coreDir)
            {
                CoreRunFiles.CleanupUpdateLeftovers(coreDir);
            }
        }
        catch
        {
        }

        foreach (var file in CoreRunFiles.ListRecordFiles(_coresDir))
        {
            try
            {
                var fileId = Path.GetFileNameWithoutExtension(file);
                var record = CoreRunFiles.TryRead(file);
                bool matches = record is not null && CoreProcessInspector.Matches(record.Identity);
                var profile = record is null ? null : allProfilesProvider().FirstOrDefault(p => p.NetworkId == record.NetworkId);
                var decision = CoreAdoption.Decide(record, matches, profile, record is not null && _instances.ContainsKey(record.NetworkId), CurrentCoreVersion);
                switch (decision.Action)
                {
                    case CoreAdoptAction.Adopt:
                        AdoptOne(record!, profile!, decision, allProfilesProvider);
                        adopted.Add(record!.NetworkId);
                        break;
                    case CoreAdoptAction.StopOrphan:
                        try
                        {
                            await _coreHost.KillDetachedAsync(record!.Identity, TimeSpan.FromSeconds(3));
                        }
                        catch (Exception ex)
                        {
                            notes.Add(Tr($"已删除的网络仍有核心在运行（PID {record!.Pid}），未能结束：{ex.Message}", $"A deleted network still has a core running (PID {record!.Pid}) that couldn't be ended: {ex.Message}"));
                        }
                        CoreRunFiles.Delete(_coresDir, record!.NetworkId);
                        DeleteRuntimeConfig(record.NetworkId);
                        break;
                    case CoreAdoptAction.DiscardExited:
                        CoreRunFiles.Delete(_coresDir, record!.NetworkId);
                        DeleteRuntimeConfig(record.NetworkId);
                        if (profile is not null)
                        {
                            AppendLog(record.NetworkId, Tr("[Host] 上次运行的核心已不在运行，已清理运行记录", "[Host] The core from the last run is no longer running. Its run record was cleaned up"));
                        }
                        break;
                    case CoreAdoptAction.DiscardInvalid:
                        CorePrivateFiles.TryDelete(file);
                        if (CoreHelperValidation.ValidateNetworkId(fileId) is null)
                        {
                            DeleteRuntimeConfig(fileId);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                notes.Add(Tr($"接管运行中的核心失败：{ex.Message}", $"Failed to take over the running core: {ex.Message}"));
            }
        }

        if (adopted.Count > 0)
        {
            try
            {
                NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
            }
            catch
            {
            }
        }
        return new CoreAdoptionReport(adopted, notes);
    }

    private void AdoptOne(CoreRunRecord record, NetworkProfile profile, CoreAdoptDecision decision, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        var networkId = record.NetworkId;
        var inst = new RunningInstance(profile, record.RpcPort, record.DevName, new CancellationTokenSource(),
            record.ConfigToml, record.StartedAtUtc == default ? DateTime.UtcNow : record.StartedAtUtc);
        var identity = record.Identity;
        var waitable = TryOpenWaitableProcess(identity);
        var core = new DetachedCoreProcess(identity, record.LogPath,
            (line, _) => inst.Post(() => AppendLog(networkId, line)),
            exitCode => inst.Post(() => OnCoreExited(inst, exitCode, allProfilesProvider)),
            waitable is not null ? CoreExitMonitor.WaitHandle : CoreExitMonitor.PollIdentity, waitable,
            stop: (p, timeout) => _coreHost.KillDetachedAsync(p.Identity, timeout),
            tailFromEnd: true, replayLines: AdoptReplayLines);
        inst.Core = core;
        _instances[networkId] = inst;

        AppendLog(networkId, Tr($"[Host] 已接管运行中的核心 {profile.DisplayName} (网卡 {record.DevName ?? "系统分配"}, RPC 127.0.0.1:{record.RpcPort}, PID={record.Pid}, 启动方式 {record.LaunchMode}, 启动于 {record.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss})",
            $"[Host] Took over the running core {profile.DisplayName} (adapter {record.DevName ?? "system-assigned"}, RPC 127.0.0.1:{record.RpcPort}, PID={record.Pid}, launch method {record.LaunchMode}, started at {record.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss})"));
        if (decision.ConfigChanged)
        {
            AppendLog(networkId, Tr("[Host] 该网络的配置在核心运行期间已修改，重新连接该网络后生效", "[Host] This network's config changed while the core was running. Reconnect the network to apply it"));
        }
        if (decision.CoreUpdated)
        {
            AppendLog(networkId, Tr("[Host] 核心已更新：当前运行的仍是旧版本核心，重新启动该网络后生效", "[Host] The core was updated, but the old core is still running. Restart the network to use the new one"));
        }
        core.Begin();
        inst.OpenGate();
        _ = Task.Run(() => PollLoopAsync(inst, allProfilesProvider));
    }

    /// <summary>Windows：按 PID 打开进程对象（打开后再确认身份，避免 PID 复用），可以等待退出并取得退出码；其他平台返回 null（轮询）。</summary>
    private static Process? TryOpenWaitableProcess(CoreProcessIdentity identity)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        Process? p = null;
        try
        {
            p = Process.GetProcessById(identity.Pid);
            _ = p.SafeHandle;
            if (CoreProcessInspector.Matches(identity))
            {
                return p;
            }
        }
        catch
        {
        }
        p?.Dispose();
        return null;
    }

    private sealed class RunningInstance
    {
        private readonly object _peerLock = new();
        private readonly object _gate = new();
        private List<Action>? _deferred = [];
        private List<HostPeerInfo> _peers = [];
        private string _lastPeersSignature = string.Empty;
        private int _lastRemotePeerCount = -1;

        /// <param name="startedConfigToml">核心启动时的配置；接管时来自运行记录，否则为当前配置。</param>
        public RunningInstance(NetworkProfile profile, int rpcPort, string? devName, CancellationTokenSource cts,
            string? startedConfigToml = null, DateTime? startTimeUtc = null)
        {
            Profile = profile;
            RpcPort = rpcPort;
            DevName = devName;
            Cts = cts;
            Token = cts.Token;
            StartTimeUtc = startTimeUtc ?? DateTime.UtcNow;
            Hostname = profile.Hostname;
            StartedConfigToml = startedConfigToml ?? profile.ConfigToml;
            _peers =
            [
                new HostPeerInfo
                {
                    NetworkId = profile.NetworkId,
                    NetworkName = profile.Label,
                    Hostname = profile.Hostname,
                    Ipv4 = string.Empty,
                    RouteType = "local",
                    IsSelf = true
                }
            ];
        }

        public NetworkProfile Profile { get; }

        /// <summary>启动时的配置。之后保存的修改要重新连接才生效，冲突检查按实际运行的配置。</summary>
        public string StartedConfigToml { get; }

        /// <summary>核心启动成功后赋值。</summary>
        public ICoreProcess? Core { get; set; }
        public int RpcPort { get; }

        /// <summary>传给核心的网卡名；为 null 时由系统分配（macOS）。</summary>
        public string? DevName { get; }
        public CancellationTokenSource Cts { get; }
        public CancellationToken Token { get; }
        public DateTime StartTimeUtc { get; }
        public string Ipv4 { get; set; } = string.Empty;
        public string Cidr { get; set; } = string.Empty;
        public string Hostname { get; set; }

        public bool IsRunning => Core is { HasExited: false };

        public void CancelPolling()
        {
            try
            {
                Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>处理核心回调：<see cref="OpenGate"/> 之前暂存，之后按到达顺序串行执行。</summary>
        public void Post(Action action)
        {
            lock (_gate)
            {
                if (_deferred is not null)
                {
                    _deferred.Add(action);
                    return;
                }
                Run(action);
            }
        }

        public void OpenGate()
        {
            lock (_gate)
            {
                var pending = _deferred;
                _deferred = null;
                if (pending is null)
                {
                    return;
                }
                foreach (var action in pending)
                {
                    Run(action);
                }
            }
        }

        private static void Run(Action action)
        {
            try
            {
                action();
            }
            catch
            {
            }
        }

        public List<HostPeerInfo> GetPeersSnapshot()
        {
            lock (_peerLock)
            {
                return [.. _peers];
            }
        }

        public bool UpdatePeers(List<HostPeerInfo> peers, out bool peerCountChanged)
        {
            var sig = string.Join('|', peers.Select(p =>
                $"{p.IsSelf}:{p.PeerId}:{p.Hostname}:{p.Ipv4}:{p.RouteType}:{p.LatencyMs}:{p.LossRate}:{p.NatType}"));
            int remoteCount = peers.Count(p => !p.IsSelf);
            lock (_peerLock)
            {
                _peers = peers;
                peerCountChanged = remoteCount != _lastRemotePeerCount;
                _lastRemotePeerCount = remoteCount;

                if (sig == _lastPeersSignature)
                {
                    return false;
                }
                _lastPeersSignature = sig;
                return true;
            }
        }

        public HostNetworkStatus ToStatus()
        {
            int count;
            lock (_peerLock)
            {
                count = _peers.Count(p => !p.IsSelf);
            }
            return new HostNetworkStatus
            {
                NetworkId = Profile.NetworkId,
                NetworkName = Profile.NetworkName,
                DisplayName = Profile.DisplayName,
                Running = IsRunning,
                Ipv4 = Ipv4,
                Cidr = Cidr,
                Hostname = Hostname,
                PeerCount = count,
                UptimeSec = (long)(DateTime.UtcNow - StartTimeUtc).TotalSeconds
            };
        }
    }

    private sealed class CliNodeInfoDto
    {
        [JsonPropertyName("ipv4_addr")]
        public string? Ipv4Addr { get; set; }

        [JsonPropertyName("hostname")]
        public string? Hostname { get; set; }
    }

    private sealed class CliPeerDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("ipv4")]
        public string? Ipv4 { get; set; }

        [JsonPropertyName("cidr")]
        public string? Cidr { get; set; }

        [JsonPropertyName("hostname")]
        public string? Hostname { get; set; }

        [JsonPropertyName("cost")]
        public string? Cost { get; set; }

        [JsonPropertyName("lat_ms")]
        public string? LatMs { get; set; }

        [JsonPropertyName("loss_rate")]
        public string? LossRate { get; set; }

        [JsonPropertyName("rx_bytes")]
        public string? RxBytes { get; set; }

        [JsonPropertyName("tx_bytes")]
        public string? TxBytes { get; set; }

        [JsonPropertyName("tunnel_proto")]
        public string? TunnelProto { get; set; }

        [JsonPropertyName("nat_type")]
        public string? NatType { get; set; }
    }
}

/// <summary>
/// 核心意外退出：网络、退出码、退出前的最后几行日志（不含“核心进程已退出”这一行）与本次运行时长。
/// 退出码为 null 表示未知（接管的核心、特权助手已断开的核心不是本进程的子进程，取不到退出码）。
/// </summary>
public sealed record UnexpectedCoreExit(string NetworkId, string DisplayName, int? ExitCode, IReadOnlyList<string> RecentLogs, TimeSpan Uptime = default)
{
    /// <summary>提示文案里的退出码部分：“退出码 3”或“退出码未知”。</summary>
    public string ExitCodeText => DescribeExitCode(ExitCode);

    public static string DescribeExitCode(int? exitCode) => exitCode is { } code ? Tr($"退出码 {code}", $"exit code {code}") : Tr("退出码未知", "exit code unknown");
}

/// <summary>核心意外退出后的自动重连退避策略（纯函数，便于测试）。</summary>
public static class CoreAutoReconnectPolicy
{
    /// <summary>连续退避上限次数。</summary>
    public const int MaxAttempts = 3;

    /// <summary>运行超过该时长后视为曾经稳定连接，再次意外退出时重置连续失败计数。</summary>
    public static readonly TimeSpan HealthyUptimeThreshold = TimeSpan.FromSeconds(30);

    /// <summary>决定下一次是否自动重连，以及等待时长与新的失败次数。</summary>
    public static (bool ShouldRetry, int NextAttempt, TimeSpan Delay) Decide(int previousFailures, TimeSpan uptime)
    {
        int failures = uptime >= HealthyUptimeThreshold ? 0 : Math.Max(0, previousFailures);
        if (failures >= MaxAttempts)
        {
            return (false, failures, TimeSpan.Zero);
        }
        int nextAttempt = failures + 1;
        TimeSpan delay = nextAttempt switch
        {
            1 => TimeSpan.FromSeconds(2),
            2 => TimeSpan.FromSeconds(5),
            _ => TimeSpan.FromSeconds(10)
        };
        return (true, nextAttempt, delay);
    }
}
