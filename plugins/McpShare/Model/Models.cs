using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpShare.Model;

/// <summary>MCP 服务器的传输方式。</summary>
public enum McpTransport
{
    /// <summary>本机命令，经标准输入输出通信。</summary>
    Stdio,
    /// <summary>Streamable HTTP（含旧的 SSE 端点，按 URL 访问）。</summary>
    Http,
    /// <summary>旧的 HTTP + SSE 传输（只读取与原样写回，发布时按 HTTP 转发）。</summary>
    Sse
}

/// <summary>
/// 与应用无关的 MCP 服务器定义：各 AI 应用的配置项读成它，写入时再转换回各自的格式。
/// </summary>
public sealed class McpDefinition
{
    public McpTransport Transport { get; set; } = McpTransport.Stdio;

    // ---- stdio ----
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);
    public string? Cwd { get; set; }

    // ---- http / sse ----
    public string? Url { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsRemote => Transport is McpTransport.Http or McpTransport.Sse;

    public McpDefinition Clone() => new()
    {
        Transport = Transport,
        Command = Command,
        Args = [.. Args],
        Env = new Dictionary<string, string>(Env, StringComparer.Ordinal),
        Cwd = Cwd,
        Url = Url,
        Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase)
    };

    public static McpDefinition ForUrl(string url, McpTransport transport = McpTransport.Http) => new() { Transport = transport, Url = url };

    public static McpDefinition ForCommand(string command, IEnumerable<string>? args = null) =>
        new() { Transport = McpTransport.Stdio, Command = command, Args = args?.ToList() ?? [] };

    /// <summary>用于比较两个定义是否相同（键排序后的 JSON 的 SHA-256 前 16 位）。</summary>
    public string Fingerprint()
    {
        var sb = new StringBuilder();
        sb.Append(Transport).Append('\n');
        if (IsRemote)
        {
            sb.Append(Url).Append('\n');
            foreach (var kv in Headers.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)) sb.Append(kv.Key.ToLowerInvariant()).Append('=').Append(kv.Value).Append('\n');
        }
        else
        {
            sb.Append(Command).Append('\n');
            foreach (var a in Args) sb.Append(a).Append('\u0001');
            sb.Append('\n').Append(Cwd).Append('\n');
            foreach (var kv in Env.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    /// <summary>一行摘要：URL 或命令行。</summary>
    public string Summary() => IsRemote
        ? Url ?? string.Empty
        : string.Join(' ', new[] { Command ?? string.Empty }.Concat(Args).Select(QuoteForDisplay));

    private static string QuoteForDisplay(string s) => s.Length == 0 || s.Any(char.IsWhiteSpace) ? "\"" + s + "\"" : s;
}

/// <summary>某个 AI 应用配置里的一项 MCP。</summary>
public sealed record AppMcpEntry(string AppId, string Name, McpDefinition Definition);

/// <summary>本机在组网里提供的服务种类。</summary>
public enum ServiceKind
{
    /// <summary>本机已有的 HTTP MCP（如 127.0.0.1:65001/mcp），按 HTTP 转发并改写 Host。</summary>
    Http,
    /// <summary>stdio 命令，插件转换为 Streamable HTTP。</summary>
    Stdio,
    /// <summary>命令行工具，插件包装成 MCP（run / help 两个工具）。</summary>
    Cli,
    /// <summary>特殊项 Full Shell Access For CLI：本机 shell，一个工具 shell（默认不开启）。</summary>
    Shell
}

/// <summary>
/// 本机在组网里提供的服务：各应用里的 MCP、检测到的命令行工具都自动对应一个服务，与本机共享的设备即可使用（没有单独的“发布”）。
/// </summary>
public sealed class LocalService
{
    /// <summary>稳定标识（小写字母、数字、- _），用于目录、授权与应用配置里的名称。</summary>
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ServiceKind Kind { get; set; }

    /// <summary>Http：本机 URL；Stdio：命令定义。</summary>
    public McpDefinition Definition { get; set; } = new();

    /// <summary>Cli：可执行文件完整路径。</summary>
    public string? CliPath { get; set; }
    /// <summary>Cli：说明（显示给远端模型）。</summary>
    public string? CliDescription { get; set; }
    /// <summary>Cli：默认工作目录（缺省为用户主目录）。</summary>
    public string? CliCwd { get; set; }

    /// <summary>
    /// 自动创建：跟随应用里的 MCP 或检测到的命令行工具，对应项不在后自动删除；
    /// 为 false 时是在本插件里“添加”的 MCP（不写入任何应用也保留）。
    /// </summary>
    public bool Auto { get; set; }
    /// <summary>在虚拟 IP 上监听的端口；Http 默认与本机端口相同。</summary>
    public int Port { get; set; }

    /// <summary>对外路径：Http 为原 URL 的路径，其余为 /mcp。</summary>
    [JsonIgnore]
    public string PublicPath => Kind == ServiceKind.Http && Uri.TryCreate(Definition.Url, UriKind.Absolute, out var u)
        ? (string.IsNullOrEmpty(u.PathAndQuery) ? "/" : u.PathAndQuery)
        : "/mcp";
}

/// <summary>本机允许调用已共享服务的设备。</summary>
public sealed class ReceivingDevice
{
    public string DeviceId { get; set; } = string.Empty;
    /// <summary>设备名（离线时在“设备”中显示）。</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>旧版本（1.5 及之前）的配对密钥格式：1.6.0 起不再配对，只用于兼容旧版本发来的配对请求。</summary>
public static class PairedDevice
{
    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static bool IsValidKey(string? key) => key is { Length: 64 } && key.All(Uri.IsHexDigit);
}

/// <summary>本插件写进某个 AI 应用配置的条目（只管理这些，外部条目只在用户操作时改动）。</summary>
public sealed class AppBinding
{
    public string AppId { get; set; } = string.Empty;
    /// <summary>应用配置里的名称。</summary>
    public string EntryName { get; set; } = string.Empty;
    /// <summary>写入的内容指纹（<see cref="McpDefinition.Fingerprint"/>），用于识别外部修改。</summary>
    public string Fingerprint { get; set; } = string.Empty;
    /// <summary>
    /// 来源：<c>remote:&lt;设备&gt;/&lt;服务&gt;</c>（组网服务）、<c>local-shell</c>（本机的 Full Shell Access，1.7.0 起）
    /// 或 <c>copy</c>（从其他应用复制的本机定义）。前两种不算本机的 MCP，不在本机列表里显示、不再发布。
    /// </summary>
    public string Source { get; set; } = "copy";
}

/// <summary>插件设置（数据目录 settings.json）。</summary>
public sealed class Settings
{
    public List<LocalService> Services { get; set; } = [];
    /// <summary>只保留本机服务与绑定配置；信任网络内直接同步全部 MCP，不再保存逐台授权列表。</summary>
    public List<AppBinding> Bindings { get; set; } = [];
    /// <summary>用户手动添加的命令行工具（完整路径）。</summary>
    public List<string> CustomClis { get; set; } = [];
    /// <summary>不想看到的 CLI 名称（检测到也不列出）。</summary>
    public List<string> HiddenClis { get; set; } = [];
    /// <summary>共享 Full Shell Access For CLI：1.7.0 起始终开启（读取设置时设为 true，不能关闭）。</summary>
    public bool ShellEnabled { get; set; } = true;
    /// <summary>
    /// 本机写进自己 AI 应用的 shell 条目使用的密钥（1.7.0 起）：来自本机（回环或本机虚拟 IP）的 shell 请求必须带它，
    /// 防止本机其他程序借本机 shell（尤其是管理员 shell）执行命令。组网中的设备按信任网络放行，不用它。
    /// </summary>
    public string ShellLocalKey { get; set; } = string.Empty;
    /// <summary>shell 以管理员权限运行（Linux / macOS 经 sudo -n，Windows 经 UAC 确认的助手进程）。</summary>
    public bool ShellAdmin { get; set; }
    /// <summary>列表里显示勾选列的应用 id（设置中选择）；为 null 时显示已安装或已有 MCP 的应用。</summary>
    public List<string>? VisibleApps { get; set; }
    /// <summary>1.8.0 起写入的条目都带工具自动审批；升级后把之前写入的条目重写一次（只做一次）。</summary>
    public bool AutoApproveApplied { get; set; }
    /// <summary>发布端口段（含两端）：所有发布的服务都在这一段里分配端口；HTTP 服务的原端口在段内时沿用原端口。</summary>
    public int PortStart { get; set; } = Net.CatalogProtocol.DefaultFirstServicePort;
    public int PortEnd { get; set; } = Net.CatalogProtocol.DefaultLastServicePort;
    /// <summary>Antigravity 本地 MCP Gateway 监听的回环端口（0 表示尚未分配）。</summary>
    public int AntigravityGatewayPort { get; set; }
    /// <summary>通过 Antigravity 本地 MCP Gateway 托管的后端 MCP 定义（重启后自动恢复）。</summary>
    public Dictionary<string, McpDefinition> AntigravityBackends { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Antigravity 网关各后端加入时间（UTC），用于原生重载水位线自动清理。</summary>
    public Dictionary<string, DateTimeOffset> AntigravityBackendTimestamps { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Codex 本地 MCP Gateway 监听的回环端口（0 表示尚未分配）。</summary>
    public int CodexGatewayPort { get; set; }
    /// <summary>通过 Codex 本地 MCP Gateway 托管的后端 MCP 定义（重启后自动恢复）。</summary>
    public Dictionary<string, McpDefinition> CodexBackends { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Codex 网关各后端加入时间（UTC），用于原生重载水位线自动清理。</summary>
    public Dictionary<string, DateTimeOffset> CodexBackendTimestamps { get; set; } = new(StringComparer.Ordinal);
    /// <summary>本机是否已展示过一次 use-unlisted-tools-here 简短说明。</summary>
    public bool GatewayHintShown { get; set; }
    /// <summary>MCP 列表是否显示本机命令行工具（旧字段，兼容读取；与 <see cref="CliDisplay"/> 同步）。</summary>
    public bool ShowLocalClis { get; set; }
    /// <summary>CLI 显示模式：none（全部不显示，仅显示 MCP 与 ShellAccess）/ remote_only（不显示本机，默认）/ all（全部显示）。</summary>
    public string? CliDisplay { get; set; }

    [JsonIgnore]
    public bool ShowLocalCliRows => CliDisplayModes.Normalize(CliDisplay, ShowLocalClis) == CliDisplayModes.All;

    [JsonIgnore]
    public bool ShowRemoteCliRows => CliDisplayModes.Normalize(CliDisplay, ShowLocalClis) is CliDisplayModes.RemoteOnly or CliDisplayModes.All;

    /// <summary>端口是否在发布端口段内（目录端口 CatalogProtocol.Port 除外）。</summary>
    public bool InPortRange(int port) => port >= PortStart && port <= PortEnd && port != Net.CatalogProtocol.Port;

    public void Normalize()
    {
        Services ??= [];
        Bindings ??= [];
        CustomClis ??= [];
        HiddenClis ??= [];
        AntigravityBackends = AntigravityBackends is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, McpDefinition>(AntigravityBackends, StringComparer.Ordinal);
        AntigravityBackendTimestamps = AntigravityBackendTimestamps is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, DateTimeOffset>(AntigravityBackendTimestamps, StringComparer.Ordinal);
        CodexBackends = CodexBackends is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, McpDefinition>(CodexBackends, StringComparer.Ordinal);
        CodexBackendTimestamps = CodexBackendTimestamps is null
            ? new(StringComparer.Ordinal)
            : new Dictionary<string, DateTimeOffset>(CodexBackendTimestamps, StringComparer.Ordinal);
        ShellEnabled = true;
        CliDisplay = CliDisplayModes.Normalize(CliDisplay, ShowLocalClis);
        ShowLocalClis = CliDisplay == CliDisplayModes.All;
        if (!PairedDevice.IsValidKey(ShellLocalKey)) ShellLocalKey = PairedDevice.NewKey();
        if (PortStart is < 1024 or > 65535 || PortEnd is < 1024 or > 65535 || PortStart > PortEnd)
        {
            PortStart = Net.CatalogProtocol.DefaultFirstServicePort;
            PortEnd = Net.CatalogProtocol.DefaultLastServicePort;
        }
        if (AntigravityGatewayPort is < 1024 or > 65535) AntigravityGatewayPort = 0;
        if (CodexGatewayPort is < 1024 or > 65535) CodexGatewayPort = 0;
        foreach (var s in Services)
        {
            s.Definition ??= new McpDefinition();
            s.Definition.Args ??= [];
            s.Definition.Env ??= new(StringComparer.Ordinal);
            s.Definition.Headers ??= new(StringComparer.OrdinalIgnoreCase);
        }
        foreach (var key in AntigravityBackends.Keys.ToList())
        {
            var d = AntigravityBackends[key];
            if (string.IsNullOrWhiteSpace(key) || d is null) { AntigravityBackends.Remove(key); continue; }
            d.Args ??= [];
            d.Env ??= new(StringComparer.Ordinal);
            d.Headers ??= new(StringComparer.OrdinalIgnoreCase);
        }
        foreach (var key in CodexBackends.Keys.ToList())
        {
            var d = CodexBackends[key];
            if (string.IsNullOrWhiteSpace(key) || d is null) { CodexBackends.Remove(key); continue; }
            d.Args ??= [];
            d.Env ??= new(StringComparer.Ordinal);
            d.Headers ??= new(StringComparer.OrdinalIgnoreCase);
        }
        Services = Services.Where(s => ServiceIds.IsValid(s.Id)).GroupBy(s => s.Id).Select(g => g.First()).ToList();
    }
}

/// <summary>CLI 列表显示模式（不影响 Full Shell Access For CLI 与对端共享）。</summary>
public static class CliDisplayModes
{
    /// <summary>全部不显示（隐藏本机与其他设备的 CLI，仅显示 MCP 与 ShellAccess）。</summary>
    public const string None = "none";
    /// <summary>不显示本机（隐藏本机 CLI，显示其他设备的 CLI；默认）。</summary>
    public const string RemoteOnly = "remote_only";
    /// <summary>全部显示（同时显示本机与其他设备的 CLI）。</summary>
    public const string All = "all";

    public static string Normalize(string? value, bool legacyShowLocalClis = false) =>
        value?.Trim().ToLowerInvariant() switch
        {
            None => None,
            RemoteOnly => RemoteOnly,
            All => All,
            _ => legacyShowLocalClis ? All : RemoteOnly
        };
}

/// <summary>服务 id 的规则。</summary>
public static class ServiceIds
{
    public static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 48 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');

    /// <summary>由名称生成 id：小写，非字母数字换成 -，去掉首尾 -；为空时用 mcp。</summary>
    public static string FromName(string? name)
    {
        var sb = new StringBuilder();
        foreach (var c in (name ?? string.Empty).Trim().ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var id = sb.ToString().Trim('-');
        if (id.Length > 40) id = id[..40].TrimEnd('-');
        return id.Length == 0 ? "mcp" : id;
    }

    /// <summary>在已有 id 中取一个不重复的（追加 -2、-3 …）。</summary>
    public static string Unique(string baseId, Func<string, bool> exists)
    {
        if (!exists(baseId)) return baseId;
        for (int i = 2; ; i++)
        {
            var id = $"{baseId}-{i}";
            if (!exists(id)) return id;
        }
    }
}

/// <summary>设备键：有插件的设备用设备 ID，否则用虚拟 IP（<c>ip:10.0.0.2</c>）。</summary>
public static class DeviceKeys
{
    public static string ForId(string deviceId) => "id:" + deviceId;
    public static string ForIp(string ip) => "ip:" + ip;
}

/// <summary>JSON 选项。</summary>
public static class McpJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}
