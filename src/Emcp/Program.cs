using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Emcp.Core;
using Emcp.Tui;
using McpShare.Mcp;

namespace Emcp;

internal static class Program
{
    public const string AppTitle = "emcp - A TUI for MCP sharing";
    public const string AppVersion = "1.0.35";

    internal static bool IsMcpShareProcessCommand(string? processNameOrCmdline)
    {
        if (string.IsNullOrWhiteSpace(processNameOrCmdline)) return false;
        var s = processNameOrCmdline.Trim();
        if (s.Equals("McpShare", StringComparison.OrdinalIgnoreCase)
            || s.Equals("mcp-share", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // host-dotnet 插件在 Linux 下的 ProcessName 是 "dotnet"，需要通过 /proc/<pid>/cmdline 匹配 McpShare.dll 或独立 McpShare 进程
        if (s.Contains("McpShare.dll", StringComparison.OrdinalIgnoreCase)
            || s.Contains("/McpShare ", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("/McpShare", StringComparison.OrdinalIgnoreCase)
            || s.Contains("/plugins/mcp-share/", StringComparison.OrdinalIgnoreCase)
            || s.Contains("\\plugins\\mcp-share\\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static IEnumerable<string> EnumerateRunningProcessCommands()
    {
        var selfPid = Environment.ProcessId;
        var results = new List<string>();
        if (OperatingSystem.IsLinux() && Directory.Exists("/proc"))
        {
            try
            {
                foreach (var dir in Directory.GetDirectories("/proc"))
                {
                    if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid == selfPid) continue;
                    try
                    {
                        var cmdlinePath = Path.Combine(dir, "cmdline");
                        if (File.Exists(cmdlinePath))
                        {
                            var raw = File.ReadAllText(cmdlinePath);
                            if (!string.IsNullOrEmpty(raw))
                            {
                                results.Add(raw.Replace('\0', ' ').Trim());
                                continue;
                            }
                        }
                        var commPath = Path.Combine(dir, "comm");
                        if (File.Exists(commPath))
                        {
                            var comm = File.ReadAllText(commPath).Trim();
                            if (!string.IsNullOrEmpty(comm)) results.Add(comm);
                        }
                    }
                    catch
                    {
                    }
                }
                return results;
            }
            catch
            {
            }
        }

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == selfPid) continue;
                results.Add(p.ProcessName);
            }
            catch
            {
            }
        }
        return results;
    }

    internal static string? FindInstalledMcpSharePlugin(IEnumerable<string>? pluginRoots = null)
    {
        IEnumerable<string> roots = pluginRoots ?? GetDefaultEasyTierPluginRoots();
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;

                    var manifestPath = Path.Combine(dir, "manifest.json");
                    if (File.Exists(manifestPath))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                            if (doc.RootElement.TryGetProperty("id", out var idProp)
                                && string.Equals(idProp.GetString(), "mcp-share", StringComparison.OrdinalIgnoreCase))
                            {
                                return dir;
                            }
                        }
                        catch
                        {
                        }
                    }

                    if (string.Equals(name, "mcp-share", StringComparison.OrdinalIgnoreCase)
                        || File.Exists(Path.Combine(dir, "McpShare.dll")))
                    {
                        return dir;
                    }
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private static IEnumerable<string> GetDefaultEasyTierPluginRoots()
    {
        var userRoot = EasyTierExt.Contracts.Models.AppDataPaths.GetDefaultRoot();
        yield return Path.Combine(userRoot, "plugins");
        yield return "/opt/easytier-with-extension/plugins";
    }

    internal static string? CheckEnvironment(
        bool isLinux,
        Func<IEnumerable<string>>? runningProcessNames = null,
        IEnumerable<string>? pluginRoots = null)
    {
        if (!isLinux)
            return EmcpLang.T(
                "emcp only supports Linux. On Windows or macOS, please use the MCP Share plugin in EasyTier-With-Extension Desktop.",
                "emcp 仅支持 Linux。Windows 与 macOS 请直接使用 EasyTier-With-Extension 桌面端的 MCP 共享插件。");

        // 不与 EasyTier-With-Extension 本身冲突，仅与 MCP 管理插件（mcp-share）冲突
        var installedPluginDir = FindInstalledMcpSharePlugin(pluginRoots);
        if (installedPluginDir is not null)
        {
            return EmcpLang.T(
                $"The MCP Share plugin (mcp-share) is installed in EasyTier-With-Extension ({installedPluginDir}). emcp conflicts with the MCP Share plugin; please uninstall the MCP Share plugin before using emcp.",
                $"检测到 EasyTier-With-Extension 已安装 MCP 管理插件（mcp-share：{installedPluginDir}）。emcp 与 MCP 管理插件冲突，请先删除/卸载 MCP 管理插件后再使用 emcp。");
        }

        try
        {
            var commands = runningProcessNames?.Invoke() ?? EnumerateRunningProcessCommands();
            foreach (var cmd in commands)
            {
                if (IsMcpShareProcessCommand(cmd))
                {
                    return EmcpLang.T(
                        "The MCP Share plugin (McpShare) is currently running on this machine. emcp conflicts with the MCP Share plugin; please stop and uninstall the MCP Share plugin before using emcp.",
                        "检测到本机正在运行 MCP 管理插件（McpShare）。emcp 与 MCP 管理插件冲突，请先停止并删除/卸载 MCP 管理插件后再使用 emcp。");
                }
            }
        }
        catch
        {
        }
        return null;
    }

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var rawArgs = args;
        // Parse optional --lang en|zh flag
        var argList = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--lang" && i + 1 < args.Length)
            {
                EmcpLang.SetLanguage(args[++i]);
                continue;
            }
            argList.Add(args[i]);
        }
        args = argList.ToArray();

