using System.Net;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>“完全信任该网络”下配对请求的判定（各插件共用）。</summary>
public static class TrustedPairing
{
    /// <summary>
    /// 收到配对请求时的处理：
    /// 来自本机信任网络的地址 → <see cref="PairRequestDecision.AutoAccept"/>（不弹确认）；
    /// 自动发起（<paramref name="auto"/>）但来源不在信任网络 → <see cref="PairRequestDecision.SilentReject"/>（不弹窗直接拒绝）；
    /// 其余 → <see cref="PairRequestDecision.Ask"/>（照常询问用户）。
    /// </summary>
    public static PairRequestDecision Decide(IEnumerable<HostNetworkStatus> networks, IPAddress? remote, bool auto) =>
        Decide(networks, null, remote, auto);

    public static PairRequestDecision Decide(IEnumerable<HostNetworkStatus> networks, IEnumerable<ServicePeerInfo>? servicePeers, IPAddress? remote, bool auto) =>
        HostNetworks.IsTrustedPeerAddress(networks, servicePeers, remote) ? PairRequestDecision.AutoAccept
        : auto ? PairRequestDecision.SilentReject
        : PairRequestDecision.Ask;

    /// <summary>是否应向在线的同插件设备自动发起一次配对：对方地址在本机信任的网络中、尚未配对、也没有请求在进行中、本次运行还没自动发起过。</summary>
    public static bool ShouldAutoPair(IEnumerable<HostNetworkStatus> networks, IPAddress? remote, bool online, bool paired, bool inProgress, bool alreadyAttempted) =>
        ShouldAutoPair(networks, null, remote, online, paired, inProgress, alreadyAttempted);

    public static bool ShouldAutoPair(IEnumerable<HostNetworkStatus> networks, IEnumerable<ServicePeerInfo>? servicePeers, IPAddress? remote, bool online, bool paired, bool inProgress, bool alreadyAttempted) =>
        online && !paired && !inProgress && !alreadyAttempted && HostNetworks.IsTrustedPeerAddress(networks, servicePeers, remote);
}

public enum PairRequestDecision
{
    /// <summary>询问本机用户。</summary>
    Ask,
    /// <summary>直接同意。</summary>
    AutoAccept,
    /// <summary>不弹窗，直接拒绝。</summary>
    SilentReject
}
