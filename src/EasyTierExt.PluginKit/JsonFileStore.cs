using System.Text.Json;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 插件数据目录下的 JSON 文件读写。读取失败（不存在、损坏）返回 null；写入先写临时文件再替换，
/// 进程中途退出也不会留下写了一半的文件。写入失败时忽略（返回 false），不影响插件运行。
/// </summary>
public sealed class JsonFileStore
{
    private static readonly JsonSerializerOptions DefaultOptions = new() { WriteIndented = true };

    private readonly JsonSerializerOptions _options;
    private readonly object? _syncRoot;

    /// <param name="directory">数据目录（不存在时创建）。</param>
    /// <param name="syncRoot">序列化时持有的锁：被保存的对象由这把锁保护时传入，避免序列化到一半时被修改。</param>
    /// <param name="options">序列化选项，缺省为缩进格式。</param>
    public JsonFileStore(string directory, object? syncRoot = null, JsonSerializerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
        _syncRoot = syncRoot;
        _options = options ?? DefaultOptions;
    }

    public string Directory { get; }

    /// <summary>数据目录下的文件路径。</summary>
    public string PathOf(string name) => Path.Combine(Directory, name);

    public T? Load<T>(string name) where T : class
    {
        try
        {
            var path = PathOf(name);
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), _options) : null;
        }
        catch
        {
            return null;
        }
    }

    public bool Save<T>(string name, T value)
    {
        try
        {
            string json;
            if (_syncRoot is null) json = JsonSerializer.Serialize(value, _options);
            else lock (_syncRoot) json = JsonSerializer.Serialize(value, _options);
            WriteAtomically(PathOf(name), json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>先写 <c>&lt;path&gt;.tmp</c> 再替换目标文件。</summary>
    public static void WriteAtomically(string path, string contents)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, contents);
        File.Move(tmp, path, overwrite: true);
    }
}
