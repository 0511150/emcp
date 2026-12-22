using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.Contracts.Ipc;

/// <summary>
/// 统一端口网关（主程序 3.0.0 起）：整套程序对虚拟网只开 TCP 65000 与 UDP 65000，按服务名转给各插件。
/// 详见 docs/统一端口65000.md。
/// <list type="bullet">
/// <item>TCP：对端连上 65000 后先发一行前导 <c>ETGW1 &lt;服务名&gt;\n</c>，之后就是插件自己的协议。
/// 主程序连到插件登记的本机回环端口，先写一行 <c>ETGW1 &lt;密钥&gt; &lt;对端IP&gt; &lt;对端端口&gt; &lt;本机IP&gt; &lt;本机端口&gt;\n</c>，再双向转发。</item>
/// <item>UDP（节点之间）：<c>'E' 'G' 版本 名长 名称 负载</c>，名称是接收方的频道名。</item>
/// <item>UDP（主程序 ↔ 插件回环）：<c>'E' 'L' 版本 方向 对端地址 对端端口 本机地址 [名长 名称] 负载</c>。</item>
/// </list>
/// </summary>
public static class PortGatewayProtocol
{
    /// <summary>网关端口（TCP 与 UDP 同号）。</summary>
    public const int Port = 65000;

    /// <summary>
    /// 过渡期旧独立端口开关（39527、39600、39700、39710、39720、39730 等）：过渡期已结束，统一只走 TCP/UDP 65000 网关。
    /// </summary>
    public static readonly bool LegacyPortsEnabled = false;

    public const string TcpMagic = "ETGW1";
    public const byte Version = 1;
    public const int MaxServiceNameLength = 64;

    /// <summary>TCP 前导一行的最大字节数（含换行）。</summary>
    public const int MaxPreambleBytes = 128;

    /// <summary>主程序 → 插件的 TCP 头一行的最大字节数（含换行）。</summary>
    public const int MaxForwardHeaderBytes = 256;

    /// <summary>主程序内部使用的频道前缀（插件不能登记）。</summary>
    public const string HostChannelPrefix = "host.";

    /// <summary>主程序之间交换发现广播的 UDP 频道。</summary>
    public const string DiscoveryChannel = "host.discovery";

    /// <summary>节点之间 UDP 头的最大长度（4 + 名称）。</summary>
    public const int MaxWireHeaderBytes = 4 + MaxServiceNameLength;

    private const byte WireMagic0 = (byte)'E';
    private const byte WireMagic1 = (byte)'G';
    private const byte LoopMagic1 = (byte)'L';
    private const byte DirectionInbound = 0;
    private const byte DirectionOutbound = 1;

