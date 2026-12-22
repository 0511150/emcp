using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using McpShare.Mcp;
using McpShare.Model;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Net;

/// <summary>设备目录协议（控制端口 <see cref="Port"/>，HTTP + JSON）。</summary>
public static class CatalogProtocol
{
    /// <summary>
    /// 目录端口（保留，不分配给发布的服务）。主程序有统一端口网关（3.0.0 起）时，目录经网关以服务名 <see cref="GatewayService"/> 接入：
    /// 对端连主程序的 65000 并先发前导一行；旧主程序上插件自己在虚拟 IP 上监听 65000。两种方式端口相同，与 1.4.x 互通。
    /// 只有发布的 MCP 服务直接占用虚拟 IP 上的端口（组网端口段，默认 65001–65535），因为 AI 应用要直连 <c>虚拟 IP:端口</c>。
    /// </summary>
    public const int Port = 65000;

    /// <summary>目录在主程序网关上的服务名（等于插件 ID）。</summary>
    public const string GatewayService = "mcp-share";
    /// <summary>2：按设备配对（1.1.0 起）；1：按服务申请（1.0.x，不兼容）。</summary>
    public const int Version = 2;
    public const string DeviceIdHeader = "X-EtMcp-Device";
    public const string DeviceNameHeader = "X-EtMcp-Name";
    /// <summary>配对密钥：目录请求与直连其他设备的 MCP 请求（写进应用的请求头）都带上，服务端核对后放行（转发给本机服务前去掉）。</summary>
    public const string KeyHeader = "X-EtMcp-Key";

    /// <summary>发布端口段的默认值（可在设置中修改）。</summary>
    public const int DefaultFirstServicePort = 65001;
    public const int DefaultLastServicePort = 65535;

    public static bool IsValidDeviceId(string? id) => id is { Length: 32 } && id.All(Uri.IsHexDigit);
}

/// <summary>工具摘要（目录里只给已授权的设备）。</summary>
public sealed class CatalogTool
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

/// <summary>本设备与请求方的共享状态（目录里的 <c>state</c>）。</summary>
public static class CatalogShareState
{
    /// <summary>已配对（或本设备完全信任请求方所在网络）：可以使用全部服务。</summary>
    public const string Shared = "shared";
    /// <summary>已配对，但本设备暂停了与请求方的共享。</summary>
    public const string Paused = "paused";
    /// <summary>没有配对（或密钥不符）。</summary>
    public const string None = "none";
}

public sealed class CatalogService
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>http / stdio / cli。</summary>
    public string Kind { get; set; } = "http";
    public int Port { get; set; }
    public string Path { get; set; } = "/mcp";
    /// <summary>发布是否正常（在监听，或原服务已可直接访问）。</summary>
    public bool Running { get; set; }
    public string? Error { get; set; }
    public string? ServerName { get; set; }
    public int? ToolCount { get; set; }
    /// <summary>Full Shell Access For CLI（kind 为 shell）是否以管理员权限运行（1.6.0 起）。</summary>
    public bool? Admin { get; set; }
    public List<CatalogTool>? Tools { get; set; }
    /// <summary>当前使用中的会话数。</summary>
    public int Sessions { get; set; }
}

public sealed class CatalogCli
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    /// <summary>1.2.0 起命令行工具都在 <see cref="CatalogDocument.Services"/> 里，始终为 true（兼容 1.1.x 显示“未发布”的判断）。</summary>
    public bool Published { get; set; } = true;
}

public sealed class CatalogDocument
{
    public int V { get; set; } = CatalogProtocol.Version;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public List<CatalogService> Services { get; set; } = [];
    public List<CatalogCli> Clis { get; set; } = [];
    /// <summary>与请求方的共享状态（<see cref="CatalogShareState"/>）；不是 shared 时没有服务与命令行工具。</summary>
    public string State { get; set; } = CatalogShareState.None;
    /// <summary>本设备完全信任请求方所在的网络（无需配对）。</summary>
    public bool Trusted { get; set; }
}

public sealed class CatalogPairBody
{
    /// <summary>请求方生成的配对密钥（对方同意后双方保存）。</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>自动发起（请求方完全信任该网络）：接收方不信任时静默拒绝，不弹确认。</summary>
    public bool Auto { get; set; }
}

public sealed class CatalogReply
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
}

/// <summary>
/// 访问其他设备的目录：对方主程序有网关时（<paramref name="viaGateway"/>）经 <see cref="McpClient.GatewayHttp"/> 连 65000 并先发服务名，
/// 否则直连对方插件的 65000。
/// </summary>
public static class CatalogClient
{
    private static HttpClient ClientFor(bool viaGateway) => viaGateway ? McpClient.GatewayHttp : McpClient.Http;

    private static HttpRequestMessage NewRequest(HttpMethod method, string ip, bool viaGateway, string path, string selfId, string selfName, IPAddress? localBind, string? key, object? body = null)
    {
        var req = new HttpRequestMessage(method, $"http://{ip}:{CatalogProtocol.Port}{path}");
        if (localBind is not null) req.Options.Set(McpClient.LocalBind, localBind);
        if (viaGateway) req.Options.Set(McpClient.GatewayService, CatalogProtocol.GatewayService);
        req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceIdHeader, selfId);
        req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceNameHeader, Uri.EscapeDataString(selfName));
        if (!string.IsNullOrEmpty(key)) req.Headers.TryAddWithoutValidation(CatalogProtocol.KeyHeader, key);
        if (body is not null) req.Content = JsonContent.Create(body, options: McpJson.Options);
        return req;
    }

    public static async Task<CatalogDocument> GetAsync(string ip, bool viaGateway, string selfId, string selfName, IPAddress? localBind, string? key, CancellationToken ct)
    {
        Exception? lastError = null;
        // 最多尝试 3 次，超时自适应递增（10s / 15s / 20s），重试时强制新连接（Connection: close）以绕过半开连接与高延迟中继抖动
        int[] timeoutsSec = [10, 15, 20];
        for (int attempt = 0; attempt < timeoutsSec.Length; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(600 * attempt), ct).ConfigureAwait(false);
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutsSec[attempt]));
            try
            {
                using var req = NewRequest(HttpMethod.Get, ip, viaGateway, "/v1/catalog", selfId, selfName, localBind, key);
                if (attempt > 0) req.Headers.ConnectionClose = true;
                using var resp = await ClientFor(viaGateway).SendAsync(req, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadFromJsonAsync<CatalogDocument>(McpJson.Options, cts.Token).ConfigureAwait(false)
                       ?? throw new InvalidDataException(Tr("目录为空", "The catalog is empty"));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastError = new TimeoutException(Tr("连接超时", "Connection timed out"));
            }
            catch (Exception ex) when (attempt + 1 < timeoutsSec.Length && !ct.IsCancellationRequested && ex is HttpRequestException or IOException or System.Net.Sockets.SocketException)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new TimeoutException(Tr("连接超时", "Connection timed out"));
    }

    public static string DecodeName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        try
        {
            var s = Uri.UnescapeDataString(raw).Trim();
            return s.Length > 64 ? s[..64] : s;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool IsLoopback(IPAddress ip) => IPAddress.IsLoopback(ip) || (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4()));
}
