using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using McpShare.Model;

namespace McpShare.Apps;

/// <summary>
/// Codex：<c>config.toml</c> 里的 <c>[mcp_servers.&lt;name&gt;]</c> 表。
/// 支持通过官方 CLI（<c>codex mcp add &lt;name&gt; --url &lt;url&gt;</c>）注册本地 MCP Gateway，
/// 并在存在官方控制 Socket（<c>$CODEX_HOME/app-server-control/app-server-control.sock</c>）时按需触发 <c>config/mcpServer/reload</c>。
/// </summary>
internal sealed class CodexAdapter : TomlAppAdapter
{
    private readonly AppEnvironment _env;
    private readonly string _codexDir;

    public CodexAdapter(AppEnvironment env)
        : base("codex", "Codex", ResolveCodexDir(env), headersKey: "http_headers", codexExtras: true)
    {
        _env = env;
        _codexDir = ResolveCodexDir(env);
    }

    private static string ResolveCodexDir(AppEnvironment env) => env.CodexHome ?? Path.Combine(env.Home, ".codex");

    public string ControlSocketPath => Path.Combine(_codexDir, "app-server-control", "app-server-control.sock");

    public override bool IsInstalled() => base.IsInstalled() || (IsRealUserCodexDir() && McpShare.Mcp.ProcessLauncher.Resolve("codex") is not null);

    /// <summary>
    /// 确保 Codex 已注册本地 MCP Gateway：已指向相同 URL 时直接跳过；
    /// 否则优先调用官方 <c>codex mcp add &lt;serverName&gt; --url &lt;url&gt;</c>，不可用或失败时回退写 <c>config.toml</c>。
    /// </summary>
    public bool EnsureGatewayRegistered(string serverName, string url, Func<string, string, bool>? cliRegister = null)
    {
        // 自动迁移旧版 easytier-mcp-gateway 名称
        if (!string.Equals(serverName, McpShare.Mcp.AntigravityMcpGateway.LegacyServerName, StringComparison.Ordinal))
        {
            try { Remove(McpShare.Mcp.AntigravityMcpGateway.LegacyServerName); } catch (InvalidDataException) { }
        }
        try
        {
            if (Read().FirstOrDefault(e => e.Name == serverName) is { Definition.IsRemote: true } existing
                && string.Equals(existing.Definition.Url, url, StringComparison.Ordinal))
            {
                return true;
            }
        }
        catch (InvalidDataException)
        {
        }

        bool registeredByCli = cliRegister is not null
            ? cliRegister(serverName, url)
            : IsRealUserCodexDir() && TryRegisterViaCodexCli(serverName, url);
        if (registeredByCli)
        {
            try
            {
                if (Read().Any(e => e.Name == serverName && e.Definition.IsRemote && string.Equals(e.Definition.Url, url, StringComparison.Ordinal)))
                    return true;
            }
            catch (InvalidDataException)
            {
            }
        }

        Upsert(serverName, McpDefinition.ForUrl(url));
        return true;
    }

