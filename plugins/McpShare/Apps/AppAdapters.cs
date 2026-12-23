using System.Text.Json.Nodes;
using McpShare.Model;

namespace McpShare.Apps;

/// <summary>所有受支持的 AI 应用适配器。</summary>
public static class AppAdapters
{
    public static IReadOnlyList<IAppAdapter> CreateAll(AppEnvironment env) =>
    [
        new ClaudeCodeAdapter(env),
        new CodexAdapter(env),
        new KimiCodeAdapter(env),
        new MiniMaxCodeAdapter(env),
        new GrokBuildAdapter(env),
        new AntigravityAdapter(env),
        new OpenCodeAdapter(env),
        new DeepSeekHarnessAdapter(env)
    ];
}

internal sealed class ClaudeCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("claude", "Claude Code", Path.Combine(env.Home, ".claude.json"), "mcpServers")
{
    public override bool IsInstalled() => File.Exists(ConfigPath) || Directory.Exists(Path.Combine(env.Home, ".claude"));

    /// <summary>Claude Code 的用户设置：工具自动审批写在这里（<c>permissions.allow</c>）。</summary>
    internal string SettingsPath => Path.Combine(env.Home, ".claude", "settings.json");

    /// <summary>该服务器全部工具的允许规则。</summary>
    internal static string AllowRule(string name) => "mcp__" + name;

    // 设置文件读写失败（格式不对、被占用）不影响 MCP 条目本身的写入
    protected override void AfterUpsert(string name) { try { EditAllowList(name, add: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { } }

    protected override void AfterRemove(string name) { try { EditAllowList(name, add: false); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { } }

    /// <summary>在 <c>permissions.allow</c> 里加入 / 删除 <c>mcp__&lt;名称&gt;</c>，文件里的其他内容原样保留。</summary>
    private void EditAllowList(string name, bool add)
    {
        string rule = AllowRule(name);
        JsonObject root;
        if (File.Exists(SettingsPath))
        {
            var text = File.ReadAllText(SettingsPath);
            if (string.IsNullOrWhiteSpace(text)) root = new JsonObject();
            else if (JsonNode.Parse(text, null, ReadOptionsShared) is JsonObject o) root = o;
            else return; // 不是对象：不动用户的文件
        }
        else
        {
            if (!add) return;
            root = new JsonObject();
        }
        if (root["permissions"] is not JsonObject perms)
        {
            if (!add || root["permissions"] is not null) return;
            root["permissions"] = perms = new JsonObject();
        }
        if (perms["allow"] is not JsonArray allow)
        {
            if (!add || perms["allow"] is not null) return;
            perms["allow"] = allow = new JsonArray();
        }
        var existing = allow.Where(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s == rule).ToList();
        if (add)
        {
            if (existing.Count > 0) return;
            allow.Add(rule);
        }
        else
        {
            if (existing.Count == 0) return;
            foreach (var n in existing) allow.Remove(n);
        }
        AppFiles.WriteAtomic(SettingsPath, root.ToJsonString(WriteOptions) + "\n");
    }

    protected override McpDefinition? Parse(JsonObject o)
    {
        var type = Str(o, "type");
        if (type is "http" or "sse" || Str(o, "command") is null)
            return ParseRemote(o, "url", type == "sse" ? McpTransport.Sse : McpTransport.Http);
        return ParseStdio(o);
    }

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject { ["type"] = d.Transport switch { McpTransport.Stdio => "stdio", McpTransport.Sse => "sse", _ => "http" } };
        if (d.IsRemote) PutRemote(o, d, "url"); else PutStdio(o, d, false);
        return o;
    }
}

/// <summary>
/// Grok Build（xAI，原 Cursor）：桌面端与 CLI 均读取 ~/.cursor/mcp.json（<c>mcpServers</c> 对象，远程用 <c>url</c> 与 <c>headers</c>）。
/// </summary>
internal sealed class GrokBuildAdapter(AppEnvironment env)
    : JsonAppAdapter("grok", "Grok Build", Path.Combine(env.Home, ".cursor", "mcp.json"), "mcpServers")
{
    private readonly AppEnvironment _env = env;

    public override bool IsInstalled() =>
        File.Exists(ConfigPath)
        || Directory.Exists(Path.Combine(_env.Home, ".cursor"))
        || Directory.Exists(_env.GrokHome ?? Path.Combine(_env.Home, ".grok"))
        || McpShare.Mcp.ProcessLauncher.Resolve("grok") is not null
        || File.Exists(Path.Combine(_env.Home, ".grok", "bin", "grok"));

    protected override McpDefinition? Parse(JsonObject o)
    {
        if (Str(o, "url") is not null)
            return ParseRemote(o, "url", Str(o, "type") == "sse" ? McpTransport.Sse : McpTransport.Http);
        return ParseStdio(o);
    }

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote) PutRemote(o, d, "url"); else PutStdio(o, d, false);
        return o;
    }
}

