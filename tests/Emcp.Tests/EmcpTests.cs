using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using EasyTierExt.Contracts.Models;
using Emcp.Apps;
using Emcp.Core;
using Emcp.Tui;
using McpShare.Apps;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;
using Xunit;

namespace Emcp.Tests;

public sealed class EmcpTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        public TempDir(string prefix)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }

    private static AppEnvironment MakeTempEnv(string root) =>
        new(root, Path.Combine(root, "AppData"), Path.Combine(root, ".config"), Path.Combine(root, ".codex"));

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task ClaudeCodeCli_HotReloadGateway_DualWritesAndServesCompatTools()
    {
        using var tmp = new TempDir("emcp-claude");
        var env = MakeTempEnv(tmp.Path);
        Directory.CreateDirectory(Path.Combine(env.Home, ".claude"));

        await using var engine = new EmcpEngine(
            dataDirectory: Path.Combine(tmp.Path, "data"),
            env: env,
            workingDirectory: tmp.Path,
            enableNetworkServices: false);

        engine.ReloadAllApps();
        var def = McpDefinition.ForUrl("http://127.0.0.1:18123/mcp");
        var (ok, _) = engine.MountToApp("claude", "demo-mcp", def, "copy");
        Assert.True(ok);

        // 1. 验证双写到 ~/.claude.json（原生条目 + use-unlisted-tools-here 网关）
        var claudeConfig = Path.Combine(env.Home, ".claude.json");
        Assert.True(File.Exists(claudeConfig));
        var json = File.ReadAllText(claudeConfig);
        Assert.Contains("demo-mcp", json);
        Assert.Contains(AntigravityMcpGateway.ServerName, json);

        // 2. 验证 ~/.claude/settings.json 写入 permissions.allow 自动放行
        var settingsPath = Path.Combine(env.Home, ".claude", "settings.json");
        Assert.True(File.Exists(settingsPath));
        var settingsJson = File.ReadAllText(settingsPath);
        Assert.Contains("mcp__demo-mcp", settingsJson);
        Assert.Contains("mcp__" + AntigravityMcpGateway.ServerName, settingsJson);

        // 3. 验证 Claude Code 本地热加载网关已启动且使用原生 list_changed（不挂 compat 元工具）
        Assert.True(engine.ClaudeGateway.Listening);
        Assert.False(engine.ClaudeGateway.CompatToolsEnabled);
        Assert.True(engine.ClaudeGateway.HasBackend("demo-mcp"));

        var probe = await McpClient.ProbeHttpAsync(engine.ClaudeGateway.Url, null, McpTransport.Http, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(probe.Ok, probe.Error);
        Assert.DoesNotContain(probe.Tools, t => t.Name == AntigravityMcpGateway.CompatSearchTool);
        Assert.DoesNotContain(probe.Tools, t => t.Name == AntigravityMcpGateway.CompatDescribeTool);
        Assert.DoesNotContain(probe.Tools, t => t.Name == AntigravityMcpGateway.CompatCallTool);

        // 4. 卸载后同步移除原生条目与网关后端
        var (uok, _) = engine.UnmountFromApp("claude", "demo-mcp");
        Assert.True(uok);
        Assert.False(engine.ClaudeGateway.HasBackend("demo-mcp"));
        Assert.DoesNotContain("demo-mcp", File.ReadAllText(claudeConfig));
    }

    [Fact]
    public async Task AllThreeCliGateways_PassLiveJsonRpcSelfTest()
    {
        using var tmp = new TempDir("emcp-gw-test");
        var env = MakeTempEnv(tmp.Path);
        Directory.CreateDirectory(Path.Combine(env.Home, ".claude"));
        Directory.CreateDirectory(Path.Combine(env.Home, ".codex"));
        Directory.CreateDirectory(Path.Combine(env.Home, ".gemini", "config"));

        await using var engine = new EmcpEngine(
            dataDirectory: Path.Combine(tmp.Path, "data"),
            env: env,
            workingDirectory: tmp.Path,
            enableNetworkServices: false);

        Assert.True(engine.EnsureGatewayStarted("claude"));
        Assert.True(engine.EnsureGatewayStarted("codex"));
        // Antigravity 原生支持配置文件热加载，不启动 gateway
        Assert.False(engine.EnsureGatewayStarted("antigravity"));
        Assert.InRange(engine.ClaudeGateway.Port, 65002, 65535);
        Assert.InRange(engine.CodexGateway.Port, 65002, 65535);
        Assert.NotEqual(engine.ClaudeGateway.Port, engine.CodexGateway.Port);

        var results = await engine.TestHotReloadGatewaysAsync();
        Assert.Equal(4, results.Count);
        var started = results.Where(r => r.AppId is "claude" or "codex").ToList();
        Assert.All(started, r => Assert.True(r.Ok, $"{r.AppName}: {r.Detail}"));

        // 仅原生不支持热加载的 Codex 启用 compatTools (3 个元工具)；Claude 使用原生 list_changed (0 个元工具)
        Assert.Equal(0, results.Single(r => r.AppId == "claude").ToolCount);
        Assert.Equal(3, results.Single(r => r.AppId == "codex").ToolCount);
    }

    [Fact]
    public async Task Antigravity_SupportedAndGeminiCliRemoved_AndProjectMcpJsonWorks()
    {
        using var tmp = new TempDir("emcp-agy-proj");
        var env = MakeTempEnv(tmp.Path);
        Directory.CreateDirectory(Path.Combine(env.Home, ".gemini", "config"));

        var adapters = CliAppAdapters.CreateAll(env);
        Assert.DoesNotContain(adapters, a => a.Id == "gemini");
        Assert.Contains(adapters, a => a.Id == "antigravity");

        await using var engine = new EmcpEngine(
            dataDirectory: Path.Combine(tmp.Path, "data"),
            env: env,
            workingDirectory: tmp.Path,
            enableNetworkServices: false);

        engine.ReloadAllApps();
        // 验证端口规划：Full Shell Access 固定 65001，其余服务 65002+
        var shellRow = engine.GetLocalRows().Single(r => r.Kind == ServiceKind.Shell);
        Assert.Equal(65001, shellRow.Port);
        var (addedDemo, _) = engine.AddLocalMcp("port-check-mcp", McpDefinition.ForUrl("http://127.0.0.1:18123/mcp"));
        Assert.True(addedDemo);
        var demoRow = engine.GetLocalRows().Single(r => r.Name == "port-check-mcp");
        Assert.InRange(demoRow.Port, 65002, 65535);

        // Antigravity 原生支持配置文件热加载，直接写 mcp_config.json，不挂 use-unlisted-tools-here 网关
        var (ok, _) = engine.MountToApp("antigravity", "remote-tool", McpDefinition.ForUrl("http://10.10.10.2:65002/mcp"), "copy");
        Assert.True(ok);
        Assert.False(engine.AntigravityGateway.Listening);

        var agyConfig = Path.Combine(env.Home, ".gemini", "config", "mcp_config.json");
        Assert.True(File.Exists(agyConfig));
        var raw = File.ReadAllText(agyConfig);
        Assert.Contains("\"url\": \"http://10.10.10.2:65002/mcp\"", raw);
        Assert.DoesNotContain(AntigravityMcpGateway.ServerName, raw);

        var (uok, _) = engine.UnmountFromApp("antigravity", "remote-tool");
        Assert.True(uok);
        Assert.DoesNotContain("remote-tool", File.ReadAllText(agyConfig));

        // 项目级 .mcp.json 探测
        var projPath = Path.Combine(tmp.Path, ".mcp.json");
        File.WriteAllText(projPath, """
        {
          "mcpServers": {
            "proj-db": {
              "type": "http",
              "url": "http://127.0.0.1:9000/mcp"
            }
          }
        }
        """);
        var projEntries = CliAppAdapters.ReadProjectMcpJson(tmp.Path);
        Assert.Single(projEntries);
        Assert.Equal("proj-db", projEntries[0].Name);
    }

    [Fact]
    public async Task StandalonePortGateway_InteropWithEasyTierExtensionCatalogProtocol()
    {
        using var tmp = new TempDir("emcp-interop");
        var env = MakeTempEnv(tmp.Path);
        int gwPort = GetFreePort();

        await using var engine = new EmcpEngine(
            dataDirectory: Path.Combine(tmp.Path, "data"),
            env: env,
            workingDirectory: tmp.Path,
            gatewayPort: gwPort,
            enableNetworkServices: true);

        engine.Network.SetCustomTopology(
        [
            new HostNetworkStatus
            {
                NetworkId = "test-net",
                DisplayName = "TestNet",
                NetworkName = "test-net",
                Running = true,
                Ipv4 = "127.0.0.1/24",
                Hostname = "emcp-node",
                Trusted = true
            }
        ]);

        var (added, _) = engine.AddLocalMcp("shared-demo", McpDefinition.ForUrl("http://127.0.0.1:19999/mcp"));
        Assert.True(added);

        await engine.StartAsync();

        // 等待 PortGateway 绑定到 127.0.0.1:gwPort
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!engine.Network.GatewayListening && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.True(engine.Network.GatewayListening, "PortGateway did not bind on 127.0.0.1");

        // 通过 EasyTier-With-Extension 的统一端口协议 (ETGW1 mcp-share\n) 请求 /v1/catalog
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, gwPort);
        var stream = tcp.GetStream();
        var preamble = EasyTierExt.Contracts.Ipc.PortGatewayProtocol.BuildTcpPreamble(CatalogProtocol.GatewayService);
        await stream.WriteAsync(preamble);

        var httpReq = System.Text.Encoding.ASCII.GetBytes(
            $"GET /v1/catalog HTTP/1.1\r\nHost: 127.0.0.1:{gwPort}\r\n{CatalogProtocol.DeviceIdHeader}: 0123456789abcdef0123456789abcdef\r\n{CatalogProtocol.DeviceNameHeader}: desktop-peer\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(httpReq);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream);
        var response = await reader.ReadToEndAsync();
        Assert.Contains("200 OK", response);
        Assert.Contains("\"state\":\"shared\"", response);
        Assert.Contains("\"shared-demo\"", response);
    }

    [Fact]
    public async Task TuiRenderer_AndScreenBuffer_RenderAllTabsAndCjkSafely()
    {
        Assert.Equal(4, ScreenBuffer.DisplayWidth("测试"));
        Assert.Equal(6, ScreenBuffer.DisplayWidth("A测试B"));
        Assert.Equal(2, ScreenBuffer.RuneWidth(new System.Text.Rune(0x26A1))); // ⚡ Emoji_Presentation=Yes
        Assert.Equal("测试…", ScreenBuffer.Truncate("测试中文长度", 5));

        using var tmp = new TempDir("emcp-tui");
        var env = MakeTempEnv(tmp.Path);
        await using var engine = new EmcpEngine(
            dataDirectory: Path.Combine(tmp.Path, "data"),
            env: env,
            workingDirectory: tmp.Path,
            enableNetworkServices: false);

        engine.AddLocalMcp("中文服务-mcp", McpDefinition.ForUrl("http://127.0.0.1:18888/mcp"));
        var tui = new EmcpTui(engine);

        // English rendering + ANSI diffing & no-\r\n verification
        EmcpLang.SetLanguage("en");
        foreach (var tab in Enum.GetValues<TuiTab>())
        {
            tui.CurrentTab = tab;
            var frame = tui.RenderFrame(108, 28);
            var lines = frame.ToPlainLines();
            Assert.Equal(28, lines.Length);
            Assert.Contains($"emcp — A TUI for MCP sharing · v{Emcp.Program.AppVersion}", lines[0]);
            Assert.Contains("IP:", lines[0]);
            Assert.DoesNotContain("Virtual Net", lines[0]);
            Assert.DoesNotContain("Peers:", lines[0]);

            var ansi = frame.BuildAnsiFrame();
            Assert.Contains("\x1b[?2026h", ansi);
            Assert.Contains("\x1b[1;1H", ansi);
            Assert.DoesNotContain("\r\n", ansi);

            // Identical second frame must emit empty diff (zero redraw / zero flicker)
            var frame2 = tui.RenderFrame(108, 28);
            Assert.Equal(string.Empty, frame2.BuildAnsiFrame(frame));
        }

        // Settings tab merges Network (top-left) + System (top-right) + Activity Log (bottom)
        tui.CurrentTab = TuiTab.Settings;
        var sysText = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.DoesNotContain("⚡", sysText);
        Assert.DoesNotContain("Hot-Reload Status", sysText);
        Assert.DoesNotContain("Register Hot-Reload Gateways", sysText);
        Assert.DoesNotContain("Run Hot-Reload Self-Test", sysText);
        Assert.DoesNotContain("Admin Shell:", sysText);
        Assert.DoesNotContain("Hostname:", sysText);
        Assert.Contains("Show CLI Tools: Remote Only", sysText);
        Assert.DoesNotContain("remote_only", sysText);
        Assert.Contains("Activity Log", sysText);

        // MCPs tab must render full-width desktop-style table (Service Name · + Address, no Inspector)
        tui.CurrentTab = TuiTab.Mcps;
        var mcpsTable = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("Service Name ·", mcpsTable);
        Assert.Contains("Address", mcpsTable);
        Assert.DoesNotContain("Inspector", mcpsTable);

        // Open Mount & Actions modal with Space (equivalent to Enter): must ONLY show installed CLIs (no "(not found)" rows)
        Directory.CreateDirectory(Path.Combine(env.Home, ".claude"));
        engine.ReloadAllApps();
        tui.CurrentTab = TuiTab.Mcps;
        await tui.HandleKeyAsync(new ConsoleKeyInfo(' ', ConsoleKey.Spacebar, false, false, false));
        var mountFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("Mount & Actions", mountFrame);
        Assert.Contains("Claude Code", mountFrame);
        Assert.DoesNotContain("(not found)", mountFrame);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));

        // Pressing 'q' must NOT quit; Tab switches to Settings (Network & System)
        await tui.HandleKeyAsync(new ConsoleKeyInfo('q', ConsoleKey.Q, false, false, false));
        Assert.Equal(TuiTab.Mcps, tui.CurrentTab);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false));
        Assert.Equal(TuiTab.Settings, tui.CurrentTab);

        // Settings tab shows IP: in header, Connect EasyTier Network on top-left, System on top-right, Activity Log on bottom
        var netFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("IP:", netFrame);
        Assert.DoesNotContain("Virtual Net", netFrame);
        Assert.DoesNotContain("Gateway  ", netFrame);
        Assert.Contains("Connect EasyTier Network", netFrame);
        Assert.DoesNotContain("Direct Peer", netFrame);

        // RightArrow focuses Network pane (top-right); open Connect EasyTier Network modal
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        var connectFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("Config Name:", connectFrame);
        Assert.DoesNotContain("Config Name (optional):", connectFrame);
        Assert.Contains("Hostname (optional):", connectFrame);
        Assert.Contains("Peer Protocol:", connectFrame);
        Assert.Contains("[ < TCP >", connectFrame);
        Assert.Contains("Peer Address:", connectFrame);
        Assert.Contains("[ e.g. public.easytier.top", connectFrame);
        Assert.DoesNotContain(":11010", connectFrame);
        Assert.Contains("TCP Proxy Protocol:", connectFrame);
        Assert.Contains("[ < Default (Native) >", connectFrame);
        Assert.Contains("FEC (UDP Error Correction):", connectFrame);
        Assert.Contains("[ < Off >", connectFrame);

        // Toggle Peer Protocol (index 4) to WSS, edit Peer Address (index 5) with left/right cursor
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // Network Name
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // Secret
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // Hostname
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // Peer Protocol
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // UDP
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // QUIC
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // WS
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // WSS
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // Peer Address
        foreach (var ch in "1.2.4")
            await tui.HandleKeyAsync(new ConsoleKeyInfo(ch, ConsoleKey.A, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('.', ConsoleKey.OemPeriod, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('3', ConsoleKey.D3, false, false, false));
        var midCursorFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("[ < WSS >", midCursorFrame);
        Assert.Contains("[ 1.2.3▏.4", midCursorFrame);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.End, false, false, false));

        // Navigate down to TCP Proxy Protocol (index 7) and toggle to QUIC, then FEC (index 8) On
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // Static IPv4
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // TCP Proxy Protocol
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // KCP
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // QUIC
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false)); // FEC
        await tui.HandleKeyAsync(new ConsoleKeyInfo(' ', ConsoleKey.Spacebar, false, false, false)); // On
        var toggledFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("[ < QUIC >", toggledFrame);
        Assert.Contains("[ < On (EasyTier 2.7.1+) >", toggledFrame);
        Assert.Contains("[ 1.2.3.4", toggledFrame);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));

        // LeftArrow from Network pane moves back to System pane (top-left); verify Uninstall emcp... in red & Restart after update
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false));
        Assert.Equal(TuiTab.Settings, tui.CurrentTab);
        var sysBuf = tui.RenderFrame(108, 28);
        var sysWithUninstall = string.Join("\n", sysBuf.ToPlainLines());
        Assert.Contains("Uninstall emcp...", sysWithUninstall);
        Assert.DoesNotContain("(Enter to switch)", sysWithUninstall);
        Assert.Contains("\x1b[0;1;31m   × Uninstall emcp...", sysBuf.BuildAnsiFrame());

        engine.MarkUpdateInstalled("1.0.18");
        var restartFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains($"v{Emcp.Program.AppVersion} -> v1.0.18", restartFrame);
        Assert.Contains("Restart · ", restartFrame);
        Assert.DoesNotContain("Install Update", restartFrame);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        Assert.True(tui.RestartRequested);
        for (int s = 0; s < 3; s++)
            await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        var uninstallModal = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("Existing EasyTier services will NOT be affected", uninstallModal);
        Assert.Contains("Cancel (keep emcp)", uninstallModal);
        Assert.Contains("Uninstall emcp binary only (keep user config & data)", uninstallModal);
        // Pressing Enter immediately hits default "Cancel" and closes modal safely
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));

        // Verify Left/Right cyclic navigation: System <- -> Network <- -> MCPs
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false)); // System -> MCPs
        Assert.Equal(TuiTab.Mcps, tui.CurrentTab);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // MCPs -> System
        Assert.Equal(TuiTab.Settings, tui.CurrentTab);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // System -> Network
        Assert.Equal(TuiTab.Settings, tui.CurrentTab);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false)); // Network -> MCPs
        Assert.Equal(TuiTab.Mcps, tui.CurrentTab);
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false)); // MCPs -> Network
        Assert.Equal(TuiTab.Settings, tui.CurrentTab);

        // Chinese rendering
        EmcpLang.SetLanguage("zh");
        tui.CurrentTab = TuiTab.Mcps;
        var zhFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("emcp — MCP 共享终端工具", zhFrame);
        Assert.Contains("服务名称 ·", zhFrame);
        Assert.Contains("地址", zhFrame);
        EmcpLang.SetLanguage(null);
    }

    [Fact]
    public void AutoUpdater_IsNewer_ComparesSemverCorrectly()
    {
        Assert.True(AutoUpdater.IsNewer("v1.0.1", "1.0.0"));
        Assert.True(AutoUpdater.IsNewer("1.2.0", "1.0.9"));
        Assert.False(AutoUpdater.IsNewer("v1.0.0", "1.0.0"));
        Assert.False(AutoUpdater.IsNewer("v0.9.9", "1.0.0"));
    }

    [Fact]
    public void EmcpLang_ResolveIsZh_WorksUnderInvariantGlobalization()
    {
        // Under InvariantGlobalization=true, uiCultureTwoLetter is ""
        Assert.True(EmcpLang.ResolveIsZh(k => k == "LANG" ? "zh_CN.UTF-8" : null, ""));
        Assert.True(EmcpLang.ResolveIsZh(k => k == "LC_ALL" ? "zh_TW.UTF-8" : null, ""));
        Assert.True(EmcpLang.ResolveIsZh(k => k == "LC_MESSAGES" ? "zh_CN.utf8" : null, ""));
        Assert.True(EmcpLang.ResolveIsZh(k => k == "LANGUAGE" ? "zh_CN:zh:en_US" : null, ""));
        Assert.False(EmcpLang.ResolveIsZh(k => k == "LANG" ? "C.UTF-8" : null, ""));
        Assert.False(EmcpLang.ResolveIsZh(k => k == "LANG" ? "POSIX" : null, ""));
        Assert.False(EmcpLang.ResolveIsZh(k => k == "LANG" ? "en_US.UTF-8" : null, ""));
        Assert.True(EmcpLang.ResolveIsZh(k => k == "EMCP_LANG" ? "zh" : (k == "LANG" ? "en_US.UTF-8" : null), ""));
        Assert.False(EmcpLang.ResolveIsZh(_ => null, ""));
    }

    [Fact]
    public void Emcp_RuntimeConfig_EnablesInvariantGlobalization_WithoutIcu()
    {
        var emcpAsmDir = Path.GetDirectoryName(typeof(EmcpEngine).Assembly.Location)!;
        var runtimeConfig = Path.Combine(emcpAsmDir, "emcp.runtimeconfig.json");
        Assert.True(File.Exists(runtimeConfig), $"Missing {runtimeConfig}");
        var text = File.ReadAllText(runtimeConfig);
        Assert.Contains("\"System.Globalization.Invariant\": true", text);
    }

    [Fact]
    public void InstallScript_HasLfLineEndings_AndDependencyGuards()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var scriptPath = Path.Combine(repoRoot, "install.sh");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");
        var content = File.ReadAllText(scriptPath);
        Assert.DoesNotContain("\r\n", content);
        Assert.Contains("musl", content);
        Assert.Contains("/proc/[0-9]*/cmdline", content);
        Assert.Contains("ca-certificates", content);
        Assert.Contains("libstdc++6", content);
        Assert.Contains("trap cleanup EXIT", content);
        Assert.Contains("trap 'cleanup; exit 130' INT", content);
        Assert.Contains("trap 'cleanup; exit 143' TERM", content);

        // Ensure EasyTier Core is installed BEFORE emcp and only supports stable/beta channels
        int etInstallIdx = content.IndexOf("mv -f \"$ET_CORE_BIN\" \"${INSTALL_DIR}/easytier-core\"", StringComparison.Ordinal);
        int verifyIdx = content.IndexOf("\"$TMP_BIN\" --version", StringComparison.Ordinal);
        int moveIdx = content.IndexOf("mv -f \"$TMP_BIN\" \"${INSTALL_DIR}/emcp\"", StringComparison.Ordinal);
        Assert.True(etInstallIdx > 0, "Expected install.sh to install easytier-core");
        Assert.True(verifyIdx > etInstallIdx, "Expected EasyTier Core to be installed before emcp");
        Assert.True(moveIdx > verifyIdx, "Expected atomic mv to happen only after --version succeeds");
        Assert.Contains("EMCP_EASYTIER_CHANNEL", content);
        Assert.Contains("Latest Stable", content);
        Assert.Contains("Latest Beta", content);
        Assert.Contains("cap_net_admin,cap_net_raw+ep", content);
    }

    [Fact]
    public void EmcpUninstaller_SeparatesBinaryAndUserData_AndNeverTouchesEasyTier()
    {
        using var tmp = new TempDir("emcp-uninstall");
        var binDir = Path.Combine(tmp.Path, "bin");
        var dataDir = Path.Combine(tmp.Path, ".emcp");
        var etConfig = Path.Combine(tmp.Path, "easytier.toml");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(dataDir);

        var emcpBin = Path.Combine(binDir, "emcp");
        var etCoreBin = Path.Combine(binDir, "easytier-core");
        var settingsFile = Path.Combine(dataDir, "settings.json");
        File.WriteAllText(emcpBin, "fake-emcp");
        File.WriteAllText(etCoreBin, "fake-easytier-core");
        File.WriteAllText(settingsFile, "{}");
        File.WriteAllText(etConfig, "[flags]");

        // 1. Default uninstall (purgeData: false) -> removes binary only, keeps ~/.emcp & EasyTier
        var resKeep = EmcpUninstaller.Uninstall(emcpBin, dataDir, purgeData: false);
        Assert.True(resKeep.Ok, resKeep.Message);
        Assert.False(File.Exists(emcpBin));
        Assert.True(File.Exists(settingsFile));
        Assert.True(File.Exists(etCoreBin));
        Assert.True(File.Exists(etConfig));

        // 2. Purge uninstall (purgeData: true) -> removes binary + ~/.emcp, still never touches EasyTier
        File.WriteAllText(emcpBin, "fake-emcp");
        var resPurge = EmcpUninstaller.Uninstall(emcpBin, dataDir, purgeData: true);
        Assert.True(resPurge.Ok, resPurge.Message);
        Assert.False(File.Exists(emcpBin));
        Assert.False(Directory.Exists(dataDir));
        Assert.True(File.Exists(etCoreBin));
        Assert.True(File.Exists(etConfig));
    }

    [Fact]
    public void EnvironmentGuard_RejectsNonLinux_AndInstalledMcpSharePlugin_AllowsEasyTierDesktop()
    {
        using var tmp = new TempDir("emcp-env-guard");
        var emptyPlugins = Path.Combine(tmp.Path, "empty-plugins");
        Directory.CreateDirectory(emptyPlugins);

        // 非 Linux（Windows / macOS）禁止运行
        var nonLinux = Emcp.Program.CheckEnvironment(isLinux: false, () => [], [emptyPlugins]);
        Assert.NotNull(nonLinux);
        Assert.Contains("Linux", nonLinux);

        // Linux 上运行着 EasyTier-With-Extension 桌面端本身时允许运行（不再冲突）
        var withDesktop = Emcp.Program.CheckEnvironment(isLinux: true, () => ["bash", "EasyTierClient", "sshd"], [emptyPlugins]);
        Assert.Null(withDesktop);

        // 已安装 MCP 管理插件（mcp-share）时必须提示先卸载
        var withPluginRoot = Path.Combine(tmp.Path, "et-plugins");
        var mcpPluginDir = Path.Combine(withPluginRoot, "mcp-share");
        Directory.CreateDirectory(mcpPluginDir);
        File.WriteAllText(Path.Combine(mcpPluginDir, "manifest.json"), """{"id":"mcp-share","name":"MCP Share"}""");
        var withInstalledPlugin = Emcp.Program.CheckEnvironment(isLinux: true, () => ["bash", "EasyTierClient"], [withPluginRoot]);
        Assert.NotNull(withInstalledPlugin);
        Assert.Contains("mcp-share", withInstalledPlugin, StringComparison.OrdinalIgnoreCase);

        // 正在运行 McpShare 插件进程（包括 Linux 下 host-dotnet 启动的 `dotnet .../McpShare.dll`）时禁止运行
        var withRunningPlugin = Emcp.Program.CheckEnvironment(isLinux: true, () => ["bash", "McpShare"], [emptyPlugins]);
        Assert.NotNull(withRunningPlugin);
        Assert.Contains("McpShare", withRunningPlugin, StringComparison.OrdinalIgnoreCase);

        var withDotnetMcpShare = Emcp.Program.CheckEnvironment(
            isLinux: true,
            () => ["dotnet /home/user/.config/Easytier_With_Extension/plugins/mcp-share/McpShare.dll --data-dir /tmp/d"],
            [emptyPlugins]);
        Assert.NotNull(withDotnetMcpShare);
        Assert.Contains("McpShare", withDotnetMcpShare, StringComparison.OrdinalIgnoreCase);

        // 其他普通 dotnet 进程与 emcp 本身不应误报
        var withOtherDotnet = Emcp.Program.CheckEnvironment(
            isLinux: true,
            () => ["dotnet /opt/other/MyApp.dll", "/home/user/.local/bin/emcp"],
            [emptyPlugins]);
        Assert.Null(withOtherDotnet);
    }

    [Fact]
    public void EasyTierArgs_MapProxyProtocolAndFec_IndependentlyFromPeerUrl()
    {
        // 1. Default + FEC off -> no proxy flags, no FEC flags, Peer URL preserved as-is
        var defArgs = Emcp.Net.StandaloneNetworkHost.BuildEasyTierArgs(new Emcp.Net.EmcpNetworkConfig
        {
            Name = "net1",
            Secret = "sec1",
            PeerUrl = "tcp://public.easytier.top:11010",
            ProxyProtocol = Emcp.Net.EmcpNetworkConfig.ProtocolDefault,
            Fec = false
        });
        Assert.Contains("tcp://public.easytier.top:11010", defArgs);
        Assert.DoesNotContain("--enable-kcp-proxy", defArgs);
        Assert.DoesNotContain("--enable-quic-proxy", defArgs);
        Assert.DoesNotContain("--enable-udp-fec", defArgs);
        Assert.DoesNotContain("--enable-udp-fec-kcp", defArgs);
        Assert.DoesNotContain("--enable-udp-fec-quic", defArgs);

        // 2. QUIC + FEC on -> --enable-quic-proxy + --enable-udp-fec + --enable-udp-fec-quic (Peer URL still tcp://)
        var quicFecArgs = Emcp.Net.StandaloneNetworkHost.BuildEasyTierArgs(new Emcp.Net.EmcpNetworkConfig
        {
            Name = "net1",
            Secret = "sec1",
            PeerUrl = "tcp://public.easytier.top:11010",
            ProxyProtocol = Emcp.Net.EmcpNetworkConfig.ProtocolQuic,
            Fec = true
        });
        Assert.Contains("tcp://public.easytier.top:11010", quicFecArgs);
        Assert.Contains("--enable-quic-proxy", quicFecArgs);
        Assert.DoesNotContain("--enable-kcp-proxy", quicFecArgs);
        Assert.Contains("--enable-udp-fec", quicFecArgs);
        Assert.Contains("--enable-udp-fec-quic", quicFecArgs);
        Assert.DoesNotContain("--enable-udp-fec-kcp", quicFecArgs);

        // 3. KCP + FEC on -> --enable-kcp-proxy + --enable-udp-fec + --enable-udp-fec-kcp
        var kcpFecArgs = Emcp.Net.StandaloneNetworkHost.BuildEasyTierArgs(new Emcp.Net.EmcpNetworkConfig
        {
            Name = "net1",
            Secret = "sec1",
            PeerUrl = "wss://peer.example.com:11012",
            ProxyProtocol = Emcp.Net.EmcpNetworkConfig.ProtocolKcp,
            Fec = true
        });
        Assert.Contains("wss://peer.example.com:11012", kcpFecArgs);
        Assert.Contains("--enable-kcp-proxy", kcpFecArgs);
        Assert.Contains("--enable-udp-fec", kcpFecArgs);
        Assert.Contains("--enable-udp-fec-kcp", kcpFecArgs);
        Assert.DoesNotContain("--enable-udp-fec-quic", kcpFecArgs);

        // 4. Default + FEC on -> only --enable-udp-fec
        var defFecArgs = Emcp.Net.StandaloneNetworkHost.BuildEasyTierArgs(new Emcp.Net.EmcpNetworkConfig
        {
            Name = "net1",
            Secret = "sec1",
            PeerUrl = "udp://1.2.3.4:11010",
            ProxyProtocol = Emcp.Net.EmcpNetworkConfig.ProtocolDefault,
            Fec = true
        });
        Assert.Contains("--enable-udp-fec", defFecArgs);
        Assert.DoesNotContain("--enable-udp-fec-kcp", defFecArgs);
        Assert.DoesNotContain("--enable-udp-fec-quic", defFecArgs);

        // 5. Fallback for older easytier-core (< 2.7.1): includeFec: false strips all FEC flags while keeping QUIC proxy
        var legacyFallback = Emcp.Net.StandaloneNetworkHost.BuildEasyTierArgs(new Emcp.Net.EmcpNetworkConfig
        {
            Name = "net1",
            Secret = "sec1",
            PeerUrl = "tcp://public.easytier.top:11010",
            ProxyProtocol = Emcp.Net.EmcpNetworkConfig.ProtocolQuic,
            Fec = true
        }, includeFec: false);
        Assert.Contains("--enable-quic-proxy", legacyFallback);
        Assert.DoesNotContain("--enable-udp-fec", legacyFallback);
        Assert.DoesNotContain("--enable-udp-fec-quic", legacyFallback);
    }

    [Fact]
    public void EasyTierPeerUrls_DefaultPortsAndWsWss443Fallback_ExpandCorrectly()
    {
        // Bare host -> tcp default 11010
        Assert.Equal(["tcp://public.easytier.top:11010"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("public.easytier.top"));

        // Explicit scheme without port -> EasyTier default ports
        Assert.Equal(["tcp://a.example.com:11010"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("tcp://a.example.com"));
        Assert.Equal(["udp://a.example.com:11010"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("udp://a.example.com"));
        Assert.Equal(["quic://a.example.com:11012"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("quic://a.example.com"));
        Assert.Equal(["wg://a.example.com:11011"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("wg://a.example.com"));
        Assert.Equal(["faketcp://a.example.com:11013"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("faketcp://a.example.com"));

        // ws without port -> default 11011 AND 443 (preserving optional path)
        Assert.Equal(["ws://relay.example.com:11011", "ws://relay.example.com:443"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("ws://relay.example.com"));
        Assert.Equal(["ws://relay.example.com:11011/et", "ws://relay.example.com:443/et"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("ws://relay.example.com/et"));

        // wss without port -> default 11012 AND 443
        Assert.Equal(["wss://relay.example.com:11012", "wss://relay.example.com:443"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("wss://relay.example.com"));

        // Explicit port -> keep as-is without adding 443
        Assert.Equal(["ws://relay.example.com:8080"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("ws://relay.example.com:8080"));
        Assert.Equal(["wss://relay.example.com:8443"],
            Emcp.Net.StandaloneNetworkHost.ExpandPeerUrls("wss://relay.example.com:8443"));

        // BuildEasyTierArgs uses PeerProtocol when PeerUrl has no scheme (e.g. PeerProtocol=ws + PeerUrl="relay.example.com")
        var args = Emcp.Net.StandaloneNetworkHost.BuildEasyTierArgs(new Emcp.Net.EmcpNetworkConfig
        {
            Name = "net1",
            Secret = "sec1",
            PeerProtocol = "ws",
            PeerUrl = "relay.example.com"
        });
        Assert.Contains("ws://relay.example.com:11011", args);
        Assert.Contains("ws://relay.example.com:443", args);
    }

    [Fact]
    public void LinuxCorePrivilege_GrantsSetcapOrFallsBackToSudo_AndErrorsClearlyWhenUnprivileged()
    {
        // Already has cap_net_admin -> launch directly without sudo
        var direct = Emcp.Net.StandaloneNetworkHost.ResolveLinuxCoreLaunch(
            "/home/u/.local/bin/easytier-core", isRoot: false, hasCap: true, () => false, () => false);
        Assert.True(direct.Ok);
        Assert.False(direct.UseSudo);

        // Missing cap, sudo setcap succeeds -> launch directly without sudo
        var granted = Emcp.Net.StandaloneNetworkHost.ResolveLinuxCoreLaunch(
            "/home/u/.local/bin/easytier-core", isRoot: false, hasCap: false, () => true, () => false);
        Assert.True(granted.Ok);
        Assert.False(granted.UseSudo);
        Assert.Contains("cap_net_admin", granted.Message);

        // setcap unavailable, passwordless sudo works -> launch via sudo -n
        var sudoFallback = Emcp.Net.StandaloneNetworkHost.ResolveLinuxCoreLaunch(
            "/home/u/.local/bin/easytier-core", isRoot: false, hasCap: false, () => false, () => true);
        Assert.True(sudoFallback.Ok);
        Assert.True(sudoFallback.UseSudo);

        // Neither cap nor passwordless sudo -> fail immediately with actionable setcap command
        var blocked = Emcp.Net.StandaloneNetworkHost.ResolveLinuxCoreLaunch(
            "/home/u/.local/bin/easytier-core", isRoot: false, hasCap: false, () => false, () => false);
        Assert.False(blocked.Ok);
        Assert.Contains("sudo setcap cap_net_admin,cap_net_raw+ep", blocked.Message);
    }

    [Fact]
    public async Task SavedEasyTierNetworks_PersistAcrossRestart_AndShowInNetworkTab()
    {
        using var tmp = new TempDir("emcp-saved-net");
        var dataDir = Path.Combine(tmp.Path, "data");
        var env = MakeTempEnv(tmp.Path);

        // Save a network with required ConfigName + Hostname + Language preference, verify persistence across restart
        EmcpLang.SetLanguage(null);
        await using (var engine1 = new EmcpEngine(dataDirectory: dataDir, env: env, workingDirectory: tmp.Path, enableNetworkServices: false))
        {
            engine1.SetLanguage("zh");
            Assert.True(EmcpLang.IsZh);

            // Missing ConfigName must be rejected
            var (badOk, _) = await engine1.SaveAndStartNetworkAsync(new Emcp.Net.EmcpNetworkConfig { Name = "Private", Secret = "sec" });
            Assert.False(badOk);

            var cfg = new Emcp.Net.EmcpNetworkConfig
            {
                ConfigName = "Home Lab",
                Name = "Private",
                Secret = "sec",
                Hostname = "MacBookKiller",
                PeerProtocol = "wss",
                PeerUrl = "lan.05s.us"
            };
            var args = Emcp.Net.StandaloneNetworkHost.BuildEasyTierArgs(cfg);
            Assert.Contains("--hostname", args);
            Assert.Contains("MacBookKiller", args);

            await engine1.SaveAndStartNetworkAsync(cfg);
            Assert.Single(engine1.SavedNetworks);
            Assert.Equal("MacBookKiller", engine1.DeviceName);
            Assert.False(engine1.SavedNetworks[0].ManuallyStopped);
        }

        // Simulate restart: clear in-memory language override, new engine restores saved Language, Hostname, and SavedNetworks
        EmcpLang.SetLanguage(null);
        await using var engine2 = new EmcpEngine(dataDirectory: dataDir, env: env, workingDirectory: tmp.Path, enableNetworkServices: false);
        Assert.True(EmcpLang.IsZh);
        Assert.Equal("MacBookKiller", engine2.DeviceName);
        Assert.Single(engine2.SavedNetworks);
        Assert.Equal("Home Lab", engine2.SavedNetworks[0].DisplayName);
        Assert.False(engine2.SavedNetworks[0].ManuallyStopped);

        EmcpLang.SetLanguage("en");
        var tui = new EmcpTui(engine2) { CurrentTab = TuiTab.Settings };
        var netFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("Connect Home Lab (lan.05s.us)", netFrame);

        // RightArrow focuses Network pane (top-right), then DownArrow selects saved network and 'e' opens Edit modal
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false));
        await tui.HandleKeyAsync(new ConsoleKeyInfo('e', ConsoleKey.E, false, false, false));
        var editNetFrame = string.Join("\n", tui.RenderFrame(108, 28).ToPlainLines());
        Assert.Contains("Edit EasyTier Network — Home Lab", editNetFrame);
        Assert.Contains("[ Home Lab", editNetFrame);
        Assert.Contains("[ Private", editNetFrame);
        Assert.Contains("[ MacBookKiller", editNetFrame);
        EmcpLang.SetLanguage(null);

        // Re-exported shell HTTP entries must be filtered out, and ShellAdmin always resets to false on startup
        Assert.True(EmcpEngine.IsReexportedShellEntry("full-shell-access-for-cli-gaming"));
        Assert.False(EmcpEngine.IsReexportedShellEntry("tripo"));
        Assert.False(engine2.ShellAdmin);
    }

    [Fact]
    public async Task DetachedEasyTierCore_SurvivesHostRestart_AndNetworkPaneUsesOneToThreeRatio()
    {
        using var tmp = new TempDir("emcp-detached-core");
        var dataDir = Path.Combine(tmp.Path, "data");
        var cfg = new Emcp.Net.EmcpNetworkConfig
        {
            Id = "home-lab",
            ConfigName = "Home Lab",
            Name = "Private",
            Secret = "sec",
            PeerUrl = "lan.05s.us"
        };

        // Simulate a running detached core record persisted on disk
        await using (var host1 = new Emcp.Net.StandaloneNetworkHost(enableNetworkServices: false, dataDirectory: dataDir))
        {
            host1.SaveDetachedCoreRecord(new Emcp.Net.DetachedCoreRecord
            {
                Id = cfg.Id,
                Pid = 424242,
                UseSudo = false,
                LogPath = Path.Combine(dataDir, "logs", "easytier-home-lab.log"),
                Config = cfg
            });
            host1.SaveDetachedCoreRecord(new Emcp.Net.DetachedCoreRecord
            {
                Id = "dead-net",
                Pid = 999999,
                Config = new Emcp.Net.EmcpNetworkConfig { Id = "dead-net", Name = "Dead" }
            });

            int adopted = host1.AdoptDetachedNetworks(pid => pid == 424242);
            Assert.Equal(1, adopted);
            Assert.True(host1.IsManagedNetworkRunning("home-lab"));
            Assert.False(host1.IsManagedNetworkRunning("dead-net"));
        }

        // After host1 DisposeAsync(), detached core record must still exist on disk (not killed on exit/restart)
        var coreFile = Path.Combine(dataDir, "cores", "home-lab.json");
        Assert.True(File.Exists(coreFile));
        Assert.False(File.Exists(Path.Combine(dataDir, "cores", "dead-net.json")));

        // New host instance adopts the same running PID without reconnecting
        await using (var host2 = new Emcp.Net.StandaloneNetworkHost(enableNetworkServices: false, dataDirectory: dataDir))
        {
            Assert.Equal(1, host2.AdoptDetachedNetworks(pid => pid == 424242));
            Assert.True(host2.IsManagedNetworkRunning("home-lab"));
            var running = host2.GetManagedNetworks();
            Assert.Single(running);
            Assert.Equal(424242, running[0].Pid);
            Assert.True(running[0].Running);
        }

        // Verify Network & System view: 1:3 top:bottom ratio (bodyH=32 -> topH=8, logY=10) and no peer list in Network box
        var env = MakeTempEnv(tmp.Path);
        await using var engine = new EmcpEngine(dataDirectory: dataDir, env: env, workingDirectory: tmp.Path, enableNetworkServices: false);
        EmcpLang.SetLanguage("en");
        var tui = new EmcpTui(engine) { CurrentTab = TuiTab.Settings };
        var lines = tui.RenderFrame(100, 36).ToPlainLines(); // bodyY=2, bodyH=32 => topH=8 => Activity Log header at row 10
        int sysIdx = lines[2].IndexOf("System", StringComparison.Ordinal);
        int netIdx = lines[2].IndexOf("Network", StringComparison.Ordinal);
        Assert.True(sysIdx >= 0 && netIdx > sysIdx, $"Expected System on left and Network on right, got: {lines[2]}");
        Assert.DoesNotContain("peers", lines[2]);
        Assert.Contains("Activity Log", lines[10]);
        EmcpLang.SetLanguage(null);
    }

    [Fact]
    public void OpenCodeAdapter_ReadsLegacyAndWritesV2Servers()
    {
        using var tmp = new TempDir("opencode-v2");
        var env = MakeTempEnv(tmp.Path);
        var ocDir = Path.Combine(env.XdgConfig, "opencode");
        Directory.CreateDirectory(ocDir);
        var cfgPath = Path.Combine(ocDir, "opencode.json");
        File.WriteAllText(cfgPath, """
        {
          "mcp": {
            "legacy-srv": { "type": "remote", "url": "http://127.0.0.1:65010/mcp", "enabled": true },
            "servers": {
              "v2-srv": { "type": "remote", "url": "http://127.0.0.1:65011/mcp" },
              "disabled-srv": { "type": "remote", "url": "http://127.0.0.1:65012/mcp", "disabled": true }
            }
          }
        }
        """);

        var adapter = AppAdapters.CreateAll(env).Single(a => a.Id == "opencode");
        var read1 = adapter.Read();
        Assert.Equal(2, read1.Count);
        Assert.Contains(read1, e => e.Name == "v2-srv" && e.Definition.Url == "http://127.0.0.1:65011/mcp");
        Assert.Contains(read1, e => e.Name == "legacy-srv" && e.Definition.Url == "http://127.0.0.1:65010/mcp");

        // Upsert writes to mcp.servers.<name> and cleans up legacy duplicate
        adapter.Upsert("legacy-srv", McpDefinition.ForUrl("http://127.0.0.1:65020/mcp"));
        var json = File.ReadAllText(cfgPath);
        Assert.Contains("\"servers\"", json);
        Assert.Contains("65020", json);
        var read2 = adapter.Read();
        Assert.Single(read2, e => e.Name == "legacy-srv" && e.Definition.Url == "http://127.0.0.1:65020/mcp");

        // Remove cleans up from mcp.servers
        Assert.True(adapter.Remove("legacy-srv"));
        Assert.DoesNotContain(adapter.Read(), e => e.Name == "legacy-srv");
    }

    [Fact]
    public async Task HotReloadGateways_AssignedStrictlyForNonNativeClisOn65002Plus()
    {
        using var tmp = new TempDir("gateways-extra");
        var env = MakeTempEnv(tmp.Path);
        var dataDir = Path.Combine(tmp.Path, "data");
        Directory.CreateDirectory(Path.Combine(env.Home, ".kimi-code"));
        Directory.CreateDirectory(Path.Combine(env.Home, ".grok"));
        Directory.CreateDirectory(Path.Combine(env.Home, ".dsh"));
        Directory.CreateDirectory(Path.Combine(env.Home, ".minimax"));
        Directory.CreateDirectory(Path.Combine(env.XdgConfig, "opencode"));

        await using var engine = new EmcpEngine(dataDirectory: dataDir, env: env, workingDirectory: tmp.Path, enableNetworkServices: false);
        var summaries = engine.GetAppSummaries().ToDictionary(a => a.Id);

        // Native config hot-reload CLIs MUST NOT have a gateway
        Assert.False(summaries["antigravity"].HasHotReloadGateway);
        Assert.False(summaries["opencode"].HasHotReloadGateway);
        Assert.False(summaries["minimax"].HasHotReloadGateway);
        Assert.False(summaries["deepseek"].HasHotReloadGateway);

        // Non-native CLIs MUST have a hot-reload gateway
        Assert.True(summaries["claude"].HasHotReloadGateway);
        Assert.True(summaries["codex"].HasHotReloadGateway);
        Assert.True(summaries["kimi"].HasHotReloadGateway);
        Assert.True(summaries["grok"].HasHotReloadGateway);

        // Starting gateways allocates strictly in 65002..65535 with no collisions
        Assert.True(engine.EnsureGatewayStarted("kimi"));
        Assert.True(engine.EnsureGatewayStarted("grok"));
        Assert.False(engine.EnsureGatewayStarted("deepseek"));
        Assert.False(engine.EnsureGatewayStarted("opencode"));
        Assert.False(engine.EnsureGatewayStarted("minimax"));

        var gws = engine.GetGatewayInfos().Where(g => g.AppId is "kimi" or "grok").ToList();
        Assert.Equal(2, gws.Count);
        Assert.All(gws, g =>
        {
            Assert.True(g.Listening);
            Assert.True(g.SupportsCompatTools);
            Assert.InRange(g.Port, 65002, 65535);
        });
        Assert.Equal(2, gws.Select(g => g.Port).Distinct().Count());

        // Grok Build uses ~/.cursor/mcp.json (same as Desktop)
        var grokAdapter = AppAdapters.CreateAll(env).Single(a => a.Id == "grok");
        Assert.Equal(Path.Combine(env.Home, ".cursor", "mcp.json"), grokAdapter.ConfigPath);
        grokAdapter.Upsert("probe", McpDefinition.ForUrl("http://127.0.0.1:65020/mcp"));
        Assert.Single(grokAdapter.Read(), e => e.Name == "probe" && e.Definition.Url == "http://127.0.0.1:65020/mcp");
    }
}
