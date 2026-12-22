using System.Text.Json.Serialization;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>侧栏节点类型：插件菜单项或文件夹。</summary>
public enum SidebarNodeKind
{
    Item,
    Folder
}

/// <summary>侧栏节点引用：插件项为键 "pluginId:menuId"，文件夹为文件夹 id。</summary>
public readonly record struct SidebarRef(SidebarNodeKind Kind, string Id)
{
    public static SidebarRef Item(string key) => new(SidebarNodeKind.Item, key);
    public static SidebarRef Folder(string folderId) => new(SidebarNodeKind.Folder, folderId);
}

public enum SidebarDropKind
{
    /// <summary>插入到目标之前（目标所在的层级）。</summary>
    Before,
    /// <summary>插入到目标之后（目标所在的层级）。</summary>
    After,
    /// <summary>放入目标文件夹末尾（只对插件项有效）。</summary>
    IntoFolder,
    /// <summary>放到根级末尾。</summary>
    RootEnd
}

/// <summary>拖放 / 移动的目标位置。</summary>
public readonly record struct SidebarDropTarget(SidebarDropKind Kind, SidebarRef Target)
{
    public static SidebarDropTarget Before(SidebarRef target) => new(SidebarDropKind.Before, target);
    public static SidebarDropTarget After(SidebarRef target) => new(SidebarDropKind.After, target);
    public static SidebarDropTarget Into(string folderId) => new(SidebarDropKind.IntoFolder, SidebarRef.Folder(folderId));
    public static SidebarDropTarget RootEnd => new(SidebarDropKind.RootEnd, default);
}

/// <summary>侧栏根级的一个节点（JSON：<c>{"type":"item","key":...}</c> 或 <c>{"type":"folder","id":...,"name":...,"expanded":...,"items":[...]}</c>）。</summary>
public sealed class PluginSidebarNode
{
    public const string ItemType = "item";
    public const string FolderType = "folder";

    [JsonPropertyName("type")]
    public string Type { get; set; } = ItemType;

