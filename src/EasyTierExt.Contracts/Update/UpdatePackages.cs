using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.Contracts.Update;

/// <summary>增量更新的三类组件：主程序自己的文件、.NET 运行时文件、EasyTier 核心（core/）。</summary>
public enum UpdateComponent
{
    App,
    Runtime,
    Core
}

/// <summary>组件中的一个文件：相对程序目录（含 EasyTierClient 的目录）的路径，正斜杠分隔；SHA256 为小写十六进制。</summary>
public sealed record ComponentFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>
/// 增量更新的文件归属与指纹规则，打包（DistPackager）与客户端（ClientUpdateService）共用：
/// <list type="bullet">
/// <item>core/ 下的文件属于核心；</item>
/// <item>程序目录顶层、且列在 *.deps.json 中 runtimepack 库的 runtime / native / resources 项里的文件属于 .NET 运行时；</item>
/// <item>其余文件属于主程序。</item>
/// </list>
/// 指纹：组件全部文件按相对路径（序号）排序，逐行写 "路径\n SHA256\n" 后再做一次 SHA256。
/// </summary>
public static class UpdatePackages
{
    public const string CoreDirectory = "core";

    /// <summary>
    /// Windows 完整包的布局（3.0.2 起）：根目录只有启动器 <c>EasyTier.exe</c> 与程序目录 <c>app</c>（内容与之前的包根目录相同），
    /// 解压后一眼能找到主程序。增量更新包仍按程序目录（app 的内容）打包，旧版本按“唯一的子目录”找到程序目录。
    /// </summary>
    public const string WindowsLauncherName = "EasyTier.exe";
    public const string WindowsAppSubdirectory = "app";
    public const string InstallManifestFileName = "install-manifest.json";
    public const string UpdateManifestFileName = "update.json";
    public const int SchemaVersion = 1;

    /// <summary>增量更新包所在仓库（每个主程序版本一个同名标签的 Release）。</summary>
    public const string UpdatesRepo = "0511150/Easytier-With-Extension-Updates";

    /// <summary>指纹在包名中使用的长度（十六进制字符）。</summary>
    public const int FingerprintNameLength = 12;

    /// <summary>程序目录中的 *.deps.json：优先 EasyTierClient.deps.json，否则唯一的一个；没有时返回 null。</summary>
    public static string? FindDepsJson(string baseDirectory)
    {
        var preferred = System.IO.Path.Combine(baseDirectory, "EasyTierClient.deps.json");
        if (File.Exists(preferred)) return preferred;
        var all = Directory.Exists(baseDirectory) ? Directory.GetFiles(baseDirectory, "*.deps.json") : [];
        return all.Length == 1 ? all[0] : null;
    }

    /// <summary>读取 deps.json 中 runtimepack 库列出的文件名（只取文件名部分，大小写不敏感）。</summary>
    public static IReadOnlySet<string> ReadRuntimeFiles(string depsJsonPath) =>
        ParseRuntimeFiles(File.ReadAllText(depsJsonPath));

    public static IReadOnlySet<string> ParseRuntimeFiles(string depsJson)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(depsJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
        {
            return names;
        }

        var runtimePacks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lib in libraries.EnumerateObject())
        {
            if (lib.Value.ValueKind == JsonValueKind.Object &&
                lib.Value.TryGetProperty("type", out var type) &&
                string.Equals(type.GetString(), "runtimepack", StringComparison.Ordinal))
            {
                runtimePacks.Add(lib.Name);
            }
        }

        foreach (var target in targets.EnumerateObject())
        {
            if (target.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (var lib in target.Value.EnumerateObject())
            {
                if (!runtimePacks.Contains(lib.Name) || lib.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var group in new[] { "runtime", "native", "resources" })
                {
                    if (!lib.Value.TryGetProperty(group, out var files) || files.ValueKind != JsonValueKind.Object) continue;
                    foreach (var file in files.EnumerateObject())
                    {
                        var name = file.Name.Replace('\\', '/');
                        var slash = name.LastIndexOf('/');
                        names.Add(slash >= 0 ? name[(slash + 1)..] : name);
                    }
                }
            }
        }
        return names;
    }

