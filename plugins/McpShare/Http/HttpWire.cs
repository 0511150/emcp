using System.Globalization;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Http;

/// <summary>
/// HTTP/1.1 报文头（请求行或状态行 + 头字段）。头字段保留原始顺序与大小写，转发时原样写出（只改需要改的字段）。
/// </summary>
public sealed class HttpHead
{
    public const int MaxHeadBytes = 64 * 1024;

    /// <summary>请求：方法；响应：空。</summary>
    public string Method { get; set; } = string.Empty;
    /// <summary>请求：目标（路径 + 查询）。</summary>
    public string Target { get; set; } = string.Empty;
    public string Version { get; set; } = "HTTP/1.1";
    /// <summary>响应：状态码；请求：0。</summary>
    public int Status { get; set; }
    public string Reason { get; set; } = string.Empty;
    public List<KeyValuePair<string, string>> Headers { get; } = [];

    public bool IsResponse => Status > 0;

    public string? Get(string name)
    {
        foreach (var h in Headers)
        {
            if (string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)) return h.Value;
        }
        return null;
    }

    /// <summary>设置头字段：替换第一个同名字段并删除其余同名字段，没有时追加。</summary>
    public void Set(string name, string value)
    {
        int first = Headers.FindIndex(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase));
        if (first < 0)
        {
            Headers.Add(new(name, value));
            return;
        }
        Headers[first] = new(Headers[first].Key, value);
        for (int i = Headers.Count - 1; i > first; i--)
        {
            if (string.Equals(Headers[i].Key, name, StringComparison.OrdinalIgnoreCase)) Headers.RemoveAt(i);
        }
    }

    public void Remove(string name) => Headers.RemoveAll(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>某个以逗号分隔的头字段是否含有某个值（忽略大小写，如 <c>Connection: keep-alive, Upgrade</c>）。</summary>
    public bool HasToken(string name, string token)
    {
        foreach (var h in Headers)
        {
            if (!string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var part in h.Value.Split(','))
            {
                if (string.Equals(part.Trim(), token, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    public bool IsChunked => HasToken("Transfer-Encoding", "chunked");

    /// <summary>Content-Length；没有或无效时为 null。</summary>
    public long? ContentLength =>
        long.TryParse(Get("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;

    /// <summary>本报文之后连接是否保持（HTTP/1.1 默认保持，HTTP/1.0 默认关闭）。</summary>
    public bool KeepAlive => Version == "HTTP/1.0" ? HasToken("Connection", "keep-alive") : !HasToken("Connection", "close");

    /// <summary>请求路径（不含查询）。</summary>
    public string Path
    {
        get
        {
            int q = Target.IndexOf('?');
            return q < 0 ? Target : Target[..q];
        }
    }

    public byte[] Serialize()
    {
        var sb = new StringBuilder(256);
        if (IsResponse) sb.Append(Version).Append(' ').Append(Status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Reason);
        else sb.Append(Method).Append(' ').Append(Target).Append(' ').Append(Version);
        sb.Append("\r\n");
        foreach (var h in Headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
        sb.Append("\r\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    public static HttpHead Response(int status, string reason) => new() { Status = status, Reason = reason };

    public static HttpHead Request(string method, string target) => new() { Method = method, Target = target };

    /// <summary>解析报文头文本（不含结尾空行）。格式不对时返回 null。</summary>
    public static HttpHead? Parse(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return null;
        var head = new HttpHead();
        var start = lines[0].Split(' ', 3);
        if (start.Length < 2) return null;
        if (start[0].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            if (!int.TryParse(start[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status) || status is < 100 or > 999) return null;
            head.Version = start[0];
            head.Status = status;
            head.Reason = start.Length > 2 ? start[2] : string.Empty;
        }
        else
        {
            if (start.Length < 3 || !start[2].StartsWith("HTTP/", StringComparison.Ordinal) || start[0].Length == 0 || start[0].Any(c => c is < 'A' or > 'Z')) return null;
            head.Method = start[0];
            head.Target = start[1];
            head.Version = start[2];
        }
        for (int i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            int colon = line.IndexOf(':');
            if (colon <= 0) return null;
            head.Headers.Add(new(line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return head;
    }
}

/// <summary>
/// 带缓冲的读取端：先按行读报文头，再按字节读报文体，缓冲里多读的数据不会丢失。
/// </summary>
public sealed class HttpReader
{
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    public HttpReader(Stream stream) => _stream = stream;

    public Stream BaseStream => _stream;

    /// <summary>缓冲中尚未读取的字节数。</summary>
    public int Buffered => _end - _start;

    private async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        if (_start > 0 && _start == _end) _start = _end = 0;
        if (_end == _buffer.Length)
        {
            if (_start == 0) return true; // 缓冲已满，交给调用方判断
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        int n = await _stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
        if (n == 0) return false;
        _end += n;
        return true;
    }

    /// <summary>读一行（不含 CRLF / LF）；在行开始前遇到 EOF 返回 null，行中途 EOF 抛出 <see cref="IOException"/>。</summary>
    public async ValueTask<string?> ReadLineAsync(int maxLength, CancellationToken ct)
    {
        var sb = new StringBuilder();
        bool any = false;
        while (true)
        {
            for (int i = _start; i < _end; i++)
            {
                if (_buffer[i] != (byte)'\n') continue;
                int len = i - _start;
                if (len > 0 && _buffer[i - 1] == (byte)'\r') len--;
                sb.Append(Encoding.Latin1.GetString(_buffer, _start, len));
                _start = i + 1;
                return sb.ToString();
            }
            if (_end > _start)
            {
                any = true;
                int take = _end - _start;
                // 留下可能的 '\r'，以便与下一块里的 '\n' 一起去掉
                if (_buffer[_end - 1] == (byte)'\r') take--;
                sb.Append(Encoding.Latin1.GetString(_buffer, _start, take));
                _start += take;
                if (sb.Length > maxLength) throw new InvalidDataException(Tr("HTTP 行过长", "HTTP line too long"));
            }
            if (!await FillAsync(ct).ConfigureAwait(false))
            {
                if (!any && sb.Length == 0 && _start == _end) return null;
                throw new IOException(Tr("连接在一行中途关闭", "The connection closed in the middle of a line"));
            }
        }
    }

    /// <summary>读报文头；连接在报文开始前正常关闭时返回 null。</summary>
    public async ValueTask<HttpHead?> ReadHeadAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        int total = 0;
        while (true)
        {
            var line = await ReadLineAsync(HttpHead.MaxHeadBytes, ct).ConfigureAwait(false);
            if (line is null)
            {
                if (lines.Count == 0) return null;
                throw new IOException(Tr("连接在报文头中途关闭", "The connection closed in the middle of the headers"));
            }
            if (line.Length == 0)
            {
                if (lines.Count == 0) continue; // 允许报文之间的空行
                break;
            }
            total += line.Length + 2;
            if (total > HttpHead.MaxHeadBytes || lines.Count > 200) throw new InvalidDataException(Tr("HTTP 报文头过大", "HTTP headers too large"));
            lines.Add(line);
        }
        return HttpHead.Parse(lines) ?? throw new InvalidDataException(Tr("HTTP 报文头格式错误", "Malformed HTTP headers"));
    }

    /// <summary>读取最多 buffer.Length 个字节（优先取缓冲）；EOF 时返回 0。</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_end > _start)
        {
            int n = Math.Min(buffer.Length, _end - _start);
            _buffer.AsMemory(_start, n).CopyTo(buffer);
            _start += n;
            return n;
        }
        return await _stream.ReadAsync(buffer, ct).ConfigureAwait(false);
    }

    public async ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken ct)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            int n = await ReadAsync(buffer[done..], ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException(Tr("连接提前关闭", "The connection closed early"));
            done += n;
        }
    }
}

/// <summary>报文体的转发与读取。</summary>
public static class HttpBody
{
    private const int CopyBuffer = 16 * 1024;

    /// <summary>响应是否没有报文体（1xx、204、304，或 HEAD 请求的响应）。</summary>
    public static bool ResponseHasNoBody(HttpHead response, string requestMethod) =>
        response.Status is < 200 or 204 or 304 || requestMethod == "HEAD";

    /// <summary>
    /// 把一个报文的报文体从 <paramref name="src"/> 原样转发到 <paramref name="dst"/>（chunked 保留分块格式，每块立即写出，SSE 不被缓冲）。
    /// 返回 false 表示报文体以关闭连接结束（之后连接不能再用）。
    /// </summary>
    public static async Task<bool> RelayAsync(HttpReader src, Stream dst, HttpHead head, string requestMethod, CancellationToken ct)
    {
        if (head.IsResponse && ResponseHasNoBody(head, requestMethod)) return true;
        if (head.IsChunked)
        {
            await RelayChunkedAsync(src, dst, ct).ConfigureAwait(false);
            return true;
        }
        if (head.ContentLength is { } length)
        {
            await RelayExactAsync(src, dst, length, ct).ConfigureAwait(false);
            return true;
        }
        if (!head.IsResponse) return true; // 请求没有长度信息：没有报文体
        // 响应以关闭连接结束
        var buf = new byte[CopyBuffer];
        while (true)
        {
            int n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) return false;
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task RelayExactAsync(HttpReader src, Stream dst, long length, CancellationToken ct)
    {
        var buf = new byte[(int)Math.Min(CopyBuffer, Math.Max(1, length))];
        long left = length;
        while (left > 0)
        {
            int n = await src.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException(Tr("报文体不完整", "Incomplete message body"));
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            left -= n;
        }
        await dst.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task RelayChunkedAsync(HttpReader src, Stream dst, CancellationToken ct)
    {
        while (true)
        {
            var sizeLine = await src.ReadLineAsync(4096, ct).ConfigureAwait(false) ?? throw new EndOfStreamException(Tr("分块报文不完整", "Incomplete chunked message"));
            long size = ParseChunkSize(sizeLine);
            await WriteAsciiAsync(dst, sizeLine + "\r\n", ct).ConfigureAwait(false);
            if (size == 0)
            {
                // 尾部字段，直到空行
                while (true)
                {
                    var trailer = await src.ReadLineAsync(HttpHead.MaxHeadBytes, ct).ConfigureAwait(false) ?? throw new EndOfStreamException(Tr("分块报文不完整", "Incomplete chunked message"));
                    await WriteAsciiAsync(dst, trailer + "\r\n", ct).ConfigureAwait(false);
                    if (trailer.Length == 0) break;
                }
                await dst.FlushAsync(ct).ConfigureAwait(false);
                return;
            }
            await RelayExactAsync(src, dst, size, ct).ConfigureAwait(false);
            var crlf = await src.ReadLineAsync(16, ct).ConfigureAwait(false);
            if (crlf is not { Length: 0 }) throw new InvalidDataException(Tr("分块格式错误", "Malformed chunk"));
            await WriteAsciiAsync(dst, "\r\n", ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public static long ParseChunkSize(string line)
    {
        int semi = line.IndexOf(';');
        var hex = (semi < 0 ? line : line[..semi]).Trim();
        if (hex.Length is 0 or > 15 || !long.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) || size < 0)
        {
            throw new InvalidDataException(Tr("分块长度无效", "Invalid chunk size"));
        }
        return size;
    }

    /// <summary>读出完整的请求 / 响应报文体（解码 chunked），超过 <paramref name="maxBytes"/> 抛出 <see cref="InvalidDataException"/>。</summary>
    public static async Task<byte[]> ReadAllAsync(HttpReader src, HttpHead head, int maxBytes, CancellationToken ct, string requestMethod = "GET")
    {
        if (head.IsResponse && ResponseHasNoBody(head, requestMethod)) return [];
        using var ms = new MemoryStream();
        if (head.IsChunked)
        {
            while (true)
            {
                var sizeLine = await src.ReadLineAsync(4096, ct).ConfigureAwait(false) ?? throw new EndOfStreamException(Tr("分块报文不完整", "Incomplete chunked message"));
                long size = ParseChunkSize(sizeLine);
                if (size == 0)
                {
                    while ((await src.ReadLineAsync(HttpHead.MaxHeadBytes, ct).ConfigureAwait(false) ?? throw new EndOfStreamException(Tr("分块报文不完整", "Incomplete chunked message"))).Length > 0) { }
                    return ms.ToArray();
                }
                if (ms.Length + size > maxBytes) throw new InvalidDataException(Tr("报文体过大", "Message body too large"));
                var chunk = new byte[size];
                await src.ReadExactlyAsync(chunk, ct).ConfigureAwait(false);
                ms.Write(chunk);
                if (await src.ReadLineAsync(16, ct).ConfigureAwait(false) is not { Length: 0 }) throw new InvalidDataException(Tr("分块格式错误", "Malformed chunk"));
            }
        }
        if (head.ContentLength is { } length)
        {
            if (length > maxBytes) throw new InvalidDataException(Tr("报文体过大", "Message body too large"));
            var body = new byte[length];
            await src.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            return body;
        }
        if (!head.IsResponse) return [];
        var buf = new byte[CopyBuffer];
        while (true)
        {
            int n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) return ms.ToArray();
            if (ms.Length + n > maxBytes) throw new InvalidDataException(Tr("报文体过大", "Message body too large"));
            ms.Write(buf, 0, n);
        }
    }

    /// <summary>丢弃报文体（拒绝请求后仍要读掉，才能继续处理同一连接上的下一个请求）。</summary>
    public static Task DrainAsync(HttpReader src, HttpHead head, CancellationToken ct) => RelayAsync(src, Stream.Null, head, head.Method, ct);

    private static ValueTask WriteAsciiAsync(Stream dst, string text, CancellationToken ct) => dst.WriteAsync(Encoding.Latin1.GetBytes(text), ct);
}

/// <summary>服务端写响应的辅助方法。</summary>
public static class HttpResponses
{
    public static string ReasonOf(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        406 => "Not Acceptable",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Status"
    };

    public static async Task WriteAsync(Stream stream, int status, string? contentType, ReadOnlyMemory<byte> body, CancellationToken ct,
        IEnumerable<KeyValuePair<string, string>>? extraHeaders = null, bool close = false)
    {
        var head = HttpHead.Response(status, ReasonOf(status));
        if (contentType is not null) head.Headers.Add(new("Content-Type", contentType));
        head.Headers.Add(new("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture)));
        head.Headers.Add(new("Cache-Control", "no-store"));
        if (extraHeaders is not null) head.Headers.AddRange(extraHeaders);
        if (close) head.Headers.Add(new("Connection", "close"));
        await stream.WriteAsync(head.Serialize(), ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteJsonAsync(Stream stream, int status, string json, CancellationToken ct,
        IEnumerable<KeyValuePair<string, string>>? extraHeaders = null, bool close = false) =>
        WriteAsync(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), ct, extraHeaders, close);

    /// <summary>简短的错误响应：<c>{"error":"..."}</c>。</summary>
    public static Task WriteErrorAsync(Stream stream, int status, string message, CancellationToken ct, bool close = false) =>
        WriteJsonAsync(stream, status, System.Text.Json.JsonSerializer.Serialize(new { error = message }), ct, null, close);
}

/// <summary>以 chunked 方式写出的 SSE 响应（每个事件立即发出）。</summary>
public sealed class SseWriter
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _ended;

    private SseWriter(Stream stream) => _stream = stream;

    public static async Task<SseWriter> StartAsync(Stream stream, IEnumerable<KeyValuePair<string, string>>? extraHeaders, CancellationToken ct)
    {
        var head = HttpHead.Response(200, "OK");
        head.Headers.Add(new("Content-Type", "text/event-stream"));
        head.Headers.Add(new("Cache-Control", "no-cache, no-transform"));
        head.Headers.Add(new("Transfer-Encoding", "chunked"));
        if (extraHeaders is not null) head.Headers.AddRange(extraHeaders);
        await stream.WriteAsync(head.Serialize(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        return new SseWriter(stream);
    }

    /// <summary>发送一个 <c>message</c> 事件，data 为一行 JSON。</summary>
    public Task WriteMessageAsync(string json, CancellationToken ct) => WriteChunkAsync("event: message\ndata: " + json.Replace("\n", "\ndata: ") + "\n\n", ct);

    /// <summary>注释行（保活，同时检测对方是否已断开）。</summary>
    public Task WriteCommentAsync(string text, CancellationToken ct) => WriteChunkAsync(": " + text + "\n\n", ct);

    private async Task WriteChunkAsync(string text, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ended) return;
            await _stream.WriteAsync(Encoding.ASCII.GetBytes(payload.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n"), ct).ConfigureAwait(false);
            await _stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await _stream.WriteAsync("\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EndAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ended) return;
            _ended = true;
            await _stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>SSE 解析：按事件返回（event 名与合并后的 data）。</summary>
public static class SseParser
{
    public sealed record SseEvent(string Event, string Data, string? Id);

    public static async IAsyncEnumerable<SseEvent> ReadAsync(TextReader reader, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string evt = "message";
        string? id = null;
        var data = new StringBuilder();
        bool hasData = false;
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) yield break;
            if (line.Length == 0)
            {
                if (hasData) yield return new SseEvent(evt, data.ToString(), id);
                evt = "message";
                data.Clear();
                hasData = false;
                continue;
            }
            if (line[0] == ':') continue;
            int colon = line.IndexOf(':');
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            switch (field)
            {
                case "event": evt = value; break;
                case "id": id = value; break;
                case "data":
                    if (hasData) data.Append('\n');
                    data.Append(value);
                    hasData = true;
                    break;
            }
        }
    }
}