    /// <summary>服务 / 频道名：1–64 个字符，只含小写字母、数字、<c>.</c>、<c>-</c>、<c>_</c>。</summary>
    public static bool IsValidServiceName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxServiceNameLength) return false;
        foreach (var c in name)
        {
            if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c is '.' or '-' or '_')) return false;
        }
        return true;
    }

    /// <summary>插件 <paramref name="pluginId"/> 能否登记服务名 <paramref name="service"/>：等于插件 ID，或以 <c>插件ID.</c> 开头。</summary>
    public static bool IsServiceOwnedBy(string service, string pluginId) =>
        IsValidServiceName(service) && !service.StartsWith(HostChannelPrefix, StringComparison.Ordinal) &&
        (string.Equals(service, pluginId, StringComparison.Ordinal) || service.StartsWith(pluginId + ".", StringComparison.Ordinal));

    // ---------------- TCP ----------------

    /// <summary>对端连上网关后发送的前导一行。</summary>
    public static byte[] BuildTcpPreamble(string service)
    {
        if (!IsValidServiceName(service)) throw new ArgumentException(Tr($"无效的服务名：{service}", $"Invalid service name: {service}"), nameof(service));
        return Encoding.ASCII.GetBytes($"{TcpMagic} {service}\n");
    }

    /// <summary>解析前导一行（不含换行）。</summary>
    public static bool TryParseTcpPreamble(string line, out string service)
    {
        service = string.Empty;
        var parts = line.Split(' ');
        if (parts.Length != 2 || parts[0] != TcpMagic || !IsValidServiceName(parts[1])) return false;
        service = parts[1];
        return true;
    }

    /// <summary>主程序转给插件时写在最前面的一行：密钥、对端与本机地址。</summary>
    public static byte[] BuildForwardHeader(string secret, IPEndPoint remote, IPEndPoint local) =>
        Encoding.ASCII.GetBytes($"{TcpMagic} {secret} {Normalize(remote.Address)} {remote.Port} {Normalize(local.Address)} {local.Port}\n");

    /// <summary>解析主程序写给插件的头一行（不含换行），密钥不符时返回 false。</summary>
    public static bool TryParseForwardHeader(string line, string secret, out IPEndPoint remote, out IPEndPoint local)
    {
        remote = local = new IPEndPoint(IPAddress.None, 0);
        var parts = line.Split(' ');
        if (parts.Length != 6 || parts[0] != TcpMagic || !FixedTimeEquals(parts[1], secret)) return false;
        if (!IPAddress.TryParse(parts[2], out var rip) || !int.TryParse(parts[3], out var rport) ||
            !IPAddress.TryParse(parts[4], out var lip) || !int.TryParse(parts[5], out var lport) ||
            rport is < 0 or > 65535 || lport is < 0 or > 65535)
        {
            return false;
        }
        remote = new IPEndPoint(rip, rport);
        local = new IPEndPoint(lip, lport);
        return true;
    }

    /// <summary>
    /// 从套接字逐字节读一行 ASCII（不多读，之后的字节留给调用方）。超过 <paramref name="maxBytes"/> 或连接关闭时返回 null。
    /// </summary>
    public static async Task<string?> ReadLineAsync(Socket socket, int maxBytes, CancellationToken ct)
    {
        var buf = new byte[maxBytes];
        int len = 0;
        while (len < maxBytes)
        {
            int n = await socket.ReceiveAsync(buf.AsMemory(len, 1), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) return null;
            if (buf[len] == (byte)'\n') return Encoding.ASCII.GetString(buf, 0, len).TrimEnd('\r');
            len++;
        }
        return null;
    }

    // ---------------- UDP：节点之间 ----------------

    /// <summary>写节点之间的 UDP 头，返回长度。</summary>
    public static int WriteWireHeader(Span<byte> dest, string channel)
    {
        dest[0] = WireMagic0;
        dest[1] = WireMagic1;
        dest[2] = Version;
        dest[3] = (byte)channel.Length;
        int n = Encoding.ASCII.GetBytes(channel, dest[4..]);
        return 4 + n;
    }

    public static bool TryParseWireHeader(ReadOnlySpan<byte> packet, out string channel, out int payloadOffset)
    {
        channel = string.Empty;
        payloadOffset = 0;
        if (packet.Length < 5 || packet[0] != WireMagic0 || packet[1] != WireMagic1 || packet[2] != Version) return false;
        int n = packet[3];
        if (n == 0 || n > MaxServiceNameLength || packet.Length < 4 + n) return false;
        channel = Encoding.ASCII.GetString(packet.Slice(4, n));
        if (!IsValidServiceName(channel)) return false;
        payloadOffset = 4 + n;
        return true;
    }

    // ---------------- UDP：主程序 ↔ 插件回环 ----------------

    /// <summary>主程序 → 插件：收到的包（对端地址、本机虚拟地址）。</summary>
    public static int WriteLoopInboundHeader(Span<byte> dest, IPEndPoint remote, IPAddress local)
    {
        dest[0] = WireMagic0;
        dest[1] = LoopMagic1;
        dest[2] = Version;
        dest[3] = DirectionInbound;
        int o = 4;
        o += WriteAddress(dest[o..], remote.Address);
        BinaryPrimitives.WriteUInt16BigEndian(dest[o..], (ushort)remote.Port);
        o += 2;
        o += WriteAddress(dest[o..], local);
        return o;
    }

    public static bool TryParseLoopInbound(ReadOnlySpan<byte> packet, out IPEndPoint remote, out IPAddress local, out int payloadOffset)
    {
        remote = new IPEndPoint(IPAddress.None, 0);
        local = IPAddress.None;
        payloadOffset = 0;
        if (packet.Length < 4 || packet[0] != WireMagic0 || packet[1] != LoopMagic1 || packet[2] != Version || packet[3] != DirectionInbound) return false;
        int o = 4;
        if (!TryReadAddress(packet[o..], out var rip, out int n) || rip is null) return false;
        o += n;
        if (packet.Length < o + 2) return false;
        int port = BinaryPrimitives.ReadUInt16BigEndian(packet[o..]);
        o += 2;
        if (!TryReadAddress(packet[o..], out var lip, out n)) return false;
        o += n;
        remote = new IPEndPoint(rip, port);
        local = lip ?? IPAddress.None;
        payloadOffset = o;
        return true;
    }

    /// <summary>插件 → 主程序：要发出的包（对端地址、可选的本机虚拟地址、对端频道）。</summary>
    public static int WriteLoopOutboundHeader(Span<byte> dest, IPEndPoint remote, IPAddress? local, string channel)
    {
        dest[0] = WireMagic0;
        dest[1] = LoopMagic1;
        dest[2] = Version;
        dest[3] = DirectionOutbound;
        int o = 4;
        o += WriteAddress(dest[o..], remote.Address);
        BinaryPrimitives.WriteUInt16BigEndian(dest[o..], (ushort)remote.Port);
        o += 2;
        o += WriteAddress(dest[o..], local);
        dest[o++] = (byte)channel.Length;
        o += Encoding.ASCII.GetBytes(channel, dest[o..]);
        return o;
    }

    public static bool TryParseLoopOutbound(ReadOnlySpan<byte> packet, out IPEndPoint remote, out IPAddress? local, out string channel, out int payloadOffset)
    {
        remote = new IPEndPoint(IPAddress.None, 0);
        local = null;
        channel = string.Empty;
        payloadOffset = 0;
        if (packet.Length < 4 || packet[0] != WireMagic0 || packet[1] != LoopMagic1 || packet[2] != Version || packet[3] != DirectionOutbound) return false;
        int o = 4;
        if (!TryReadAddress(packet[o..], out var rip, out int n) || rip is null) return false;
        o += n;
        if (packet.Length < o + 2) return false;
        int port = BinaryPrimitives.ReadUInt16BigEndian(packet[o..]);
        o += 2;
        if (!TryReadAddress(packet[o..], out local, out n)) return false;
        o += n;
        if (packet.Length < o + 1) return false;
        int len = packet[o++];
        if (len == 0 || len > MaxServiceNameLength || packet.Length < o + len) return false;
        channel = Encoding.ASCII.GetString(packet.Slice(o, len));
        if (!IsValidServiceName(channel)) return false;
        o += len;
        remote = new IPEndPoint(rip, port);
        payloadOffset = o;
        return true;
    }

    /// <summary>回环头的最大长度。</summary>
    public const int MaxLoopHeaderBytes = 4 + 17 + 2 + 17 + 1 + MaxServiceNameLength;

    private static int WriteAddress(Span<byte> dest, IPAddress? address)
    {
        if (address is null)
        {
            dest[0] = 0;
            return 1;
        }
        address = Normalize(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            dest[0] = 4;
            address.TryWriteBytes(dest.Slice(1, 4), out _);
            return 5;
        }
        dest[0] = 6;
        address.TryWriteBytes(dest.Slice(1, 16), out _);
        return 17;
    }

    private static bool TryReadAddress(ReadOnlySpan<byte> src, out IPAddress? address, out int consumed)
    {
        address = null;
        consumed = 0;
        if (src.Length < 1) return false;
        switch (src[0])
        {
            case 0:
                consumed = 1;
                return true;
            case 4 when src.Length >= 5:
                address = new IPAddress(src.Slice(1, 4));
                consumed = 5;
                return true;
            case 6 when src.Length >= 17:
                address = new IPAddress(src.Slice(1, 16));
                consumed = 17;
                return true;
            default:
                return false;
        }
    }

    /// <summary>IPv4 映射的 IPv6 地址换成 IPv4。</summary>
    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool FixedTimeEquals(string a, string b) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}

