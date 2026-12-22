using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace McpShare.Mcp;

/// <summary>JSON-RPC 2.0 消息的判断与构造（MCP 的消息都是一行 JSON 对象）。</summary>
public static class JsonRpc
{
    /// <summary>本插件实现的 MCP 协议版本（客户端请求其他版本时，按规范回应本版本）。</summary>
    public const string ProtocolVersion = "2025-06-18";

    public static readonly string[] SupportedVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    public static string? Method(JsonNode? msg) => msg is JsonObject o && o["method"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool HasId(JsonNode? msg) => msg is JsonObject o && o.ContainsKey("id") && o["id"] is not null;

    /// <summary>请求：有 method 与 id。</summary>
    public static bool IsRequest(JsonNode? msg) => Method(msg) is not null && HasId(msg);

    /// <summary>通知：有 method 没有 id。</summary>
    public static bool IsNotification(JsonNode? msg) => Method(msg) is not null && !HasId(msg);

    /// <summary>响应：有 id 与 result / error，没有 method。</summary>
    public static bool IsResponse(JsonNode? msg) => msg is JsonObject o && Method(msg) is null && HasId(msg) && (o.ContainsKey("result") || o.ContainsKey("error"));

    /// <summary>id 的比较键（数字与字符串区分开）。</summary>
    public static string IdKey(JsonNode? msg) => msg is JsonObject o && o["id"] is { } id ? id.ToJsonString() : string.Empty;

    public static JsonObject Result(JsonNode? id, JsonNode? result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result ?? new JsonObject()
    };

    public static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    public static JsonObject Request(JsonNode id, string method, JsonNode? @params = null)
    {
        var o = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (@params is not null) o["params"] = @params;
        return o;
    }

    public static JsonObject Notification(string method, JsonNode? @params = null)
    {
        var o = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (@params is not null) o["params"] = @params;
        return o;
    }

    /// <summary>解析一条或一批消息（批量为数组）。不是 JSON 对象 / 数组时返回 null。</summary>
    public static List<JsonNode>? ParseBatch(ReadOnlySpan<byte> utf8, out bool isBatch)
    {
        isBatch = false;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(utf8);
        }
        catch (JsonException)
        {
            return null;
        }
        if (node is JsonObject) return [node];
        if (node is JsonArray arr && arr.Count > 0 && arr.All(n => n is JsonObject))
        {
            isBatch = true;
            return arr.Select(n => n!.DeepClone()).ToList();
        }
        return null;
    }

    public static string? GetString(JsonNode? node, string name) =>
        node is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int ServerError = -32000;
}

/// <summary>调用方（远端设备）信息。</summary>
public sealed record McpCaller(string DeviceKey, string DeviceName, string RemoteIp);

/// <summary>
/// 一个 MCP 会话的服务端：客户端消息由 <see cref="SendAsync"/> 送入，服务器发出的消息从 <see cref="Output"/> 读出。
/// stdio 进程与插件内置的 CLI 服务器都实现它，由 <see cref="StreamableHttpServer"/> 转换为 Streamable HTTP。
/// </summary>
public interface IMcpSession : IAsyncDisposable
{
    Task SendAsync(JsonNode message, CancellationToken ct);

    ChannelReader<JsonNode> Output { get; }

    /// <summary>出错退出时的说明（如进程退出码与最后几行 stderr）。</summary>
    string? ExitReason { get; }
}

/// <summary>创建会话。</summary>
public interface IMcpBackend
{
    Task<IMcpSession> StartSessionAsync(McpCaller caller, CancellationToken ct);
}
