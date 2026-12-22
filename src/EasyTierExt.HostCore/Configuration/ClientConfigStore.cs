using EasyTierExt.Contracts.Models;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.HostCore.Platform;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>启动时配置损坏的处理结果：<paramref name="BrokenPath"/> 为保留下来的损坏文件，<paramref name="FromBackup"/> 为是否从备份恢复（否则为默认配置）。</summary>
public sealed record ConfigRecovery(string BrokenPath, bool FromBackup);

public sealed class MarketplaceSourceConfig
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("is_official")]
    public bool IsOfficial { get; set; }

    [JsonPropertyName("cached_plugin_count")]
    public int CachedPluginCount { get; set; }

    [JsonIgnore]
    public bool LastLoadFailed { get; set; }
}

public sealed class ClientConfig
{
    /// <summary>2.x 的官方插件源（独立仓库 Easytier_Extension_v2_Registry，schema v3）。</summary>
    public const string OfficialStoreUrl = "https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json";

    /// <summary>1.x 的官方插件源（schema v2，只有 Windows 包）。1.x 客户端继续使用；从 1.x 升级的配置读取时换成 <see cref="OfficialStoreUrl"/>。</summary>
    public const string LegacyV1OfficialStoreUrl = "https://0511150.github.io/Easytier_Extension_Registry/registry.json";

    /// <summary>2.0 开发期间短暂使用过的地址（1.x 插件源仓库的 v2/ 目录），同样换成 <see cref="OfficialStoreUrl"/>。</summary>
    internal const string InterimV2OfficialStoreUrl = "https://0511150.github.io/Easytier_Extension_Registry/v2/registry.json";