        if (args.Length > 0)
        {
            var pre = args[0].ToLowerInvariant();
            if (pre is "-h" or "--help" or "help")
            {
                PrintHelp();
                return 0;
            }
            if (pre is "-v" or "--version" or "version")
            {
                Console.WriteLine($"{AppTitle} (v{AppVersion})");
                return 0;
            }
        }

        if (CheckEnvironment(OperatingSystem.IsLinux()) is { } envError)
        {
            Console.Error.WriteLine(envError);
            return 1;
        }

        // Stdio-to-HTTP MCP 客户端桥（供只支持 stdio 的 AI 应用连接 HTTP MCP）
        if (args.Length >= 2 && args[0] == "--stdio-bridge")
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
            using var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 2; i + 1 < args.Length; i += 2)
            {
                if (args[i] != "--header") continue;
                int colon = args[i + 1].IndexOf(':');
                if (colon > 0) headers[args[i + 1][..colon].Trim()] = args[i + 1][(colon + 1)..].Trim();
            }
            return await StdioBridge.RunAsync(args[1], stdin, stdout, stderr, CancellationToken.None, headers);
        }

        if (args.Length > 0)
        {
            var cmd = args[0].ToLowerInvariant();
            if (cmd is "-h" or "--help" or "help")
            {
                PrintHelp();
                return 0;
            }
            if (cmd is "-v" or "--version" or "version")
            {
                Console.WriteLine($"{AppTitle} (v{AppVersion})");
                return 0;
            }
            if (cmd == "daemon")
            {
                return await RunDaemonAsync().ConfigureAwait(false);
            }
            if (cmd == "status")
            {
                return await RunStatusAsync(args.Contains("--json", StringComparer.OrdinalIgnoreCase)).ConfigureAwait(false);
            }
            if (cmd == "list")
            {
                return await RunListAsync(args.Contains("--json", StringComparer.OrdinalIgnoreCase)).ConfigureAwait(false);
            }
            if (cmd == "test-gateways")
            {
                return await RunTestGatewaysAsync().ConfigureAwait(false);
            }
            if (cmd == "update")
            {
                return await RunUpdateAsync().ConfigureAwait(false);
            }
            if (cmd == "uninstall")
            {
                bool purge = args.Contains("--purge", StringComparer.OrdinalIgnoreCase);
                bool yes = args.Contains("--yes", StringComparer.OrdinalIgnoreCase)
                    || args.Contains("-y", StringComparer.OrdinalIgnoreCase);
                return RunUninstall(purge, yes);
            }

            Console.Error.WriteLine($"Unknown command: {args[0]}");
            PrintHelp();
            return 2;
        }

        // 默认：启动交互式 TUI
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("emcp TUI requires an interactive terminal. Use 'emcp status', 'emcp list', or 'emcp daemon' in non-interactive shells.");
            return 1;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        bool restartRequested;
        await using (var engine = new EmcpEngine())
        {
            await engine.StartAsync(cts.Token).ConfigureAwait(false);
            var tui = new EmcpTui(engine);
            await tui.RunAsync(cts.Token).ConfigureAwait(false);
            restartRequested = tui.RestartRequested;
        }

        if (restartRequested)
        {
            RestartSelf(rawArgs);
        }
        return 0;
    }

    private static void RestartSelf(string[] rawArgs)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;

        if (OperatingSystem.IsLinux())
        {
            var argv = new string?[rawArgs.Length + 2];
            argv[0] = exe;
            for (int i = 0; i < rawArgs.Length; i++) argv[i + 1] = rawArgs[i];
            argv[^1] = null;
            // Replace current process image in-place so the updated binary takes over the same TTY seamlessly
            _ = Execv(exe, argv);
        }

        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in rawArgs) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            proc?.WaitForExit();
        }
        catch
        {
        }
    }

    [DllImport("libc", EntryPoint = "execv", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Execv(string path, string?[] argv);

    private static async Task<int> RunDaemonAsync()
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await using var engine = new EmcpEngine();
        await engine.StartAsync(cts.Token).ConfigureAwait(false);
        Console.WriteLine($"{AppTitle} — daemon mode");
        Console.WriteLine($"Device : {engine.DeviceName} ({engine.DeviceId})");
        Console.WriteLine($"Data   : {engine.DataDirectory}");
        Console.WriteLine($"PortGW : {(engine.Network.GatewayListening ? $"listening 65000 on {string.Join(", ", engine.Network.ListeningAddresses)}" : "idle")}");
        Console.WriteLine("Press Ctrl+C to stop.");

        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        return 0;
    }

    private static async Task<int> RunStatusAsync(bool json)
    {
        await using var engine = new EmcpEngine(enableNetworkServices: false);
        engine.ReloadAllApps();
        var apps = engine.GetAppSummaries();
        var local = engine.GetLocalRows();
        var gws = engine.GetGatewayInfos();

        if (json)
        {
            var payload = new
            {
                app = AppTitle,
                version = AppVersion,
                device_id = engine.DeviceId,
                device_name = engine.DeviceName,
                data_dir = engine.DataDirectory,
                easytier_core = engine.Network.EasyTierCorePath,
                easytier_cli = engine.Network.EasyTierCliPath,
                apps = apps.Select(a => new { a.Id, a.Name, a.Installed, a.EntryCount, a.ConfigPath, a.HasHotReloadGateway }),
                local_mcps = local.Select(r => new { r.Name, kind = r.Kind.ToString().ToLowerInvariant(), r.Port, apps = r.MountedApps }),
                gateways = gws.Select(g => new { g.AppId, g.Listening, g.Url, g.RegisteredInConfig, g.SupportsCompatTools, g.ControlSocketPresent })
            };
            Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        Console.WriteLine($"{AppTitle} (v{AppVersion})");
        Console.WriteLine($"  Interop : Compatible with EasyTier-With-Extension (mcp-share, unified port 65000)");
        Console.WriteLine($"  Device  : {engine.DeviceName} ({engine.DeviceId[..12]}…)");
        Console.WriteLine($"  DataDir : {engine.DataDirectory}");
        Console.WriteLine($"  EasyTier: core={(engine.Network.EasyTierCorePath is not null ? "found" : "missing")}, cli={(engine.Network.EasyTierCliPath is not null ? "found" : "missing")}");
        Console.WriteLine();
        Console.WriteLine("Installed AI CLIs:");
        foreach (var a in apps.Where(x => x.Installed))
        {
            var gwTag = a.HasHotReloadGateway ? " [hot-reload gateway]" : "";
            Console.WriteLine($"  • {a.Name,-18} ({a.EntryCount} MCPs){gwTag}  {a.ConfigPath}");
        }
        Console.WriteLine();
        Console.WriteLine($"Local MCPs ({local.Count}):");
        foreach (var r in local)
        {
            Console.WriteLine($"  • {r.Name,-26} {r.Kind,-6} port={(r.Port > 0 ? r.Port.ToString() : "-"),-6} apps=[{string.Join(",", r.MountedApps)}]");
        }
        return 0;
    }

    private static async Task<int> RunListAsync(bool json)
    {
        await using var engine = new EmcpEngine(enableNetworkServices: false);
        engine.ReloadAllApps();
        var local = engine.GetLocalRows();
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(local.Select(r => new
            {
                r.Name,
                kind = r.Kind.ToString().ToLowerInvariant(),
                r.Port,
                summary = r.Definition.Summary(),
                apps = r.MountedApps
            }), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        foreach (var r in local)
        {
            Console.WriteLine($"{r.Name,-26} {r.Kind,-6} {(r.Port > 0 ? ":" + r.Port : "-"),-7} {r.Definition.Summary()}");
        }
        return 0;
    }

    private static async Task<int> RunTestGatewaysAsync()
    {
        await using var engine = new EmcpEngine(enableNetworkServices: false);
        engine.EnsureGatewayStarted("claude");
        engine.EnsureGatewayStarted("codex");
        engine.EnsureGatewayStarted("antigravity");
        var results = await engine.TestHotReloadGatewaysAsync().ConfigureAwait(false);
        bool allOk = true;
        foreach (var r in results)
        {
            Console.WriteLine($"{(r.Ok ? "[PASS]" : "[FAIL]")} {r.AppName,-18} {r.Detail}");
            if (!r.Ok) allOk = false;
        }
        return allOk ? 0 : 1;
    }

    private static async Task<int> RunUpdateAsync()
    {
        Console.WriteLine(EmcpLang.T($"Checking for updates (current v{AppVersion})...", $"正在检查更新（当前版本 v{AppVersion}）..."));
        var info = await AutoUpdater.CheckForUpdateAsync().ConfigureAwait(false);
        if (info is null)
        {
            Console.WriteLine(EmcpLang.T($"emcp v{AppVersion} is already up to date.", $"emcp v{AppVersion} 已是最新版本。"));
            return 0;
        }
        Console.WriteLine(EmcpLang.T($"Downloading v{info.LatestVersion}...", $"发现新版本 v{info.LatestVersion}，正在下载..."));
        var (ok, msg) = await AutoUpdater.ApplyUpdateAsync(info).ConfigureAwait(false);
        Console.WriteLine(msg);
        return ok ? 0 : 1;
    }

    private static int RunUninstall(bool purge, bool assumeYes)
    {
        var binPath = EmcpUninstaller.ResolveExecutablePath();
        var dataDir = EmcpUninstaller.ResolveDefaultDataDirectory();

        Console.WriteLine(EmcpLang.T("emcp Uninstall Summary:", "emcp 卸载确认："));
        Console.WriteLine(EmcpLang.T(
            $"  Program binary : {binPath ?? "(not a standalone binary)"}",
            $"  程序文件       ：{binPath ?? "（非独立可执行文件）"}"));
        Console.WriteLine(EmcpLang.T(
            $"  User data      : {dataDir}",
            $"  用户数据       ：{dataDir}"));
        Console.WriteLine(EmcpLang.T(
            "  EasyTier       : Untouched (existing EasyTier services & binaries will NOT be modified)",
            "  EasyTier 服务  ：不受影响（不会停止或删除现有 EasyTier 服务与核心程序）"));

        if (!assumeYes)
        {
            if (Console.IsInputRedirected)
            {
                Console.Error.WriteLine(EmcpLang.T(
                    "Confirmation required. Re-run interactively or pass --yes to confirm.",
                    "需要确认卸载。请在交互终端运行，或附加 --yes 参数确认。"));
                return 1;
            }
            Console.Write(EmcpLang.T("Proceed with uninstall? [y/N]: ", "确认卸载 emcp？[y/N]："));
            var reply = (Console.ReadLine() ?? string.Empty).Trim();
            if (!reply.Equals("y", StringComparison.OrdinalIgnoreCase)
                && !reply.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(EmcpLang.T("Uninstall cancelled.", "已取消卸载。"));
                return 0;
            }
            if (!purge && Directory.Exists(dataDir))
            {
                Console.Write(EmcpLang.T($"Also remove user data ({dataDir})? [y/N]: ", $"是否同时删除用户数据（{dataDir}）？[y/N]："));
                var purgeReply = (Console.ReadLine() ?? string.Empty).Trim();
                if (purgeReply.Equals("y", StringComparison.OrdinalIgnoreCase)
                    || purgeReply.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    purge = true;
                }
            }
        }

        var result = EmcpUninstaller.Uninstall(binPath, dataDir, purge);
        if (result.Ok)
        {
            Console.WriteLine(result.Message);
            return 0;
        }
        Console.Error.WriteLine(result.Message);
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"{AppTitle} (v{AppVersion})");
        Console.WriteLine("Linux-only standalone TUI for MCP sharing, interoperable with EasyTier-With-Extension (mcp-share).");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  emcp                              Launch interactive TUI");
        Console.WriteLine("  emcp daemon                       Run headless sharing daemon");
        Console.WriteLine("  emcp update                       Check and install the latest release");
        Console.WriteLine("  emcp uninstall [--purge] [--yes]  Uninstall emcp (keeps user data by default; never touches EasyTier)");
        Console.WriteLine("  emcp status [--json]              Show detected AI tools, local MCPs, and EasyTier status");
        Console.WriteLine("  emcp list [--json]                List local MCP servers");
        Console.WriteLine("  emcp --lang en|zh                 Set interface language");
        Console.WriteLine("  emcp --version                    Show version");
        Console.WriteLine("  emcp --help                       Show this help");
    }
}
