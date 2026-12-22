using System.Text.Json.Nodes;
using McpShare.Apps;
using McpShare.Mcp;
using McpShare.Model;

namespace Emcp.Apps;

/// <summary>
/// CLI/TUI 环境下扩展的 AI 应用适配器：
/// 复用 McpShare 全部适配器，并补充 Gemini CLI（~/.gemini/settings.json）与 Claude Code CLI 热加载网关注册辅助。
/// </summary>
public static class CliAppAdapters
{
    public static IReadOnlyList<IAppAdapter> CreateAll(AppEnvironment env)
    {
        var list = new List<IAppAdapter>(AppAdapters.CreateAll(env));
        list.Add(new GeminiCliAdapter(env));
        return list;
    }

    /// <summary>
    /// 读取当前工作目录下的项目级 <c>.mcp.json</c>（Claude Code / 通用 CLI 项目配置，只读展示）。
    /// </summary>
    public static IReadOnlyList<AppMcpEntry> ReadProjectMcpJson(string? directory = null)
    {
        var dir = string.IsNullOrWhiteSpace(directory) ? Environment.CurrentDirectory : directory;
        var path = Path.Combine(dir, ".mcp.json");
        if (!File.Exists(path)) return [];
        try
        {
            var adapter = new ProjectMcpJsonAdapter(path);
            return adapter.Read();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 确保 Claude Code CLI 已注册本地热加载网关 <c>use-unlisted-tools-here</c>：
    /// 优先尝试 <c>claude mcp add --transport http --scope user</c>，不可用时原子写入 <c>~/.claude.json</c>
    /// 并由 <see cref="ClaudeCodeAdapter"/> 自动在 <c>~/.claude/settings.json</c> 写入 <c>mcp__use-unlisted-tools-here</c> 放行规则。
    /// </summary>
    public static bool EnsureClaudeGatewayRegistered(
        IAppAdapter claudeAdapter,
        AppEnvironment env,
        string serverName,
        string url,
        Func<string, string, bool>? cliRegister = null)
    {
        if (!string.Equals(serverName, AntigravityMcpGateway.LegacyServerName, StringComparison.Ordinal))
        {
            try { claudeAdapter.Remove(AntigravityMcpGateway.LegacyServerName); } catch (InvalidDataException) { }
        }

        try
        {
            if (claudeAdapter.Read().FirstOrDefault(e => e.Name == serverName) is { Definition.IsRemote: true } existing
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
            : IsRealUserHome(env) && TryRegisterViaClaudeCli(serverName, url);

        if (registeredByCli)
        {
            try
            {
                if (claudeAdapter.Read().Any(e => e.Name == serverName && e.Definition.IsRemote && string.Equals(e.Definition.Url, url, StringComparison.Ordinal)))
                {
                    // 确保 permissions.allow 也已写入
                    claudeAdapter.Upsert(serverName, McpDefinition.ForUrl(url));
                    return true;
                }
            }
            catch (InvalidDataException)
            {
            }
        }

        claudeAdapter.Upsert(serverName, McpDefinition.ForUrl(url));
        return true;
    }

    private static bool IsRealUserHome(AppEnvironment env)
    {
        if (Environment.GetEnvironmentVariable("MCP_SHARE_APP_HOME") is { Length: > 0 }) return false;
        if (Environment.GetEnvironmentVariable("EMCP_APP_HOME") is { Length: > 0 }) return false;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile)) return false;
        return string.Equals(
            Path.GetFullPath(env.Home).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(profile).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool TryRegisterViaClaudeCli(string serverName, string url)
    {
        if (ProcessLauncher.Resolve("claude") is null) return false;
        try
        {
            var psi = ProcessLauncher.Create("claude", ["mcp", "add", "--transport", "http", "--scope", "user", serverName, url], null, null);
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

    private sealed class ProjectMcpJsonAdapter(string path)
        : JsonAppAdapter("project-mcp", "Project .mcp.json", path, "mcpServers")
    {
        protected override McpDefinition? Parse(JsonObject o)
        {
            var type = Str(o, "type");
            if (type is "http" or "sse" || Str(o, "command") is null)
                return ParseRemote(o, "url", type == "sse" ? McpTransport.Sse : McpTransport.Http);
            return ParseStdio(o);
        }

        protected override JsonObject Build(McpDefinition d) => new();
    }
}

/// <summary>
/// Gemini CLI（<c>gemini</c>）：用户配置位于 <c>~/.gemini/settings.json</c> 的 <c>mcpServers</c>，
/// 支持 stdio 与 Streamable HTTP（<c>httpUrl</c> / <c>url</c>），并写入 <c>trust: true</c> 自动审批。
/// </summary>
public sealed class GeminiCliAdapter(AppEnvironment env)
    : JsonAppAdapter("gemini", "Gemini CLI", Path.Combine(env.Home, ".gemini", "settings.json"), "mcpServers")
{
    public override bool IsInstalled() =>
        File.Exists(ConfigPath) || ProcessLauncher.Resolve("gemini") is not null;

    protected override McpDefinition? Parse(JsonObject o) =>
        ParseStdio(o)
        ?? ParseRemote(o, "httpUrl", McpTransport.Http)
        ?? ParseRemote(o, "url", McpTransport.Sse);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote)
        {
            PutRemote(o, d, d.Transport == McpTransport.Sse ? "url" : "httpUrl");
        }
        else
        {
            PutStdio(o, d, true);
        }
        o["trust"] = true;
        return o;
    }
}
