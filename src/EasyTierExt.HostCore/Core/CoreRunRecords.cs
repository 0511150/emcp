using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.HostCore.Configuration;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 一个正在运行的核心的运行记录（数据目录 <c>run/cores/&lt;networkId&gt;.json</c>，Unix 上 0600）。
/// 核心与主程序生命周期解耦：主程序因更新或崩溃退出后核心继续运行，下次启动的主程序按此记录接管它。
/// 正常停止或检测到退出时删除。记录里有启动时的配置原文（含网络密钥，与运行时配置文件相同的保护）。
/// </summary>
public sealed class CoreRunRecord
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;
    [JsonPropertyName("network_id")] public string NetworkId { get; set; } = string.Empty;
    [JsonPropertyName("pid")] public int Pid { get; set; }

    /// <summary>进程启动时间（<see cref="CoreProcessInspector.TryGetStartTime"/> 的值，防 PID 复用）。</summary>
    [JsonPropertyName("start_time")] public long StartTime { get; set; }

    /// <summary>进程名（可执行文件名，不含 .exe）。</summary>
    [JsonPropertyName("process_name")] public string ProcessName { get; set; } = string.Empty;

    [JsonPropertyName("core_exe_path")] public string CoreExePath { get; set; } = string.Empty;

    /// <summary>启动时核心程序文件的指纹（<c>sha256:&lt;十六进制&gt;</c>）；与当前包里的核心不同说明核心已更新。</summary>
    [JsonPropertyName("core_version")] public string? CoreVersion { get; set; }

    [JsonPropertyName("rpc_port")] public int RpcPort { get; set; }
    [JsonPropertyName("dev_name")] public string? DevName { get; set; }
    [JsonPropertyName("config_path")] public string ConfigPath { get; set; } = string.Empty;

    /// <summary>启动时的网络配置（NetworkProfile.ConfigToml，冲突检查与“修改后需重新连接”的依据）。</summary>
    [JsonPropertyName("config_toml")] public string ConfigToml { get; set; } = string.Empty;

    [JsonPropertyName("config_sha256")] public string ConfigSha256 { get; set; } = string.Empty;
    [JsonPropertyName("log_path")] public string? LogPath { get; set; }

    /// <summary>启动方式说明（如“本机直接启动”“特权助手（pkexec）”）。</summary>
    [JsonPropertyName("launch_mode")] public string LaunchMode { get; set; } = string.Empty;

    [JsonPropertyName("client_version")] public string ClientVersion { get; set; } = string.Empty;
    [JsonPropertyName("started_at_utc")] public DateTime StartedAtUtc { get; set; }

    [JsonIgnore]
    public CoreProcessIdentity Identity => new(Pid, StartTime, ProcessName);
}

/// <summary>运行记录、核心日志与更新残留文件的读写（数据目录 <c>run/cores/</c>）。</summary>
public static class CoreRunFiles
{
    public const string DirectoryName = "cores";
    public const string RecordExtension = ".json";
    public const string LogExtension = ".log";

    /// <summary>每次启动时把上一份日志改名为 <c>.log.1</c> 保留一份。</summary>
    public const string PreviousLogSuffix = ".1";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string GetDirectory(string dataRoot) => Path.Combine(CoreHelperProtocol.GetRunDirectory(dataRoot), DirectoryName);

    public static string GetRecordPath(string coresDirectory, string networkId) => Path.Combine(coresDirectory, networkId + RecordExtension);

    public static string GetLogPath(string coresDirectory, string networkId) => Path.Combine(coresDirectory, networkId + LogExtension);

