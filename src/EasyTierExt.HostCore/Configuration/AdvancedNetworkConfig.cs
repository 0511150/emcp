using System.Globalization;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>高级设置里的一个功能开关：对应 TOML 中的一个布尔键（<see cref="Inverted"/> 时界面勾选表示该键为 false）。</summary>
/// <param name="Section">所在表，<c>flags</c> 或顶层（空串）。</param>
/// <param name="CoreDefault">键不存在时核心采用的值。</param>
public sealed record AdvancedFlag(string Section, string Key, string Label, string Tip, bool CoreDefault = false, bool Inverted = false);

/// <summary>端口转发：本地 <see cref="Bind"/> 转发到虚拟网络中的 <see cref="Destination"/>。</summary>
public sealed record PortForwardEntry(string Proto, string Bind, string Destination);

/// <summary>访问控制规则（<c>[[acl.acl_v1.chains.rules]]</c>）。</summary>
public sealed record AclRule
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public string Action { get; init; } = AdvancedNetworkConfig.AclAllow;
    public string Protocol { get; init; } = AdvancedNetworkConfig.AclAnyProtocol;
    public uint Priority { get; init; }
    public IReadOnlyList<string> SourceIps { get; init; } = [];
    public IReadOnlyList<string> DestinationIps { get; init; } = [];
    public IReadOnlyList<string> SourcePorts { get; init; } = [];
    public IReadOnlyList<string> Ports { get; init; } = [];

    /// <summary>界面不编辑的其他键（限速、分组等），原样保留。</summary>
    public IReadOnlyList<(string Key, string Raw)> Extra { get; init; } = [];
}

/// <summary>访问控制规则链（<c>[[acl.acl_v1.chains]]</c>）。</summary>
public sealed record AclChain
{
    public string Name { get; init; } = string.Empty;
    public string ChainType { get; init; } = AdvancedNetworkConfig.AclInbound;
    public string Description { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public string DefaultAction { get; init; } = AdvancedNetworkConfig.AclAllow;
    public IReadOnlyList<AclRule> Rules { get; init; } = [];
    public IReadOnlyList<(string Key, string Raw)> Extra { get; init; } = [];
}

/// <summary>访问控制声明分组（<c>[[acl.acl_v1.group.declares]]</c>）。</summary>
public sealed record AclGroupDeclare(string GroupName, string GroupSecret);

/// <summary>访问控制分组配置（<c>[acl.acl_v1.group]</c>）：声明分组与当前节点所属分组。</summary>
public sealed record AclGroupConfig(IReadOnlyList<AclGroupDeclare> Declares, IReadOnlyList<string> Members);

/// <summary>
/// 高级设置表单与 TOML 的读写：每个方法读或改写一份 TOML 文本中的对应键，其余内容（注释、未识别字段）原样保留。
/// 普通设置已有的项（节点名、地址、Peer、KCP / QUIC 代理、用户态协议栈 / 绑定物理网卡）不在这里重复。
/// </summary>
public static class AdvancedNetworkConfig
{
    public const string AclInbound = "Inbound";
    public const string AclOutbound = "Outbound";
    public const string AclForward = "Forward";
    public const string AclAllow = "Allow";
    public const string AclDrop = "Drop";
    public const string AclAnyProtocol = "Any";

    /// <summary>规则链类型与显示名。</summary>
    public static (string Type, string Label)[] ChainTypes => [(AclInbound, Tr("入站", "Inbound")), (AclOutbound, Tr("出站", "Outbound")), (AclForward, Tr("转发", "Forward"))];

    /// <summary>规则协议与显示名。</summary>
    public static (string Value, string Label)[] Protocols => [(AclAnyProtocol, Tr("任意", "Any")), ("TCP", "TCP"), ("UDP", "UDP"), ("ICMP", "ICMP"), ("ICMPv6", "ICMPv6")];

    /// <summary>VPN Portal 开启时的默认客户端网段与监听地址。</summary>
    public const string DefaultVpnPortalCidr = "10.14.14.0/24";
    public const string DefaultVpnPortalListen = "0.0.0.0:11013";
    public const int DefaultSocks5Port = 1080;

