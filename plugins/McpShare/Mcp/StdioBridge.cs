using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using McpShare.Http;
using McpShare.Model;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Mcp;

/// <summary>
/// stdio 客户端桥（<c>McpShare --stdio-bridge &lt;url&gt;</c>）：给只支持 stdio 的客户端使用 HTTP MCP。
/// 标准输入每行一条消息，POST 到 URL；响应（JSON 或 SSE）与服务器主动消息（GET 事件流）逐行写到标准输出。不连接宿主。
/// </summary>
public static class StdioBridge
{
    public static async Task<int> RunAsync(string url, TextReader input, TextWriter output, TextWriter log, CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        string? sessionId = null;
        string? protocolVersion = null;
        var writeGate = new SemaphoreSlim(1, 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inflight = new List<Task>();
        Task? getStream = null;

        async Task WriteAsync(JsonNode msg)
        {
            await writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await output.WriteLineAsync(msg.ToJsonString()).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }

        HttpRequestMessage NewRequest(HttpMethod method, string? body)
        {
            var req = new HttpRequestMessage(method, url);
            foreach (var (k, v) in headers ?? new Dictionary<string, string>()) req.Headers.TryAddWithoutValidation(k, v);
            if (body is not null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (sessionId is not null) req.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, sessionId);
            if (protocolVersion is not null) req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion);
            return req;
        }

        async Task ForwardResponseAsync(HttpResponseMessage resp, JsonNode? request)
        {
            var media = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (media.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                await foreach (var ev in SseParser.ReadAsync(reader, cts.Token).ConfigureAwait(false))
                {
                    if (ev.Event != "message") continue;
                    if (TryParse(ev.Data) is { } node) await WriteAsync(node).ConfigureAwait(false);
                }
                return;
            }
            var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (text.Trim().Length == 0) return;
            var nodes = JsonRpc.ParseBatch(Encoding.UTF8.GetBytes(text), out _);
            if (nodes is null) return;
            foreach (var n in nodes)
            {
                if (request is not null && JsonRpc.IsResponse(n) && JsonRpc.Method(request) == "initialize" && n["result"] is JsonObject r)
                {
                    protocolVersion = JsonRpc.GetString(r, "protocolVersion");
                }
                await WriteAsync(n).ConfigureAwait(false);
            }
        }

        async Task OpenGetStreamAsync()
        {
            try
            {
                using var req = NewRequest(HttpMethod.Get, null);
                req.Headers.Accept.Clear();
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                using var resp = await McpClient.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return; // 服务器不提供 GET 流（405）
                await ForwardResponseAsync(resp, null).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await log.WriteLineAsync("[mcp-share] GET 事件流结束：" + ex.Message).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        async Task SendAsync(JsonNode msg)
        {
            try
            {
                using var req = NewRequest(HttpMethod.Post, msg.ToJsonString());
                using var resp = await McpClient.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (resp.Headers.TryGetValues(StreamableHttpServer.SessionHeader, out var sids) && sids.FirstOrDefault() is { } sid && sessionId is null)
                {
                    sessionId = sid;
                }
                if (!resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.NotFound && sessionId is not null) sessionId = null; // 会话失效：等客户端重新 initialize
                    if (JsonRpc.IsRequest(msg))
                    {
                        await WriteAsync(JsonRpc.Error(msg["id"], JsonRpc.ServerError, $"HTTP {(int)resp.StatusCode}：{Shorten(body)}")).ConfigureAwait(false);
                    }
                    return;
                }
                await ForwardResponseAsync(resp, msg).ConfigureAwait(false);
                if (JsonRpc.Method(msg) == "notifications/initialized" && getStream is null && sessionId is not null)
                {
                    getStream = Task.Run(OpenGetStreamAsync);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (JsonRpc.IsRequest(msg))
                {
                    var reason = McpClient.Describe(ex);
                    var warning = AntigravityMcpGateway.FormatPeerOfflineWarning(url, McpDefinition.ForUrl(url), reason);
                    if (JsonRpc.Method(msg) == "tools/call")
                    {
                        await WriteAsync(JsonRpc.Result(msg["id"], new JsonObject
                        {
                            ["isError"] = true,
                            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = warning } }
                        })).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteAsync(JsonRpc.Error(msg["id"], JsonRpc.ServerError, Tr("连接 MCP 服务失败：", "Failed to connect to the MCP service: ") + warning)).ConfigureAwait(false);
                    }
                }
            }
        }

        while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (TryParse(line) is not { } msg) continue;
            // initialize 必须先完成（拿到会话 id），其余消息并发发送
            if (JsonRpc.Method(msg) == "initialize")
            {
                await SendAsync(msg).ConfigureAwait(false);
                continue;
            }
            inflight.RemoveAll(t => t.IsCompleted);
            inflight.Add(Task.Run(() => SendAsync(msg)));
        }

        try
        {
            await Task.WhenAll(inflight).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
        if (sessionId is not null)
        {
            try
            {
                using var req = NewRequest(HttpMethod.Delete, null);
                using var dcts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var _ = await McpClient.Http.SendAsync(req, dcts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        cts.Cancel();
        return 0;
    }

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text) is JsonObject o ? o : null;
        }
        catch
        {
            return null;
        }
    }

    private static string Shorten(string s)
    {
        s = s.Trim();
        return s.Length > 200 ? s[..200] + "…" : s;
    }
}