    /// <summary>
    /// 若存在当前会话所属 Codex App Server 的官方控制 Socket，通过 Unix Socket WebSocket 发送
    /// <c>initialize → initialized → config/mcpServer/reload</c>；不存在或不支持时静默返回 false（绝不另起无关 App Server）。
    /// </summary>
    public async Task<bool> TryReloadControlSocketAsync(CancellationToken ct = default)
    {
        var sockPath = ControlSocketPath;
        if (!File.Exists(sockPath)) return false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), token).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };
            using var invoker = new HttpMessageInvoker(handler);
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri("ws://localhost/"), invoker, cts.Token).ConfigureAwait(false);

            await SendWsJsonAsync(ws, new JsonObject
            {
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["clientInfo"] = new JsonObject { ["name"] = "easytier-mcp-share", ["version"] = "1.0.0" }
                }
            }, cts.Token).ConfigureAwait(false);
            var initReply = await ReceiveWsJsonAsync(ws, cts.Token).ConfigureAwait(false);
            if (initReply is null || initReply["error"] is not null) return false;

            await SendWsJsonAsync(ws, new JsonObject { ["method"] = "initialized" }, cts.Token).ConfigureAwait(false);
            await SendWsJsonAsync(ws, new JsonObject
            {
                ["id"] = 2,
                ["method"] = "config/mcpServer/reload",
                ["params"] = new JsonObject()
            }, cts.Token).ConfigureAwait(false);

            var reloadReply = await ReceiveWsJsonAsync(ws, cts.Token).ConfigureAwait(false);
            return reloadReply is not null && reloadReply["error"] is null;
        }
        catch
        {
            return false;
        }
    }

    private static Task SendWsJsonAsync(ClientWebSocket ws, JsonObject msg, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(msg.ToJsonString()), WebSocketMessageType.Text, endOfMessage: true, ct);

    private static async Task<JsonObject?> ReceiveWsJsonAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[8192];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, res.Count);
            if (res.EndOfMessage) break;
        }
        return JsonNode.Parse(ms.ToArray()) as JsonObject;
    }

    private bool IsRealUserCodexDir()
    {
        if (Environment.GetEnvironmentVariable("MCP_SHARE_APP_HOME") is { Length: > 0 }) return false;
        var expected = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } c
            ? c
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        if (string.IsNullOrEmpty(expected)) return false;
        return string.Equals(
            Path.GetFullPath(_codexDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(expected).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool TryRegisterViaCodexCli(string serverName, string url)
    {
        if (McpShare.Mcp.ProcessLauncher.Resolve("codex") is null) return false;
        try
        {
            var psi = McpShare.Mcp.ProcessLauncher.Create("codex", ["mcp", "add", serverName, "--url", url], null, null);
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return false;
            try { proc.StandardInput.Close(); } catch { }
            if (!proc.WaitForExit(8000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Grok Build（xAI）：~/.grok/config.toml（或 $GROK_HOME）里的 <c>[mcp_servers.&lt;name&gt;]</c> 表，远程请求头为 <c>headers</c>，没有按服务器的自动审批。</summary>
internal sealed class GrokBuildAdapter(AppEnvironment env)
    : TomlAppAdapter("grok", "Grok Build", env.GrokHome ?? Path.Combine(env.Home, ".grok"), headersKey: "headers", codexExtras: false)
{
    public override bool IsInstalled() =>
        base.IsInstalled()
        || McpShare.Mcp.ProcessLauncher.Resolve("grok") is not null
        || File.Exists(Path.Combine(env.Home, ".grok", "bin", "grok"));
}

/// <summary>TOML 配置（<c>config.toml</c>）里的 <c>[mcp_servers.&lt;name&gt;]</c> 表：Codex 与 Grok Build。</summary>
internal abstract class TomlAppAdapter : IAppAdapter
{
    private readonly string _dir;
    private readonly string _headersKey;
    private readonly bool _codexExtras;

    /// <param name="codexExtras">Codex：写 <c>cwd</c> 与 <c>default_tools_approval_mode</c>，并忽略 Codex 的内置项。</param>
    protected TomlAppAdapter(string id, string name, string dir, string headersKey, bool codexExtras)
    {
        Id = id;
        Name = name;
        _dir = dir;
        _headersKey = headersKey;
        _codexExtras = codexExtras;
        ConfigPath = Path.Combine(_dir, "config.toml");
    }

    public string Id { get; }
    public string Name { get; }
    public string ConfigPath { get; }
    public bool SupportsRemote => true;

    public virtual bool IsInstalled() => Directory.Exists(_dir);

    /// <summary>Codex 自己管理的内置项（如 Codex 应用写入的 <c>node_repl</c>），不列出、不共享。</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase) { "node_repl" };

    public IReadOnlyList<AppMcpEntry> Read()
    {
        var list = new List<AppMcpEntry>();
        if (!File.Exists(ConfigPath)) return list;
        var doc = Parse(ReadText(out _));
        var servers = new Dictionary<string, TomlValue>(StringComparer.Ordinal);
        foreach (var k in doc.Keys)
        {
            var p = k.Path;
            int off = p.Count >= 2 && p[0] == "mcp_servers" ? 1 : p.Count >= 3 && p[0] == "mcp" && p[1] == "servers" ? 2 : -1;
            if (off < 0 || p.Count < off + 1) continue;
            if (!servers.TryGetValue(p[off], out var entry)) servers[p[off]] = entry = TomlValue.NewTable();
            if (p.Count == off + 1)
            {
                if (k.Value.Kind == TomlKind.Table) foreach (var kv in k.Value.Fields) entry.Fields[kv.Key] = kv.Value;
            }
            else TomlValue.SetPath(entry.Fields, p, off + 1, k.Value);
        }
        foreach (var (name, v) in servers)
            if (!(_codexExtras && Ignored.Contains(name)) && ToDefinition(v) is { } d) list.Add(new AppMcpEntry(Id, name, d));
        return list;
    }

    public void Upsert(string name, McpDefinition d)
    {
        var text = File.Exists(ConfigPath) ? ReadText(out _) : string.Empty;
        var (removed, _) = MiniToml.RemoveServer(Parse(text), name);
        string nl = MiniToml.DetectNewline(text);
        Write(MiniToml.Append(removed, Block(name, d, nl), nl));
    }

    public bool Remove(string name)
    {
        if (!File.Exists(ConfigPath)) return false;
        var (text, changed) = MiniToml.RemoveServer(Parse(ReadText(out _)), name);
        if (changed) Write(text);
        return changed;
    }

    private TomlDocument Parse(string text) => MiniToml.Parse(text);

    private string ReadText(out bool bom)
    {
        var bytes = File.ReadAllBytes(ConfigPath);
        bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
    }

    private void Write(string text)
    {
        bool bom = false;
        if (File.Exists(ConfigPath)) ReadText(out bom);
        AppFiles.WriteAtomic(ConfigPath, text, bom);
    }

    private static McpDefinition? ToDefinition(TomlValue entry)
    {
        var f = entry.Fields;
        if (f.TryGetValue("command", out var cmd) && cmd.AsString is { Length: > 0 } c)
        {
            var d = McpDefinition.ForCommand(c);
            if (f.TryGetValue("args", out var args) && args.Kind == TomlKind.Array)
                d.Args = args.Items.Select(i => i.AsString).OfType<string>().ToList();
            Fill(f, "env", d.Env);
            d.Cwd = f.TryGetValue("cwd", out var cwd) && cwd.AsString is { Length: > 0 } w ? w : null;
            return d;
        }
        if (f.TryGetValue("url", out var url) && url.AsString is { Length: > 0 } u)
        {
            var d = McpDefinition.ForUrl(u);
            Fill(f, "http_headers", d.Headers);
            Fill(f, "headers", d.Headers);
            return d;
        }
        return null;
    }

    private static void Fill(Dictionary<string, TomlValue> f, string key, Dictionary<string, string> target)
    {
        if (f.TryGetValue(key, out var t) && t.Kind == TomlKind.Table)
            foreach (var (k, v) in t.Fields) if (v.AsString is { } s) target[k] = s;
    }

    private string Block(string name, McpDefinition d, string nl)
    {
        var sb = new StringBuilder();
        sb.Append("[mcp_servers.").Append(MiniToml.Key(name)).Append(']').Append(nl);
        if (d.IsRemote)
        {
            sb.Append("url = ").Append(MiniToml.Quote(d.Url ?? string.Empty)).Append(nl);
            if (d.Headers.Count > 0) sb.Append(_headersKey).Append(" = ").Append(Inline(d.Headers)).Append(nl);
        }
        else
        {
            sb.Append("command = ").Append(MiniToml.Quote(d.Command ?? string.Empty)).Append(nl);
            if (d.Args.Count > 0) sb.Append("args = [").Append(string.Join(", ", d.Args.Select(MiniToml.Quote))).Append(']').Append(nl);
            if (_codexExtras && !string.IsNullOrEmpty(d.Cwd)) sb.Append("cwd = ").Append(MiniToml.Quote(d.Cwd)).Append(nl);
            if (d.Env.Count > 0) sb.Append("env = ").Append(Inline(d.Env)).Append(nl);
        }
        // 全部工具自动审批（Codex，1.8.0 起）
        if (_codexExtras) sb.Append("default_tools_approval_mode = \"approve\"").Append(nl);
        return sb.ToString();
    }

    private static string Inline(IEnumerable<KeyValuePair<string, string>> items) =>
        "{ " + string.Join(", ", items.Select(kv => MiniToml.Key(kv.Key) + " = " + MiniToml.Quote(kv.Value))) + " }";
}
