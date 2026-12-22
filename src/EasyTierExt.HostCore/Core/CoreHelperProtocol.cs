using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EasyTierExt.Contracts.Ipc;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 主程序（界面，监听 Unix Domain Socket）与特权助手（root，连接）之间的 JSON-RPC 约定。
/// 双方是同一个可执行文件，协议只在本程序内部使用。
/// </summary>
public static class CoreHelperProtocol
{
    /// <summary>助手 → 主程序（请求）：出示令牌，主程序以恒定时间比较校验。</summary>
    public const string HelperHello = "helper.hello";

    /// <summary>主程序 → 助手（请求）：结束全部核心后退出。</summary>
    public const string HelperShutdown = "helper.shutdown";

    /// <summary>主程序 → 助手（请求）：启动核心，返回 PID。</summary>
    public const string CoreStart = "core.start";

    /// <summary>主程序 → 助手（请求）：结束本助手启动的核心进程树。</summary>
    public const string CoreStop = "core.stop";

    /// <summary>
    /// 主程序 → 助手（请求）：按 PID + 启动时间结束一个 easytier-core（之前的助手 / 主程序启动、已分离运行的核心）。
    /// 助手确认目标确实是核心程序且启动时间相符才结束，见 <see cref="CoreHelperValidation.ValidateKillTarget"/>。
    /// </summary>
    public const string CoreKill = "core.kill";

    /// <summary>主程序 → 常驻守护进程（请求）：握手，应答里带守护进程版本（见 <see cref="DaemonHelloResult"/>）。</summary>
    public const string DaemonHello = "daemon.hello";

    /// <summary>助手 → 主程序（通知）：核心输出的一行。</summary>
    public const string CoreOutput = "core.output";

    /// <summary>助手 → 主程序（通知）：核心已退出。</summary>
    public const string CoreExited = "core.exited";

    public const string SocketArg = "--socket";
    public const string TokenFileArg = "--token-file";
    public const string ParentPidArg = "--parent-pid";
    public const string DataRootArg = "--data-root";

    public const string RunDirectoryName = "run";
    public const string SocketFileName = "core-helper.sock";

    /// <summary>sun_path 上限（Linux 108、macOS 104 字节）留出余量。</summary>
    public const int MaxSocketPathBytes = 100;

    /// <summary>数据目录过深时 socket 改放 <c>/tmp/etext-&lt;uid&gt;-&lt;随机&gt;/</c>。</summary>
    public const string FallbackDirectoryPrefix = "etext-";

    /// <summary>令牌为 32 字节随机数的十六进制小写形式。</summary>
    public const int TokenBytes = 32;

    public static string GetRunDirectory(string dataRoot) => Path.Combine(dataRoot, RunDirectoryName);

    /// <summary>运行时配置目录（EasyTierManager 写入，助手只接受这里的配置文件）。</summary>
    public static string GetNetworksConfigDirectory(string dataRoot) => Path.Combine(dataRoot, "config", "networks");

    /// <summary>socket 路径过长时的备用根目录：Unix 为 /tmp，Windows（仅测试用）为系统临时目录。</summary>
    public static string GetFallbackSocketRoot() => OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";

    public static bool FitsSocketPathLimit(string path) => Encoding.UTF8.GetByteCount(path) <= MaxSocketPathBytes;

    /// <summary>数据目录下的首选 socket 路径；超过 <see cref="MaxSocketPathBytes"/> 字节时返回 null（改用备用目录）。</summary>
    public static string? GetPreferredSocketPath(string dataRoot)
    {
        var path = Path.Combine(GetRunDirectory(dataRoot), SocketFileName);
        return FitsSocketPathLimit(path) ? path : null;
    }

    public static string BuildFallbackDirectoryName(uint uid, string randomHex) => $"{FallbackDirectoryPrefix}{uid}-{randomHex}";

    public static string BuildTokenFileName(string randomHex) => $"core-helper-{randomHex}.token";

