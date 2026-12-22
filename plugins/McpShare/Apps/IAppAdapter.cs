using McpShare.Model;

namespace McpShare.Apps;

/// <summary>
/// 一个 AI 应用的 MCP 配置读写。只改 MCP 所在的那个键里指定名称的条目，文件里的其他内容（其他键、其他条目、未知字段）原样保留。
/// </summary>
public interface IAppAdapter
{
    /// <summary>稳定标识，如 <c>claude</c>、<c>codex</c>。</summary>
    string Id { get; }

    /// <summary>显示名称，如 <c>Claude Code</c>。</summary>
    string Name { get; }

    /// <summary>配置文件完整路径。</summary>
    string ConfigPath { get; }

    /// <summary>能否直接写 HTTP（url）条目；不能时由调用方改写成本插件的 stdio 客户端桥。</summary>
    bool SupportsRemote { get; }

    /// <summary>应用看起来已安装：配置文件或其所在的应用目录存在。</summary>
    bool IsInstalled();

    /// <summary>读取全部 MCP 条目。文件不存在时返回空；内容无法解析时抛出 <see cref="InvalidDataException"/>（消息给用户看）。</summary>
    IReadOnlyList<AppMcpEntry> Read();

    /// <summary>
    /// 写入（新增或整体替换）名为 <paramref name="name"/> 的条目。文件或目录不存在时创建；本次运行第一次改写已有文件前在旁边留一份 <c>.etbak</c> 备份。
    /// 远程定义而 <see cref="SupportsRemote"/> 为 false 时抛出 <see cref="NotSupportedException"/>。
    /// 1.8.0 起同时设置该条目的工具自动审批（应用支持时）：Codex <c>default_tools_approval_mode = "approve"</c>，
    /// Gemini CLI <c>trust: true</c>，Claude Code 在 <c>~/.claude/settings.json</c> 的 <c>permissions.allow</c> 加 <c>mcp__&lt;名称&gt;</c>。
    /// </summary>
    void Upsert(string name, McpDefinition definition);

    /// <summary>删除名为 <paramref name="name"/> 的条目；不存在时返回 false。</summary>
    bool Remove(string name);
}

/// <summary>各应用配置所在的目录（测试时指向临时目录）。</summary>
public sealed record AppEnvironment(string Home, string AppData, string XdgConfig, string? CodexHome,
    string? GrokHome = null, string? KimiCodeHome = null, string? MiniMaxDataDir = null, string? DshHome = null)
{
    /// <summary>当前用户的真实目录：Windows AppData 为 %APPDATA%，macOS 为 ~/Library/Application Support，Linux 为 $XDG_CONFIG_HOME 或 ~/.config；XdgConfig 在所有系统上为 $XDG_CONFIG_HOME 或 ~/.config。</summary>
    public static AppEnvironment Current()
    {
        // 调试 / 端到端测试：把所有应用配置放到指定目录下，不碰真实配置
        if (Environment.GetEnvironmentVariable("MCP_SHARE_APP_HOME") is { Length: > 0 } root)
        {
            return new AppEnvironment(root, Path.Combine(root, "AppData"), Path.Combine(root, ".config"), null);
        }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".config");
        string appData = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Application Support")
            : xdg;
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        return new AppEnvironment(home, appData, xdg, Env("CODEX_HOME"), Env("GROK_HOME"), Env("KIMI_CODE_HOME"), Env("MINIMAX_DATA_DIR"), Env("DSH_HOME"));
    }
}
