using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpShare.Model;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Apps;

/// <summary>配置文件的原子写入与首次修改前的备份（供 JSON 与 TOML 适配器共用）。</summary>
internal static class AppFiles
{
    private static readonly HashSet<string> BackedUp = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本进程第一次改写已有文件前，在旁边留一份 .etbak。</summary>
    public static void BackupOnce(string path)
    {
        if (!File.Exists(path)) return;
        lock (BackedUp)
        {
            if (!BackedUp.Add(path)) return;
        }
        try { File.Copy(path, path + ".etbak", true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>先写 .tmp 再覆盖移动；必要时创建目录。</summary>
    public static void WriteAtomic(string path, string text, bool bom = false)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        BackupOnce(path);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(bom));
        File.Move(tmp, path, true);
    }
}

/// <summary>
/// JSON 配置文件的应用适配器基类：用 JsonNode 读写，保留属性顺序与未知字段，只改容器键下指定名称的条目。
/// </summary>
public abstract class JsonAppAdapter : IAppAdapter
{
    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    internal static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly JsonDocumentOptions ReadOptionsShared = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private readonly string _containerKey;

    protected JsonAppAdapter(string id, string name, string configPath, string containerKey)
    {
        Id = id;
        Name = name;
        ConfigPath = configPath;
        _containerKey = containerKey;
    }

    public string Id { get; }
    public string Name { get; }
    public string ConfigPath { get; }
    public virtual bool SupportsRemote => true;

    public virtual bool IsInstalled() =>
        File.Exists(ConfigPath) || (Path.GetDirectoryName(ConfigPath) is { Length: > 0 } dir && Directory.Exists(dir));

    /// <summary>把配置里的一项读成定义；既不是命令也不是 URL 时返回 null。</summary>
    protected abstract McpDefinition? Parse(JsonObject entry);

    /// <summary>把定义转成本应用的配置项。</summary>
    protected abstract JsonObject Build(McpDefinition definition);

    public virtual IReadOnlyList<AppMcpEntry> Read()
    {
        var list = new List<AppMcpEntry>();
        if (Load() is not { } root || root[_containerKey] is not JsonObject container) return list;
        foreach (var (name, node) in container)
            if (node is JsonObject o && Parse(o) is { } def) list.Add(new AppMcpEntry(Id, name, def));
        return list;
    }

    public virtual void Upsert(string name, McpDefinition definition)
    {
        if (definition.IsRemote && !SupportsRemote) throw new NotSupportedException(Tr($"{Name} 不支持 URL 形式的 MCP", $"{Name} doesn't support URL-based MCP servers"));
        var root = Load() ?? new JsonObject();
        JsonObject container;
        if (root[_containerKey] is JsonObject existing) container = existing;
        else if (root[_containerKey] is null) { container = new JsonObject(); root[_containerKey] = container; }
        else throw new InvalidDataException(Tr($"{Name} 的配置文件中“{_containerKey}”不是对象：{ConfigPath}", $"\"{_containerKey}\" in the {Name} config file is not an object: {ConfigPath}"));
        container[name] = Build(definition);
        Save(root);
        AfterUpsert(name);
    }

    /// <summary>条目写入后（如在其他文件里设置自动审批）。</summary>
    protected virtual void AfterUpsert(string name) { }

    /// <summary>条目删除后。</summary>
    protected virtual void AfterRemove(string name) { }

    public virtual bool Remove(string name)
    {
        if (Load() is not { } root || root[_containerKey] is not JsonObject container || !container.Remove(name)) return false;
        Save(root);
        AfterRemove(name);
        return true;
    }

    protected JsonObject? Load()
    {
        if (!File.Exists(ConfigPath)) return null;
        var text = File.ReadAllText(ConfigPath);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try
        {
            if (JsonNode.Parse(text, null, ReadOptions) is JsonObject o) return o;
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            throw new InvalidDataException(Tr($"{Name} 的配置文件不是有效的 JSON：{ConfigPath}", $"The {Name} config file is not valid JSON: {ConfigPath}"), e);
        }
        throw new InvalidDataException(Tr($"{Name} 的配置文件顶层不是对象：{ConfigPath}", $"The top level of the {Name} config file is not an object: {ConfigPath}"));
    }

    protected void Save(JsonObject root) => AppFiles.WriteAtomic(ConfigPath, root.ToJsonString(WriteOptions) + "\n");

    // ---- 读写辅助 ----

    protected static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    protected static List<string> Strs(JsonObject o, string key)
    {
        var list = new List<string>();
        if (o[key] is JsonArray a)
            foreach (var n in a) if (Scalar(n) is { } s) list.Add(s);
        return list;
    }

    protected static void FillMap(JsonObject o, string key, Dictionary<string, string> target)
    {
        if (o[key] is not JsonObject m) return;
        foreach (var (k, n) in m) if (Scalar(n) is { } s) target[k] = s;
    }

    private static string? Scalar(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s;
        return v.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? v.ToJsonString() : null;
    }

    protected static McpDefinition? ParseStdio(JsonObject o)
    {
        if (Str(o, "command") is not { Length: > 0 } cmd) return null;
        var d = McpDefinition.ForCommand(cmd, Strs(o, "args"));
        FillMap(o, "env", d.Env);
        d.Cwd = Str(o, "cwd") is { Length: > 0 } cwd ? cwd : null;
        return d;
    }

    protected static McpDefinition? ParseRemote(JsonObject o, string urlKey, McpTransport transport)
    {
        if (Str(o, urlKey) is not { Length: > 0 } url) return null;
        var d = McpDefinition.ForUrl(url, transport);
        FillMap(o, "headers", d.Headers);
        return d;
    }

    protected static JsonArray ToArray(IEnumerable<string> items) => new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

    protected static JsonObject ToObject(IEnumerable<KeyValuePair<string, string>> items)
    {
        var o = new JsonObject();
        foreach (var (k, v) in items) o[k] = v;
        return o;
    }

    /// <summary>写入 command/args/env（空的省略），cwd 视应用而定。</summary>
    protected static void PutStdio(JsonObject o, McpDefinition d, bool withCwd)
    {
        o["command"] = d.Command ?? string.Empty;
        if (d.Args.Count > 0) o["args"] = ToArray(d.Args);
        if (d.Env.Count > 0) o["env"] = ToObject(d.Env);
        if (withCwd && !string.IsNullOrEmpty(d.Cwd)) o["cwd"] = d.Cwd;
    }

    protected static void PutRemote(JsonObject o, McpDefinition d, string urlKey)
    {
        o[urlKey] = d.Url ?? string.Empty;
        if (d.Headers.Count > 0) o["headers"] = ToObject(d.Headers);
    }
}
