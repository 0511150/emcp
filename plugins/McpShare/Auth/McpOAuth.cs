using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Auth;

/// <summary>一个 MCP 服务的 OAuth 令牌（与刷新所需的客户端信息）。</summary>
public sealed class OAuthToken
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = string.Empty;
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_at")] public DateTimeOffset? ExpiresAt { get; set; }
    [JsonPropertyName("token_endpoint")] public string TokenEndpoint { get; set; } = string.Empty;
    [JsonPropertyName("client_id")] public string ClientId { get; set; } = string.Empty;
    [JsonPropertyName("client_secret")] public string? ClientSecret { get; set; }
    [JsonPropertyName("resource")] public string? Resource { get; set; }
    [JsonPropertyName("scope")] public string? Scope { get; set; }

    /// <summary>已过期或一分钟内过期。</summary>
    [JsonIgnore] public bool Expiring => ExpiresAt is { } t && t <= DateTimeOffset.UtcNow.AddMinutes(1);

    [JsonIgnore] public string Authorization => "Bearer " + AccessToken;
}

/// <summary>
/// MCP 授权（MCP 规范 2025-06 起的 OAuth 2.1）：未授权时服务返回 401 →
/// 读取受保护资源元数据（RFC 9728）找到授权服务器 → 授权服务器元数据（RFC 8414 / OIDC）→
/// 动态注册客户端（RFC 7591）→ 浏览器里授权码 + PKCE（回调到本机 127.0.0.1 的临时端口）→ 换取令牌（带 RFC 8707 resource）。
/// 令牌过期前用 refresh_token 刷新。
/// </summary>
public static partial class McpOAuth
{
    public static string ClientName => Tr("EasyTier MCP 共享", "EasyTier MCP Share");

    /// <summary>OAuth 请求走系统代理（授权服务器都在互联网上）。</summary>
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>登录：打开浏览器完成授权，返回令牌。<paramref name="openBrowser"/> 收到授权地址。</summary>
    public static async Task<OAuthToken> LoginAsync(string serverUrl, Action<string> openBrowser, TimeSpan timeout, CancellationToken ct)
    {
        var server = new Uri(serverUrl);
        var (resourceMeta, scopeHint) = await DiscoverResourceAsync(server, ct).ConfigureAwait(false);
        string issuer = resourceMeta?["authorization_servers"] is JsonArray { Count: > 0 } servers && servers[0]?.GetValue<string>() is { Length: > 0 } s0
            ? s0
            : server.GetLeftPart(UriPartial.Authority);
        var asMeta = await DiscoverAuthServerAsync(new Uri(issuer), ct).ConfigureAwait(false);
        var origin = new Uri(issuer).GetLeftPart(UriPartial.Authority);
        string authorize = Str(asMeta, "authorization_endpoint") ?? origin + "/authorize";
        string tokenEndpoint = Str(asMeta, "token_endpoint") ?? origin + "/token";
        string? register = Str(asMeta, "registration_endpoint") ?? (asMeta is null ? origin + "/register" : null);
        string? scope = scopeHint ?? (resourceMeta?["scopes_supported"] is JsonArray scopes && scopes.Count > 0
            ? string.Join(' ', scopes.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrEmpty(x)))
            : null);
        string resource = Str(resourceMeta, "resource") ?? CanonicalResource(server);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string redirect = $"http://127.0.0.1:{port}/callback";

