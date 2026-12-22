using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Plugins;

/// <summary>
/// 把清单里的 <c>entry</c> 换算成插件目录内的入口程序路径。<c>entry</c> 只能是文件名（不允许目录分隔符或 <c>..</c>），
/// 按 <see cref="PluginPlatforms.ResolveEntryFileName"/> 换算：非 Windows 去掉 .exe，Windows 无扩展名时补 .exe。
/// </summary>
public static class PluginEntryResolver
{
    /// <summary>入口程序相对插件目录的路径（即换算后的文件名）；不合法时抛出 <see cref="InvalidDataException"/>。</summary>
    public static string ResolveRelativePath(string entry, string rid) => PluginPlatforms.ResolveEntryFileName(entry, rid);

    /// <summary>入口程序的完整路径，保证位于 <paramref name="pluginDirectory"/> 之内；不合法时抛出 <see cref="InvalidDataException"/>。</summary>
    public static string ResolveFullPath(string pluginDirectory, string entry, string rid)
    {
        ArgumentNullException.ThrowIfNull(pluginDirectory);
        var relative = ResolveRelativePath(entry, rid);
        var root = Path.GetFullPath(pluginDirectory);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootWithSeparator, comparison))
        {
            throw new InvalidDataException(Tr($"manifest.entry 必须位于插件目录内：{entry}", $"manifest.entry must be inside the plugin folder: {entry}"));
        }
        return full;
    }
}
