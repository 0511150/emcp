using System.Text.Json;

namespace EasyTierExt.HostCore.Configuration;

public sealed record PluginVersion(string Id, string Name, string Version);
public sealed record VersionSnapshot(string Client, PluginVersion[] Plugins);
public sealed record PreviousVersion(DateTimeOffset UpdatedAt, VersionSnapshot Before);
public sealed record VersionHistory(VersionSnapshot Current, PreviousVersion[] Previous);

public sealed partial class ClientConfigStore
{
    // 只记成功安装后的版本变化。第一次扫描建立基线，安装新插件、卸载和同版本重装不占历史名额。
    public VersionHistory ObserveVersions(string client, IEnumerable<PluginVersion> installed)
    {
        var current = new VersionSnapshot(client, installed.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray());
        string path = Path.Combine(Path.GetDirectoryName(_configPath)!, "version_history.json");
        VersionHistory? saved = null;
        if (File.Exists(path))
        {
            try
            {
                saved = JsonSerializer.Deserialize<VersionHistory>(File.ReadAllText(path));
                if (saved is not null && (!Valid(saved.Current) || saved.Previous is null ||
                    saved.Previous.Any(p => p is null || !Valid(p.Before)))) saved = null;
            }
            catch (JsonException) { }
        }
        if (saved is not null && saved.Current.Client == client && saved.Current.Plugins.SequenceEqual(current.Plugins)
            && saved.Previous.Length <= 10) return saved;

        IEnumerable<PreviousVersion> history = saved?.Previous ?? [];
        if (saved is not null && (saved.Current.Client != client ||
            saved.Current.Plugins.Any(old => current.Plugins.Any(p =>
                StringComparer.OrdinalIgnoreCase.Equals(old.Id, p.Id) && old.Version != p.Version))))
        {
            history = history.Prepend(new PreviousVersion(DateTimeOffset.UtcNow, saved.Current));
        }
        var result = new VersionHistory(current, history.Take(10).ToArray());
        WriteConfigFile(path, JsonSerializer.Serialize(result));
        return result;
    }

    private static bool Valid(VersionSnapshot? snapshot) =>
        snapshot is { Client.Length: > 0, Plugins: not null } &&
        snapshot.Plugins.All(p => p is { Id.Length: > 0, Version.Length: > 0 });
}
