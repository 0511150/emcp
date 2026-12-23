namespace EasyTierExt.HostCore.Configuration;

/// <summary>
/// 普通设置里的 Peer 地址：协议单独选择，地址只写主机（可带端口）。
/// <list type="bullet">
/// <item>不写端口时用该协议的默认端口（与 easytier-core 以 11010 为基准生成的监听一致：tcp / udp 11010，ws / wg 11011，wss / quic 11012，faketcp 11013）。</item>
/// <item>wss 不写端口时同时连接默认端口与 443（常见的 HTTPS 反向代理）。</item>
/// <item>写了 <c>协议://</c> 的条目原样使用（不写端口时同样补默认端口）。</item>
/// </list>
/// 配置文件里保存完整的 URI；显示时按所选协议还原成简写（<see cref="Compact"/>）。
/// </summary>
public static class PeerAddresses
{
    public const string Tcp = "tcp";
    public const string Udp = "udp";
    public const string Quic = "quic";
    public const string Ws = "ws";
    public const string Wss = "wss";
    public const string Wg = "wg";
    public const string FakeTcp = "faketcp";

    /// <summary>wss 不写端口时额外连接的端口。</summary>
    public const int WssExtraPort = 443;

    /// <summary>界面里可选的协议（显示顺序）。</summary>
    public static readonly IReadOnlyList<(string Scheme, string Label)> Choices =
    [
        (Tcp, "TCP"), (Udp, "UDP"), (Quic, "QUIC"), (Ws, "WS"), (Wss, "WSS"), (FakeTcp, "FakeTCP")
    ];

    /// <summary>协议的默认端口；不认识的协议返回 null。</summary>
    public static int? DefaultPort(string scheme) => scheme.ToLowerInvariant() switch
    {
        Tcp or Udp => 11010,
        Ws or Wg => 11011,
        Wss or Quic => 11012,
        FakeTcp => 11013,
        _ => null
    };

    /// <summary>把界面条目展开为配置里的 URI 列表（去重，保持顺序）。</summary>
    public static IReadOnlyList<string> Expand(string scheme, IEnumerable<string> entries)
    {
        scheme = string.IsNullOrWhiteSpace(scheme) ? Tcp : scheme.Trim().ToLowerInvariant();
        var result = new List<string>();
        // 协议和主机不区分大小写；WebSocket 路径必须按原文区分。
        var seen = new HashSet<(string Authority, string Path)>();
        void Add(string uri)
        {
            int slash = uri.IndexOf('/', uri.IndexOf("://", StringComparison.Ordinal) + 3);
            int end = slash < 0 ? uri.Length : slash;
            if (seen.Add((uri[..end].ToUpperInvariant(), uri[end..]))) result.Add(uri);
        }

        foreach (var raw in entries)
        {
            var entry = raw.Trim();
            if (entry.Length == 0) continue;

            string s = scheme;
            string rest = entry;
            int sep = entry.IndexOf("://", StringComparison.Ordinal);
            if (sep > 0)
            {
                s = entry[..sep].ToLowerInvariant();
                rest = entry[(sep + 3)..];
            }

            // 路径（如 ws 的 “/”）原样保留
            string path = string.Empty;
            int slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                path = rest[slash..];
                rest = rest[..slash];
            }

            var (host, port) = SplitHostPort(rest);
            if (host.Length == 0) continue;
            if (port is null && DefaultPort(s) is null)
            {
                Add(entry); // 不认识的协议：原样保留
                continue;
            }
            if (port is { } p)
            {
                Add($"{s}://{host}:{p}{path}");
                continue;
            }
            Add($"{s}://{host}:{DefaultPort(s)}{path}");
            if (s is Wss or Ws) Add($"{s}://{host}:{WssExtraPort}{path}");
        }
        return result;
    }

    /// <summary>
    /// 配置里的 URI 还原为界面显示：选用最多的协议；该协议的条目只显示主机（非默认端口时带端口），
    /// wss 的默认端口与 443 合并为一条；其他协议的条目显示完整 URI。没有 Peer 时协议为 TCP。
    /// </summary>
    public static (string Scheme, IReadOnlyList<string> Entries) Compact(IEnumerable<string> uris)
    {
        var parsed = uris.Select(u => u.Trim()).Where(u => u.Length > 0).Select(Parse).ToList();
        string scheme = parsed.Where(p => p.Scheme is not null && Choices.Any(c => c.Scheme == p.Scheme))
            .GroupBy(p => p.Scheme!).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? Tcp;

        var entries = new List<string>();
        foreach (var p in parsed)
        {
            if (p.Scheme != scheme || p.Host.Length == 0)
            {
                entries.Add(p.Raw);
                continue;
            }
            bool defaultPort = p.Port == DefaultPort(scheme);
            if (scheme is Wss or Ws && p.Port == WssExtraPort &&
                parsed.Any(o => o.Scheme == scheme && o.Host == p.Host && o.Port == DefaultPort(scheme) && o.Path == p.Path))
            {
                continue; // 与默认端口合并显示
            }
            string text = defaultPort ? p.Host : $"{p.Host}:{p.Port}";
            if (p.Path is { Length: > 0 } path && path != "/") text += path;
            if (!entries.Contains(text)) entries.Add(text);
        }
        return (scheme, entries);
    }

    private sealed record Parsed(string Raw, string? Scheme, string Host, int? Port, string Path);

    private static Parsed Parse(string uri)
    {
        int sep = uri.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0) return new Parsed(uri, null, string.Empty, null, string.Empty);
        string scheme = uri[..sep].ToLowerInvariant();
        string rest = uri[(sep + 3)..];
        string path = string.Empty;
        int slash = rest.IndexOf('/');
        if (slash >= 0)
        {
            path = rest[slash..];
            rest = rest[..slash];
        }
        var (host, port) = SplitHostPort(rest);
        return new Parsed(uri, scheme, host, port ?? DefaultPort(scheme), path);
    }

    /// <summary>拆分主机与端口，支持 IPv6 方括号写法（<c>[::1]:11010</c>）。</summary>
    private static (string Host, int? Port) SplitHostPort(string text)
    {
        text = text.Trim();
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']');
            if (close < 0) return (text, null);
            string host = text[..(close + 1)];
            string after = text[(close + 1)..];
            return after.StartsWith(':') && int.TryParse(after[1..], out int p6) ? (host, p6) : (host, null);
        }
        int colon = text.LastIndexOf(':');
        // 不带方括号的 IPv6（多个冒号）视为没有端口
        if (colon > 0 && text.IndexOf(':') == colon && int.TryParse(text[(colon + 1)..], out int port))
        {
            return (text[..colon], port);
        }
        return (text, null);
    }
}