        if (register is null) throw new InvalidOperationException(Tr("该服务不支持自动注册客户端，无法在这里登录（可在“编辑”里填写 Authorization 请求头）", "This service doesn't support automatic client registration, so you can't sign in here (you can enter an Authorization header in \"Edit\")"));
        var (clientId, clientSecret) = await RegisterAsync(register, redirect, scope, ct).ConfigureAwait(false);

        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = Base64Url(RandomNumberGenerator.GetBytes(16));
        var query = new List<KeyValuePair<string, string>>
        {
            new("response_type", "code"), new("client_id", clientId), new("redirect_uri", redirect),
            new("code_challenge", challenge), new("code_challenge_method", "S256"), new("state", state), new("resource", resource)
        };
        if (!string.IsNullOrWhiteSpace(scope)) query.Add(new("scope", scope));
        string url = authorize + (authorize.Contains('?') ? "&" : "?") + string.Join('&', query.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
        openBrowser(url);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        string code;
        try
        {
            code = await WaitForCodeAsync(listener, state, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(Tr("等待浏览器授权超时", "Timed out waiting for browser authorization"));
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirect,
            ["client_id"] = clientId, ["code_verifier"] = verifier, ["resource"] = resource
        };
        if (clientSecret is not null) form["client_secret"] = clientSecret;
        var token = await TokenRequestAsync(tokenEndpoint, form, ct).ConfigureAwait(false);
        token.TokenEndpoint = tokenEndpoint;
        token.ClientId = clientId;
        token.ClientSecret = clientSecret;
        token.Resource = resource;
        token.Scope ??= scope;
        return token;
    }

    /// <summary>用 refresh_token 刷新；没有 refresh_token 或刷新被拒时抛出异常（需要重新登录）。</summary>
    public static async Task<OAuthToken> RefreshAsync(OAuthToken old, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(old.RefreshToken)) throw new InvalidOperationException(Tr("登录已过期，请重新登录", "Sign-in expired. Please sign in again."));
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = old.RefreshToken!, ["client_id"] = old.ClientId
        };
        if (old.Resource is not null) form["resource"] = old.Resource;
        if (old.ClientSecret is not null) form["client_secret"] = old.ClientSecret;
        var token = await TokenRequestAsync(old.TokenEndpoint, form, ct).ConfigureAwait(false);
        token.TokenEndpoint = old.TokenEndpoint;
        token.ClientId = old.ClientId;
        token.ClientSecret = old.ClientSecret;
        token.Resource = old.Resource;
        token.RefreshToken ??= old.RefreshToken;
        token.Scope ??= old.Scope;
        return token;
    }

    /// <summary>令牌按服务地址保存：去掉查询与片段，主机小写，末尾斜杠统一去掉。</summary>
    public static string KeyOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? CanonicalResource(u) : url.Trim();

    private static string CanonicalResource(Uri u) =>
        (u.Scheme.ToLowerInvariant() + "://" + u.Authority.ToLowerInvariant() + u.AbsolutePath).TrimEnd('/');

    // ---------------- 发现 ----------------

    /// <summary>受保护资源元数据：先看 401 的 WWW-Authenticate（resource_metadata、scope），再按约定地址查找。</summary>
    private static async Task<(JsonObject? Meta, string? Scope)> DiscoverResourceAsync(Uri server, CancellationToken ct)
    {
        string? metaUrl = null, scope = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, server)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"mcp-share","version":"1"}}}""",
                    Encoding.UTF8, "application/json")
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.Unauthorized && resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(Tr("该服务不需要登录", "This service doesn't require sign-in"));
            }
            foreach (var h in resp.Headers.WwwAuthenticate)
            {
                var p = h.Parameter ?? string.Empty;
                metaUrl ??= Param(p, "resource_metadata");
                scope ??= Param(p, "scope");
            }
        }
        catch (HttpRequestException)
        {
            // 连不上时下面的元数据请求会给出更明确的错误
        }
        var candidates = new List<string>();
        if (metaUrl is not null) candidates.Add(metaUrl);
        string origin = server.GetLeftPart(UriPartial.Authority);
        string path = server.AbsolutePath.TrimEnd('/');
        if (path.Length > 0) candidates.Add(origin + "/.well-known/oauth-protected-resource" + path);
        candidates.Add(origin + "/.well-known/oauth-protected-resource");
        foreach (var c in candidates)
        {
            if (await GetJsonAsync(c, ct).ConfigureAwait(false) is { } meta) return (meta, scope);
        }
        return (null, scope);
    }

    private static async Task<JsonObject?> DiscoverAuthServerAsync(Uri issuer, CancellationToken ct)
    {
        string origin = issuer.GetLeftPart(UriPartial.Authority);
        string path = issuer.AbsolutePath.TrimEnd('/');
        var candidates = path.Length > 0
            ? new[] { origin + "/.well-known/oauth-authorization-server" + path, origin + "/.well-known/openid-configuration" + path, origin + path + "/.well-known/openid-configuration" }
            : new[] { origin + "/.well-known/oauth-authorization-server", origin + "/.well-known/openid-configuration" };
        foreach (var c in candidates)
        {
            if (await GetJsonAsync(c, ct).ConfigureAwait(false) is { } meta && Str(meta, "authorization_endpoint") is not null) return meta;
        }
        return null;
    }

    private static async Task<JsonObject?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-06-18");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<(string ClientId, string? Secret)> RegisterAsync(string endpoint, string redirect, string? scope, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["client_name"] = ClientName,
            ["redirect_uris"] = new JsonArray(redirect),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none"
        };
        if (!string.IsNullOrWhiteSpace(scope)) body["scope"] = scope;
        using var resp = await Http.PostAsync(endpoint, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(Tr($"注册客户端失败（HTTP {(int)resp.StatusCode}）{Brief(text)}", $"Client registration failed (HTTP {(int)resp.StatusCode}) {Brief(text)}"));
        var o = JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException(Tr("注册客户端的响应无法解析", "Can't parse the client registration response"));
        return (Str(o, "client_id") ?? throw new InvalidDataException(Tr("注册客户端的响应没有 client_id", "The client registration response has no client_id")), Str(o, "client_secret"));
    }

    private static async Task<OAuthToken> TokenRequestAsync(string endpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonObject? o = null;
        try { o = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        if (!resp.IsSuccessStatusCode || o is null || Str(o, "access_token") is not { Length: > 0 } access)
        {
            string err = Str(o, "error_description") ?? Str(o, "error") ?? Brief(text);
            throw new InvalidOperationException(Tr($"获取令牌失败（HTTP {(int)resp.StatusCode}）{(err.Length > 0 ? "：" + err : string.Empty)}", $"Failed to get a token (HTTP {(int)resp.StatusCode}){(err.Length > 0 ? ": " + err : string.Empty)}"));
        }
        long? expires = o["expires_in"] is JsonValue v && v.TryGetValue<long>(out var n) ? n
            : o["expires_in"] is JsonValue sv && sv.TryGetValue<string>(out var ns) && long.TryParse(ns, out var n2) ? n2 : null;
        return new OAuthToken
        {
            AccessToken = access,
            RefreshToken = Str(o, "refresh_token"),
            ExpiresAt = expires is > 0 ? DateTimeOffset.UtcNow.AddSeconds(expires.Value) : null,
            Scope = Str(o, "scope")
        };
    }

    // ---------------- 本机回调 ----------------

    /// <summary>在 127.0.0.1 临时端口上等浏览器回调 <c>/callback?code=…&amp;state=…</c>，回一个“可以关闭此页面”的页面。</summary>
    private static async Task<string> WaitForCodeAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            var stream = client.GetStream();
            string? target = await ReadRequestTargetAsync(stream, ct).ConfigureAwait(false);
            if (target is null || !target.StartsWith("/callback", StringComparison.Ordinal))
            {
                await RespondAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                continue;
            }
            var q = ParseQuery(target);
            if (q.GetValueOrDefault("state") != state)
            {
                await RespondAsync(stream, 400, Page(Tr("登录失败", "Sign-in failed"), Tr("回调参数不匹配，请回到 EasyTier 重新登录。", "The callback parameters don't match. Go back to EasyTier and sign in again.")), ct).ConfigureAwait(false);
                continue;
            }
            if (q.GetValueOrDefault("error") is { } error)
            {
                string desc = q.GetValueOrDefault("error_description") ?? error;
                await RespondAsync(stream, 200, Page(Tr("登录未完成", "Sign-in not completed"), desc), ct).ConfigureAwait(false);
                throw new InvalidOperationException(error == "access_denied" ? Tr("已取消授权", "Authorization canceled") : Tr("授权失败：", "Authorization failed: ") + desc);
            }
            if (q.GetValueOrDefault("code") is not { Length: > 0 } code)
            {
                await RespondAsync(stream, 400, Page(Tr("登录失败", "Sign-in failed"), Tr("回调里没有授权码。", "The callback has no authorization code.")), ct).ConfigureAwait(false);
                continue;
            }
            await RespondAsync(stream, 200, Page(Tr("登录成功", "Signed in"), Tr("可以关闭此页面，回到 EasyTier。", "You can close this page and go back to EasyTier.")), ct).ConfigureAwait(false);
            return code;
        }
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        int total = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (total < buf.Length)
            {
                int n = await stream.ReadAsync(buf.AsMemory(total), cts.Token).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (Encoding.ASCII.GetString(buf, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        var first = Encoding.ASCII.GetString(buf, 0, total).Split("\r\n")[0].Split(' ');
        return first.Length >= 2 && first[0] == "GET" ? first[1] : null;
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(head, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
    }

    private static string Page(string title, string text) =>
        $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>{WebUtility.HtmlEncode(title)}</title></head>" +
        $"<body style=\"font-family:system-ui,sans-serif;background:#141416;color:#e6e6e6;display:flex;align-items:center;justify-content:center;height:100vh;margin:0\">" +
        $"<div style=\"text-align:center\"><h2>{WebUtility.HtmlEncode(title)}</h2><p style=\"color:#9a9aa3\">{WebUtility.HtmlEncode(text)}</p></div></body></html>";

    // ---------------- 工具 ----------------

    internal static Dictionary<string, string> ParseQuery(string target)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        int q = target.IndexOf('?');
        if (q < 0) return result;
        foreach (var part in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string k = Uri.UnescapeDataString((eq < 0 ? part : part[..eq]).Replace('+', ' '));
            string v = eq < 0 ? string.Empty : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            result.TryAdd(k, v);
        }
        return result;
    }

    /// <summary>WWW-Authenticate 参数（<c>resource_metadata="…"</c>，引号可省略）。</summary>
    internal static string? Param(string header, string name)
    {
        var m = Regex.Match(header, $@"(?:^|[\s,]){Regex.Escape(name)}\s*=\s*(?:""([^""]*)""|([^\s,]+))", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Brief(string text)
    {
        text = text.Trim();
        return text.Length > 120 ? text[..120] + "…" : text;
    }
}
