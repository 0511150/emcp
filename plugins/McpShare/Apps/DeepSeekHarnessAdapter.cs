using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpShare.Model;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Apps;

/// <summary>Harness 用户级 Cordis 补丁。仅修改对应的 insert 条目，不重写其他插件或求值 !!js。</summary>
internal sealed class DeepSeekHarnessAdapter(AppEnvironment env) : IAppAdapter
{
    private const string Client = "@deepseek-ai/dsh-mcp-client";
    public string Id => "deepseek";
    public string Name => "DeepSeek Harness";
    public bool SupportsRemote => true;
    public string ConfigPath { get; } = Path.Combine(Home(env), "cordis.patch.yml");
    public bool IsInstalled() => Directory.Exists(Path.GetDirectoryName(ConfigPath));

    private static string Home(AppEnvironment env)
    {
        var path = env.DshHome?.Trim();
        if (string.IsNullOrEmpty(path)) return Path.Combine(env.Home, ".dsh");
        if (path == "~") return env.Home;
        if (path.StartsWith("~/") || path.StartsWith(@"~\")) return Path.Combine(env.Home, path[2..]);
        return Path.GetFullPath(path);
    }

    private static YamlNode? Field(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(key, out var node) ? node : null;

    private static string? Text(YamlMappingNode map, string key) => (Field(map, key) as YamlScalarNode)?.Value;

    private static InvalidDataException Invalid() => new(Tr(
        "无法安全修改 DeepSeek Harness 的 Cordis 补丁", "Cannot safely edit the DeepSeek Harness Cordis patch"));

    private static YamlSequenceNode? Parse(string text)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            if (stream.Documents.Count == 0) return null;
            if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlSequenceNode root) throw Invalid();
            return root;
        }
        catch (YamlException e) { throw new InvalidDataException(Invalid().Message, e); }
    }