    private static bool IsLegacyOfficialUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ||
        url.Contains("github-owner", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(url.Trim(), LegacyV1OfficialStoreUrl, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(url.Trim(), InterimV2OfficialStoreUrl, StringComparison.OrdinalIgnoreCase);

    /// <summary>配置格式版本：2 起新建网络默认不监听端口，并迁移旧版默认监听。</summary>
    public const int CurrentConfigVersion = 2;

    [JsonPropertyName("config_version")]
    public int ConfigVersion { get; set; }

    [JsonPropertyName("marketplace_url")]
    public string MarketplaceUrl { get; set; } = "market/registry.json";

    [JsonPropertyName("marketplace_sources")]
    public List<MarketplaceSourceConfig> MarketplaceSources { get; set; } = [];

    [JsonPropertyName("github_mirror_prefix")]
    public string GithubMirrorPrefix { get; set; } = string.Empty;

    [JsonPropertyName("minimize_to_tray")]
    public bool MinimizeToTray { get; set; } = true;

    [JsonPropertyName("run_on_startup")]
    public bool RunOnStartup { get; set; }

    /// <summary>
    /// 免重复授权（默认开启）：管理员权限只在第一次授权，之后启动不再询问。
    /// Windows 登记“免 UAC 启动”计划任务；Linux 给核心设置 cap_net_admin 文件能力；macOS 安装常驻的特权助手（LaunchDaemon）。
    /// 关闭时撤销这些设置（之后每次启动都在开始时询问一次）。
    /// </summary>
    [JsonPropertyName("persistent_privilege")]
    public bool PersistentPrivilege { get; set; } = true;

    /// <summary>在“客户端设置”里手动安装的 EasyTier 核心版本（如 v2.6.4）；null 表示随主程序的版本。主程序在线更新后启动时按它恢复。</summary>
    [JsonPropertyName("core_version")]
    public string? CoreVersion { get; set; }

    /// <summary>是否在版本列表手动锁定了指定核心版本（如回退旧版或锁定 Beta）；为 false 时若随主程序更新带来了不低于它的新版核心，启动时不再降级覆盖。</summary>
    [JsonPropertyName("core_version_pinned")]
    public bool CoreVersionPinned { get; set; }

    /// <summary>核心版本列表包含 Beta（预发布）版本；默认只列稳定版。</summary>
    [JsonPropertyName("core_include_beta")]
    public bool CoreIncludeBeta { get; set; }

    /// <summary>
    /// 界面语言（3.0.3 起）：<c>en</c> / <c>zh</c> / <c>auto</c>（跟随系统）。新建的配置默认为 <c>en</c>（English）；
    /// 之前版本的配置没有该字段（null），按简体中文，避免升级后界面突然切换。
    /// </summary>
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    /// <summary>实际使用的语言设置：没有设置（旧配置）时为 <c>zh</c>。</summary>
    [JsonIgnore]
    public string EffectiveLanguage => string.IsNullOrWhiteSpace(Language) ? EasyTierExt.Contracts.Localization.Lang.Zh : Language;

    [JsonPropertyName("networks")]
    public List<NetworkProfile> Networks { get; set; } = [];

    public void EnsureSourcesNormalized()
    {
        MarketplaceSources ??= [];
        var official = MarketplaceSources.FirstOrDefault(s => s.IsOfficial);
        if (official is null)
        {
            official = new MarketplaceSourceConfig
            {
                Id = "official",
                Name = "官方插件商店",
                Url = OfficialStoreUrl,
                Enabled = true,
                IsOfficial = true
            };
            MarketplaceSources.Insert(0, official);
        }
        else
        {
            official.Id = string.IsNullOrWhiteSpace(official.Id) ? "official" : official.Id;
            official.Name = "官方插件商店";
            official.Enabled = true;
            if (IsLegacyOfficialUrl(official.Url))
            {
                official.Url = OfficialStoreUrl;
            }
            var idx = MarketplaceSources.IndexOf(official);
            if (idx > 0)
            {
                MarketplaceSources.RemoveAt(idx);
                MarketplaceSources.Insert(0, official);
            }
        }

        if (!string.IsNullOrWhiteSpace(MarketplaceUrl) &&
            !string.Equals(MarketplaceUrl.Trim(), "market/registry.json", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(MarketplaceUrl.Trim(), OfficialStoreUrl, StringComparison.OrdinalIgnoreCase) &&
            !IsLegacyOfficialUrl(MarketplaceUrl))
        {
            var customUrl = MarketplaceUrl.Trim();
            if (!MarketplaceSources.Any(s => string.Equals(s.Url.Trim(), customUrl, StringComparison.OrdinalIgnoreCase)))
            {
                MarketplaceSources.Add(new MarketplaceSourceConfig
                {
                    Name = "自定义插件源",
                    Url = customUrl,
                    Enabled = true,
                    IsOfficial = false
                });
            }
            MarketplaceUrl = "market/registry.json";
        }
    }
}

public sealed class NetworkProfile
{
    public const string DefaultPeer = "tcp://public.easytier.top:11010";

    /// <summary>
    /// 新建网络：网络名与密钥随机生成。默认节点是公共服务器，固定的默认名称与密钥会让所有没改设置的用户进到同一个网络。
    /// （属性初值仍是旧的固定值，只用于读取缺少这些字段的旧配置。）
    /// </summary>
    public static NetworkProfile CreateNew(string? displayName = null)
    {
        const string alphabet = "abcdefghijkmnpqrstuvwxyz23456789";
        var profile = new NetworkProfile
        {
            NetworkName = "et-" + System.Security.Cryptography.RandomNumberGenerator.GetString(alphabet, 8),
            NetworkSecret = System.Security.Cryptography.RandomNumberGenerator.GetString(alphabet, 16)
        };
        if (!string.IsNullOrWhiteSpace(displayName)) profile.DisplayName = displayName;
        return profile;
    }

    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = Guid.NewGuid().ToString("N")[..8];

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = EasyTierExt.Contracts.Localization.Lang.Tr("默认网络", "Default network");

    /// <summary>界面上显示的网络名：网络备注（<see cref="DisplayName"/>），没有备注时为真实网络名（3.0.4 起，传给插件的 network_name 也是它）。</summary>
    [JsonIgnore]
    public string Label => NetworkLabel.Of(DisplayName, NetworkName);

    [JsonPropertyName("auto_start")]
    public bool AutoStart { get; set; }

    /// <summary>
    /// 完全信任该网络（高级设置）：该网络内的设备使用插件无需配对、无需本机同意。
    /// 本程序自己的设置，不写入 ConfigToml，也不传给 easytier-core。
    /// </summary>
    [JsonPropertyName("trust_network")]
    public bool TrustNetwork { get; set; }

    /// <summary>EasyTier TOML 配置，网络参数的唯一数据源。</summary>
    [JsonPropertyName("config_toml")]
    public string ConfigToml { get; set; } = string.Empty;

    // 以下字段是 ConfigToml 的只读缓存，由 NetworkConfigToml 刷新；ConfigToml 为空时用作生成初值。
    [JsonPropertyName("network_name")]
    public string NetworkName { get; set; } = "easytier-ext";

    [JsonPropertyName("network_secret")]
    public string NetworkSecret { get; set; } = "easytier-secret";

    [JsonPropertyName("peer_urls")]
    public List<string> PeerUrls { get; set; } = [DefaultPeer];

    /// <summary>
    /// "dhcp" | "static"
    /// </summary>
    [JsonPropertyName("ipv4_mode")]
    public string Ipv4Mode { get; set; } = "dhcp";

    [JsonPropertyName("static_ipv4")]
    public string StaticIpv4 { get; set; } = NetworkConfigToml.DefaultStaticIpv4;

    /// <summary>1.4.0 及以前的默认静态地址；从未用过静态地址的配置读取时换成新默认值。</summary>
    internal const string LegacyDefaultStaticIpv4 = "10.10.10.10/24";

    /// <summary>3.2.2 及以前的默认静态地址（.255 在 /24 下为广播地址）；从未用过静态地址的配置读取时换成新默认值。</summary>
    internal const string LegacyBroadcastDefaultStaticIpv4 = "10.10.10.255/32";

    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = Environment.MachineName;

    /// <summary>旧版 client.json 中的结构化高级字段，仅用于一次性迁移到 ConfigToml。</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? LegacyFields { get; set; }
}

public sealed partial class ClientConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>数据目录名（三个平台相同）。</summary>
    public const string AppDataFolderName = AppDataPaths.AppFolderName;

    /// <summary>Linux / macOS：数据目录与 config 目录的权限（配置里有网络密钥，仅本人可访问）。</summary>
    public const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Linux / macOS：client.json 等配置文件的权限。</summary>
    public const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _configPath;
    private readonly string _pluginsStatePath;
    private readonly string? _legacyAppBaseDirectory;

    /// <summary>
    /// 默认数据目录：Windows <c>%AppData%\Easytier_With_Extension</c>；
    /// Linux <c>$XDG_CONFIG_HOME/Easytier_With_Extension</c>（缺省 <c>~/.config</c>）；
    /// macOS <c>~/Library/Application Support/Easytier_With_Extension</c>。
    /// </summary>
    public static string GetDefaultAppDataRoot() => AppDataPaths.GetDefaultRoot();

    /// <summary>按平台计算数据目录（纯函数，参数为对应平台的 %AppData%、$XDG_CONFIG_HOME 与主目录）。规则与插件共用，见 <see cref="AppDataPaths"/>。</summary>
    public static string ResolveAppDataRoot(HostOs os, string? windowsAppData, string? xdgConfigHome, string homeDirectory) =>
        AppDataPaths.ResolveRoot(
            os switch { HostOs.Windows => PluginPlatforms.WinX64, HostOs.Linux => PluginPlatforms.LinuxX64, _ => PluginPlatforms.OsxArm64 },
            windowsAppData, xdgConfigHome, homeDirectory);

    /// <summary>
    /// 启动时读取界面语言设置（不创建、不迁移任何文件）：没有配置文件（第一次运行）默认为 <c>en</c>（English），
    /// 配置里没有该字段（旧版本的配置）为 <c>zh</c>，读取失败按 <c>en</c>。
    /// </summary>
    public static string ReadLanguageSetting(string dataRootDirectory)
    {
        var path = Path.Combine(dataRootDirectory, "config", "client.json");
        try
        {
            if (!File.Exists(path)) return EasyTierExt.Contracts.Localization.Lang.En;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("language", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
                ? s
                : EasyTierExt.Contracts.Localization.Lang.Zh;
        }
        catch
        {
            return EasyTierExt.Contracts.Localization.Lang.Zh;
        }
    }

    public ClientConfigStore(string dataRootDirectory, string? legacyAppBaseDirectory = null)
    {
        _legacyAppBaseDirectory = legacyAppBaseDirectory;
        var configDir = Path.Combine(dataRootDirectory, "config");
        CreatePrivateDirectory(dataRootDirectory, tightenExisting: false);
        CreatePrivateDirectory(configDir, tightenExisting: true);
        _configPath = Path.Combine(configDir, "client.json");
        _pluginsStatePath = Path.Combine(configDir, "plugins_state.json");
    }

    /// <summary>
    /// 创建目录。Linux / macOS 上新建的目录（含缺失的上级目录）权限为 0700；
    /// <paramref name="tightenExisting"/> 为 true 时，已存在的目录也去掉组与其他用户的权限。Windows 上等同 Directory.CreateDirectory。
    /// </summary>
    public static void CreatePrivateDirectory(string path, bool tightenExisting)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path, PrivateDirectoryMode);
            return;
        }
        if (tightenExisting)
        {
            try
            {
                if (File.GetUnixFileMode(path) != PrivateDirectoryMode)
                {
                    File.SetUnixFileMode(path, PrivateDirectoryMode);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 不是本人所有的目录无法修改权限，保持原样
            }
        }
    }

    /// <summary>
    /// 旧版（1.x）配置存放在程序目录下；数据目录里还没有对应文件时复制过来。
    /// 旧文件与目标是同一位置时不复制；Linux / macOS 上还跳过符号链接（不把链接指向的任意文件复制进数据目录）。
    /// 任何失败都忽略（程序目录可能只读，或位于 .app 包内）。
    /// </summary>
    private void MigrateLegacyFile(string fileName, string targetPath)
    {
        if (File.Exists(targetPath) || string.IsNullOrWhiteSpace(_legacyAppBaseDirectory))
        {
            return;
        }
        try
        {
            var legacyPath = Path.GetFullPath(Path.Combine(_legacyAppBaseDirectory, "config", fileName));
            if (string.Equals(legacyPath, Path.GetFullPath(targetPath), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            var info = new FileInfo(legacyPath);
            if (!info.Exists || (!OperatingSystem.IsWindows() && info.LinkTarget is not null))
            {
                return;
            }
            File.Copy(legacyPath, targetPath, overwrite: false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(targetPath, PrivateFileMode);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 原子写入（三平台一致，3.0.7 起 Windows 也是）：先写临时文件再改名替换，写到一半断电 / 崩溃时原文件不受影响。
    /// Windows 上目标文件被杀毒软件等短暂占用时重试几次。
    /// </summary>
    private static void WriteConfigFile(string path, string contents)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                AtomicFile.WriteAllText(path, contents, PrivateFileMode);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 4 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }

    /// <summary>上次正常读取的配置（损坏时据此恢复）。</summary>
    private string BackupPath => _configPath + ".bak";

    /// <summary>
    /// 本次启动时 client.json 无法解析（写到一半、被截断或改坏）：原文件已改名保留，配置从备份恢复或重置为默认。
    /// 没有发生时为 null。界面据此提示一次。
    /// </summary>
    public ConfigRecovery? Recovery { get; private set; }

    /// <summary>读取并解析配置；文件为空或不是合法 JSON 时返回 null（读文件本身的错误照常抛出）。</summary>
    private static ClientConfig? TryParse(string path, out string json)
    {
        json = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{') return null;
        try
        {
            var cfg = JsonSerializer.Deserialize<ClientConfig>(json, JsonOptions);
            if (cfg is not null)
            {
                cfg.Networks ??= [];
                cfg.MarketplaceSources ??= [];
            }
            return cfg;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ClientConfig CreateDefaultConfig() => new()
    {
        ConfigVersion = ClientConfig.CurrentConfigVersion,
        Language = EasyTierExt.Contracts.Localization.Lang.En,
        Networks = [NetworkProfile.CreateNew()]
    };

    public ClientConfig Load()
    {
        MigrateLegacyFile("client.json", _configPath);

        if (!File.Exists(_configPath))
        {
            var defaultConfig = CreateDefaultConfig();
            Save(defaultConfig);
            return defaultConfig;
        }

        var cfg = TryParse(_configPath, out var json);
        if (cfg is null)
        {
            // 损坏的配置不能让程序每次启动都退出：原文件改名保留，先用上次正常读取时的备份，没有备份时用默认配置
            string broken = $"{_configPath}.broken-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Move(_configPath, broken, overwrite: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { broken = _configPath; }
            ClientConfig? backup = null;
            try
            {
                if (File.Exists(BackupPath)) backup = TryParse(BackupPath, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            Recovery = new ConfigRecovery(broken, backup is not null);
            cfg = backup ?? CreateDefaultConfig();
            if (cfg.Networks.Count == 0) cfg.Networks.Add(NetworkProfile.CreateNew());
            cfg.EnsureSourcesNormalized();
            Save(cfg);
            return cfg;
        }

        // 记下这份能正常读取的配置，下次损坏时从它恢复
        try { WriteConfigFile(BackupPath, json); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (cfg.Networks.Count == 0)
        {
            cfg.Networks.Add(NetworkProfile.CreateNew());
        }
        cfg.EnsureSourcesNormalized();
        bool changed = false;
        foreach (var n in cfg.Networks.Where(n => n.Ipv4Mode == "dhcp" &&
            (n.StaticIpv4 == NetworkProfile.LegacyDefaultStaticIpv4 || n.StaticIpv4 == NetworkProfile.LegacyBroadcastDefaultStaticIpv4)))
        {
            n.StaticIpv4 = NetworkConfigToml.DefaultStaticIpv4;
            changed = true;
        }
        if (cfg.ConfigVersion < 2)
        {
            foreach (var n in cfg.Networks) NetworkConfigToml.DisableLegacyDefaultListeners(n);
            cfg.ConfigVersion = ClientConfig.CurrentConfigVersion;
            changed = true;
        }
        if (EnsureNetworkConfigs(cfg) || changed)
        {
            Save(cfg);
        }
        return cfg;
    }

    // 不替换运行中网络持有的 profile 引用。磁盘提交成功前不修改原对象或其缓存。
    public void SaveNetwork(ClientConfig config, NetworkProfile profile, string toml, string name, bool autoStart)
    {
        int index = config.Networks.IndexOf(profile);
        if (index < 0) throw new InvalidOperationException("Network no longer exists.");
        var draft = JsonSerializer.Deserialize<ClientConfig>(JsonSerializer.Serialize(config, JsonOptions), JsonOptions)!;
        var candidate = draft.Networks[index];
        NetworkConfigToml.Store(candidate, toml);
        candidate.DisplayName = name;
        candidate.AutoStart = autoStart;
        Save(draft);
        NetworkConfigToml.Store(profile, candidate.ConfigToml);
        profile.DisplayName = name;
        profile.AutoStart = autoStart;
    }

    public void Save(ClientConfig config)
    {
        config.EnsureSourcesNormalized();
        EnsureNetworkConfigs(config);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        WriteConfigFile(_configPath, json);
    }

    private static bool EnsureNetworkConfigs(ClientConfig config)
    {
        config.Networks ??= [];
        bool generated = false;
        foreach (var network in config.Networks)
        {
            generated |= NetworkConfigToml.EnsureGenerated(network);
        }
        return generated;
    }

    public Dictionary<string, bool> LoadPluginStates()
    {
        MigrateLegacyFile("plugins_state.json", _pluginsStatePath);

        if (!File.Exists(_pluginsStatePath))
        {
            var defaults = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["screen-share"] = true
            };
            SavePluginStates(defaults);
            return defaults;
        }

        try
        {
            var json = File.ReadAllText(_pluginsStatePath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, bool>>(json, JsonOptions);
            return loaded is null
                ? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, bool>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SavePluginStates(Dictionary<string, bool> states)
    {
        var json = JsonSerializer.Serialize(states, JsonOptions);
        WriteConfigFile(_pluginsStatePath, json);
    }

    /// <summary>左侧“扩展插件”侧栏布局文件 <c>config/plugin_sidebar.json</c>。</summary>
    private string PluginSidebarPath => Path.Combine(Path.GetDirectoryName(_configPath)!, "plugin_sidebar.json");

    /// <summary>读取侧栏布局；文件不存在或损坏时返回空布局（插件项按默认顺序追加）。</summary>
    public PluginSidebarLayout LoadPluginSidebarLayout()
    {
        try
        {
            if (File.Exists(PluginSidebarPath))
            {
                var layout = JsonSerializer.Deserialize<PluginSidebarLayout>(File.ReadAllText(PluginSidebarPath), JsonOptions);
                if (layout is not null)
                {
                    return layout.Normalize();
                }
            }
        }
        catch
        {
        }
        return new PluginSidebarLayout();
    }

    public void SavePluginSidebarLayout(PluginSidebarLayout layout)
    {
        var json = JsonSerializer.Serialize(layout.Normalize(), JsonOptions);
        WriteConfigFile(PluginSidebarPath, json);
    }
}