    /// <summary>助手命令行参数（不含可执行文件本身）。</summary>
    public static IReadOnlyList<string> BuildHelperArguments(string socketPath, string tokenFilePath, int parentPid, string dataRoot) =>
    [
        CoreHelperEntry.HelperArg,
        SocketArg, socketPath,
        TokenFileArg, tokenFilePath,
        ParentPidArg, parentPid.ToString(System.Globalization.CultureInfo.InvariantCulture),
        DataRootArg, dataRoot
    ];

    /// <summary>把请求参数反序列化为 <typeparamref name="T"/>；格式不对时抛出中文错误。</summary>
    internal static T ParseParams<T>(JsonElement? element) where T : class
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException(Tr("请求参数无效", "Invalid request parameters"));
        }
        try
        {
            return element.Value.Deserialize<T>(IpcJsonContext.Options) ?? throw new InvalidOperationException(Tr("请求参数无效", "Invalid request parameters"));
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(Tr("请求参数无效", "Invalid request parameters"));
        }
    }
}

/// <summary>助手命令行：<c>--core-helper --socket &lt;路径&gt; --token-file &lt;路径&gt; --parent-pid &lt;PID&gt; --data-root &lt;目录&gt;</c>。</summary>
public sealed record CoreHelperArguments(string SocketPath, string TokenFilePath, int ParentPid, string DataRoot)
{
    public static bool TryParse(IReadOnlyList<string> args, out CoreHelperArguments? parsed, out string error)
    {
        parsed = null;
        string? socket = null, tokenFile = null, parentPid = null, dataRoot = null;
        int i = 0;
        if (args.Count > 0 && string.Equals(args[0], CoreHelperEntry.HelperArg, StringComparison.Ordinal))
        {
            i = 1;
        }
        for (; i < args.Count; i++)
        {
            var name = args[i];
            if (i + 1 >= args.Count)
            {
                error = Tr($"参数 {name} 缺少取值", $"Argument {name} has no value");
                return false;
            }
            var value = args[++i];
            switch (name)
            {
                case CoreHelperProtocol.SocketArg: socket = value; break;
                case CoreHelperProtocol.TokenFileArg: tokenFile = value; break;
                case CoreHelperProtocol.ParentPidArg: parentPid = value; break;
                case CoreHelperProtocol.DataRootArg: dataRoot = value; break;
                default:
                    error = Tr($"未知参数：{name}", $"Unknown argument: {name}");
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(socket) || string.IsNullOrWhiteSpace(tokenFile) ||
            string.IsNullOrWhiteSpace(parentPid) || string.IsNullOrWhiteSpace(dataRoot))
        {
            error = Tr("缺少必需参数（--socket、--token-file、--parent-pid、--data-root）", "Missing required arguments (--socket, --token-file, --parent-pid, --data-root)");
            return false;
        }
        if (!int.TryParse(parentPid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pid) || pid <= 0)
        {
            error = Tr($"父进程 PID 无效：{parentPid}", $"Invalid parent PID: {parentPid}");
            return false;
        }
        if (!Path.IsPathFullyQualified(socket) || !Path.IsPathFullyQualified(tokenFile) || !Path.IsPathFullyQualified(dataRoot))
        {
            error = Tr("socket、令牌文件与数据目录都必须是绝对路径", "The socket, token file and data folder must all be absolute paths");
            return false;
        }

        parsed = new CoreHelperArguments(
            Path.GetFullPath(socket),
            Path.GetFullPath(tokenFile),
            pid,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)));
        error = string.Empty;
        return true;
    }
}

/// <summary>助手对来自 socket 的请求所做的校验。全部为纯函数，返回 null 表示通过，否则返回中文错误信息。</summary>
public static partial class CoreHelperValidation
{
    public const int MinRpcPort = 1024;
    public const int MaxRpcPort = 65535;
    public const long MaxTokenFileBytes = 4096;

    /// <summary>core.start 中配置内容（config_text）的最大字符数。</summary>
    public const int MaxConfigTextLength = 1024 * 1024;

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex TokenRegex();