    /// <summary>按相对程序目录的路径（正斜杠或反斜杠）判断文件属于哪个组件。</summary>
    public static UpdateComponent Classify(string relativePath, IReadOnlySet<string> runtimeFiles)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(runtimeFiles);
        var rel = NormalizeRelativePath(relativePath);
        if (rel.StartsWith(CoreDirectory + "/", StringComparison.OrdinalIgnoreCase))
        {
            return UpdateComponent.Core;
        }
        if (!rel.Contains('/') && runtimeFiles.Contains(rel))
        {
            return UpdateComponent.Runtime;
        }
        return UpdateComponent.App;
    }

    /// <summary>程序目录下全部文件（相对路径，正斜杠，序号排序）。</summary>
    public static List<string> EnumerateRelativeFiles(string baseDirectory)
    {
        var root = System.IO.Path.GetFullPath(baseDirectory);
        var list = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => System.IO.Path.GetRelativePath(root, f).Replace('\\', '/'))
            .ToList();
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    /// <summary>计算程序目录中某个组件的文件清单（含 SHA256，按路径排序）。</summary>
    public static List<ComponentFile> CollectComponentFiles(string baseDirectory, UpdateComponent component, IReadOnlySet<string> runtimeFiles)
    {
        var result = new List<ComponentFile>();
        foreach (var rel in EnumerateRelativeFiles(baseDirectory))
        {
            if (Classify(rel, runtimeFiles) != component) continue;
            result.Add(new ComponentFile(rel, ComputeFileSha256(System.IO.Path.Combine(baseDirectory, rel))));
        }
        return result;
    }

    /// <summary>指纹：按路径（序号）排序后对 "路径\nSHA256\n" 序列做 SHA256，小写十六进制。</summary>
    public static string ComputeFingerprint(IEnumerable<ComponentFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var sorted = files.Select(f => new ComponentFile(NormalizeRelativePath(f.Path), f.Sha256.Trim().ToLowerInvariant()))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();
        var sb = new StringBuilder();
        foreach (var f in sorted)
        {
            sb.Append(f.Path).Append('\n').Append(f.Sha256).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>以共享读写删除方式打开（运行中的核心与已加载的 DLL 也能读取）计算 SHA256。</summary>
    public static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    public static string NormalizeRelativePath(string path) => path.Replace('\\', '/').TrimStart('/');

    public static string AppPackageName(string rid, string version, string extension) =>
        $"app-{rid}-v{version.Trim().TrimStart('v', 'V')}{extension}";

    public static string RuntimePackageName(string rid, string fingerprint) =>
        $"runtime-{rid}-{fingerprint[..Math.Min(FingerprintNameLength, fingerprint.Length)]}.zip";

    public static string CorePackageName(string rid, string fingerprint) =>
        $"core-{rid}-{fingerprint[..Math.Min(FingerprintNameLength, fingerprint.Length)]}.zip";

    /// <summary>更新仓库中某个标签下附件的下载地址。</summary>
    public static string ReleaseAssetUrl(string tag, string assetName) =>
        $"https://github.com/{UpdatesRepo}/releases/download/{tag}/{assetName}";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>install-manifest.json：安装目录中当前 runtime 与 core 的指纹和文件清单（随包发布，安装 / 更新后即为本机状态）。</summary>
public sealed class InstallManifest
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = UpdatePackages.SchemaVersion;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("rid")] public string Rid { get; set; } = string.Empty;
    [JsonPropertyName("runtime")] public InstallComponent Runtime { get; set; } = new();
    [JsonPropertyName("core")] public InstallComponent Core { get; set; } = new();

    /// <summary>按程序目录当前内容生成（打包时调用）。</summary>
    public static InstallManifest Create(string baseDirectory, string version, string rid)
    {
        var deps = UpdatePackages.FindDepsJson(baseDirectory)
            ?? throw new FileNotFoundException(Tr("程序目录中找不到 *.deps.json，无法区分 .NET 运行时文件。", "No *.deps.json in the app folder, so the .NET runtime files can't be identified."), baseDirectory);
        var runtimeFiles = UpdatePackages.ReadRuntimeFiles(deps);
        if (runtimeFiles.Count == 0)
        {
            throw new InvalidDataException(Tr($"{deps} 中没有 runtimepack 项（不是自包含发布？）。", $"{deps} has no runtimepack entries (not a self-contained build?)."));
        }
        return new InstallManifest
        {
            Version = version.Trim().TrimStart('v', 'V'),
            Rid = rid,
            Runtime = InstallComponent.From(UpdatePackages.CollectComponentFiles(baseDirectory, UpdateComponent.Runtime, runtimeFiles)),
            Core = InstallComponent.From(UpdatePackages.CollectComponentFiles(baseDirectory, UpdateComponent.Core, runtimeFiles))
        };
    }

    public void Write(string baseDirectory) =>
        File.WriteAllText(System.IO.Path.Combine(baseDirectory, UpdatePackages.InstallManifestFileName),
            JsonSerializer.Serialize(this, UpdatePackages.JsonOptions), new UTF8Encoding(false));

    /// <summary>读取程序目录中的 install-manifest.json；不存在、格式不对或 schema 不符时返回 null。</summary>
    public static InstallManifest? TryRead(string baseDirectory)
    {
        try
        {
            var path = System.IO.Path.Combine(baseDirectory, UpdatePackages.InstallManifestFileName);
            if (!File.Exists(path)) return null;
            var m = JsonSerializer.Deserialize<InstallManifest>(File.ReadAllText(path), UpdatePackages.JsonOptions);
            if (m is null || m.Schema != UpdatePackages.SchemaVersion || string.IsNullOrWhiteSpace(m.Rid) ||
                string.IsNullOrWhiteSpace(m.Runtime?.Fingerprint) || string.IsNullOrWhiteSpace(m.Core?.Fingerprint) ||
                m.Runtime.Files.Count == 0 || m.Core.Files.Count == 0)
            {
                return null;
            }
            return m;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 按清单逐个计算本机文件的 SHA256，重新算出的指纹与记录相符时返回该指纹，否则返回 null
    /// （文件缺失、被改动、核心被单独更新过等都视为不相符）。
    /// </summary>
    public static string? VerifyComponent(string baseDirectory, InstallComponent component)
    {
        try
        {
            if (component.Files.Count == 0) return null;
            var actual = new List<ComponentFile>(component.Files.Count);
            foreach (var f in component.Files)
            {
                var rel = UpdatePackages.NormalizeRelativePath(f.Path);
                if (rel.Split('/').Any(seg => seg is ".." or "")) return null;
                var full = System.IO.Path.Combine(baseDirectory, rel);
                if (!File.Exists(full)) return null;
                actual.Add(new ComponentFile(rel, UpdatePackages.ComputeFileSha256(full)));
            }
            var fp = UpdatePackages.ComputeFingerprint(actual);
            return string.Equals(fp, component.Fingerprint, StringComparison.OrdinalIgnoreCase) ? fp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

public sealed class InstallComponent
{
    [JsonPropertyName("fingerprint")] public string Fingerprint { get; set; } = string.Empty;
    [JsonPropertyName("files")] public List<ComponentFile> Files { get; set; } = [];

    public static InstallComponent From(List<ComponentFile> files) =>
        new() { Fingerprint = UpdatePackages.ComputeFingerprint(files), Files = files };
}

/// <summary>update.json（schema 1）：一个主程序版本各平台的 app / runtime / core 包。</summary>
public sealed class UpdateManifest
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = UpdatePackages.SchemaVersion;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("rids")] public Dictionary<string, UpdateRidPackages> Rids { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static UpdateManifest Parse(string json)
    {
        var m = JsonSerializer.Deserialize<UpdateManifest>(json, UpdatePackages.JsonOptions)
            ?? throw new InvalidDataException(Tr("update.json 为空。", "update.json is empty."));
        m.Rids = new Dictionary<string, UpdateRidPackages>(m.Rids ?? [], StringComparer.OrdinalIgnoreCase);
        return m;
    }

    public string ToJson() => JsonSerializer.Serialize(this, UpdatePackages.JsonOptions);
}

public sealed class UpdateRidPackages
{
    [JsonPropertyName("app")] public UpdatePackageRef? App { get; set; }
    [JsonPropertyName("runtime")] public UpdatePackageRef? Runtime { get; set; }
    [JsonPropertyName("core")] public UpdatePackageRef? Core { get; set; }

    public UpdatePackageRef? Get(UpdateComponent component) => component switch
    {
        UpdateComponent.App => App,
        UpdateComponent.Runtime => Runtime,
        _ => Core
    };
}

public sealed class UpdatePackageRef
{
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }

    /// <summary>只有 runtime 与 core 有。</summary>
    [JsonPropertyName("fingerprint")] public string? Fingerprint { get; set; }
}