    // 组网服务名可达 40 字符。只缩短 Harness 工具前缀，绑定仍用原名。
    private const string IdPrefix = "et-mcp-";
    private static string ServerName(string name) => name.Length <= 32 ? name :
        name[..21] + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..10];

    private sealed record Row(YamlMappingNode Patch, YamlSequenceNode List, YamlMappingNode Entry, YamlMappingNode Config, string Name);

    private static IEnumerable<Row> Rows(YamlSequenceNode? root)
    {
        if (root is null) yield break;
        foreach (var patch in root.Children.OfType<YamlMappingNode>())
        {
            if (Field(patch, "insert") is not YamlSequenceNode list) continue;
            foreach (var entry in list.Children.OfType<YamlMappingNode>())
                if (Text(entry, "name") == Client && Field(entry, "config") is YamlMappingNode config &&
                    Text(config, "serverName") is { Length: > 0 } name)
                {
                    var id = Text(entry, "id");
                    if (id is not null && id.StartsWith(IdPrefix, StringComparison.Ordinal))
                    {
                        var original = id[IdPrefix.Length..];
                        if (original.Length is > 32 and <= 40 && ServerName(original) == name) name = original;
                    }
                    yield return new(patch, list, entry, config, name);
                }
        }
    }

    private static string Literal(YamlNode node) =>
        node is YamlScalarNode { Value: { } value } && !node.Tag.ToString().EndsWith(":js", StringComparison.Ordinal)
            ? value : throw Invalid();

    private static void CopyMap(YamlNode? node, Dictionary<string, string> target)
    {
        if (node is null) return;
        if (node is not YamlMappingNode map) throw Invalid();
        foreach (var (key, value) in map.Children) target[Literal(key)] = Literal(value);
    }

    private string Load() => File.Exists(ConfigPath) ? File.ReadAllText(ConfigPath) : "";

    public IReadOnlyList<AppMcpEntry> Read()
    {
        var result = new List<AppMcpEntry>();
        foreach (var row in Rows(Parse(Load())))
        {
            var c = row.Config;
            if (Text(row.Entry, "disabled") == "true") continue;
            McpDefinition d;
            if (Text(c, "transport") == "streamable-http" && Field(c, "url") is { } url)
            {
                d = McpDefinition.ForUrl(Literal(url));
                CopyMap(Field(c, "headers"), d.Headers);
            }
            else if (Text(c, "transport") == "stdio" && Field(c, "command") is { } command)
            {
                d = McpDefinition.ForCommand(Literal(command));
                if (Field(c, "args") is YamlSequenceNode args) d.Args.AddRange(args.Children.Select(Literal));
                if (Field(c, "cwd") is { } cwd) d.Cwd = Literal(cwd);
                CopyMap(Field(c, "env"), d.Env);
            }
            else continue;
            result.Add(new(Id, row.Name, d));
        }
        return result;
    }

    public void Upsert(string name, McpDefinition definition)
    {
        if (name.Length is < 1 or > 40 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidDataException(Tr("服务名限 1–40 个英文字母、数字、_ 或 -", "Use 1–40 letters, digits, _ or -"));
        if (definition.Transport == McpTransport.Sse) throw new NotSupportedException("DeepSeek Harness: stdio / Streamable HTTP");
        Edit(name, definition);
    }

    public bool Remove(string name) => Edit(name, null);

    // YamlDotNet 集合节点的 End 只指向起始标记。块式集合取末项，流式集合按配对标记定位。
    private static int End(string text, YamlNode node, int depth = 0)
    {
        if (depth > 64) throw Invalid();
        if (node is YamlScalarNode) return checked((int)node.End.Index);
        if (node is YamlMappingNode { Style: MappingStyle.Block } map)
            return End(text, map.Children.Last().Value, depth + 1);
        if (node is YamlSequenceNode { Style: SequenceStyle.Block } list)
            return End(text, list.Children.Last(), depth + 1);

        var parser = new Parser(new StringReader(text));
        int level = 0;
        while (parser.MoveNext())
        {
            var token = parser.Current!;
            if (token.Start.Index < node.Start.Index) continue;
            if (token is MappingStart or SequenceStart) level++;
            if (token is MappingEnd or SequenceEnd && --level == 0)
            {
                int end = checked((int)token.Start.Index);
                if (end >= text.Length || text[end] != (node is YamlMappingNode ? '}' : ']')) throw Invalid();
                return end + 1;
            }
        }
        throw Invalid();
    }

    private bool Edit(string name, McpDefinition? d)
    {
        string text = Load();
        var root = Parse(text);
        var matches = Rows(root).Where(r => r.Name == name).ToList();
        if (matches.Count > 1) throw Invalid();
        var row = matches.FirstOrDefault();
        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        string updated;
        if (d is null)
        {
            if (row is null) return false;
            var list = row.List.Children.Count == 1 ? root! : row.List;
            var item = list == root ? row.Patch : row.Entry;
            if (list.Style == SequenceStyle.Flow || (list == root && row.Patch.Children.Count != 1)) throw Invalid();
            int start = text.LastIndexOf('\n', (int)item.Start.Index) + 1;
            if (text[start..(int)item.Start.Index].Trim() != "-") throw Invalid();
            int end = End(text, item);
            updated = text[..start] + (list.Children.Count == 1 ? "[]" : "") + text[end..];
        }
        else
        {
            // JSON 是 YAML 的流式子集。所有用户输入均按字符串转义，不拼接 YAML 指令。
            string server = ServerName(name);
            if (Rows(root).Any(r => r.Name != name && Text(r.Config, "serverName") == server)) throw Invalid();
            var config = new Dictionary<string, object?> { ["serverName"] = server };
            if (d.IsRemote)
            {
                config["transport"] = "streamable-http";
                config["url"] = d.Url;
                config["headers"] = d.Headers;
            }
            else
            {
                config["transport"] = "stdio";
                config["command"] = d.Command;
                config["args"] = d.Args;
                config["env"] = d.Env;
                if (d.Cwd is not null) config["cwd"] = d.Cwd;
            }
            if (row is not null)
            {
                if (Text(row.Entry, "disabled") == "true") throw Invalid();
                updated = text[..(int)row.Config.Start.Index] + JsonSerializer.Serialize(config) + text[End(text, row.Config)..];
            }
            else
            {
                var entry = new { id = IdPrefix + name, name = Client, config };
                string insert = "- insert:" + nl + "    - " + JsonSerializer.Serialize(entry);
                if (root is null) updated = text + (text.Length > 0 ? nl : "") + insert + nl;
                else if (root.Children.Count == 0) updated = text[..(int)root.Start.Index] + insert + text[End(text, root)..];
                else
                {
                    if (root.Style == SequenceStyle.Flow) throw Invalid();
                    int pos = End(text, root);
                    // 保留上一条配置的行尾注释。
                    int lf = text.IndexOf('\n', pos);
                    if (lf < 0) pos = text.Length;
                    else if (text[pos..lf].TrimStart().StartsWith('#')) pos = text[lf - 1] == '\r' ? lf - 1 : lf;
                    updated = text[..pos] + nl + insert + text[pos..];
                }
            }
        }
        if (Rows(Parse(updated)).Count(r => r.Name == name) != (d is null ? 0 : 1)) throw Invalid();
        if (Load() != text) throw Invalid();
        AppFiles.WriteAtomic(ConfigPath, updated);
        return true;
    }
}
