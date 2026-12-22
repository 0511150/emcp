using System.Text.Json;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 发现服务对端（<see cref="ServicePeerInfo"/>）的元数据约定：插件注册时在 <c>meta</c> 里放协议版本 <c>v</c>，
/// 需要识别设备的插件再放设备 ID <c>id</c>。
/// </summary>
public static class ServicePeerMeta
{
    /// <summary>协议版本 <c>meta.v</c>；没有或不是整数时返回 <paramref name="fallback"/>（对端发来的元数据不可信，不抛异常）。</summary>
    public static int Version(ServicePeerInfo peer, int fallback = 0) =>
        peer.Meta.ValueKind == JsonValueKind.Object && peer.Meta.TryGetProperty("v", out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    /// <summary>字符串字段 <c>meta.&lt;key&gt;</c>；没有、不是字符串或 <paramref name="isValid"/> 不通过时返回 null。</summary>
    public static string? GetString(ServicePeerInfo peer, string key, Func<string?, bool>? isValid = null)
    {
        if (peer.Meta.ValueKind != JsonValueKind.Object || !peer.Meta.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var s = v.GetString();
        return isValid is null || isValid(s) ? s : null;
    }

    /// <summary>设备 ID <c>meta.id</c>。</summary>
    public static string? DeviceId(ServicePeerInfo peer, Func<string?, bool>? isValid = null) => GetString(peer, "id", isValid);

    /// <summary>连接优先顺序：直连（p2p）在前，其次按延迟从低到高。</summary>
    public static IOrderedEnumerable<T> OrderByRoute<T>(IEnumerable<T> items, Func<T, ServicePeerInfo> peerOf) =>
        items.OrderBy(x => string.Equals(peerOf(x).RouteType, "p2p", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(x => HostNetworks.ParseLatencyMs(peerOf(x).LatencyMs));

    /// <inheritdoc cref="OrderByRoute{T}(IEnumerable{T}, Func{T, ServicePeerInfo})"/>
    public static IOrderedEnumerable<ServicePeerInfo> OrderByRoute(IEnumerable<ServicePeerInfo> peers) => OrderByRoute(peers, p => p);
}
