using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Apps;

public enum TomlKind { String, Raw, Array, Table }

/// <summary>TOML 值：字符串、原样文本（数字/布尔/日期）、数组或表。</summary>
public sealed class TomlValue
{
    public TomlKind Kind { get; init; }
    public string Text { get; init; } = string.Empty;
    public List<TomlValue> Items { get; } = [];
    public Dictionary<string, TomlValue> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>字符串或原样标量的文本，其他类型为 null。</summary>
    public string? AsString => Kind is TomlKind.String or TomlKind.Raw ? Text : null;

    public static TomlValue NewTable() => new() { Kind = TomlKind.Table };

    /// <summary>把 <paramref name="value"/> 放到 <paramref name="path"/>（从 <paramref name="from"/> 起）；中间的表按需创建，两边都是表时合并。</summary>
    public static void SetPath(Dictionary<string, TomlValue> fields, IReadOnlyList<string> path, int from, TomlValue value)
    {
        for (int i = from; i < path.Count - 1; i++)
        {
            if (!fields.TryGetValue(path[i], out var t) || t.Kind != TomlKind.Table) fields[path[i]] = t = NewTable();
            fields = t.Fields;
        }
        var last = path[^1];
        if (value.Kind == TomlKind.Table && fields.TryGetValue(last, out var ex) && ex.Kind == TomlKind.Table)
            foreach (var kv in value.Fields) ex.Fields[kv.Key] = kv.Value;
        else fields[last] = value;
    }
}

/// <summary>表头 <c>[a.b]</c> / <c>[[a]]</c>：整个表占 [Start, ContentEnd)，不含其后的空行与注释。</summary>
public sealed class TomlTable(IReadOnlyList<string> path, bool isArray, int start, int contentEnd)
{
    public IReadOnlyList<string> Path { get; } = path;
    public bool IsArray { get; } = isArray;
    public int Start { get; } = start;
    public int ContentEnd { get; internal set; } = contentEnd;
}

/// <summary>一行 <c>key = value</c>（可跨多行）。Path 是完整路径（表头路径 + 键路径）。</summary>
public sealed record TomlKeyLine(int Table, IReadOnlyList<string> Path, TomlValue Value, int Start, int End);

public sealed class TomlDocument(string text)
{
    public string Text { get; } = text;
    public List<TomlTable> Tables { get; } = [];
    public List<TomlKeyLine> Keys { get; } = [];
}

/// <summary>够 Codex 配置用的最小 TOML 读取与编辑：只改动指定条目，其余文本（含换行风格）原样保留。</summary>
public static class MiniToml
{
    public static TomlDocument Parse(string text) => new Parser(text).Run();

    /// <summary>名称段是否需要加引号。</summary>
    public static string Key(string segment) =>
        segment.Length > 0 && segment.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-')
            ? segment : Quote(segment);

