using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>普通设置表单覆盖的配置项。</summary>
public sealed record NetworkFormValues
{
    public const string ProtocolDefault = "default";
    public const string ProtocolKcp = "kcp";
    public const string ProtocolQuic = "quic";

    public IReadOnlyList<string> Peers { get; init; } = [];
    public string NetworkName { get; init; } = string.Empty;
    public string NetworkSecret { get; init; } = string.Empty;
    public string Hostname { get; init; } = string.Empty;
    public bool Dhcp { get; init; }

    /// <summary>DHCP 分配地址的网段（如 <c>10.10.10.0/24</c>）；为空时用核心默认网段。</summary>
    public string DhcpSubnet { get; init; } = string.Empty;

    public string StaticIpv4 { get; init; } = string.Empty;
    public string Protocol { get; init; } = ProtocolDefault;

    /// <summary>UDP FEC 前向纠错：按所选协议自动启用 enable_udp_fec（及 KCP / QUIC 对应 FEC 开关）。</summary>
    public bool Fec { get; init; }

    /// <summary>联机兼容：为子网代理和 KCP 代理开启用户态网络栈，并绑定物理网卡。</summary>
    public bool GameCompat { get; init; } = true;

    public bool SamePeers(NetworkFormValues other) => Peers.ToHashSet().SetEquals(other.Peers);

    public bool SameAddress(NetworkFormValues other) =>
        Dhcp == other.Dhcp && (Dhcp ? DhcpSubnet == other.DhcpSubnet : StaticIpv4 == other.StaticIpv4);

    public bool SameAs(NetworkFormValues other) =>
        SamePeers(other) && SameAddress(other) &&
        NetworkName == other.NetworkName && NetworkSecret == other.NetworkSecret &&
        Hostname == other.Hostname && Protocol == other.Protocol && Fec == other.Fec && GameCompat == other.GameCompat;
}

/// <summary>
/// 每个网络以一份 EasyTier TOML 配置为唯一数据源；普通设置只是其中若干键的表单视图。
/// </summary>
public static class NetworkConfigToml
{
    /// <summary>Windows 的 TUN 网卡名（未写明 dev_name 时的默认值）。</summary>
    public const string TunDeviceName = "EasyTier_With_Extension";

    /// <summary>Linux 未写明 dev_name 时的默认网卡名。</summary>
    public const string LinuxTunDeviceName = "easytier_ext";

    /// <summary>Linux 网卡名的最大字节数（IFNAMSIZ 16 含结尾 NUL）。</summary>
    public const int LinuxMaxDeviceNameBytes = 15;

    /// <summary>未写明时默认开启的核心选项：绑定物理网卡、用户态网络栈、转发本机 UDP 广播（局域网游戏发现房间）。</summary>
    private static readonly string[] DefaultOnFlags = ["bind_device", "use_smoltcp", "enable_udp_broadcast_relay"];

    public const string AssistantUrl = "https://easytier.cn/assistant/";

    /// <summary>新建网络时静态地址的默认值（避免 .0 网段地址与 .255 广播地址）。</summary>
    public const string DefaultStaticIpv4 = "10.10.10.1/32";

    /// <summary>静态地址未写掩码时按 /32 处理（与核心一致）。</summary>
    public static string NormalizeIpv4(string? value)
    {
        var v = (value ?? string.Empty).Trim();
        return v.Length == 0 || v.Contains('/') ? v : v + "/32";
    }

    /// <summary>界面显示用：/32 不显示，其他掩码照常显示。</summary>
    public static string DisplayIpv4(string? value)
    {
        var v = NormalizeIpv4(value);
        return v.EndsWith("/32", StringComparison.Ordinal) ? v[..^3] : v;
    }

    /// <summary>核心默认的 DHCP 网段（没有指定网段、网络里也没有其他节点时从这里分配）。</summary>
    public const string DefaultDhcpSubnet = "10.126.126.0/24";

    /// <summary>新建网络时默认的 DHCP 网段（界面显示为 <c>10.10.10.x</c>）。</summary>
    public const string DefaultNewNetworkDhcpSubnet = "10.10.10.0/24";