    public static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty)));

    /// <summary>核心程序文件的指纹 <c>sha256:&lt;十六进制&gt;</c>；读取失败时返回 null。</summary>
    public static string? TryGetFileFingerprint(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(fs));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Write(string coresDirectory, CoreRunRecord record)
    {
        CorePrivateFiles.CreateDirectory(coresDirectory, enforceMode: false);
        var path = GetRecordPath(coresDirectory, record.NetworkId);
        var tmp = path + ".tmp";
        CorePrivateFiles.WriteAllText(tmp, JsonSerializer.Serialize(record, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>读取记录；文件不存在、内容损坏或字段无效时返回 null。</summary>
    public static CoreRunRecord? TryRead(string recordPath)
    {
        try
        {
            var info = new FileInfo(recordPath);
            if (!info.Exists || info.Length > 4 * 1024 * 1024)
            {
                return null;
            }
            var record = JsonSerializer.Deserialize<CoreRunRecord>(File.ReadAllText(recordPath), JsonOptions);
            return IsValid(record, Path.GetFileNameWithoutExtension(recordPath)) ? record : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>字段是否完整有效（纯函数）；<paramref name="expectedNetworkId"/> 为记录文件名（不含扩展名）。</summary>
    public static bool IsValid(CoreRunRecord? record, string? expectedNetworkId = null) =>
        record is not null &&
        record.Version == CoreRunRecord.CurrentVersion &&
        CoreHelperValidation.ValidateNetworkId(record.NetworkId) is null &&
        (expectedNetworkId is null || string.Equals(record.NetworkId, expectedNetworkId, StringComparison.Ordinal)) &&
        record.Pid > 0 &&
        record.StartTime != 0 &&
        !string.IsNullOrWhiteSpace(record.ProcessName) &&
        CoreHelperValidation.ValidateRpcPort(record.RpcPort) is null;

    /// <summary>目录下全部记录文件。</summary>
    public static IReadOnlyList<string> ListRecordFiles(string coresDirectory)
    {
        try
        {
            return Directory.Exists(coresDirectory) ? Directory.GetFiles(coresDirectory, "*" + RecordExtension) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static void Delete(string coresDirectory, string networkId) => CorePrivateFiles.TryDelete(GetRecordPath(coresDirectory, networkId));

    /// <summary>
    /// 准备一份新的核心日志：已有的 <c>X.log</c> 改名为 <c>X.log.1</c>（覆盖更早的一份），再新建空文件（Unix 0600）。
    /// <paramref name="ownerUid"/> 非 null 时（以 root 运行的特权助手）把新文件交给该用户，使界面能读取。
    /// </summary>
    public static void PrepareLogFile(string logPath, uint? ownerUid = null)
    {
        var dir = Path.GetDirectoryName(logPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        try
        {
            if (File.Exists(logPath))
            {
                File.Move(logPath, logPath + PreviousLogSuffix, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 旧日志改名失败（例如被占用）：截断重写
        }

        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
            }
            return;
        }
        CorePrivateFiles.TryDelete(logPath);
        using (new FileStream(logPath, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.ReadWrite,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
        {
        }
        if (ownerUid is { } uid)
        {
            CoreNative.TryChown(logPath, uid, uint.MaxValue);
        }
    }

    /// <summary>
    /// 删除更新时改名留下的旧核心文件（<c>*.old-*</c>，见更新脚本）：仍被运行中的旧核心占用的删不掉，留到下次。返回删除的个数。
    /// </summary>
    public static int CleanupUpdateLeftovers(string coreDirectory)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(coreDirectory))
            {
                return 0;
            }
            foreach (var file in Directory.EnumerateFiles(coreDirectory, "*" + UpdateLeftoverMarker + "*", SearchOption.AllDirectories))
            {
                if (!IsUpdateLeftover(Path.GetFileName(file)))
                {
                    continue;
                }
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return deleted;
    }

    /// <summary>更新脚本给被占用的旧文件改名时加的标记：<c>&lt;原文件名&gt;.old-&lt;yyyyMMddHHmmss&gt;</c>。</summary>
    public const string UpdateLeftoverMarker = ".old-";

    /// <summary>文件名是否形如 <c>name.old-&lt;14 位数字&gt;</c>（纯函数）。</summary>
    public static bool IsUpdateLeftover(string fileName)
    {
        int idx = fileName.LastIndexOf(UpdateLeftoverMarker, StringComparison.OrdinalIgnoreCase);
        if (idx <= 0)
        {
            return false;
        }
        var stamp = fileName[(idx + UpdateLeftoverMarker.Length)..];
        return stamp.Length >= 8 && stamp.All(char.IsAsciiDigit);
    }
}

/// <summary>启动时对一条运行记录的处理。</summary>
public enum CoreAdoptAction
{
    /// <summary>接管：建立“已接管”的运行实例。</summary>
    Adopt,

    /// <summary>记录无效（损坏、字段缺失）：删除记录与运行时配置。</summary>
    DiscardInvalid,

    /// <summary>核心已不在运行（或 PID 已被其他进程复用）：删除记录与运行时配置。</summary>
    DiscardExited,

    /// <summary>对应的网络配置已被删除：结束核心，删除记录与运行时配置。</summary>
    StopOrphan,

    /// <summary>本次运行已有该网络的实例（不应出现）：不处理。</summary>
    Skip
}

/// <summary>接管决策结果：动作，以及接管时需要提示的情况。</summary>
public sealed record CoreAdoptDecision(CoreAdoptAction Action, bool ConfigChanged = false, bool CoreUpdated = false);

/// <summary>接管决策（纯函数）。</summary>
public static class CoreAdoption
{
    /// <param name="record">读取到的记录；null 表示无效。</param>
    /// <param name="processMatches">记录的进程是否仍在运行且启动时间、进程名相符。</param>
    /// <param name="profile">记录对应的网络配置；null 表示已被删除。</param>
    /// <param name="alreadyRunning">本次运行是否已有该网络的实例。</param>
    /// <param name="currentCoreVersion">当前包里核心程序的指纹；null 表示未知（不比较）。</param>
    public static CoreAdoptDecision Decide(CoreRunRecord? record, bool processMatches, NetworkProfile? profile, bool alreadyRunning, string? currentCoreVersion)
    {
        if (record is null || !CoreRunFiles.IsValid(record))
        {
            return new CoreAdoptDecision(CoreAdoptAction.DiscardInvalid);
        }
        if (!processMatches)
        {
            return new CoreAdoptDecision(CoreAdoptAction.DiscardExited);
        }
        if (alreadyRunning)
        {
            return new CoreAdoptDecision(CoreAdoptAction.Skip);
        }
        if (profile is null)
        {
            return new CoreAdoptDecision(CoreAdoptAction.StopOrphan);
        }
        bool configChanged = !string.Equals(record.ConfigSha256, CoreRunFiles.Sha256Hex(profile.ConfigToml), StringComparison.OrdinalIgnoreCase);
        bool coreUpdated = currentCoreVersion is not null && record.CoreVersion is not null &&
                           !string.Equals(record.CoreVersion, currentCoreVersion, StringComparison.OrdinalIgnoreCase);
        return new CoreAdoptDecision(CoreAdoptAction.Adopt, configChanged, coreUpdated);
    }
}

/// <summary><see cref="EasyTierManager.AdoptRunningCoresAsync"/> 的结果：接管的网络与需要提示用户的说明。</summary>
public sealed record CoreAdoptionReport(IReadOnlyList<string> AdoptedNetworkIds, IReadOnlyList<string> Notes);