    /// <summary>生成基本字符串字面量。</summary>
    public static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < ' ' or '\u007f': sb.Append("\\u").Append(((int)c).ToString("x4")); break;
                default: sb.Append(c); break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>检测换行风格。</summary>
    public static string DetectNewline(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>
    /// 删除 <c>mcp_servers.&lt;name&gt;</c> 及其子表，以及 <c>[mcp_servers]</c>/根表里以该名称开头的点号键行。
    /// 删除后若留下两个连续空行则收拢一个；返回是否删除了内容。
    /// </summary>
    public static (string Text, bool Removed) RemoveServer(TomlDocument doc, string name)
    {
        var ranges = new List<(int S, int E)>();
        var gone = new HashSet<int>();
        for (int i = 0; i < doc.Tables.Count; i++)
        {
            var t = doc.Tables[i];
            if (t.Path.Count >= 2 && t.Path[0] == "mcp_servers" && t.Path[1] == name)
            {
                ranges.Add((t.Start, t.ContentEnd));
                gone.Add(i);
            }
        }
        foreach (var k in doc.Keys)
            if (!gone.Contains(k.Table) && k.Path.Count >= 2 && k.Path[0] == "mcp_servers" && k.Path[1] == name)
                ranges.Add((k.Start, k.End));
        if (ranges.Count == 0) return (doc.Text, false);

        var sb = new StringBuilder(doc.Text);
        foreach (var (s0, e) in ranges.OrderByDescending(r => r.S))
        {
            int s = s0;
            sb.Remove(s, e - s);
            if (!BlankBefore(sb, s)) continue;
            while (s < sb.Length && BlankLineLength(sb, s) is > 0 and var len) sb.Remove(s, len);
            if (s >= sb.Length) sb.Remove(s - (sb[s - 2] == '\r' ? 2 : 1), sb[s - 2] == '\r' ? 2 : 1);
        }
        return (sb.ToString(), true);
    }

    /// <summary>在末尾追加一个块（前面空一行）。</summary>
    public static string Append(string text, string block, string newline)
    {
        var sb = new StringBuilder(text);
        if (sb.Length > 0 && sb[^1] != '\n') sb.Append(newline);
        if (sb.Length > 0 && !BlankBefore(sb, sb.Length)) sb.Append(newline);
        return sb.Append(block).ToString();
    }

    private static bool BlankBefore(StringBuilder sb, int s) =>
        s >= 2 && sb[s - 1] == '\n' && (sb[s - 2] == '\n' || (sb[s - 2] == '\r' && (s == 2 || (s >= 3 && sb[s - 3] == '\n'))));

    private static int BlankLineLength(StringBuilder sb, int s) =>
        sb[s] == '\n' ? 1 : sb[s] == '\r' && s + 1 < sb.Length && sb[s + 1] == '\n' ? 2 : 0;

    // ---------------- 解析 ----------------

    private sealed class Parser(string s)
    {
        private int _p;

        public TomlDocument Run()
        {
            var doc = new TomlDocument(s);
            int table = -1;
            IReadOnlyList<string> tablePath = [];
            while (_p < s.Length)
            {
                int lineStart = _p;
                SkipWs();
                if (_p >= s.Length) break;
                char c = s[_p];
                if (c is '\n' or '\r') { SkipEol(); continue; }
                if (c == '#') { SkipComment(); continue; }
                if (c == '[')
                {
                    bool arr = _p + 1 < s.Length && s[_p + 1] == '[';
                    _p += arr ? 2 : 1;
                    var path = ParseKey();
                    SkipWs();
                    Expect(']');
                    if (arr) Expect(']');
                    EndOfLine();
                    doc.Tables.Add(new TomlTable(path, arr, lineStart, _p));
                    table = doc.Tables.Count - 1;
                    tablePath = path;
                    continue;
                }
                var key = ParseKey();
                SkipWs();
                Expect('=');
                SkipWs();
                var value = ParseValue();
                EndOfLine();
                doc.Keys.Add(new TomlKeyLine(table, [.. tablePath, .. key], value, lineStart, _p));
                if (table >= 0) doc.Tables[table].ContentEnd = _p;
            }
            return doc;
        }

        private InvalidDataException Fail(string msg)
        {
            int line = 1;
            for (int i = 0; i < _p && i < s.Length; i++) if (s[i] == '\n') line++;
            return new InvalidDataException(Tr($"Codex 的 config.toml 无法解析（第 {line} 行）：{msg}", $"Can't parse Codex config.toml (line {line}): {msg}"));
        }

        private void SkipWs() { while (_p < s.Length && s[_p] is ' ' or '\t') _p++; }

        private void SkipComment() { while (_p < s.Length && s[_p] is not ('\n' or '\r')) _p++; SkipEol(); }

        private void SkipEol()
        {
            if (_p < s.Length && s[_p] == '\r') _p++;
            if (_p < s.Length && s[_p] == '\n') _p++;
        }

        private void Expect(char c)
        {
            if (_p >= s.Length || s[_p] != c) throw Fail(Tr($"缺少“{c}”", $"Missing \"{c}\""));
            _p++;
        }

        private void EndOfLine()
        {
            SkipWs();
            if (_p < s.Length && s[_p] == '#') while (_p < s.Length && s[_p] is not ('\n' or '\r')) _p++;
            if (_p >= s.Length) return;
            if (s[_p] is not ('\n' or '\r')) throw Fail(Tr("一行里有多余内容", "Unexpected content at the end of the line"));
            SkipEol();
        }

        /// <summary>数组/内联表里的空白：含换行与注释。</summary>
        private void SkipAll()
        {
            while (_p < s.Length)
            {
                if (s[_p] is ' ' or '\t' or '\n' or '\r') _p++;
                else if (s[_p] == '#') while (_p < s.Length && s[_p] != '\n') _p++;
                else break;
            }
        }

        private List<string> ParseKey()
        {
            var parts = new List<string>();
            while (true)
            {
                SkipWs();
                if (_p >= s.Length) throw Fail(Tr("键不完整", "Incomplete key"));
                if (s[_p] == '"') parts.Add(ParseBasic());
                else if (s[_p] == '\'') parts.Add(ParseLiteral());
                else
                {
                    int st = _p;
                    while (_p < s.Length && s[_p] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-') _p++;
                    if (_p == st) throw Fail(Tr("无法识别的键", "Unrecognized key"));
                    parts.Add(s[st.._p]);
                }
                SkipWs();
                if (_p < s.Length && s[_p] == '.') _p++; else return parts;
            }
        }

        private TomlValue Str(string v) => new() { Kind = TomlKind.String, Text = v };

        private TomlValue ParseValue()
        {
            if (_p >= s.Length) throw Fail(Tr("缺少值", "Missing value"));
            char c = s[_p];
            if (c == '"') return StartsWith("\"\"\"") ? Str(ParseMultiBasic()) : Str(ParseBasic());
            if (c == '\'') return StartsWith("'''") ? Str(ParseMultiLiteral()) : Str(ParseLiteral());
            if (c == '[')
            {
                _p++;
                var arr = new TomlValue { Kind = TomlKind.Array };
                while (true)
                {
                    SkipAll();
                    if (_p >= s.Length) throw Fail(Tr("数组没有结束", "Unterminated array"));
                    if (s[_p] == ']') { _p++; return arr; }
                    arr.Items.Add(ParseValue());
                    SkipAll();
                    if (_p < s.Length && s[_p] == ',') _p++;
                    else if (_p < s.Length && s[_p] == ']') { _p++; return arr; }
                    else throw Fail(Tr("数组里缺少“,”或“]”", "Missing \",\" or \"]\" in array"));
                }
            }
            if (c == '{')
            {
                _p++;
                var tbl = TomlValue.NewTable();
                while (true)
                {
                    SkipAll();
                    if (_p >= s.Length) throw Fail(Tr("内联表没有结束", "Unterminated inline table"));
                    if (s[_p] == '}') { _p++; return tbl; }
                    var key = ParseKey();
                    SkipAll();
                    Expect('=');
                    SkipAll();
                    TomlValue.SetPath(tbl.Fields, key, 0, ParseValue());
                    SkipAll();
                    if (_p < s.Length && s[_p] == ',') _p++;
                    else if (_p < s.Length && s[_p] == '}') { _p++; return tbl; }
                    else throw Fail(Tr("内联表里缺少“,”或“}”", "Missing \",\" or \"}\" in inline table"));
                }
            }
            int st = _p;
            while (_p < s.Length && s[_p] is not (',' or ']' or '}' or '#' or ' ' or '\t' or '\n' or '\r')) _p++;
            if (_p == st) throw Fail(Tr("无法识别的值", "Unrecognized value"));
            return new TomlValue { Kind = TomlKind.Raw, Text = s[st.._p] };
        }

        private bool StartsWith(string t) => string.CompareOrdinal(s, _p, t, 0, t.Length) == 0;

        private string ParseBasic()
        {
            _p++;
            var sb = new StringBuilder();
            while (true)
            {
                if (_p >= s.Length || s[_p] is '\n' or '\r') throw Fail(Tr("字符串没有结束", "Unterminated string"));
                char c = s[_p++];
                if (c == '"') return sb.ToString();
                if (c == '\\') Escape(sb); else sb.Append(c);
            }
        }

        private string ParseLiteral()
        {
            int st = ++_p;
            while (_p < s.Length && s[_p] is not ('\'' or '\n' or '\r')) _p++;
            if (_p >= s.Length || s[_p] != '\'') throw Fail(Tr("字符串没有结束", "Unterminated string"));
            return s[st.._p++];
        }

        private string ParseMultiBasic()
        {
            _p += 3;
            if (_p < s.Length && s[_p] == '\r') _p++;
            if (_p < s.Length && s[_p] == '\n') _p++;
            var sb = new StringBuilder();
            while (true)
            {
                if (_p >= s.Length) throw Fail(Tr("多行字符串没有结束", "Unterminated multi-line string"));
                if (StartsWith("\"\"\""))
                {
                    int extra = 0;
                    while (extra < 2 && _p + 3 + extra < s.Length && s[_p + 3 + extra] == '"') extra++;
                    sb.Append('"', extra);
                    _p += 3 + extra;
                    return sb.ToString();
                }
                char c = s[_p++];
                if (c != '\\') { sb.Append(c); continue; }
                int q = _p;
                while (q < s.Length && s[q] is ' ' or '\t') q++;
                if (q < s.Length && s[q] is '\n' or '\r')
                {
                    while (q < s.Length && s[q] is ' ' or '\t' or '\n' or '\r') q++;
                    _p = q;
                }
                else Escape(sb);
            }
        }

        private string ParseMultiLiteral()
        {
            _p += 3;
            if (_p < s.Length && s[_p] == '\r') _p++;
            if (_p < s.Length && s[_p] == '\n') _p++;
            int st = _p;
            while (_p < s.Length && !StartsWith("'''")) _p++;
            if (_p >= s.Length) throw Fail(Tr("多行字符串没有结束", "Unterminated multi-line string"));
            int extra = 0;
            while (extra < 2 && _p + 3 + extra < s.Length && s[_p + 3 + extra] == '\'') extra++;
            var res = s[st..(_p + extra)];
            _p += 3 + extra;
            return res;
        }

        private void Escape(StringBuilder sb)
        {
            if (_p >= s.Length) throw Fail(Tr("转义不完整", "Incomplete escape"));
            char e = s[_p++];
            switch (e)
            {
                case 'b': sb.Append('\b'); break;
                case 't': sb.Append('\t'); break;
                case 'n': sb.Append('\n'); break;
                case 'f': sb.Append('\f'); break;
                case 'r': sb.Append('\r'); break;
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case 'u' or 'U':
                    int n = e == 'u' ? 4 : 8;
                    if (_p + n > s.Length || !int.TryParse(s.AsSpan(_p, n), System.Globalization.NumberStyles.HexNumber, null, out int cp) || cp > 0x10FFFF)
                        throw Fail(Tr("无效的 \\u 转义", "Invalid \\u escape"));
                    _p += n;
                    sb.Append(char.ConvertFromUtf32(cp));
                    break;
                default: throw Fail(Tr($"无效的转义 \\{e}", $"Invalid escape \\{e}"));
            }
        }
    }
}
