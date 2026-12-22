using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyTierExt.Contracts.Models;

public sealed class HostNetworkStatus
{
    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = string.Empty;

    [JsonPropertyName("network_name")]
    public string NetworkName { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    [JsonPropertyName("ipv4")]
    public string Ipv4 { get; set; } = string.Empty;

    [JsonPropertyName("cidr")]
    public string Cidr { get; set; } = string.Empty;

    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("rx_bytes")]
    public long RxBytes { get; set; }

    [JsonPropertyName("tx_bytes")]
    public long TxBytes { get; set; }

    [JsonPropertyName("uptime_sec")]
    public long UptimeSec { get; set; }

    [JsonPropertyName("peer_count")]
    public int PeerCount { get; set; }

    /// <summary>
    /// 用户在该网络的高级设置中勾选了“完全信任该网络”（主程序 2.2.3 起）：该网络内的设备使用插件时无需配对、无需本机同意。
    /// 旧主程序不发送此字段，按 false 处理。
    /// </summary>
    [JsonPropertyName("trusted")]
    public bool Trusted { get; set; }

    /// <summary>
    /// 该网络在主程序配置中启用了 EasyTier 底层 UDP FEC（enable_udp_fec = true）：
    /// 插件（如屏幕共享）据此自动关闭应用层视频 FEC 与音频冗余，避免与主程序底层 FEC 嵌套。旧主程序不发送此字段，按 false 处理。
    /// </summary>
    [JsonPropertyName("udp_fec")]
    public bool UdpFec { get; set; }
}

public sealed class HostPeerInfo
{
    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = string.Empty;

    [JsonPropertyName("network_name")]
    public string NetworkName { get; set; } = string.Empty;

    [JsonPropertyName("peer_id")]
    public string PeerId { get; set; } = string.Empty;

    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("ipv4")]
    public string Ipv4 { get; set; } = string.Empty;

    [JsonPropertyName("route_type")]
    public string RouteType { get; set; } = "relay";

    [JsonPropertyName("latency_ms")]
    public string LatencyMs { get; set; } = "-";

    [JsonPropertyName("loss_rate")]
    public string LossRate { get; set; } = "-";

    [JsonPropertyName("nat_type")]
    public string NatType { get; set; } = "-";

    [JsonPropertyName("tunnel_proto")]
    public string TunnelProto { get; set; } = "-";

    [JsonPropertyName("rx_bytes")]
    public string RxBytes { get; set; } = "-";

    [JsonPropertyName("tx_bytes")]
    public string TxBytes { get; set; } = "-";

    [JsonPropertyName("is_self")]
    public bool IsSelf { get; set; }
}

public sealed class ServicePeerInfo
{
    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = string.Empty;

    [JsonPropertyName("network_name")]
    public string NetworkName { get; set; } = string.Empty;

    [JsonPropertyName("ipv4")]
    public string Ipv4 { get; set; } = string.Empty;

    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("route_type")]
    public string RouteType { get; set; } = "relay";

    [JsonPropertyName("latency_ms")]
    public string LatencyMs { get; set; } = "-";

    [JsonPropertyName("port")]
    public int Port { get; set; }

    [JsonPropertyName("proto")]
    public string Proto { get; set; } = "tcp";

    [JsonPropertyName("meta")]
    public JsonElement Meta { get; set; }

    /// <summary>
    /// 对端主程序的统一端口网关（65000），且对端插件已在网关登记了与插件 ID 同名的服务；0 表示对端是旧版本或未接入网关，
    /// 这时仍连 <see cref="Port"/>（旧端口）。主程序 3.0.0 起。
    /// </summary>
    [JsonPropertyName("gateway_port")]
    public int GatewayPort { get; set; }
}

/// <summary>界面上显示的网络名：有网络备注时用备注，否则用真实网络名（主程序 3.0.4 起，插件收到的 network_name 也是它）。</summary>
public static class NetworkLabel
{
    public static string Of(string? displayName, string? networkName) =>
        string.IsNullOrWhiteSpace(displayName) ? networkName ?? string.Empty : displayName.Trim();
}