    /// <summary>
    /// 令牌必须与主程序生成的格式一致（32 字节随机数的 64 位小写十六进制）。
    /// 助手只把符合格式的内容发给 socket：即使令牌文件在检查与读取之间被换成指向 root 专属文件的链接，也不会带出文件内容。
    /// </summary>
    public static bool IsValidToken(string? token) => token is not null && TokenRegex().IsMatch(token);

    /// <summary>以私有副本启动核心时，配置内容必须存在、不超过 <see cref="MaxConfigTextLength"/> 个字符且不含 NUL。</summary>
    public static string? ValidateConfigText(string? configText)
    {
        if (string.IsNullOrEmpty(configText))
        {
            return Tr("请求缺少配置内容", "The request has no config content");
        }
        if (configText.Length > MaxConfigTextLength)
        {
            return Tr($"配置内容过大（超过 {MaxConfigTextLength} 个字符）", $"Config content is too large (over {MaxConfigTextLength} characters)");
        }
        return configText.Contains('\0') ? Tr("配置内容无效", "Invalid config content") : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NetworkIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,15}$")]
    private static partial Regex LinuxDevNameRegex();

    [GeneratedRegex("^core-helper-[0-9a-f]{16}\\.token$")]
    private static partial Regex TokenFileNameRegex();

    [GeneratedRegex("^etext-[0-9]+-[0-9a-f]{16}$")]
    private static partial Regex FallbackDirectoryRegex();

    public static string? ValidateNetworkId(string? networkId) =>
        networkId is not null && NetworkIdRegex().IsMatch(networkId) ? null : Tr($"网络 ID 无效：{networkId}", $"Invalid network ID: {networkId}");

    public static string? ValidateRpcPort(int port) =>
        port is >= MinRpcPort and <= MaxRpcPort ? null : Tr($"RPC 端口无效：{port}（应在 {MinRpcPort}–{MaxRpcPort} 之间）", $"Invalid RPC port: {port} (must be between {MinRpcPort} and {MaxRpcPort})");

    /// <summary>
    /// Linux：可省略，给出时必须匹配 <c>^[A-Za-z0-9_.-]{1,15}$</c>；macOS：必须为空（系统分配 utunN）；
    /// Windows（助手仅用于测试）：可省略，给出时不超过 64 个字符且不含控制字符。
    /// </summary>
    public static string? ValidateDevName(string? devName, string rid)
    {
        if (string.IsNullOrEmpty(devName))
        {
            return null;
        }
        if (rid.StartsWith("osx", StringComparison.OrdinalIgnoreCase))
        {
            return Tr("macOS 不支持指定网卡名（由系统分配 utun 网卡）", "macOS doesn't support setting the adapter name (the system assigns a utun adapter)");
        }
        if (rid.StartsWith("win", StringComparison.OrdinalIgnoreCase))
        {
            return devName.Length <= 64 && !devName.Any(char.IsControl) ? null : Tr($"网卡名无效：{devName}", $"Invalid adapter name: {devName}");
        }
        return LinuxDevNameRegex().IsMatch(devName) && devName is not ("." or "..")
            ? null
            : Tr($"网卡名无效：{devName}（只能包含字母、数字、_ . -，且不超过 15 个字符）", $"Invalid adapter name: {devName} (only letters, digits, _ . - and at most 15 characters)");
    }

    /// <summary>
    /// 配置文件必须是 <c>&lt;数据目录&gt;/config/networks/</c> 下（直接位于其中）已存在的普通文件；
    /// 规范化后比较路径，数据目录以下的各级（config、networks、文件本身）不能是符号链接。
    /// </summary>
    public static string? ValidateConfigPath(string? configPath, string dataRoot, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(configPath) || configPath.Contains('\0'))
        {
            return Tr("配置文件路径为空", "The config file path is empty");
        }
        if (!Path.IsPathFullyQualified(configPath))
        {
            return Tr($"配置文件路径必须是绝对路径：{configPath}", $"The config file path must be absolute: {configPath}");
        }

