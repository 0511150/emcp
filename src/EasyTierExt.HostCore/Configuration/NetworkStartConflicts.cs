using System.Net;
using System.Net.Sockets;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>启动前发现与正在运行的网络冲突：不启动，也不替用户改配置，由用户决定怎么改。</summary>
public sealed class NetworkStartConflictException(string displayName, IReadOnlyList<string> conflicts)
    : InvalidOperationException(Tr($"网络“{displayName}”没有启动：\n", $"Network \"{displayName}\" was not started:\n") + string.Join("\n", conflicts.Select(c => "• " + c)))
{
    public IReadOnlyList<string> Conflicts { get; } = conflicts;
}

/// <summary>
/// 启动网络前检查与本机正在运行的其他网络是否冲突：
/// 虚拟 IP 相同、虚拟网段重叠（两边掩码都小于 32 位）、监听同一端口。
/// </summary>
public static class NetworkStartConflicts
{
    /// <param name="DisplayName">网络的显示名称。</param>
    /// <param name="ConfigToml">该网络启动时使用的配置。</param>
    /// <param name="AssignedCidr">核心实际分配到的地址（如 <c>10.10.10.5/24</c>，DHCP 网络由此得知地址）；还不知道时为空。</param>
    public sealed record RunningNetwork(string DisplayName, string ConfigToml, string? AssignedCidr = null);

    /// <summary>返回冲突说明（每条一句，可直接展示给用户）；没有冲突时为空。</summary>
    public static List<string> Find(string configToml, IEnumerable<RunningNetwork> running)
    {
        var result = new List<string>();
        var form = TryRead(configToml);
        var address = form is { Dhcp: false } ? TryParseCidr(form.StaticIpv4) : null;
        var listeners = ParseListeners(configToml);

        foreach (var other in running)
        {
            var otherForm = TryRead(other.ConfigToml);
            var otherAddress = (otherForm is { Dhcp: false } ? TryParseCidr(otherForm.StaticIpv4) : null)
                ?? TryParseCidr(other.AssignedCidr);

            if (address is { } a && otherAddress is { } b)
            {
                if (a.Address.Equals(b.Address))
                {
                    result.Add(Tr($"虚拟 IP {a.Address} 已被正在运行的网络“{other.DisplayName}”使用。同一台电脑上的两个网络不能用相同的虚拟 IP，" +
                                  "请修改其中一个网络的地址（建议用不同网段，例如 10.10.20.x）或改用 DHCP。",
                        $"Virtual IP {a.Address} is already used by the running network \"{other.DisplayName}\". Two networks on the same computer can't use the same virtual IP. " +
                        "Change the address of one of them (preferably to a different range, such as 10.10.20.x) or use DHCP."));
                }
                else if (a.Prefix < 32 && b.Prefix < 32 && Overlaps(a, b))
                {
                    result.Add(Tr($"虚拟网段 {a} 与正在运行的网络“{other.DisplayName}”的网段 {b} 重叠，访问重叠地址的流量可能走错网络。请改用不重叠的网段。",
                        $"Virtual range {a} overlaps range {b} of the running network \"{other.DisplayName}\". Traffic to overlapping addresses may go to the wrong network. Use ranges that don't overlap."));
                }
            }

            foreach (var mine in listeners)
            {
                if (ParseListeners(other.ConfigToml).Any(theirs => mine.ConflictsWith(theirs)))
                {
                    result.Add(Tr($"监听端口 {mine.Transport.ToUpperInvariant()} {mine.Port}（{mine.Text}）已被正在运行的网络“{other.DisplayName}”使用。请改用其他端口或删除这项监听。",
                        $"Listening port {mine.Transport.ToUpperInvariant()} {mine.Port} ({mine.Text}) is already used by the running network \"{other.DisplayName}\". Use another port or remove this listener."));
                }
            }
        }
        return result;
    }

    private static NetworkFormValues? TryRead(string? toml)
    {
        try { return NetworkConfigToml.Read(toml ?? string.Empty); }
        catch (FormatException) { return null; }
    }

    internal readonly record struct Cidr(IPAddress Address, int Prefix)
    {
        public override string ToString() => $"{Address}/{Prefix}";
    }

    internal static Cidr? TryParseCidr(string? value)
    {
        var v = NetworkConfigToml.NormalizeIpv4(value);
        if (v.Length == 0) return null;
        var slash = v.IndexOf('/');
        if (!IPAddress.TryParse(v[..slash], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return null;
        if (!int.TryParse(v[(slash + 1)..], out var prefix) || prefix is < 0 or > 32) return null;
        return new Cidr(ip, prefix);
    }

    private static bool Overlaps(Cidr a, Cidr b)
    {
        var prefix = Math.Min(a.Prefix, b.Prefix);
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return (ToUInt(a.Address) & mask) == (ToUInt(b.Address) & mask);
    }

    private static uint ToUInt(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
    }

    internal readonly record struct Listener(string Text, string Transport, string Host, int Port)
    {
        private bool IsWildcard => Host is "" or "0.0.0.0" or "[::]" or "::";

        /// <summary>同一传输层协议的同一端口；两边都绑定了不同的具体地址时不冲突。</summary>
        public bool ConflictsWith(Listener other) =>
            Transport == other.Transport && Port == other.Port &&
            (IsWildcard || other.IsWildcard || string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase));
    }

    internal static List<Listener> ParseListeners(string? toml)
    {
        var list = new List<Listener>();
        List<string>? items;
        try { items = new TomlDocumentEditor(toml).GetStringArray("", "listeners"); }
        catch (FormatException) { return list; }
        foreach (var raw in items ?? [])
        {
            var text = raw.Trim();
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Port <= 0) continue;
            var scheme = uri.Scheme.ToLowerInvariant();
            // ws / wss 走 TCP，wg / quic 走 UDP：与同端口的 tcp / udp 监听冲突
            var transport = scheme switch
            {
                "tcp" or "ws" or "wss" => "tcp",
                "udp" or "wg" or "quic" => "udp",
                _ => scheme
            };
            list.Add(new Listener(text, transport, uri.Host, uri.Port));
        }
        return list;
    }
}