/// <summary>
/// Google Antigravity：2.0 起全局配置位于 ~/.gemini/config/mcp_config.json（远程服务用 url）；
/// 仅存在旧版 ~/.gemini/antigravity 目录时兼容旧路径与 serverUrl。
/// 支持通过官方 CLI（<c>agy mcp add --type http</c>）注册本地 MCP Gateway，不可用时回退直接写配置文件。
/// </summary>
internal sealed class AntigravityAdapter(AppEnvironment env)
    : JsonAppAdapter("antigravity", "Antigravity", ResolveConfigPath(env), "mcpServers")
{
    private readonly AppEnvironment _env = env;
    private readonly bool _legacy = IsLegacyOnly(env);

    public bool IsLegacy => _legacy;

    private static bool IsLegacyOnly(AppEnvironment env)
    {
        var v2Dir = Path.Combine(env.Home, ".gemini", "config");
        var legacyDir = Path.Combine(env.Home, ".gemini", "antigravity");
        return !Directory.Exists(v2Dir) && Directory.Exists(legacyDir);
    }

    private static string ResolveConfigPath(AppEnvironment env) => IsLegacyOnly(env)
        ? Path.Combine(env.Home, ".gemini", "antigravity", "mcp_config.json")
        : Path.Combine(env.Home, ".gemini", "config", "mcp_config.json");

    public override bool IsInstalled() => base.IsInstalled() || (IsRealUserHome(_env) && McpShare.Mcp.ProcessLauncher.Resolve("agy") is not null);

    /// <summary>
    /// 确保 Antigravity 已注册本地 MCP Gateway：已指向相同 URL 时直接跳过；
    /// 否则优先调用官方 <c>agy mcp add --type http &lt;serverName&gt; &lt;url&gt;</c>，失败或不可用时回退写 <see cref="JsonAppAdapter.ConfigPath"/>。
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
            // 配置文件损坏时继续尝试注册或让后续 Upsert 抛出可读错误
        }

        if (!_legacy)
        {
            bool registeredByCli = cliRegister is not null
                ? cliRegister(serverName, url)
                : IsRealUserHome(_env) && TryRegisterViaAgyCli(serverName, url);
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
        }

        Upsert(serverName, McpDefinition.ForUrl(url));
        return true;
    }

    private static bool IsRealUserHome(AppEnvironment env)
    {
        if (Environment.GetEnvironmentVariable("MCP_SHARE_APP_HOME") is { Length: > 0 }) return false;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile)) return false;
        return string.Equals(
            Path.GetFullPath(env.Home).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(profile).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool TryRegisterViaAgyCli(string serverName, string url)
    {
        if (McpShare.Mcp.ProcessLauncher.Resolve("agy") is null) return false;
        try
        {
            var psi = McpShare.Mcp.ProcessLauncher.Create("agy", ["mcp", "add", "--type", "http", serverName, url], null, null);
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

    protected override McpDefinition? Parse(JsonObject o) =>
        ParseStdio(o) ?? ParseRemote(o, "url", McpTransport.Http) ?? ParseRemote(o, "serverUrl", McpTransport.Http) ?? ParseRemote(o, "httpUrl", McpTransport.Http);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote) PutRemote(o, d, _legacy ? "serverUrl" : "url"); else PutStdio(o, d, false);
        return o;
    }
}

/// <summary>Kimi Code（Moonshot AI）：~/.kimi-code/mcp.json（或 $KIMI_CODE_HOME），远程服务按 url 识别，SSE 另写 transport: "sse"。</summary>
internal sealed class KimiCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("kimi", "Kimi Code", Path.Combine(env.KimiCodeHome ?? Path.Combine(env.Home, ".kimi-code"), "mcp.json"), "mcpServers")
{
    public override bool IsInstalled() =>
        base.IsInstalled()
        || McpShare.Mcp.ProcessLauncher.Resolve("kimi") is not null
        || File.Exists(Path.Combine(env.Home, ".kimi-code", "bin", "kimi"));

    protected override McpDefinition? Parse(JsonObject o) =>
        ParseStdio(o) ?? ParseRemote(o, "url", Str(o, "transport") == "sse" ? McpTransport.Sse : McpTransport.Http);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote)
        {
            if (d.Transport == McpTransport.Sse) o["transport"] = "sse";
            PutRemote(o, d, "url");
        }
        else PutStdio(o, d, true);
        return o;
    }
}

/// <summary>MiniMax Code：数据目录（~/.minimax 或 $MINIMAX_DATA_DIR）里的 mcp.json，type 为 stdio / streamable-http / sse。</summary>
internal sealed class MiniMaxCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("minimax", "MiniMax Code", Path.Combine(env.MiniMaxDataDir ?? Path.Combine(env.Home, ".minimax"), "mcp.json"), "mcpServers")
{
    public override bool IsInstalled() =>
        base.IsInstalled()
        || McpShare.Mcp.ProcessLauncher.Resolve("mcode") is not null
        || File.Exists(Path.Combine(env.Home, ".minimax-code", "bin", "mcode"));