    /// <summary><c>dhcp</c> 写成网段字符串时的网段；写成布尔值或没写时为 null。</summary>
    private static string? ReadDhcpSubnet(TomlDocumentEditor doc) =>
        doc.GetRaw("", "dhcp") is { } raw && (raw.StartsWith('"') || raw.StartsWith('\'')) ? doc.GetString("", "dhcp") : null;

    /// <summary>
    /// 把界面输入的网段规范为 CIDR：<c>10.10.10.x</c> / <c>10.10.10</c> / <c>10.10.10.0</c> → <c>10.10.10.0/24</c>，
    /// <c>10.10.x.x</c> → <c>10.10.0.0/16</c>，<c>10.10.10.5/24</c> → <c>10.10.10.0/24</c>。留空返回空串，无效返回 null。
    /// 掩码最长 /30（核心要求网段内至少有可分配的地址）。
    /// </summary>
    public static string? NormalizeDhcpSubnet(string? value)
    {
        var v = (value ?? string.Empty).Trim();
        if (v.Length == 0) return string.Empty;
        int prefix;
        string[] parts;
        var slash = v.Split('/');
        if (slash.Length == 2)
        {
            if (!int.TryParse(slash[1], out prefix) || prefix is < 0 or > 30) return null;
            parts = slash[0].Split('.');
            if (parts.Length != 4) return null;
        }
        else if (slash.Length == 1)
        {
            var list = v.Split('.').ToList();
            while (list.Count > 0 && list[^1] is "x" or "X" or "*" or "") list.RemoveAt(list.Count - 1);
            if (list.Count is < 1 or > 4) return null;
            prefix = list.Count == 4 ? 24 : list.Count * 8;
            while (list.Count < 4) list.Add("0");
            parts = [.. list];
        }
        else
        {
            return null;
        }
        uint ip = 0;
        foreach (var p in parts)
        {
            if (!byte.TryParse(p, out var b) || p.Length > 3) return null;
            ip = (ip << 8) | b;
        }
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        ip &= mask;
        return $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}/{prefix}";
    }

    /// <summary>界面显示网段：/24、/16、/8 写成 <c>10.10.10.x</c> 这样，其他掩码显示 CIDR；无法识别的原样返回。</summary>
    public static string DisplayDhcpSubnet(string? value)
    {
        if (NormalizeDhcpSubnet(value) is not { Length: > 0 } cidr) return (value ?? string.Empty).Trim();
        var slash = cidr.IndexOf('/');
        var octets = cidr[..slash].Split('.');
        int keep = cidr[(slash + 1)..] switch { "24" => 3, "16" => 2, "8" => 1, _ => -1 };
        return keep < 0 ? cidr : string.Join('.', octets.Take(keep).Concat(Enumerable.Repeat("x", 4 - keep)));
    }

    /// <summary>配置是否把 <c>dhcp</c> 写成了网段（EasyTier 2.7.1 起支持）。语法错误时为 false。</summary>
    public static bool HasDhcpSubnet(string toml)
    {
        try { return ReadDhcpSubnet(new TomlDocumentEditor(toml)) is not null; }
        catch (FormatException) { return false; }
    }

    /// <summary>EasyTier 2.7.1 起新增的 [flags] 键（旧核心不认时由运行时降级剥离）。</summary>
    private static readonly string[] V271OnlyFlags =
    [
        "enable_udp_fec",
        "enable_udp_fec_kcp",
        "enable_udp_fec_quic",
        "disable_relay_data",
        "prefer_peer_relay"
    ];

    /// <summary>配置是否包含需要 EasyTier 2.7.1 及以上核心的新项（DHCP 网段、UDP FEC、禁止中转数据、优先节点中转）。语法错误时为 false。</summary>
    public static bool HasV271Features(string toml)
    {
        try
        {
            var doc = new TomlDocumentEditor(toml);
            if (ReadDhcpSubnet(doc) is not null) return true;
            return V271OnlyFlags.Any(key => doc.Contains("flags", key));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>旧核心不认 2.7.1 新项：把 <c>dhcp</c> 网段改回 <c>dhcp = true</c> 并移除 2.7.1 新增的 flags 键。</summary>
    public static string WithoutV271Features(string toml)
    {
        var doc = new TomlDocumentEditor(toml);
        if (ReadDhcpSubnet(doc) is not null) doc.Set("", "dhcp", "true");
        foreach (var key in V271OnlyFlags) doc.Remove("flags", key);
        return doc.Text;
    }

    /// <summary>旧核心不认 <c>dhcp</c> 网段：改回 <c>dhcp = true</c>（从默认网段或已有节点的网段分配）。</summary>
    public static string WithoutDhcpSubnet(string toml)
    {
        var doc = new TomlDocumentEditor(toml);
        if (ReadDhcpSubnet(doc) is not null) doc.Set("", "dhcp", "true");
        return doc.Text;
    }

    /// <exception cref="FormatException">TOML 语法错误，消息含行号。</exception>
    public static NetworkFormValues Read(string toml)
 => Read(new TomlDocumentEditor(toml));

    private static NetworkFormValues Read(TomlDocumentEditor doc) => new()
    {
        Peers = doc.GetArrayTableStrings("peer", "uri"),
        NetworkName = doc.GetString("network_identity", "network_name") ?? string.Empty,
        NetworkSecret = doc.GetString("network_identity", "network_secret") ?? string.Empty,
        Hostname = doc.GetString("", "hostname") ?? string.Empty,
        Dhcp = ReadDhcpSubnet(doc) is not null || doc.GetBool("", "dhcp"),
        DhcpSubnet = ReadDhcpSubnet(doc) ?? string.Empty,
        StaticIpv4 = NormalizeIpv4(doc.GetString("", "ipv4")),
        Protocol = doc.GetBool("flags", "enable_kcp_proxy") ? NetworkFormValues.ProtocolKcp
            : doc.GetBool("flags", "enable_quic_proxy") ? NetworkFormValues.ProtocolQuic
            : NetworkFormValues.ProtocolDefault,
        Fec = doc.GetBool("flags", "enable_udp_fec"),
        // 未写明时按默认开启处理，保存时会由 EnsureDefaults 补全
        GameCompat = doc.GetBool("flags", "use_smoltcp", true) && doc.GetBool("flags", "bind_device", true)
    };

    /// <summary>仅改写与表单取值不同的键，其余内容原样保留。</summary>
    public static string Apply(string toml, NetworkFormValues form)
    {
        var doc = new TomlDocumentEditor(toml);
        var current = Read(doc);

        if (form.NetworkName != current.NetworkName)
            doc.Set("network_identity", "network_name", TomlDocumentEditor.Quote(form.NetworkName));
        if (form.NetworkSecret != current.NetworkSecret)
            doc.Set("network_identity", "network_secret", TomlDocumentEditor.Quote(form.NetworkSecret));

        if (form.Hostname != current.Hostname)
        {
            if (form.Hostname.Length == 0) doc.Remove("", "hostname");
            else doc.Set("", "hostname", TomlDocumentEditor.Quote(form.Hostname));
        }

        if (!form.SameAddress(current))
        {
            doc.Set("", "dhcp", !form.Dhcp ? "false"
                : form.DhcpSubnet.Length > 0 ? TomlDocumentEditor.Quote(form.DhcpSubnet) : "true");
            if (form.Dhcp || form.StaticIpv4.Length == 0) doc.Remove("", "ipv4");
            else doc.Set("", "ipv4", TomlDocumentEditor.Quote(form.StaticIpv4));
        }

        if (!form.SamePeers(current))
            doc.SyncArrayTableStrings("peer", "uri", form.Peers.Distinct().ToList());

        if (form.Protocol != current.Protocol || form.Fec != current.Fec)
        {
            SetFlag(doc, "enable_kcp_proxy", form.Protocol == NetworkFormValues.ProtocolKcp);
            SetFlag(doc, "enable_quic_proxy", form.Protocol == NetworkFormValues.ProtocolQuic);
            SetFlag(doc, "enable_udp_fec", form.Fec);
            SetFlag(doc, "enable_udp_fec_kcp", form.Fec && form.Protocol == NetworkFormValues.ProtocolKcp);
            SetFlag(doc, "enable_udp_fec_quic", form.Fec && form.Protocol == NetworkFormValues.ProtocolQuic);
        }
        if (form.GameCompat != current.GameCompat)
        {
            doc.Set("flags", "use_smoltcp", form.GameCompat ? "true" : "false");
            // 关闭时不动 bind_device：核心本身默认绑定物理网卡，只有开启时才需要保证它为 true
            if (form.GameCompat) doc.Set("flags", "bind_device", "true");
        }
        return doc.Text;
    }

    private static void SetFlag(TomlDocumentEditor doc, string key, bool on)
    {
        if (on) doc.Set("flags", key, "true");
        else doc.Remove("flags", key);
    }

    /// <summary>
    /// 平台默认网卡名：Windows <see cref="TunDeviceName"/>，Linux <see cref="LinuxTunDeviceName"/>，
    /// macOS 为 null（由系统分配 utunN，配置中不写 dev_name）。
    /// </summary>
    public static string? GetDefaultDeviceName(HostOs os) => os switch
    {
        HostOs.Windows => TunDeviceName,
        HostOs.Linux => LinuxTunDeviceName,
        _ => null
    };

    /// <summary>补全未写明的客户端默认项：网卡名称（当前平台有默认值时）与 DefaultOnFlags；已写明的取值不变。</summary>
    public static string EnsureDefaults(string toml) => EnsureDefaults(toml, HostOsInfo.Current);

    /// <summary>
    /// 按指定平台补全默认项：Windows / Linux 未写明 dev_name 时写入该平台的默认网卡名；
    /// macOS 不写 dev_name（已写明的保留，启动时由 <see cref="PrepareRuntimeToml"/> 从运行时配置中删除）。
    /// </summary>
    public static string EnsureDefaults(string toml, HostOs os)
    {
        var doc = new TomlDocumentEditor(toml);
        if (GetDefaultDeviceName(os) is { } defaultName && string.IsNullOrWhiteSpace(doc.GetString("flags", "dev_name")))
        {
            doc.Set("flags", "dev_name", TomlDocumentEditor.Quote(defaultName));
        }
        foreach (var key in DefaultOnFlags)
        {
            if (!doc.Contains("flags", key)) doc.Set("flags", key, "true");
        }
        return doc.Text;
    }

    /// <summary>配置中写明的网卡名；未写明或为空白时返回 null。</summary>
    /// <exception cref="FormatException">TOML 语法错误。</exception>
    public static string? GetConfiguredDeviceName(string toml) =>
        new TomlDocumentEditor(toml).GetString("flags", "dev_name") is { } name && !string.IsNullOrWhiteSpace(name)
            ? name
            : null;

    /// <summary>配置中的网卡名；未写明时为当前平台的默认值（macOS 没有默认值，返回空串）。</summary>
    public static string GetDeviceName(string toml) =>
        GetConfiguredDeviceName(toml) ?? GetDefaultDeviceName(HostOsInfo.Current) ?? string.Empty;

    /// <summary>同名网卡无法被多个核心实例同时使用，冲突时追加序号。</summary>
    public static string MakeUniqueDeviceName(string name, IReadOnlyCollection<string> inUse)
    {
        var candidate = name;
        for (int i = 2; inUse.Contains(candidate, StringComparer.OrdinalIgnoreCase); i++)
        {
            candidate = $"{name}_{i}";
        }
        return candidate;
    }

    /// <summary>
    /// Linux：生成不与 <paramref name="inUse"/> 冲突、且不超过 <paramref name="maxBytes"/> 字节（UTF-8）的网卡名。
    /// 名称本身过长时截断；冲突时截断主体后追加 _2、_3…，保证加上序号后仍不超长。
    /// </summary>
    public static string MakeUniqueLinuxDeviceName(string name, IReadOnlyCollection<string> inUse, int maxBytes = LinuxMaxDeviceNameBytes)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 4);
        var candidate = TruncateUtf8(name, maxBytes);
        for (int i = 2; inUse.Contains(candidate, StringComparer.OrdinalIgnoreCase); i++)
        {
            var suffix = $"_{i}";
            candidate = TruncateUtf8(name, maxBytes - Encoding.UTF8.GetByteCount(suffix)) + suffix;
        }
        return candidate;
    }

    /// <summary>
    /// Linux 网卡名只用字母、数字、<c>_ . -</c>（与特权助手的校验一致）：其他字符（空格、/、:、中文等）替换为 _；
    /// 不含任何字母或数字时改用 <see cref="LinuxTunDeviceName"/>。
    /// </summary>
    public static string SanitizeLinuxDeviceName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        var sb = new StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '_');
        }
        var result = sb.ToString();
        return result.Any(char.IsAsciiLetterOrDigit) ? result : LinuxTunDeviceName;
    }

    /// <summary>按 UTF-8 字节数截断，不拆开多字节字符或代理对。</summary>
    public static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }
        int bytes = 0;
        int i = 0;
        while (i < value.Length)
        {
            int len = char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]) ? 2 : 1;
            int charBytes = Encoding.UTF8.GetByteCount(value.AsSpan(i, len));
            if (bytes + charBytes > maxBytes)
            {
                break;
            }
            bytes += charBytes;
            i += len;
        }
        return value[..i];
    }

    /// <summary>
    /// 当前平台启动核心时使用的网卡名：Windows 与 Linux 返回不与 <paramref name="inUse"/> 冲突的名称
    /// （Linux 不超过 15 字节）；macOS 由系统分配 utunN，返回 null（不传 --dev-name）。
    /// </summary>
    /// <exception cref="FormatException">TOML 语法错误。</exception>
    public static string? ResolveRuntimeDeviceName(string toml, IReadOnlyCollection<string> inUse) =>
        ResolveRuntimeDeviceName(toml, inUse, HostOsInfo.Current);

    /// <summary>
    /// 按指定平台计算启动核心时的网卡名：
    /// <list type="bullet">
    /// <item>Windows：配置的名称（缺省 <see cref="TunDeviceName"/>），冲突时追加序号（与 1.x 一致）；</item>
    /// <item>Linux：配置的名称（缺省或为 Windows 默认名时用 <see cref="LinuxTunDeviceName"/>），非法字符替换为 _，
    /// 连同序号不超过 15 字节且不与已用名冲突；</item>
    /// <item>macOS：null。</item>
    /// </list>
    /// </summary>
    public static string? ResolveRuntimeDeviceName(string toml, IReadOnlyCollection<string> inUse, HostOs os)
    {
        switch (os)
        {
            case HostOs.Windows:
                return MakeUniqueDeviceName(GetConfiguredDeviceName(toml) ?? TunDeviceName, inUse);
            case HostOs.Linux:
            {
                var configured = GetConfiguredDeviceName(toml)?.Trim();
                // Windows 上导出的配置带着 Windows 默认名（超长），在 Linux 上换成 Linux 默认名
                var name = configured is null || string.Equals(configured, TunDeviceName, StringComparison.OrdinalIgnoreCase)
                    ? LinuxTunDeviceName
                    : SanitizeLinuxDeviceName(configured);
                return MakeUniqueLinuxDeviceName(name, inUse);
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// 写入运行时配置文件前按平台调整 TOML：把 dev_name 设为 <paramref name="devName"/>（已相同时不改动），
    /// 为 null 时删除 dev_name（macOS）。其余内容与注释原样保留。
    /// </summary>
    /// <exception cref="FormatException">TOML 语法错误。</exception>
    public static string PrepareRuntimeToml(string toml, string? devName)
    {
        var doc = new TomlDocumentEditor(toml);
        if (devName is null)
        {
            doc.Remove("flags", "dev_name");
        }
        else if (!string.Equals(doc.GetString("flags", "dev_name"), devName, StringComparison.Ordinal))
        {
            doc.Set("flags", "dev_name", TomlDocumentEditor.Quote(devName));
        }
        return doc.Text;
    }

    /// <summary>补全配置、校验并刷新 profile 上的缓存字段。</summary>
    /// <exception cref="FormatException">TOML 语法错误或静态地址无效。</exception>
    public static void Store(NetworkProfile profile, string toml)
    {
        var final = EnsureDefaults(toml);
        var values = Read(final);
        ValidateIpv4(values);
        profile.ConfigToml = final;
        RefreshProfile(profile, values);
    }

    /// <summary>旧版配置或新建网络没有 TOML 时由结构化字段生成一份，已有 TOML 则补全默认项。返回配置是否变化。</summary>
    public static bool EnsureGenerated(NetworkProfile profile) => EnsureGenerated(profile, HostOsInfo.Current);

    /// <summary>同 <see cref="EnsureGenerated(NetworkProfile)"/>，按指定平台生成 / 补全默认网卡名。</summary>
    public static bool EnsureGenerated(NetworkProfile profile, HostOs os)
    {
        if (!string.IsNullOrWhiteSpace(profile.ConfigToml))
        {
            try
            {
                var completed = EnsureDefaults(profile.ConfigToml, os);
                bool changed = completed != TomlDocumentEditor.Normalize(profile.ConfigToml);
                profile.ConfigToml = completed;
                RefreshProfile(profile, Read(completed));
                return changed;
            }
            catch (FormatException)
            {
                return false;
            }
        }
        profile.ConfigToml = Generate(profile, os);
        profile.LegacyFields = null;
        RefreshProfile(profile, Read(profile.ConfigToml));
        return true;
    }

    /// <summary>启动网络前校验配置里的地址：拦截会导致 EasyTier / 系统无法连接的无效静态 IPv4（如末位 .0 / .255 或网段首尾地址）。</summary>
    public static void ValidateForStart(string toml)
    {
        var values = Read(toml);
        ValidateIpv4(values);
    }

    /// <summary>
    /// 校验静态 IPv4 地址；有效或为空时返回 null，否则返回原因说明。
    /// EasyTier 核心会将 /32 映射为 /24 挂载到虚拟网卡，且 smoltcp 用户态网络栈固定按 /24 处理；
    /// 网段地址（如末位 .0）或广播地址（如末位 .255）会导致网卡分配或连接失败。
    /// </summary>
    public static string? ValidateStaticIpv4Error(string? value, bool smoltcpEnabled = true)
    {
        var normalized = NormalizeIpv4(value);
        if (normalized.Length == 0) return null;

        var parts = normalized.Split('/');
        if (parts.Length != 2 || parts[0].Split('.').Length != 4 ||
            !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse(parts[1], out int prefix) || prefix is < 1 or > 32)
        {
            return Tr($"静态 IPv4 地址无效：{normalized}", $"Invalid static IPv4 address: {normalized}");
        }

        var octets = ip.GetAddressBytes();
        var shown = DisplayIpv4(normalized);
        if (octets[0] == 0)
        {
            return Tr($"静态 IPv4 地址无效（不能使用 0.x.x.x）：{shown}", $"Invalid static IPv4 address (0.x.x.x is not usable): {shown}");
        }
        if (octets[0] == 127)
        {
            return Tr($"静态 IPv4 地址不能使用回环网段 127.x.x.x：{shown}", $"Static IPv4 address cannot use loopback range 127.x.x.x: {shown}");
        }
        if (octets[0] >= 224)
        {
            return Tr($"静态 IPv4 地址不能使用组播或保留地址：{shown}", $"Static IPv4 address cannot use multicast or reserved addresses: {shown}");
        }

        // EasyTier 核心对 /32 统一按 /24 挂载网卡
        int effectivePrefix = prefix == 32 ? 24 : prefix;
        uint addr = (uint)((octets[0] << 24) | (octets[1] << 16) | (octets[2] << 8) | octets[3]);
        if (effectivePrefix <= 30)
        {
            uint hostMask = uint.MaxValue >> effectivePrefix;
            uint hostBits = addr & hostMask;
            if (hostBits == 0)
            {
                string example = $"{octets[0]}.{octets[1]}.{octets[2]}.{Math.Clamp(octets[3] + 1, 1, 254)}" + (prefix == 32 ? "" : $"/{prefix}");
                return octets[3] == 0
                    ? Tr($"静态 IPv4 地址 {shown} 最后一位不能为 0（该地址为网段地址，会导致无法连接），请改用 1 ~ 254（例如 {example}）",
                        $"Static IPv4 address {shown} cannot end in .0 (it's a network address and cannot connect). Use 1–254 instead (for example {example}).")
                    : Tr($"静态 IPv4 地址 {shown} 是 /{effectivePrefix} 的网段地址，无法用于连接，请改用网段内的主机地址（例如 {example}）",
                        $"Static IPv4 address {shown} is the network address of /{effectivePrefix} and cannot connect. Use a host address in the subnet instead (for example {example}).");
            }
            if (hostBits == hostMask)
            {
                string example = $"{octets[0]}.{octets[1]}.{octets[2]}.{Math.Clamp(octets[3] - 1, 1, 254)}" + (prefix == 32 ? "" : $"/{prefix}");
                return octets[3] == 255
                    ? Tr($"静态 IPv4 地址 {shown} 最后一位不能为 255（该地址为广播地址，会导致无法连接），请改用 1 ~ 254（例如 {example}）",
                        $"Static IPv4 address {shown} cannot end in .255 (it's a broadcast address and cannot connect). Use 1–254 instead (for example {example}).")
                    : Tr($"静态 IPv4 地址 {shown} 是 /{effectivePrefix} 的广播地址，无法用于连接，请改用网段内的主机地址（例如 {example}）",
                        $"Static IPv4 address {shown} is the broadcast address of /{effectivePrefix} and cannot connect. Use a host address in the subnet instead (for example {example}).");
            }
        }

        // EasyTier 用户态网络栈（smoltcp）按 /24 挂载接口，开启联机兼容时末位 .0 / .255 同样会导致连接异常
        if (smoltcpEnabled && octets[3] is 0 or 255)
        {
            string example = $"{octets[0]}.{octets[1]}.{octets[2]}.1" + (prefix == 32 ? "" : $"/{prefix}");
            return Tr(
                $"静态 IPv4 地址 {shown} 最后一位为 {octets[3]}，开启“联机兼容”（smoltcp）时会被视为网段/广播地址导致无法连接；请改用 1 ~ 254（例如 {example}）或关闭联机兼容",
                $"Static IPv4 address {shown} ends in .{octets[3]}, which breaks connections when Gaming compatibility (smoltcp) is enabled. Use 1–254 (for example {example}) or disable Gaming compatibility.");
        }

        return null;
    }

    private static void ValidateIpv4(NetworkFormValues values)
    {
        if (values.Dhcp)
        {
            if (values.DhcpSubnet.Length > 0 && NormalizeDhcpSubnet(values.DhcpSubnet) is null)
                throw new FormatException(Tr($"DHCP 网段无效：{values.DhcpSubnet}（例如 10.10.10.x）", $"Invalid DHCP range: {values.DhcpSubnet} (for example 10.10.10.x)"));
            return;
        }
        if (ValidateStaticIpv4Error(values.StaticIpv4, values.GameCompat) is { } err)
        {
            throw new FormatException(err);
        }
    }

    private static void RefreshProfile(NetworkProfile profile, NetworkFormValues values)
    {
        profile.NetworkName = values.NetworkName;
        profile.NetworkSecret = values.NetworkSecret;
        profile.Hostname = values.Hostname.Length == 0 ? Environment.MachineName : values.Hostname;
        profile.PeerUrls = [.. values.Peers];
        profile.Ipv4Mode = values.Dhcp ? "dhcp" : "static";
        if (values.StaticIpv4.Length > 0) profile.StaticIpv4 = values.StaticIpv4;
    }

    /// <summary>1.4.1 及以前为每个网络自动写入的监听端口。多个网络都监听 11010 时只有第一个能启动。</summary>
    public static readonly string[] LegacyDefaultListeners = ["tcp://0.0.0.0:11010", "udp://0.0.0.0:11010"];

    private static bool IsLegacyDefaultListeners(IEnumerable<string> listeners) =>
        listeners.Select(l => l.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(LegacyDefaultListeners);

    /// <summary>
    /// 一次性迁移：把旧版自动写入的默认监听改为不监听（listeners = []）。
    /// 用户自己改过的端口不受影响。返回配置是否变化。
    /// </summary>
    public static bool DisableLegacyDefaultListeners(NetworkProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ConfigToml)) return false;
        try
        {
            var doc = new TomlDocumentEditor(profile.ConfigToml);
            var listeners = doc.GetStringArray("", "listeners");
            if (listeners is null || !IsLegacyDefaultListeners(listeners)) return false;
            doc.Set("", "listeners", "[]");
            profile.ConfigToml = doc.Text;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false; // 解析不了的配置原样保留，绝不影响启动
        }
    }

    private static string Generate(NetworkProfile p, HostOs os)
    {
        var legacy = p.LegacyFields;
        bool noTun = LegacyBool(legacy, "no_tun");
        List<string> peers = LegacyString(legacy, "connection_mode") switch
        {
            "manual" => p.PeerUrls,
            "standalone" => [],
            "public" => [LegacyString(legacy, "public_server") ?? NetworkProfile.DefaultPeer],
            _ => p.PeerUrls
        };
        // 默认不监听端口：多个网络才能同时运行；旧版界面自动填的 11010 也视为未设置
        var legacyListeners = LegacyList(legacy, "listeners");
        List<string> listeners = legacyListeners is not null && !IsLegacyDefaultListeners(legacyListeners) ? legacyListeners : [];

        var sb = new StringBuilder();
        sb.Append($"instance_name = {Q(p.NetworkId)}\n");
        if (!string.IsNullOrWhiteSpace(p.Hostname)) sb.Append($"hostname = {Q(p.Hostname.Trim())}\n");
        // 旧版的无 TUN 模式从不申请虚拟 IP
        if (!noTun)
        {
            bool isStatic = p.Ipv4Mode == "static" && !string.IsNullOrWhiteSpace(p.StaticIpv4);
            // 新建网络默认以 DHCP 10.10.10.x（10.10.10.0/24）分配地址；从旧版迁移的网络沿用 dhcp = true
            string dhcpValue = legacy is null ? Q(DefaultNewNetworkDhcpSubnet) : "true";
            sb.Append(isStatic ? $"ipv4 = {Q(NormalizeIpv4(p.StaticIpv4))}\ndhcp = false\n" : $"dhcp = {dhcpValue}\n");
        }
        sb.Append($"listeners = [{string.Join(", ", listeners.Select(Q))}]\n");

        sb.Append($"\n[network_identity]\nnetwork_name = {Q(p.NetworkName)}\nnetwork_secret = {Q(p.NetworkSecret)}\n");

        foreach (var peer in peers.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct())
            sb.Append($"\n[[peer]]\nuri = {Q(peer)}\n");

        foreach (var cidr in LegacyList(legacy, "proxy_cidrs") ?? [])
        {
            // 旧版沿用 -n 参数，支持 "真实网段->映射网段"
            var parts = cidr.Split("->", StringSplitOptions.TrimEntries);
            sb.Append($"\n[[proxy_network]]\ncidr = {Q(parts[0])}\n");
            if (parts.Length == 2) sb.Append($"mapped_cidr = {Q(parts[1])}\n");
        }

        sb.Append("\n[flags]\n");
        if (GetDefaultDeviceName(os) is { } devName) sb.Append($"dev_name = {Q(devName)}\n");
        foreach (var flag in DefaultOnFlags) sb.Append($"{flag} = true\n");
        if (LegacyBool(legacy, "disable_encryption"))
            sb.Append("enable_encryption = false\n");
        else if (LegacyString(legacy, "encryption_algorithm") is { Length: > 0 } alg && alg != "aes-gcm")
            sb.Append($"encryption_algorithm = {Q(alg)}\n");
        if (legacy is not null && legacy.TryGetValue("mtu", out var m) && m.ValueKind == JsonValueKind.Number &&
            m.TryGetInt32(out int mtu) && mtu > 0 && mtu != 1360)
            sb.Append($"mtu = {mtu}\n");
        foreach (var flag in new[] { "latency_first", "enable_kcp_proxy", "enable_quic_proxy", "no_tun" })
        {
            if (LegacyBool(legacy, flag)) sb.Append($"{flag} = true\n");
        }
        // 新建的网络默认使用 QUIC 代理（“协议”默认 QUIC）；从旧版迁移的网络沿用原设置
        if (legacy is null) sb.Append("enable_quic_proxy = true\n");
        return sb.ToString();
    }

    private static string Q(string value) => TomlDocumentEditor.Quote(value);

    private static bool LegacyBool(Dictionary<string, JsonElement>? d, string key) =>
        d is not null && d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? LegacyString(Dictionary<string, JsonElement>? d, string key) =>
        d is not null && d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static List<string>? LegacyList(Dictionary<string, JsonElement>? d, string key) =>
        d is not null && d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).ToList()
            : null;
}
