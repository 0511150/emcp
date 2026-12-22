using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.Contracts.Models;

/// <summary>
/// 插件与主程序的平台标识（.NET RID 风格：win-x64、win-arm64、linux-x64、linux-arm64、osx-x64、osx-arm64）。
/// 插件清单必须声明 <c>platforms</c>；未声明的清单不支持任何平台（不能安装、启用）。
/// <para>
/// 平台匹配规则集中在 <see cref="CompatibleRids"/> / <see cref="ResolvePackageRid"/>：先精确匹配 RID；
/// 只有 win-arm64 再回退到 win-x64（Windows 11 on ARM 能以 x64 仿真运行 x64 程序），其他平台不做任何回退。
/// 插件中心选包、本地导入、已安装插件的启用 / 启动与更新检查都按这条规则判断。
/// </para>
/// </summary>
public static class PluginPlatforms
{
    public const string WinX64 = "win-x64";
    public const string WinArm64 = "win-arm64";
    public const string LinuxX64 = "linux-x64";
    public const string LinuxArm64 = "linux-arm64";
    public const string OsxX64 = "osx-x64";
    public const string OsxArm64 = "osx-arm64";

    /// <summary>官方构建的全部平台。</summary>
    public static readonly IReadOnlyList<string> Official = [WinX64, WinArm64, LinuxX64, LinuxArm64, OsxX64, OsxArm64];

    private static readonly IReadOnlyList<string> WinArm64Compatible = [WinArm64, WinX64];

    /// <summary>
    /// 当前进程的平台标识（按进程架构计算：Rosetta 下的 x64 进程得到 osx-x64，
    /// Windows on ARM 上以 x64 仿真运行的进程得到 win-x64）。
    /// </summary>
    public static string CurrentRid { get; } = Compute(RuntimeInformation.ProcessArchitecture);

    public static string Compute(Architecture architecture)
    {
        string os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsLinux() ? "linux"
            : RuntimeInformation.OSDescription.Split(' ')[0].ToLowerInvariant();
        return Compose(os, architecture);
    }

    /// <summary>由操作系统前缀（win / linux / osx）与架构拼出平台标识，如 ("win", Arm64) → win-arm64。</summary>
    public static string Compose(string os, Architecture architecture)
    {
        ArgumentNullException.ThrowIfNull(os);
        string arch = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => architecture.ToString().ToLowerInvariant()
        };
        return $"{os.Trim().ToLowerInvariant()}-{arch}";
    }

    public static bool IsWindowsRid(string rid) => rid.StartsWith("win", StringComparison.OrdinalIgnoreCase);

    /// <summary>清单 / 插件源声明的平台（去掉空白项）；未声明时为空列表。</summary>
    public static IReadOnlyList<string> Effective(IReadOnlyCollection<string>? platforms) =>
        platforms is { Count: > 0 } ? [.. platforms.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())] : [];

    /// <summary>错误提示里的“插件声明支持”：平台以顿号分隔；未声明时说明清单缺少 platforms。</summary>
    public static string DescribeDeclared(IReadOnlyCollection<string>? platforms)
    {
        var declared = Effective(platforms);
        return declared.Count > 0
            ? string.Join(Tr("、", ", "), declared)
            : Tr("无（插件清单缺少 platforms）", "none (the plugin manifest has no platforms)");
    }

    /// <summary>
    /// 在 <paramref name="rid"/> 上可以使用的插件包平台，按优先级排列：第一个总是 <paramref name="rid"/> 本身；
    /// win-arm64 之后再接 win-x64（x64 仿真运行）。其他平台只有自身。
    /// </summary>
    public static IReadOnlyList<string> CompatibleRids(string rid)
    {
        ArgumentNullException.ThrowIfNull(rid);
        var r = rid.Trim();
        return string.Equals(r, WinArm64, StringComparison.OrdinalIgnoreCase) ? WinArm64Compatible : [r];
    }

    /// <summary>
    /// 在 <paramref name="rid"/> 上应使用 <paramref name="platforms"/> 中的哪个平台：
    /// 先精确匹配，win-arm64 再回退 win-x64；都不匹配或未声明平台时返回 null（返回值取 <see cref="CompatibleRids"/> 中的写法）。
    /// </summary>
    public static string? ResolvePackageRid(IEnumerable<string>? platforms, string rid)
    {
        var declared = platforms?.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        if (declared is not { Count: > 0 })
        {
            return null;
        }
        foreach (var candidate in CompatibleRids(rid))
        {
            if (declared.Any(p => string.Equals(p, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>插件声明的平台能否在 <paramref name="rid"/> 上运行（含 win-arm64 → win-x64 仿真回退）。</summary>
    public static bool Supports(IReadOnlyCollection<string>? platforms, string rid) =>
        ResolvePackageRid(platforms, rid) is not null;

    public static bool SupportsCurrent(IReadOnlyCollection<string>? platforms) => Supports(platforms, CurrentRid);

    /// <summary>在 <paramref name="rid"/> 上要用的包平台不是 <paramref name="rid"/> 本身（即 win-arm64 上以 x64 仿真运行）。</summary>
    public static bool IsEmulatedFallback(string? packageRid, string rid) =>
        packageRid is not null && !string.Equals(packageRid.Trim(), rid.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把清单里的 <c>entry</c> 换算成当前平台的文件名：非 Windows 去掉 .exe，Windows 上无扩展名时补 .exe。
    /// 只接受文件名（不允许目录分隔符或 ..），防止插件包指向包外的程序。
    /// </summary>
    public static string ResolveEntryFileName(string entry, string rid)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var name = entry.Trim().Replace('\\', '/');
        if (name.Length == 0 || name.Contains('/') || name == "." || name == "..")
        {
            throw new InvalidDataException(Tr($"manifest.entry 必须是插件目录内的文件名：{entry}", $"manifest.entry must be a file name inside the plugin folder: {entry}"));
        }
        bool hasExe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (IsWindowsRid(rid))
        {
            return hasExe || System.IO.Path.HasExtension(name) ? name : name + ".exe";
        }
        return hasExe ? name[..^4] : name;
    }
}