    /// <summary>界面上的功能开关（标签与说明随当前语言）。</summary>
    public static IReadOnlyList<AdvancedFlag> Flags =>
    [
        new("flags", "latency_first", Tr("开启延迟优先模式", "Latency-first mode"), Tr("尽量走延迟最低的路径转发流量，默认走跳数最少的路径", "Route traffic over the lowest-latency path instead of the fewest hops")),
        new("flags", "enable_ipv6", Tr("禁用 IPv6", "Disable IPv6"), Tr("不使用 IPv6 连接其他节点", "Don't use IPv6 to connect to other peers"), CoreDefault: true, Inverted: true),
        new("", "ipv6_public_addr_auto", Tr("自动获取公网 IPv6", "Get a public IPv6 automatically"), Tr("从共享了公网 IPv6 子网的节点自动获取一个公网 IPv6 地址", "Get a public IPv6 address from a peer that shares a public IPv6 subnet")),
        new("flags", "disable_kcp_input", Tr("禁用 KCP 输入", "Disable KCP input"), Tr("不允许其他节点用 KCP 代理访问本节点，对方改用原始 TCP", "Don't let other peers reach this device through the KCP proxy; they use plain TCP instead")),
        new("flags", "disable_quic_input", Tr("禁用 QUIC 输入", "Disable QUIC input"), Tr("不允许其他节点用 QUIC 代理访问本节点，对方改用原始 TCP", "Don't let other peers reach this device through the QUIC proxy; they use plain TCP instead")),
        new("flags", "disable_p2p", Tr("禁用 P2P", "Disable P2P"), Tr("不主动与其他节点直连，流量经中转节点转发（标记了需要 P2P 的节点除外）", "Don't connect directly to other peers; traffic goes through relay peers (except peers marked as needing P2P)")),
        new("flags", "p2p_only", Tr("仅 P2P", "P2P only"), Tr("只与已经直连的节点通信，不经中转", "Only talk to directly connected peers, never through relays")),
        new("flags", "lazy_p2p", Tr("延迟 P2P", "Lazy P2P"), Tr("有流量要发给某个节点时才尝试与它直连", "Only try a direct connection to a peer when there is traffic for it")),
        new("flags", "no_tun", Tr("无 TUN 模式", "No TUN mode"), Tr("不创建虚拟网卡，本机不能直接访问虚拟网络，只能通过子网代理等方式被访问", "Don't create a virtual adapter; this device can't access the virtual network directly and can only be reached through subnet proxies and similar")),
        new("flags", "enable_exit_node", Tr("启用出口节点", "Enable exit node"), Tr("允许其他节点把本节点设为出口，经本节点访问外网", "Let other peers use this device as an exit node to reach the internet")),
        new("flags", "relay_all_peer_rpc", Tr("转发 RPC 包", "Relay RPC packets"), Tr("即使对方不在网络白名单中也转发它的 RPC 包，帮助白名单外的节点建立 P2P", "Relay RPC packets even for peers not in the network whitelist, helping them set up P2P")),
        new("flags", "need_p2p", Tr("需要 P2P", "Need P2P"), Tr("即使其他节点开了延迟 P2P，也要求它们主动与本节点直连", "Ask other peers to connect directly to this device even if they use lazy P2P")),
        new("flags", "multi_thread", Tr("启用多线程", "Multi-threading"), Tr("核心使用多线程运行", "Run the core with multiple threads"), CoreDefault: true),
        new("flags", "proxy_forward_by_system", Tr("系统转发", "System forwarding"), Tr("子网代理的数据包交给系统内核转发，不用内置 NAT", "Let the system kernel forward subnet proxy packets instead of the built-in NAT")),
        new("flags", "enable_encryption", Tr("禁用加密", "Disable encryption"), Tr("节点之间通信不加密，必须与其他节点一致", "Don't encrypt traffic between peers; must match the other peers"), CoreDefault: true, Inverted: true),
        new("flags", "disable_tcp_hole_punching", Tr("禁用 TCP 打洞", "Disable TCP hole punching"), Tr("不尝试 TCP 打洞直连", "Don't try TCP hole punching for direct connections")),
        new("flags", "disable_udp_hole_punching", Tr("禁用 UDP 打洞", "Disable UDP hole punching"), Tr("不尝试 UDP 打洞直连", "Don't try UDP hole punching for direct connections")),
        new("flags", "enable_udp_broadcast_relay", Tr("UDP 广播中继", "UDP broadcast relay"), Tr("仅 Windows：把本机的 UDP 广播转发给其他节点，帮助局域网游戏发现房间", "Windows only: relay this device's UDP broadcasts to other peers so LAN games can find rooms")),
        new("flags", "disable_upnp", Tr("禁用 UPnP", "Disable UPnP"), Tr("不使用 UPnP / NAT-PMP 自动映射监听端口", "Don't use UPnP / NAT-PMP to map listening ports automatically")),
        new("flags", "disable_sym_hole_punching", Tr("禁用对称 NAT 打洞", "Disable symmetric NAT hole punching"), Tr("不对对称 NAT（NAT4）尝试生日攻击式打洞，这种方式可能被运营商拦截", "Don't try birthday-style hole punching for symmetric NAT (NAT4); ISPs may block it")),
        new("flags", "accept_dns", Tr("启用魔法 DNS", "Enable magic DNS"), Tr("可用 节点名.et.net 访问其他节点；会修改系统 DNS 设置", "Reach other peers as hostname.et.net; changes the system DNS settings")),
        new("flags", "private_mode", Tr("启用私有模式", "Private mode"), Tr("只允许网络密钥相同的节点经本节点中转", "Only relay for peers with the same network secret")),
        new("flags", "disable_relay_data", Tr("禁止中转数据", "Disable data relay"), Tr("只转发控制信令，不为其他节点中转数据流量（需要 EasyTier 2.7.1 及以上核心）", "Only relay control packets; do not relay data traffic for other peers (needs EasyTier 2.7.1 or later)")),
        new("flags", "prefer_peer_relay", Tr("优先节点中转", "Prefer peer relay"), Tr("优先通过已中转到目标的同网直连节点转发，减少重复建立直连（需要 EasyTier 2.7.1 及以上核心）", "Prefer direct credential peers that already relay to the destination (needs EasyTier 2.7.1 or later)")),
    ];

