using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.Contracts.Models;

public sealed class PluginManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>英文名称（3.0.3 起，可选）：界面为 English 时显示，没有时显示 <see cref="Name"/>。</summary>
    [JsonPropertyName("name_en")]
    public string? NameEn { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>英文说明（3.0.3 起，可选）。</summary>
    [JsonPropertyName("description_en")]
    public string? DescriptionEn { get; set; }

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = "🧩";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "扩展工具";

    /// <summary>插件中心卡片标题行的标签（如“公用网络”“专用网络”“无需网络”），3.0.2 起；放不下的不显示。</summary>
    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    [JsonPropertyName("homepage")]
    public string Homepage { get; set; } = string.Empty;

    [JsonPropertyName("min_host_version")]
    public string MinHostVersion { get; set; } = "1.0.0";

    /// <summary>当前界面语言下的名称。</summary>
    [JsonIgnore]
    public string DisplayName => Localization.Lang.Pick(Name, NameEn);

    /// <summary>当前界面语言下的说明。</summary>
    [JsonIgnore]
    public string DisplayDescription => Localization.Lang.Pick(Description, DescriptionEn);

    /// <summary>入口程序文件名。可写 <c>Name.exe</c>、不带扩展名，或框架依赖插件的 <c>Name.dll</c>；非 Windows 平台自动去掉 .exe（见 <see cref="PluginPlatforms.ResolveEntryFileName"/>）。</summary>
    [JsonPropertyName("entry")]
    public string Entry { get; set; } = string.Empty;

    /// <summary>
    /// 运行方式（3.2.0 起，可选）：<c>host-dotnet</c> 表示框架依赖的 .NET 插件，由主程序以共享运行时子进程启动；
    /// 省略时直接启动入口可执行文件（兼容旧版自包含插件及第三方原生插件）。
    /// </summary>
    [JsonPropertyName("runtime")]
    public string? Runtime { get; set; }

    /// <summary>
    /// 插件包支持的平台（必填）：win-x64 / win-arm64 / linux-x64 / linux-arm64 / osx-x64 / osx-arm64。
    /// 省略时插件不支持任何平台、不能安装；每个平台的插件包都应带上完整列表。
    /// 只声明 win-x64 的插件在 win-arm64 主程序上也可用（以 x64 仿真运行，见 <see cref="PluginPlatforms.ResolvePackageRid"/>）。
    /// </summary>
    [JsonPropertyName("platforms")]
    public List<string>? Platforms { get; set; }

    [JsonPropertyName("menus")]
    public List<PluginMenuSpec> Menus { get; set; } = [];
}

public sealed class PluginMenuSpec
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>英文菜单标题（3.0.3 起，可选）。</summary>
    [JsonPropertyName("title_en")]
    public string? TitleEn { get; set; }

    /// <summary>当前界面语言下的菜单标题。</summary>
    [JsonIgnore]
    public string DisplayTitle => Localization.Lang.Pick(Title, TitleEn);
}

public static class MenuNamingValidator
{
    public static (bool IsValid, string? ErrorMessage) Validate(PluginManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            return (false, Tr("manifest.id 不能为空。", "manifest.id must not be empty."));
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            return (false, Tr("manifest.name 不能为空。", "manifest.name must not be empty."));
        }

        if (string.IsNullOrWhiteSpace(manifest.Entry))
        {
            return (false, Tr("manifest.entry 不能为空。", "manifest.entry must not be empty."));
        }

        if (manifest.Menus.Count == 0)
        {
            return (false, Tr("manifest.menus 至少需要声明一个菜单项。", "manifest.menus must declare at least one menu item."));
        }

        var expectedPrefix = $"{manifest.Name} - ";
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var menu in manifest.Menus)
        {
            if (string.IsNullOrWhiteSpace(menu.Id))
            {
                return (false, Tr("菜单项 id 不能为空。", "Menu item id must not be empty."));
            }

            if (!seenIds.Add(menu.Id))
            {
                return (false, Tr($"菜单项 id '{menu.Id}' 重复。", $"Menu item id '{menu.Id}' is duplicated."));
            }

            // 2.0.3 起：标题只需非空（单菜单插件在侧栏显示插件名称，多菜单显示菜单标题）；
            // 旧的“插件名 - 菜单名”形式仍然接受，但前缀后不能为空
            if (string.IsNullOrWhiteSpace(menu.Title) ||
                (menu.Title.StartsWith(expectedPrefix, StringComparison.Ordinal) &&
                 string.IsNullOrWhiteSpace(menu.Title[expectedPrefix.Length..])))
            {
                return (false, Tr($"菜单项 '{menu.Id}' 的标题不能为空。", $"Menu item '{menu.Id}' must have a title."));
            }
        }

        return (true, null);
    }
}

public sealed class RegistryIndex
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 2;

    [JsonPropertyName("store_name")]
    public string StoreName { get; set; } = string.Empty;

    [JsonPropertyName("store_description")]
    public string StoreDescription { get; set; } = string.Empty;

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = string.Empty;

    [JsonPropertyName("plugins")]
    public List<RegistryPluginEntry> Plugins { get; set; } = [];
}