        var root = NormalizeDirectory(dataRoot);
        var configDir = Path.Combine(root, "config");
        var networksDir = CoreHelperProtocol.GetNetworksConfigDirectory(root);
        var full = Path.GetFullPath(configPath);
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !PathEquals(NormalizeDirectory(parent), networksDir) || Path.GetFileName(full).Length == 0)
        {
            return Tr($"配置文件必须位于 {networksDir} 目录下：{configPath}", $"The config file must be inside {networksDir}: {configPath}");
        }

        foreach (var dir in new[] { configDir, networksDir })
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists)
            {
                return Tr($"配置目录不存在：{dir}", $"Config folder doesn't exist: {dir}");
            }
            if (IsLink(info))
            {
                return Tr($"配置目录不能是符号链接：{dir}", $"The config folder must not be a symbolic link: {dir}");
            }
        }

        var file = new FileInfo(full);
        if (IsLink(file))
        {
            return Tr($"配置文件不能是符号链接：{full}", $"The config file must not be a symbolic link: {full}");
        }
        if (!file.Exists)
        {
            return Tr($"配置文件不存在：{full}", $"Config file doesn't exist: {full}");
        }
        fullPath = full;
        return null;
    }

    /// <summary>
    /// core.kill 的目标校验（纯函数）：PID 必须大于 1 且不是助手自己；目标仍在运行（<paramref name="actualStartTime"/> 非 null），
    /// 启动时间与请求一致，且进程名与助手的核心程序名相符（<paramref name="expectedProcessName"/>）。
    /// 返回 null 表示可以结束；<paramref name="alreadyExited"/> 为 true 表示目标已不在（或 PID 已被复用），不结束任何进程、视为成功。
    /// </summary>
    public static string? ValidateKillTarget(int pid, long startTime, long? actualStartTime, string? actualProcessName,
        string expectedProcessName, int selfPid, out bool alreadyExited)
    {
        alreadyExited = false;
        if (pid <= 1 || pid == selfPid)
        {
            return Tr($"PID 无效：{pid}", $"Invalid PID: {pid}");
        }
        if (startTime == 0)
        {
            return Tr("缺少进程启动时间，拒绝结束进程", "Process start time is missing, so the process won't be ended");
        }
        if (actualStartTime is null || actualStartTime.Value != startTime)
        {
            // 进程已退出，或该 PID 已属于另一个进程：什么也不做
            alreadyExited = true;
            return null;
        }
        if (!CoreProcessInspector.NameMatches(actualProcessName, expectedProcessName))
        {
            return Tr($"PID {pid} 不是 {expectedProcessName}（{actualProcessName ?? "未知进程"}），拒绝结束", $"PID {pid} is not {expectedProcessName} ({actualProcessName ?? "unknown process"}), so it won't be ended");
        }
        return null;
    }

    /// <summary>socket 必须是 <c>&lt;数据目录&gt;/run/core-helper.sock</c>，或备用根目录下 <c>etext-&lt;uid&gt;-&lt;16 位十六进制&gt;/core-helper.sock</c>。</summary>
    public static string? ValidateSocketPath(string socketPath, string dataRoot, string fallbackRoot)
    {
        var full = Path.GetFullPath(socketPath);
        if (!string.Equals(Path.GetFileName(full), CoreHelperProtocol.SocketFileName, StringComparison.Ordinal))
        {
            return Tr($"socket 路径无效：{socketPath}", $"Invalid socket path: {socketPath}");
        }
        var dir = Path.GetDirectoryName(full);
        if (dir is null)
        {
            return Tr($"socket 路径无效：{socketPath}", $"Invalid socket path: {socketPath}");
        }
        dir = NormalizeDirectory(dir);
        if (PathEquals(dir, NormalizeDirectory(CoreHelperProtocol.GetRunDirectory(dataRoot))))
        {
            return null;
        }
        var dirParent = Path.GetDirectoryName(dir);
        if (dirParent is not null &&
            PathEquals(NormalizeDirectory(dirParent), NormalizeDirectory(fallbackRoot)) &&
            FallbackDirectoryRegex().IsMatch(Path.GetFileName(dir)))
        {
            return null;
        }
        return Tr($"socket 路径无效：{socketPath}", $"Invalid socket path: {socketPath}");
    }

    /// <summary>令牌文件必须是 <c>&lt;数据目录&gt;/run/core-helper-&lt;16 位十六进制&gt;.token</c>（仅检查路径形式）。</summary>
    public static string? ValidateTokenFilePath(string tokenFilePath, string dataRoot)
    {
        var full = Path.GetFullPath(tokenFilePath);
        var dir = Path.GetDirectoryName(full);
        if (dir is null ||
            !PathEquals(NormalizeDirectory(dir), NormalizeDirectory(CoreHelperProtocol.GetRunDirectory(dataRoot))) ||
            !TokenFileNameRegex().IsMatch(Path.GetFileName(full)))
        {
            return Tr($"令牌文件路径无效：{tokenFilePath}", $"Invalid token file path: {tokenFilePath}");
        }
        return null;
    }

    internal static bool IsLink(FileSystemInfo info)
    {
        info.Refresh();
        if (info.LinkTarget is not null)
        {
            return true;
        }
        return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;
    }

    internal static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool PathEquals(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

public sealed class HelperHelloParams
{
    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;

    [JsonPropertyName("pid")]
    public int Pid { get; set; }
}

public sealed class HelperOkResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }
}