    // ---------------- 功能开关 ----------------

    /// <summary>界面上的勾选状态。</summary>
    public static bool GetFlag(string toml, AdvancedFlag flag)
    {
        bool raw = new TomlDocumentEditor(toml).GetBool(flag.Section, flag.Key, flag.CoreDefault);
        return flag.Inverted ? !raw : raw;
    }

    /// <summary>按界面勾选状态写入（总是写明取值，避免保存时补全的默认值把它改回去）。</summary>
    public static string SetFlag(string toml, AdvancedFlag flag, bool isChecked)
    {
        var doc = new TomlDocumentEditor(toml);
        bool raw = flag.Inverted ? !isChecked : isChecked;
        doc.Set(flag.Section, flag.Key, raw ? "true" : "false");
        return doc.Text;
    }

    // ---------------- 单值 ----------------

    public static string GetString(string toml, string section, string key) =>
        new TomlDocumentEditor(toml).GetString(section, key) ?? string.Empty;

    /// <summary>写入字符串；空串时删除该键（采用核心默认值）。</summary>
    public static string SetString(string toml, string section, string key, string? value)
    {
        var doc = new TomlDocumentEditor(toml);
        var v = (value ?? string.Empty).Trim();
        if (v.Length == 0) doc.Remove(section, key);
        else doc.Set(section, key, TomlDocumentEditor.Quote(v));
        return doc.Text;
    }

    /// <summary>键是否写明（用于“点击开启”类选项的开关状态）。</summary>
    public static bool Has(string toml, string section, string key) => new TomlDocumentEditor(toml).Contains(section, key);

    public static string Remove(string toml, string section, string key)
    {
        var doc = new TomlDocumentEditor(toml);
        doc.Remove(section, key);
        return doc.Text;
    }