public sealed class RegistryPluginEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>英文名称（3.0.3 起，可选，来自插件清单的 name_en）。</summary>
    [JsonPropertyName("name_en")]
    public string? NameEn { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>英文说明（3.0.3 起，可选）。</summary>
    [JsonPropertyName("description_en")]
    public string? DescriptionEn { get; set; }

    /// <summary>当前界面语言下的名称。</summary>
    [JsonIgnore]
    public string DisplayName => Localization.Lang.Pick(Name, NameEn);

    /// <summary>当前界面语言下的说明。</summary>
    [JsonIgnore]
    public string DisplayDescription => Localization.Lang.Pick(Description, DescriptionEn);

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = "🧩";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "扩展工具";

    /// <summary>插件中心卡片标题行的标签（如“公用网络”“专用网络”“无需网络”），3.0.2 起；放不下的不显示。</summary>
    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    [JsonPropertyName("homepage")]
    public string Homepage { get; set; } = string.Empty;

    [JsonPropertyName("min_host_version")]
    public string MinHostVersion { get; set; } = "1.0.0";

    [JsonPropertyName("published_at")]
    public string PublishedAt { get; set; } = string.Empty;

    /// <summary>插件源 schema v3：插件声明支持的平台（展示用，可安装的平台以 <see cref="Packages"/> 为准）。</summary>
    [JsonPropertyName("platforms")]
    public List<string>? Platforms { get; set; }

    /// <summary>插件源 schema v3：按平台标识（RID）给出的插件包；没有 packages 的条目不能安装。</summary>
    [JsonPropertyName("packages")]
    public Dictionary<string, RegistryPackage>? Packages { get; set; }

    /// <summary>
    /// 插件源 2.2.2 起：之前发布过的版本（新的在前，不含 <see cref="Version"/>），插件中心点版本号可安装其中任一版本。旧插件源没有该字段。
    /// </summary>
    [JsonPropertyName("history")]
    public List<RegistryPluginVersion>? History { get; set; }

    /// <summary>本条目换成历史版本 <paramref name="version"/>（名称、图标等沿用当前条目，不带历史）。</summary>
    public RegistryPluginEntry ForVersion(RegistryPluginVersion version) => new()
    {
        Id = Id,
        Name = Name,
        NameEn = NameEn,
        Version = version.Version,
        Author = Author,
        Description = Description,
        DescriptionEn = DescriptionEn,
        Icon = Icon,
        Category = Category,
        Tags = Tags,
        Homepage = Homepage,
        MinHostVersion = string.IsNullOrWhiteSpace(version.MinHostVersion) ? MinHostVersion : version.MinHostVersion,
        PublishedAt = version.PublishedAt,
        Platforms = version.Packages?.Keys.ToList(),
        Packages = version.Packages
    };

    /// <summary>可选的全部版本：当前版本在前，随后是 <see cref="History"/>（去掉与当前版本相同的）。</summary>
    public IReadOnlyList<RegistryPluginEntry> AllVersions()
    {
        var current = new RegistryPluginEntry
        {
            Id = Id, Name = Name, NameEn = NameEn, Version = Version, Author = Author, Description = Description, DescriptionEn = DescriptionEn, Icon = Icon, Category = Category, Tags = Tags,
            Homepage = Homepage, MinHostVersion = MinHostVersion, PublishedAt = PublishedAt, Platforms = Platforms, Packages = Packages
        };
        var list = new List<RegistryPluginEntry> { current };
        foreach (var h in History ?? [])
        {
            if (h is null || string.IsNullOrWhiteSpace(h.Version)) continue;
            if (list.Any(e => string.Equals(e.Version, h.Version, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(ForVersion(h));
        }
        return list;
    }

    /// <summary>
    /// 该条目在 <paramref name="rid"/> 上可安装的插件包；不支持该平台时返回 null。
    /// 选包规则见 <see cref="PluginPlatforms.ResolvePackageRid"/>：先精确匹配，win-arm64 没有专用包时用 win-x64 包（x64 仿真运行）。
    /// </summary>
    public RegistryPackage? ResolvePackage(string rid) => ResolvePackageWithRid(rid)?.Package;

    /// <summary>
    /// 同 <see cref="ResolvePackage"/>，并给出实际选中的包平台（win-arm64 回退时为 win-x64）。
    /// </summary>
    public (string Rid, RegistryPackage Package)? ResolvePackageWithRid(string rid)
    {
        if (Packages is not { Count: > 0 })
        {
            return null;
        }
        foreach (var candidate in PluginPlatforms.CompatibleRids(rid))
        {
            foreach (var (key, pkg) in Packages)
            {
                if (pkg is not null &&
                    string.Equals(key.Trim(), candidate, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(pkg.DownloadUrl))
                {
                    return (candidate, pkg);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 该条目支持的全部平台：有 packages 时为带下载地址的包的平台；
    /// 没有 packages（本地导入的插件在界面里也用这个类型表示）时为 platforms。
    /// </summary>
    public IReadOnlyList<string> GetSupportedPlatforms() =>
        Packages is { Count: > 0 }
            ? [.. Packages.Where(kv => !string.IsNullOrWhiteSpace(kv.Value.DownloadUrl)).Select(kv => kv.Key.Trim())]
            : PluginPlatforms.Effective(Platforms);
}

/// <summary>插件源里的一个历史版本（<see cref="RegistryPluginEntry.History"/>）。</summary>
public sealed class RegistryPluginVersion
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("min_host_version")]
    public string MinHostVersion { get; set; } = string.Empty;

    [JsonPropertyName("published_at")]
    public string PublishedAt { get; set; } = string.Empty;

    [JsonPropertyName("packages")]
    public Dictionary<string, RegistryPackage>? Packages { get; set; }
}

public sealed class RegistryPackage
{
    [JsonPropertyName("download_url")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }
}