/// <summary>常驻守护进程对 <c>daemon.hello</c> 的应答：版本用于判断是否需要重装。</summary>
public sealed class DaemonHelloResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("uid")]
    public uint Uid { get; set; }
}

public sealed class CoreStartParams
{
    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = string.Empty;

    [JsonPropertyName("config_path")]
    public string ConfigPath { get; set; } = string.Empty;

    /// <summary>
    /// 配置文件的内容（主程序读取后随请求发送）。以 root 运行的助手把它写入私有目录交给核心，
    /// 不让核心按用户目录里的路径打开文件；见 <see cref="CoreHelperServerOptions.PrivateDirectoryRoot"/>。
    /// </summary>
    [JsonPropertyName("config_text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConfigText { get; set; }

    [JsonPropertyName("rpc_port")]
    public int RpcPort { get; set; }

    [JsonPropertyName("dev_name")]
    public string? DevName { get; set; }
}

public sealed class CoreStartResult
{
    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    /// <summary>进程启动时间（<see cref="CoreProcessInspector.TryGetStartTime"/>）；旧版助手不返回（0）。</summary>
    [JsonPropertyName("start_time")]
    public long StartTime { get; set; }

    /// <summary>核心进程名（不含 .exe）。</summary>
    [JsonPropertyName("process_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProcessName { get; set; }

    /// <summary>核心日志文件（助手创建、交给主程序的用户读取）；旧版助手不返回（输出经 core.output 转发）。</summary>
    [JsonPropertyName("log_path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LogPath { get; set; }
}

public sealed class CoreKillParams
{
    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("start_time")]
    public long StartTime { get; set; }

    [JsonPropertyName("timeout_ms")]
    public int TimeoutMs { get; set; }
}

public sealed class CoreKillResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    /// <summary>目标已不在运行（已结束，或本来就已退出 / 身份不符）。</summary>
    [JsonPropertyName("exited")]
    public bool Exited { get; set; }
}

public sealed class CoreStopParams
{
    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = string.Empty;

    [JsonPropertyName("timeout_ms")]
    public int TimeoutMs { get; set; }
}

/// <summary>
/// 助手发出的通知的公共字段。除规格中的 network_id 外还带：
/// pid（区分同一网络先后启动的核心实例）与 seq（每个连接从 1 递增；JsonRpcPipeConnection 并发分发通知，
/// 主程序据此恢复原始顺序，保证日志行序与“输出先于退出”）。
/// </summary>
public abstract class CoreHelperNotification
{
    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = string.Empty;

    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("seq")]
    public long Seq { get; set; }
}

public sealed class CoreOutputNotification : CoreHelperNotification
{
    [JsonPropertyName("line")]
    public string Line { get; set; } = string.Empty;

    [JsonPropertyName("is_error")]
    public bool IsError { get; set; }
}

public sealed class CoreExitedNotification : CoreHelperNotification
{
    [JsonPropertyName("exit_code")]
    public int ExitCode { get; set; }
}