    /// <summary>插件项的键 "pluginId:menuId"。</summary>
    [JsonPropertyName("key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("expanded")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Expanded { get; set; }

    /// <summary>文件夹内的插件项键（有序）。</summary>
    [JsonPropertyName("items")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Items { get; set; }

    [JsonIgnore]
    public bool IsFolder => string.Equals(Type, FolderType, StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsExpanded => Expanded != false;

    public static PluginSidebarNode NewItem(string key) => new() { Type = ItemType, Key = key };

    public static PluginSidebarNode NewFolder(string id, string name, bool expanded = true, IEnumerable<string>? items = null) =>
        new() { Type = FolderType, Id = id, Name = name, Expanded = expanded, Items = [.. items ?? []] };

    internal PluginSidebarNode Clone() => IsFolder
        ? NewFolder(Id ?? string.Empty, Name ?? string.Empty, IsExpanded, Items)
        : NewItem(Key ?? string.Empty);
}

/// <summary>
/// 左侧“扩展插件”侧栏的布局：根级插件项与文件夹的顺序，文件夹的名称、展开状态与其中的插件项（文件夹不嵌套）。
/// 保存在数据目录 <c>config/plugin_sidebar.json</c>。所有操作都是纯函数：不修改当前实例，返回新的布局。
/// 布局里可以有当前未启用的插件项（界面上不显示，但保留位置，重新启用后回到原处）。
/// </summary>
public sealed class PluginSidebarLayout
{
    public const int CurrentVersion = 1;

    /// <summary>文件夹名称的最大长度（字符）。</summary>
    public const int MaxFolderNameLength = 40;

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("entries")]
    public List<PluginSidebarNode> Entries { get; set; } = [];

    /// <summary>插件项的键。</summary>
    public static string ItemKey(string pluginId, string menuId) => $"{pluginId}:{menuId}";

    /// <summary>键所属的插件 id（第一个冒号之前）。</summary>
    public static string PluginIdOf(string key)
    {
        int i = key.IndexOf(':');
        return i < 0 ? key : key[..i];
    }

    /// <summary>整理文件夹名称：去掉首尾空白、换行，超长截断；空名称返回 null（不接受）。</summary>
    public static string? NormalizeFolderName(string? name)
    {
        if (name is null) return null;
        var cleaned = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length > MaxFolderNameLength ? cleaned[..MaxFolderNameLength].TrimEnd() : cleaned;
    }

    public PluginSidebarLayout Clone() => new()
    {
        Version = CurrentVersion,
        Entries = [.. Entries.Select(e => e.Clone())]
    };

    /// <summary>
    /// 整理读入的布局：去掉无效节点、重复的键（保留第一次出现的位置）与重复的文件夹 id，文件夹内的键补成列表。
    /// </summary>
    public PluginSidebarLayout Normalize()
    {
        var result = new PluginSidebarLayout();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenFolders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in Entries ?? [])
        {
            if (node is null) continue;
            if (node.IsFolder)
            {
                if (string.IsNullOrWhiteSpace(node.Id) || !seenFolders.Add(node.Id)) continue;
                var items = (node.Items ?? []).Where(k => !string.IsNullOrWhiteSpace(k) && seenKeys.Add(k)).ToList();
                result.Entries.Add(PluginSidebarNode.NewFolder(node.Id, NormalizeFolderName(node.Name) ?? "文件夹", node.IsExpanded, items));
            }
            else if (!string.IsNullOrWhiteSpace(node.Key) && seenKeys.Add(node.Key))
            {
                result.Entries.Add(PluginSidebarNode.NewItem(node.Key));
            }
        }
        return result;
    }

    /// <summary>布局里的全部插件项键（含文件夹内的）。</summary>
    public IEnumerable<string> AllKeys() =>
        Entries.SelectMany(e => e.IsFolder ? e.Items ?? [] : e.Key is null ? [] : [e.Key]);

    public bool Contains(string key) => AllKeys().Contains(key, StringComparer.Ordinal);

    public PluginSidebarNode? FindFolder(string folderId) =>
        Entries.FirstOrDefault(e => e.IsFolder && string.Equals(e.Id, folderId, StringComparison.Ordinal));

    /// <summary>插件项所在的文件夹 id；在根级或不在布局里时为 null。</summary>
    public string? FolderOf(string key) =>
        Entries.FirstOrDefault(e => e.IsFolder && (e.Items ?? []).Contains(key, StringComparer.Ordinal))?.Id;

    /// <summary>合并当前可显示的插件项：布局里没有的（新安装 / 新启用的）追加到根级末尾，其余保持原位。</summary>
    public PluginSidebarLayout Merge(IEnumerable<string> availableKeys)
    {
        var result = Normalize();
        var known = new HashSet<string>(result.AllKeys(), StringComparer.Ordinal);
        foreach (var key in availableKeys)
        {
            if (!string.IsNullOrWhiteSpace(key) && known.Add(key))
            {
                result.Entries.Add(PluginSidebarNode.NewItem(key));
            }
        }
        return result;
    }

    /// <summary>插件卸载：删除该插件的全部菜单项（文件夹保留）。</summary>
    public PluginSidebarLayout RemovePlugin(string pluginId)
    {
        bool Belongs(string? key) => key is not null && string.Equals(PluginIdOf(key), pluginId, StringComparison.Ordinal);
        var result = Clone();
        result.Entries.RemoveAll(e => !e.IsFolder && Belongs(e.Key));
        foreach (var folder in result.Entries.Where(e => e.IsFolder))
        {
            folder.Items!.RemoveAll(k => Belongs(k));
        }
        return result;
    }

    /// <summary>新建文件夹（根级末尾，展开）。名称为空时不新建，返回原布局的副本，<paramref name="folderId"/> 为 null。</summary>
    public PluginSidebarLayout CreateFolder(string? name, out string? folderId, string? id = null)
    {
        var result = Clone();
        var normalized = NormalizeFolderName(name);
        if (normalized is null)
        {
            folderId = null;
            return result;
        }
        folderId = id;
        while (string.IsNullOrWhiteSpace(folderId) || result.FindFolder(folderId) is not null)
        {
            folderId = "f" + Guid.NewGuid().ToString("N")[..8];
        }
        result.Entries.Add(PluginSidebarNode.NewFolder(folderId, normalized));
        return result;
    }

    /// <summary>重命名文件夹；名称为空或文件夹不存在时不变。</summary>
    public PluginSidebarLayout RenameFolder(string folderId, string? name)
    {
        var result = Clone();
        var normalized = NormalizeFolderName(name);
        var folder = result.FindFolder(folderId);
        if (folder is not null && normalized is not null)
        {
            folder.Name = normalized;
        }
        return result;
    }

    /// <summary>删除文件夹：其中的插件项按原顺序移回根级、放在文件夹原来的位置（不卸载插件）。</summary>
    public PluginSidebarLayout DeleteFolder(string folderId)
    {
        var result = Clone();
        int index = result.Entries.FindIndex(e => e.IsFolder && string.Equals(e.Id, folderId, StringComparison.Ordinal));
        if (index < 0) return result;
        var items = result.Entries[index].Items ?? [];
        result.Entries.RemoveAt(index);
        result.Entries.InsertRange(index, items.Select(PluginSidebarNode.NewItem));
        return result;
    }

    public PluginSidebarLayout SetExpanded(string folderId, bool expanded)
    {
        var result = Clone();
        var folder = result.FindFolder(folderId);
        if (folder is not null) folder.Expanded = expanded;
        return result;
    }

    public PluginSidebarLayout ToggleExpanded(string folderId)
    {
        var folder = FindFolder(folderId);
        return folder is null ? Clone() : SetExpanded(folderId, !folder.IsExpanded);
    }

    /// <summary>把插件项放进文件夹末尾。</summary>
    public PluginSidebarLayout MoveToFolder(string key, string folderId) =>
        Move(SidebarRef.Item(key), SidebarDropTarget.Into(folderId));

    /// <summary>把文件夹内的插件项移到根级，放在该文件夹之后；不在文件夹里时不变。</summary>
    public PluginSidebarLayout MoveOutOfFolder(string key)
    {
        var folderId = FolderOf(key);
        return folderId is null ? Clone() : Move(SidebarRef.Item(key), SidebarDropTarget.After(SidebarRef.Folder(folderId)));
    }

    /// <summary>
    /// 移动节点。插件项可以放到任意插件项前后、文件夹前后、文件夹内或根级末尾；
    /// 文件夹只在根级移动：目标是文件夹内的插件项时按其所在文件夹计算，放入文件夹无效（不嵌套）。
    /// 源或目标不存在、目标就是源时不变。
    /// </summary>
    public PluginSidebarLayout Move(SidebarRef source, SidebarDropTarget target)
    {
        var result = Clone();
        if (target.Kind is SidebarDropKind.Before or SidebarDropKind.After && target.Target == source)
        {
            return result;
        }
        return source.Kind == SidebarNodeKind.Folder
            ? result.MoveFolderInPlace(source.Id, target) ? result : Clone()
            : result.MoveItemInPlace(source.Id, target) ? result : Clone();
    }

    private int RootIndexOf(SidebarRef r) => r.Kind == SidebarNodeKind.Folder
        ? Entries.FindIndex(e => e.IsFolder && string.Equals(e.Id, r.Id, StringComparison.Ordinal))
        : Entries.FindIndex(e => !e.IsFolder && string.Equals(e.Key, r.Id, StringComparison.Ordinal));

    private bool MoveFolderInPlace(string folderId, SidebarDropTarget target)
    {
        if (target.Kind == SidebarDropKind.IntoFolder) return false;
        int sourceIndex = RootIndexOf(SidebarRef.Folder(folderId));
        if (sourceIndex < 0) return false;

        SidebarRef anchor = target.Target;
        if (target.Kind != SidebarDropKind.RootEnd && anchor.Kind == SidebarNodeKind.Item && RootIndexOf(anchor) < 0)
        {
            // 目标是文件夹内的插件项：按其所在的文件夹计算
            var containing = FolderOf(anchor.Id);
            if (containing is null) return false;
            anchor = SidebarRef.Folder(containing);
        }
        if (target.Kind != SidebarDropKind.RootEnd)
        {
            if (anchor == SidebarRef.Folder(folderId)) return false;
            if (RootIndexOf(anchor) < 0) return false;
        }

        var node = Entries[sourceIndex];
        Entries.RemoveAt(sourceIndex);
        if (target.Kind == SidebarDropKind.RootEnd)
        {
            Entries.Add(node);
            return true;
        }
        int anchorIndex = RootIndexOf(anchor);
        Entries.Insert(target.Kind == SidebarDropKind.After ? anchorIndex + 1 : anchorIndex, node);
        return true;
    }

    private bool MoveItemInPlace(string key, SidebarDropTarget target)
    {
        if (!Contains(key)) return false;

        // 先确认目标存在，再取出源
        switch (target.Kind)
        {
            case SidebarDropKind.IntoFolder:
                if (FindFolder(target.Target.Id) is null) return false;
                break;
            case SidebarDropKind.Before:
            case SidebarDropKind.After:
                if (target.Target.Kind == SidebarNodeKind.Folder ? FindFolder(target.Target.Id) is null : !Contains(target.Target.Id)) return false;
                break;
        }

        int rootIndex = RootIndexOf(SidebarRef.Item(key));
        if (rootIndex >= 0)
        {
            Entries.RemoveAt(rootIndex);
        }
        else
        {
            foreach (var folder in Entries.Where(e => e.IsFolder))
            {
                folder.Items!.Remove(key);
            }
        }

        switch (target.Kind)
        {
            case SidebarDropKind.RootEnd:
                Entries.Add(PluginSidebarNode.NewItem(key));
                return true;
            case SidebarDropKind.IntoFolder:
                FindFolder(target.Target.Id)!.Items!.Add(key);
                return true;
        }

        bool after = target.Kind == SidebarDropKind.After;
        int anchorRoot = RootIndexOf(target.Target);
        if (anchorRoot >= 0)
        {
            Entries.Insert(after ? anchorRoot + 1 : anchorRoot, PluginSidebarNode.NewItem(key));
            return true;
        }
        var containing = FindFolder(FolderOf(target.Target.Id)!)!;
        int anchorIndex = containing.Items!.IndexOf(target.Target.Id);
        containing.Items.Insert(after ? anchorIndex + 1 : anchorIndex, key);
        return true;
    }
}