/// <summary>
/// 插件 → 宿主请求 <c>gateway.register</c>：把服务名 <see cref="Service"/> 接到插件的本机回环端口（宿主 features 含 <c>port_gateway</c> 时可用）。
/// 同名再次登记会覆盖；插件进程退出时宿主自动注销。
/// </summary>
public sealed class GatewayRegisterParams
{
    /// <summary>服务 / 频道名：插件 ID，或 <c>插件ID.xxx</c>（见 <see cref="PortGatewayProtocol.IsServiceOwnedBy"/>）。</summary>
    [JsonPropertyName("service")]
    public string Service { get; set; } = string.Empty;

    /// <summary>插件在 127.0.0.1 上监听的 TCP 端口；0 表示不收 TCP。</summary>
    [JsonPropertyName("tcp_port")]
    public int TcpPort { get; set; }

    /// <summary>插件在 127.0.0.1 上绑定的 UDP 端口；0 表示不收发 UDP。</summary>
    [JsonPropertyName("udp_port")]
    public int UdpPort { get; set; }
}

public sealed class GatewayRegisterResult
{
    /// <summary>网关对虚拟网开放的端口（65000）。</summary>
    [JsonPropertyName("port")]
    public int Port { get; set; }

    /// <summary>主程序在 127.0.0.1 上的 UDP 中转端口：插件要发出的 UDP 包发到这里。</summary>
    [JsonPropertyName("udp_relay_port")]
    public int UdpRelayPort { get; set; }

    /// <summary>TCP 头一行里的密钥，插件据此确认连接来自主程序。</summary>
    [JsonPropertyName("secret")]
    public string Secret { get; set; } = string.Empty;
}

public sealed class GatewayUnregisterParams
{
    [JsonPropertyName("service")]
    public string Service { get; set; } = string.Empty;

    /// <summary><c>tcp</c> / <c>udp</c>：只注销该部分；缺省时全部注销。</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }
}