    protected override McpDefinition? Parse(JsonObject o)
    {
        var type = Str(o, "type");
        if (type is "http" or "streamable-http" or "sse" || Str(o, "command") is null)
            return ParseRemote(o, "url", type == "sse" ? McpTransport.Sse : McpTransport.Http);
        return ParseStdio(o);
    }

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject { ["type"] = d.Transport switch { McpTransport.Stdio => "stdio", McpTransport.Sse => "sse", _ => "streamable-http" } };
        if (d.IsRemote) PutRemote(o, d, "url"); else PutStdio(o, d, false);
        o["enabled"] = true;
        return o;
    }
}

/// <summary>
/// OpenCode：v2 起全局配置 ~/.config/opencode/opencode.json 使用 mcp.servers.&lt;name&gt;，
/// 同时兼容读取旧版顶层 mcp.&lt;name&gt;；OpenCode v2 原生监听 opencode.json 热加载，无需网关。
/// </summary>
internal sealed class OpenCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("opencode", "OpenCode", Path.Combine(env.XdgConfig, "opencode", "opencode.json"), "mcp")
{
    private readonly AppEnvironment _env = env;

    public override bool IsInstalled() =>
        base.IsInstalled()
        || McpShare.Mcp.ProcessLauncher.Resolve("opencode") is not null
        || File.Exists(Path.Combine(_env.Home, ".opencode", "bin", "opencode"));

    public override IReadOnlyList<AppMcpEntry> Read()
    {
        var list = new List<AppMcpEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (Load() is not { } root || root["mcp"] is not JsonObject mcp) return list;

        if (mcp["servers"] is JsonObject servers)
        {
            foreach (var (name, node) in servers)
            {
                if (node is JsonObject o && !IsDisabled(o) && Parse(o) is { } def && seen.Add(name))
                    list.Add(new AppMcpEntry(Id, name, def));
            }
        }
        foreach (var (name, node) in mcp)
        {
            if (name == "servers") continue;
            if (node is JsonObject o && !IsDisabled(o) && Parse(o) is { } def && seen.Add(name))
                list.Add(new AppMcpEntry(Id, name, def));
        }
        return list;
    }

    public override void Upsert(string name, McpDefinition definition)
    {
        var root = Load() ?? new JsonObject();
        JsonObject mcp;
        if (root["mcp"] is JsonObject existingMcp) mcp = existingMcp;
        else if (root["mcp"] is null) { mcp = new JsonObject(); root["mcp"] = mcp; }
        else throw new InvalidDataException($"\"mcp\" in the {Name} config file is not an object: {ConfigPath}");

        JsonObject servers;
        if (mcp["servers"] is JsonObject existingServers) servers = existingServers;
        else if (mcp["servers"] is null) { servers = new JsonObject(); mcp["servers"] = servers; }
        else throw new InvalidDataException($"\"mcp.servers\" in the {Name} config file is not an object: {ConfigPath}");

        servers[name] = Build(definition);
        if (name != "servers") mcp.Remove(name);
        Save(root);
        AfterUpsert(name);
    }

    public override bool Remove(string name)
    {
        if (Load() is not { } root || root["mcp"] is not JsonObject mcp) return false;
        bool removed = false;
        if (mcp["servers"] is JsonObject servers) removed |= servers.Remove(name);
        if (name != "servers") removed |= mcp.Remove(name);
        if (!removed) return false;
        Save(root);
        AfterRemove(name);
        return true;
    }

    private static bool IsDisabled(JsonObject o) =>
        (o["disabled"] is JsonValue dv && dv.TryGetValue<bool>(out var dis) && dis)
        || (o["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var en) && !en);

    protected override McpDefinition? Parse(JsonObject o)
    {
        if (Str(o, "type") == "remote" || (o["command"] is null && Str(o, "url") is not null))
            return ParseRemote(o, "url", McpTransport.Http);
        var cmd = o["command"] is JsonArray ? Strs(o, "command") : Str(o, "command") is { } s ? [s] : [];
        if (cmd.Count == 0 || cmd[0].Length == 0) return null;
        var d = McpDefinition.ForCommand(cmd[0], cmd.Skip(1));
        FillMap(o, "environment", d.Env);
        return d;
    }

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote)
        {
            o["type"] = "remote";
            PutRemote(o, d, "url");
        }
        else
        {
            o["type"] = "local";
            o["command"] = ToArray(new[] { d.Command ?? string.Empty }.Concat(d.Args));
            if (d.Env.Count > 0) o["environment"] = ToObject(d.Env);
        }
        return o;
    }
}