    /// <summary>整数（MTU 等）；没写或不是整数时为空串。</summary>
    public static string GetNumber(string toml, string section, string key)
    {
        var raw = new TomlDocumentEditor(toml).GetRaw(section, key);
        return raw is not null && ulong.TryParse(raw.Replace("_", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
    }

    /// <summary>写入整数；空串删除该键，不是非负整数时不改动并返回 null。</summary>
    public static string? SetNumber(string toml, string section, string key, string? value)
    {
        var v = (value ?? string.Empty).Trim();
        var doc = new TomlDocumentEditor(toml);
        if (v.Length == 0)
        {
            doc.Remove(section, key);
            return doc.Text;
        }
        if (!ulong.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        doc.Set(section, key, n.ToString(CultureInfo.InvariantCulture));
        return doc.Text;
    }

    /// <summary>实例接收限速：界面以 Mbit/s 显示，TOML 中为字节/秒。</summary>
    public static string GetRecvLimitMbps(string toml)
    {
        var bytes = GetNumber(toml, "flags", "instance_recv_bps_limit");
        return bytes.Length == 0 ? string.Empty : (ulong.Parse(bytes, CultureInfo.InvariantCulture) / 125_000d).ToString("0.##", CultureInfo.InvariantCulture);
    }

    public static string? SetRecvLimitMbps(string toml, string? mbps)
    {
        var v = (mbps ?? string.Empty).Trim();
        if (v.Length == 0) return SetNumber(toml, "flags", "instance_recv_bps_limit", null);
        if (!double.TryParse(v, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var m) || m <= 0) return null;
        return SetNumber(toml, "flags", "instance_recv_bps_limit", ((ulong)Math.Round(m * 125_000)).ToString(CultureInfo.InvariantCulture));
    }

    // ---------------- 字符串数组 ----------------

    /// <summary>字符串数组键（listeners、routes、exit_nodes、mapped_listeners）；没写时为空列表。</summary>
    public static List<string> GetList(string toml, string key) => new TomlDocumentEditor(toml).GetStringArray("", key) ?? [];

    /// <summary>
    /// 写入字符串数组。<paramref name="keepEmpty"/>：为空时仍写 <c>key = []</c>（如 listeners 的“不监听”），否则删除该键。
    /// </summary>
    public static string SetList(string toml, string key, IEnumerable<string> values, bool keepEmpty = false)
    {
        var list = values.Select(v => v.Trim()).Where(v => v.Length > 0).Distinct().ToList();
        var doc = new TomlDocumentEditor(toml);
        if (list.Count == 0 && !keepEmpty) doc.Remove("", key);
        else doc.Set("", key, TomlDocumentEditor.StringArray(list));
        return doc.Text;
    }

    // ---------------- 子网代理 ----------------

    /// <summary>子网代理：<c>[[proxy_network]]</c>，映射写成 <c>网段->映射网段</c>。</summary>
    public static List<string> GetProxyNetworks(string toml) =>
        new TomlDocumentEditor(toml).GetTables()
            .Where(t => t.IsArray && t.Name == "proxy_network")
            .Select(t =>
            {
                var cidr = Str(t.Raw("cidr"));
                var mapped = Str(t.Raw("mapped_cidr"));
                return mapped.Length > 0 ? $"{cidr}->{mapped}" : cidr;
            })
            .Where(s => s.Length > 0)
            .ToList();

    public static string SetProxyNetworks(string toml, IEnumerable<string> entries)
    {
        var doc = new TomlDocumentEditor(toml);
        doc.RemoveTables(n => n == "proxy_network");
        var sb = new StringBuilder();
        foreach (var e in entries.Select(e => e.Trim()).Where(e => e.Length > 0).Distinct())
        {
            var parts = e.Split("->", 2, StringSplitOptions.TrimEntries);
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("[[proxy_network]]\n").Append("cidr = ").Append(TomlDocumentEditor.Quote(parts[0])).Append('\n');
            if (parts.Length == 2 && parts[1].Length > 0) sb.Append("mapped_cidr = ").Append(TomlDocumentEditor.Quote(parts[1])).Append('\n');
        }
        doc.AppendTables(sb.ToString());
        return doc.Text;
    }

    // ---------------- VPN Portal (WireGuard) ----------------

    /// <summary>VPN Portal（<c>[vpn_portal_config]</c>）；没开或 <c>enabled = false</c> 时为 null。</summary>
    public static (string ClientCidr, string Listen)? GetVpnPortal(string toml)
    {
        var doc = new TomlDocumentEditor(toml);
        var t = doc.GetTables().FirstOrDefault(t => !t.IsArray && t.Name == "vpn_portal_config");
        if (t is null || !Bool(t.Raw("enabled"), true)) return null;
        return (Str(t.Raw("client_cidr")), Str(t.Raw("wireguard_listen")));
    }

    /// <summary>写入或删除（<paramref name="portal"/> 为 null）VPN Portal（EasyTier 2.7.1 格式：enabled + wireguard_listen，不写已移除的 client_cidr）。</summary>
    public static string SetVpnPortal(string toml, (string ClientCidr, string Listen)? portal)
    {
        var doc = new TomlDocumentEditor(toml);
        if (portal is not { } p)
        {
            doc.RemoveTables(n => n == "vpn_portal_config");
            doc.Remove("", "vpn_portal_config");
            return doc.Text;
        }
        doc.Remove("vpn_portal_config", "client_cidr");
        doc.Set("vpn_portal_config", "enabled", "true");
        doc.Set("vpn_portal_config", "wireguard_listen", TomlDocumentEditor.Quote(p.Listen.Trim()));
        return doc.Text;
    }

    // ---------------- socks5 ----------------

    /// <summary>socks5 服务器端口（<c>socks5_proxy = "socks5://0.0.0.0:端口"</c>）；没开时为 null。</summary>
    public static int? GetSocks5Port(string toml)
    {
        var url = new TomlDocumentEditor(toml).GetString("", "socks5_proxy");
        if (url is null) return null;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Port > 0 ? u.Port : DefaultSocks5Port;
    }

    public static string SetSocks5Port(string toml, int? port)
    {
        var doc = new TomlDocumentEditor(toml);
        if (port is not { } p) doc.Remove("", "socks5_proxy");
        else doc.Set("", "socks5_proxy", TomlDocumentEditor.Quote($"socks5://0.0.0.0:{p}"));
        return doc.Text;
    }

    // ---------------- 端口转发 ----------------

    public static List<PortForwardEntry> GetPortForwards(string toml) =>
        new TomlDocumentEditor(toml).GetTables()
            .Where(t => t.IsArray && t.Name == "port_forward")
            .Select(t => new PortForwardEntry(Str(t.Raw("proto")) is { Length: > 0 } p ? p.ToLowerInvariant() : "tcp", Str(t.Raw("bind_addr")), Str(t.Raw("dst_addr"))))
            .ToList();

    /// <summary>写入端口转发；本地或目标地址为空的条目不写。</summary>
    public static string SetPortForwards(string toml, IEnumerable<PortForwardEntry> entries)
    {
        var doc = new TomlDocumentEditor(toml);
        doc.RemoveTables(n => n == "port_forward");
        var sb = new StringBuilder();
        foreach (var e in entries.Where(e => e.Bind.Trim().Length > 0 && e.Destination.Trim().Length > 0))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("[[port_forward]]\n")
                .Append("bind_addr = ").Append(TomlDocumentEditor.Quote(e.Bind.Trim())).Append('\n')
                .Append("dst_addr = ").Append(TomlDocumentEditor.Quote(e.Destination.Trim())).Append('\n')
                .Append("proto = ").Append(TomlDocumentEditor.Quote(e.Proto == "udp" ? "udp" : "tcp")).Append('\n');
        }
        doc.AppendTables(sb.ToString());
        return doc.Text;
    }

    /// <summary>端口转发地址是否为 IP:端口（IPv6 写作 [::]:端口）。</summary>
    public static bool IsSocketAddress(string? value) => System.Net.IPEndPoint.TryParse((value ?? string.Empty).Trim(), out var ep) && ep.Port > 0;

    // ---------------- 访问控制 ----------------

    private const string ChainsTable = "acl.acl_v1.chains";
    private const string RulesTable = "acl.acl_v1.chains.rules";
    private const string GroupTable = "acl.acl_v1.group";
    private const string GroupDeclaresTable = "acl.acl_v1.group.declares";

    /// <summary>读取访问控制分组配置（声明分组与节点所属分组）。</summary>
    public static AclGroupConfig GetAclGroups(string toml)
    {
        var doc = new TomlDocumentEditor(toml);
        var members = doc.GetStringArray(GroupTable, "members") ?? [];
        var declares = doc.GetTables()
            .Where(t => t.IsArray && t.Name == GroupDeclaresTable)
            .Select(t => new AclGroupDeclare(Str(t.Raw("group_name")), Str(t.Raw("group_secret"))))
            .Where(d => d.GroupName.Length > 0)
            .ToList();
        return new AclGroupConfig(declares, members);
    }

    /// <summary>写入访问控制分组配置；声明分组与成员均为空时删除相关表，不影响规则链。</summary>
    public static string SetAclGroups(string toml, AclGroupConfig groups)
    {
        var doc = new TomlDocumentEditor(toml);
        doc.RemoveTables(n => n is GroupTable or GroupDeclaresTable);
        var declares = groups.Declares
            .Select(d => new AclGroupDeclare(d.GroupName.Trim(), d.GroupSecret.Trim()))
            .Where(d => d.GroupName.Length > 0)
            .ToList();
        var members = groups.Members
            .Select(m => m.Trim())
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (declares.Count == 0 && members.Count == 0) return doc.Text;

        var sb = new StringBuilder();
        if (members.Count > 0)
        {
            sb.Append('[').Append(GroupTable).Append("]\n");
            Line(sb, "members", TomlDocumentEditor.StringArray(members));
        }
        foreach (var d in declares)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("[[").Append(GroupDeclaresTable).Append("]]\n");
            Line(sb, "group_name", TomlDocumentEditor.Quote(d.GroupName));
            Line(sb, "group_secret", TomlDocumentEditor.Quote(d.GroupSecret));
        }
        doc.AppendTables(sb.ToString());
        return doc.Text;
    }

    /// <summary>规则链（按 TOML 中的顺序，规则归属于它前面最近的规则链）。分组等其他 ACL 配置不在这里读写。</summary>
    public static List<AclChain> GetAclChains(string toml)
    {
        var chains = new List<AclChain>();
        List<AclRule>? rules = null;
        foreach (var t in new TomlDocumentEditor(toml).GetTables())
        {
            if (t.IsArray && t.Name == ChainsTable)
            {
                if (rules is not null) chains[^1] = chains[^1] with { Rules = rules };
                rules = [];
                chains.Add(new AclChain
                {
                    Name = Str(t.Raw("name")),
                    ChainType = EnumName(ChainTypeNumbers, t.Raw("chain_type"), AclInbound),
                    Description = Str(t.Raw("description")),
                    Enabled = Bool(t.Raw("enabled"), true),
                    DefaultAction = EnumName(ActionNumbers, t.Raw("default_action"), AclAllow),
                    Extra = t.Entries.Where(e => e.Key is not ("name" or "chain_type" or "description" or "enabled" or "default_action")).ToList()
                });
            }
            else if (t.IsArray && t.Name == RulesTable && rules is not null)
            {
                rules.Add(new AclRule
                {
                    Name = Str(t.Raw("name")),
                    Description = Str(t.Raw("description")),
                    Enabled = Bool(t.Raw("enabled"), true),
                    Action = EnumName(ActionNumbers, t.Raw("action"), AclAllow),
                    Protocol = EnumName(ProtocolNumbers, t.Raw("protocol"), AclAnyProtocol),
                    Priority = uint.TryParse(t.Raw("priority"), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) ? pr : 0,
                    SourceIps = List(t.Raw("source_ips")),
                    DestinationIps = List(t.Raw("destination_ips")),
                    SourcePorts = List(t.Raw("source_ports")),
                    Ports = List(t.Raw("ports")),
                    Extra = t.Entries.Where(e => e.Key is not ("name" or "description" or "enabled" or "action" or "protocol" or "priority"
                        or "source_ips" or "destination_ips" or "source_ports" or "ports")).ToList()
                });
            }
        }
        if (rules is not null && chains.Count > 0) chains[^1] = chains[^1] with { Rules = rules };
        return chains;
    }

    /// <summary>重写全部规则链（分组 <c>[acl.acl_v1.group]</c> 等其他 ACL 配置保留不动）。</summary>
    public static string SetAclChains(string toml, IEnumerable<AclChain> chains)
    {
        var doc = new TomlDocumentEditor(toml);
        doc.RemoveTables(n => n is ChainsTable or RulesTable);
        var sb = new StringBuilder();
        foreach (var c in chains)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("[[").Append(ChainsTable).Append("]]\n");
            Line(sb, "name", TomlDocumentEditor.Quote(c.Name));
            Line(sb, "chain_type", EnumNumber(ChainTypeNumbers, c.ChainType));
            if (c.Description.Length > 0) Line(sb, "description", TomlDocumentEditor.Quote(c.Description));
            Line(sb, "enabled", c.Enabled ? "true" : "false");
            Line(sb, "default_action", EnumNumber(ActionNumbers, c.DefaultAction));
            foreach (var (k, raw) in c.Extra) Line(sb, k, raw);
            foreach (var r in c.Rules)
            {
                sb.Append("\n[[").Append(RulesTable).Append("]]\n");
                Line(sb, "name", TomlDocumentEditor.Quote(r.Name));
                if (r.Description.Length > 0) Line(sb, "description", TomlDocumentEditor.Quote(r.Description));
                if (r.Priority > 0) Line(sb, "priority", r.Priority.ToString(CultureInfo.InvariantCulture));
                Line(sb, "enabled", r.Enabled ? "true" : "false");
                Line(sb, "protocol", EnumNumber(ProtocolNumbers, r.Protocol));
                if (r.Ports.Count > 0) Line(sb, "ports", TomlDocumentEditor.StringArray(r.Ports));
                if (r.SourceIps.Count > 0) Line(sb, "source_ips", TomlDocumentEditor.StringArray(r.SourceIps));
                if (r.DestinationIps.Count > 0) Line(sb, "destination_ips", TomlDocumentEditor.StringArray(r.DestinationIps));
                if (r.SourcePorts.Count > 0) Line(sb, "source_ports", TomlDocumentEditor.StringArray(r.SourcePorts));
                Line(sb, "action", EnumNumber(ActionNumbers, r.Action));
                foreach (var (k, raw) in r.Extra) Line(sb, k, raw);
            }
        }
        doc.AppendTables(sb.ToString());
        return doc.Text;
    }

