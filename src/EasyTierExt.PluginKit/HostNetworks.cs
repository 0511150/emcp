using System.Globalization;
using System.Net;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>宿主网络列表（<c>host.getNetworks</c> / <c>event.networksChanged</c>）的常用换算。</summary>
public static class HostNetworks
{
    /// <summary>去掉 <c>10.0.0.1/24</c> 中的前缀长度。</summary>
    public static string? StripPrefix(string? ip) => ip?.Split('/')[0].Trim();

    /// <summary>解析虚拟 IP（可带前缀长度）；无效时返回 null。</summary>
    public static IPAddress? ParseAddress(string? ip) => IPAddress.TryParse(StripPrefix(ip), out var addr) ? addr : null;

    /// <summary>正在运行的网络的本机虚拟 IP（服务端只监听这些地址）。</summary>
    public static List<IPAddress> RunningAddresses(IEnumerable<HostNetworkStatus> networks) =>
        networks.Where(n => n.Running).Select(n => ParseAddress(n.Ipv4)).OfType<IPAddress>().ToList();

    /// <summary>本机在 <paramref name="networkId"/> 网络中的虚拟 IP（连接对端时作为源地址）。</summary>
    public static IPAddress? LocalAddressFor(IEnumerable<HostNetworkStatus> networks, string networkId) =>
        ParseAddress(networks.FirstOrDefault(n => n.NetworkId == networkId)?.Ipv4);

    /// <summary>本机名称：第一个运行中网络里设置的主机名，没有时为计算机名。</summary>
    public static string LocalName(IEnumerable<HostNetworkStatus> networks)
    {
        var host = networks.FirstOrDefault(n => n.Running && !string.IsNullOrWhiteSpace(n.Hostname))?.Hostname;
        return string.IsNullOrWhiteSpace(host) ? Environment.MachineName : host.Trim();
    }

    /// <summary>
    /// 地址属于本机已勾选“完全信任该网络”（<see cref="HostNetworkStatus.Trusted"/>）且正在运行的网络时返回 true：
    /// 来自该地址的配对、访问请求直接同意，不弹确认。按本机在该网络中的虚拟 IP 与前缀长度（如 <c>10.0.0.1/24</c>）判断网段。
    /// </summary>
    public static bool IsTrustedAddress(IEnumerable<HostNetworkStatus> networks, IPAddress? address) =>
        TrustedNetworkFor(networks, address) is not null;

    /// <summary>该网络用于网段判断的 CIDR（优先取带前缀长度的 <see cref="HostNetworkStatus.Cidr"/>，缺省回退到 <see cref="HostNetworkStatus.Ipv4"/>）。</summary>
    private static string EffectiveCidr(HostNetworkStatus network) =>
        string.IsNullOrWhiteSpace(network.Cidr) ? network.Ipv4 : network.Cidr;

    /// <summary>地址所在的、本机完全信任的运行中网络；没有时为 null。</summary>
    public static HostNetworkStatus? TrustedNetworkFor(IEnumerable<HostNetworkStatus> networks, IPAddress? address)
    {
        if (address is null) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        foreach (var n in networks)
        {
            if (!n.Running || !n.Trusted) continue;
            if (InSubnet(EffectiveCidr(n), address)) return n;
        }
        return null;
    }

    /// <summary>
    /// 地址属于本机完全信任的运行中网络（网段匹配，或属于在信任网络中发现的对端节点）时返回 true。
    /// 兼容跨 /24 静态地址与 /16 等非 /24 虚拟网段。
    /// </summary>
    public static bool IsTrustedPeerAddress(IEnumerable<HostNetworkStatus> networks, IEnumerable<ServicePeerInfo>? servicePeers, IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var list = networks as IReadOnlyCollection<HostNetworkStatus> ?? networks.ToList();
        if (TrustedNetworkFor(list, address) is not null) return true;
        if (servicePeers is null) return false;
        var text = address.ToString();
        return servicePeers.Any(p => string.Equals(StripPrefix(p.Ipv4), text, StringComparison.Ordinal) && IsTrustedNetwork(list, p.NetworkId));
    }

    /// <summary>网络 <paramref name="networkId"/> 正在运行且本机完全信任时返回 true。</summary>
    public static bool IsTrustedNetwork(IEnumerable<HostNetworkStatus> networks, string? networkId) =>
        !string.IsNullOrEmpty(networkId) && networks.Any(n => n.Running && n.Trusted && n.NetworkId == networkId);

    /// <summary>地址所在的运行中网络是否已开启主程序底层 UDP FEC（用于插件避免与主程序 FEC 嵌套）。</summary>
    public static bool HasUdpFecForAddress(IEnumerable<HostNetworkStatus> networks, IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        foreach (var n in networks)
        {
            if (!n.Running || !n.UdpFec) continue;
            if (InSubnet(EffectiveCidr(n), address)) return true;
        }
        return false;
    }

    /// <summary>网络 <paramref name="networkId"/> 正在运行且已开启主程序底层 UDP FEC 时返回 true。</summary>
    public static bool HasUdpFec(IEnumerable<HostNetworkStatus> networks, string? networkId) =>
        !string.IsNullOrEmpty(networkId) && networks.Any(n => n.Running && n.UdpFec && n.NetworkId == networkId);

    /// <summary><paramref name="cidrIp"/>（如 <c>10.0.0.1/24</c>，没有前缀长度时按 /24）所在网段是否包含 <paramref name="address"/>。</summary>
    public static bool InSubnet(string? cidrIp, IPAddress address)
    {
        if (string.IsNullOrWhiteSpace(cidrIp)) return false;
        var parts = cidrIp.Split('/');
        if (!IPAddress.TryParse(parts[0].Trim(), out var net) || net.AddressFamily != address.AddressFamily) return false;
        int bits = parts.Length > 1 && int.TryParse(parts[1], out var b) ? b : (net.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 24 : 64);
        // EasyTier 静态 IPv4 默认带 /32 主机掩码，判断同网段时按 /24 处理
        if (net.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && bits == 32) bits = 24;
        byte[] x = net.GetAddressBytes(), y = address.GetAddressBytes();
        bits = Math.Clamp(bits, 0, x.Length * 8);
        for (int i = 0; i < x.Length && bits > 0; i++, bits -= 8)
        {
            int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((x[i] & mask) != (y[i] & mask)) return false;
        }
        return true;
    }

    /// <summary>解析延迟（毫秒）；无法解析（如 <c>-</c>）时为 <see cref="double.MaxValue"/>，排在最后。</summary>
    public static double ParseLatencyMs(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? ms : double.MaxValue;
}