    /// <summary>规则的匹配条件摘要（规则列表“匹配”列），如“TCP · 10.0.0.0/24 → 10.0.0.2 :80”。</summary>
    public static string DescribeMatch(AclRule r)
    {
        var parts = new List<string> { Protocols.FirstOrDefault(p => p.Value == r.Protocol).Label ?? r.Protocol };
        string src = r.SourceIps.Count > 0 ? string.Join(",", r.SourceIps) : Tr("任意", "Any");
        string dst = r.DestinationIps.Count > 0 ? string.Join(",", r.DestinationIps) : Tr("任意", "Any");
        if (r.SourcePorts.Count > 0) src += ":" + string.Join(",", r.SourcePorts);
        if (r.Ports.Count > 0) dst += ":" + string.Join(",", r.Ports);
        parts.Add($"{src} → {dst}");
        return string.Join(" · ", parts);
    }

    /// <summary>逗号 / 空格分隔的列表（IP、端口）。</summary>
    public static List<string> SplitList(string? text) =>
        (text ?? string.Empty).Split([',', '，', ' ', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    // ACL 的枚举：核心 2.6.x 只接受数字（protobuf 枚举值），新版核心与官方配置生成器写名称。写数字，读两种写法。
    private static readonly (string Name, int Number)[] ChainTypeNumbers = [(AclInbound, 1), (AclOutbound, 2), (AclForward, 3)];
    private static readonly (string Name, int Number)[] ActionNumbers = [(AclAllow, 1), (AclDrop, 2)];
    private static readonly (string Name, int Number)[] ProtocolNumbers = [("TCP", 1), ("UDP", 2), ("ICMP", 3), ("ICMPv6", 4), (AclAnyProtocol, 5)];

    private static string EnumNumber((string Name, int Number)[] map, string name) =>
        map.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)).Number is var n and > 0
            ? n.ToString(CultureInfo.InvariantCulture)
            : map[0].Number.ToString(CultureInfo.InvariantCulture);

    private static string EnumName((string Name, int Number)[] map, string? raw, string fallback)
    {
        if (raw is null) return fallback;
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            return map.FirstOrDefault(m => m.Number == n).Name ?? fallback;
        var s = Str(raw);
        return map.FirstOrDefault(m => string.Equals(m.Name, s, StringComparison.OrdinalIgnoreCase)).Name ?? fallback;
    }

    private static void Line(StringBuilder sb, string key, string raw) => sb.Append(key).Append(" = ").Append(raw).Append('\n');

    private static string Str(string? raw) => raw is null ? string.Empty : TomlDocumentEditor.ParseStringValue(raw) ?? string.Empty;

    private static bool Bool(string? raw, bool fallback) => raw switch { "true" => true, "false" => false, _ => fallback };

    private static List<string> List(string? raw) => raw is null ? [] : TomlDocumentEditor.ParseStringArrayValue(raw);
}
