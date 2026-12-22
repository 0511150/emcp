using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Update;

/// <summary>EasyTier 官方仓库的一个核心版本（本平台的包）。</summary>
public sealed record CoreRelease(string Tag, bool Prerelease, DateTimeOffset? PublishedAt, string AssetName, string DownloadUrl, long SizeBytes, string? ExpectedSha256 = null)
{
    /// <summary>不带 v 的版本号，如 2.6.4。</summary>
    public string Version => CoreUpdateService.NormalizeVersion(Tag);
}

/// <summary>启动时从缓存恢复手动核心版本的结果。</summary>
public sealed record CoreRestoreOutcome(bool Restored, bool SupersededByBundled);

/// <summary>
/// EasyTier 核心管理：列出官方 Release（稳定版 / Beta），下载本平台的包并替换主程序 core 目录里的文件。
/// 运行中的核心继续使用旧文件（Windows 先改名再复制，Linux / macOS 先删除再复制），重新连接网络后换成新版本。
/// 手动安装的版本另存一份到数据目录（<see cref="CacheDirectory"/>），主程序在线更新换回随包核心后，下次启动按它恢复。
/// </summary>
public sealed class CoreUpdateService
{
    public const string Repo = "EasyTier/EasyTier";
    public const string ReleasesApiUrl = $"https://api.github.com/repos/{Repo}/releases?per_page=40";
    public const string ReleasesPageUrl = $"https://github.com/{Repo}/releases";

    /// <summary>推荐的 Beta 核心版本（支持 UDP FEC、自定义 DHCP 网段等新特性）。</summary>
    public const string RecommendedBetaVersion = "2.7.1";

    /// <summary>是否为推荐的 Beta 核心版本。</summary>
    public static bool IsRecommendedBeta(CoreRelease release) =>
        release.Prerelease && string.Equals(release.Version, RecommendedBetaVersion, StringComparison.OrdinalIgnoreCase);

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly HttpClient _http;

    public CoreUpdateService() : this(Http)
    {
    }

    /// <summary>测试用：指定 HttpClient（例如模拟 GitHub 的处理器）。</summary>
    public CoreUpdateService(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EasyTierWithExtension/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>本平台在 EasyTier Release 里的包名前缀（如 easytier-windows-x86_64）；不支持的平台为 null。</summary>
    public static string? AssetBaseName(string rid) => rid switch
    {
        "win-x64" => "easytier-windows-x86_64",
        "win-arm64" => "easytier-windows-arm64",
        "linux-x64" => "easytier-linux-x86_64",
        "linux-arm64" => "easytier-linux-aarch64",
        "osx-x64" => "easytier-macos-x86_64",
        "osx-arm64" => "easytier-macos-aarch64",
        _ => null
    };

    /// <summary>
    /// 本平台能否在界面里更换核心：macOS 的核心在签名的程序包里、常驻特权助手使用自己的副本，暂不支持。
    /// </summary>
    public static bool IsSupported => !OperatingSystem.IsMacOS() && AssetBaseName(PlatformInfo.Rid) is not null;

    public static string NormalizeVersion(string? tag) => (tag ?? string.Empty).Trim().TrimStart('v', 'V');

    /// <summary>比较核心版本号（如 2.6.4、2.7.0-rc1）：数字部分逐段比较，相同时正式版比预发布版新。</summary>
    public static int CompareVersions(string a, string b)
    {
        static (Version Num, string Pre) Parse(string v)
        {
            v = v.Trim().TrimStart('v', 'V');
            int dash = v.IndexOf('-');
            string num = dash < 0 ? v : v[..dash], pre = dash < 0 ? string.Empty : v[(dash + 1)..];
            var parts = num.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).Concat([0, 0, 0]).Take(4).ToArray();
            return (new Version(parts[0], parts[1], parts[2], parts[3]), pre);
        }
        var (an, ap) = Parse(a);
        var (bn, bp) = Parse(b);
        int c = an.CompareTo(bn);
        if (c != 0) return c;
        if (ap.Length == 0 || bp.Length == 0) return Math.Sign(bp.Length.CompareTo(ap.Length));
        return string.Compare(ap, bp, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>最近的 Release（新的在前，不含草稿与没有本平台包的版本）。</summary>
    public async Task<IReadOnlyList<CoreRelease>> ListReleasesAsync(CancellationToken ct = default)
    {
        var json = await _http.GetStringAsync(ReleasesApiUrl, ct).ConfigureAwait(false);
        return ParseReleases(json, PlatformInfo.Rid);
    }

    public static IReadOnlyList<CoreRelease> ParseReleases(string json, string rid)
    {
        var baseName = AssetBaseName(rid);
        if (baseName is null) return [];
        var list = new List<CoreRelease>();
        foreach (var r in JsonSerializer.Deserialize<List<ReleaseDto>>(json) ?? [])
        {
            // 跳过草稿与 nightly 等不是版本号的标签
            if (r.Draft || string.IsNullOrWhiteSpace(r.TagName) || !char.IsDigit(NormalizeVersion(r.TagName).FirstOrDefault())) continue;
            var expected = $"{baseName}-{r.TagName}.zip";
            var asset = r.Assets?.FirstOrDefault(a => string.Equals(a.Name, expected, StringComparison.OrdinalIgnoreCase))
                ?? r.Assets?.FirstOrDefault(a => a.Name is { } n && n.StartsWith(baseName + "-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (asset?.DownloadUrl is not { Length: > 0 } url) continue;
            string? expectedSha256 = null;
            if (!string.IsNullOrWhiteSpace(asset.Digest) &&
                asset.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                expectedSha256 = asset.Digest["sha256:".Length..].Trim();
            }
            list.Add(new CoreRelease(r.TagName!, r.Prerelease, r.PublishedAt, asset.Name!, url, asset.Size, expectedSha256));
        }
        return list;
    }

    /// <summary>按通道筛选：稳定版只含正式版，Beta 含预发布版（新的在前）。</summary>
    public static IReadOnlyList<CoreRelease> ForChannel(IEnumerable<CoreRelease> releases, bool includeBeta) =>
        [.. releases.Where(r => includeBeta || !r.Prerelease)];

    private static readonly Regex VersionPattern = new(@"\d+\.\d+\.\d+(?:[-.][0-9A-Za-z]+)*", RegexOptions.Compiled);

    /// <summary>运行 <c>easytier-core --version</c> 读取版本号（如 2.6.4）；失败为 null。</summary>
    public static string? GetInstalledVersion(string coreExePath)
    {
        if (!File.Exists(coreExePath)) return null;
        try
        {
            var psi = new ProcessStartInfo(coreExePath, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(5000))
            {
                try { p.Kill(true); } catch { }
                return null;
            }
            return ParseVersionOutput(stdout.Result);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从 <c>--version</c> 的输出取版本号（去掉 git 哈希等后缀，如 “easytier-core 2.6.4-9a1b2c3” → 2.6.4）。</summary>
    public static string? ParseVersionOutput(string? output)
    {
        var m = VersionPattern.Match(output ?? string.Empty);
        if (!m.Success) return null;
        var v = m.Value;
        // 只保留 x.y.z 与 rc / beta 之类的预发布标记，去掉 git 短哈希
        var parts = v.Split('-');
        var keep = new List<string> { parts[0] };
        foreach (var p in parts.Skip(1))
        {
            if (Regex.IsMatch(p, "^[0-9a-f]{7,}$")) break;
            keep.Add(p);
        }
        return string.Join('-', keep);
    }

    /// <summary>手动安装的核心另存的目录（数据目录下 core-versions/&lt;tag&gt;）。</summary>
    public static string CacheDirectory(string dataRoot, string tag) => Path.Combine(dataRoot, "core-versions", tag);

    /// <summary>随主程序附带的核心备份目录（数据目录下 core-versions/.bundled），用于一键恢复。</summary>
    public static string BundledBackupDirectory(string dataRoot) => Path.Combine(dataRoot, "core-versions", ".bundled");

    /// <summary>下载 <paramref name="release"/> 并装进 <paramref name="coreDirectory"/>，同时另存到 <paramref name="dataRoot"/> 下。</summary>
    public Task InstallAsync(CoreRelease release, string coreDirectory, string dataRoot, string? mirrorPrefix, IProgress<double>? progress, CancellationToken ct = default)
        => InstallAsync(release, coreDirectory, dataRoot, mirrorPrefix, progress, snapshotCurrentAsBundled: false, ct);

    /// <summary>
    /// 下载 <paramref name="release"/> 并装进 <paramref name="coreDirectory"/>，同时另存到 <paramref name="dataRoot"/> 下。
    /// 有 <see cref="CoreRelease.ExpectedSha256"/> 时允许经 <paramref name="mirrorPrefix"/> 下载并在回调内校验（不符自动直连）；无校验值时只直连。
    /// </summary>
    public async Task InstallAsync(
        CoreRelease release,
        string coreDirectory,
        string dataRoot,
        string? mirrorPrefix,
        IProgress<double>? progress,
        bool snapshotCurrentAsBundled,
        CancellationToken ct = default)
    {
        var temp = Path.Combine(Path.GetTempPath(), "etext-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var zip = Path.Combine(temp, release.AssetName);
            var expectedSha = string.IsNullOrWhiteSpace(release.ExpectedSha256) ? null : release.ExpectedSha256.Trim();
            var effectiveMirror = expectedSha is null ? null : mirrorPrefix;

            await MarketplaceService.WithMirrorAsync(release.DownloadUrl, effectiveMirror, async url =>
            {
                await ClientUpdateService.DownloadFileAsync(_http, new Uri(url), zip, progress, null, ct).ConfigureAwait(false);
                if (expectedSha is not null)
                {
                    var actual = MarketplaceService.ComputeSha256(zip);
                    if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(Tr(
                            $"核心包 SHA256 校验失败: 期望 {expectedSha}，实际 {actual}",
                            $"Core package SHA256 check failed: expected {expectedSha}, got {actual}"));
                    }
                }
                return true;
            }, ct).ConfigureAwait(false);

            var extract = Path.Combine(temp, "x");
            ClientUpdateService.ExtractArchive(zip, extract);
            var source = FindCoreDirectory(extract) ?? throw new InvalidDataException(Tr($"{release.AssetName} 里找不到 {PlatformInfo.CoreExeName}。", $"{PlatformInfo.CoreExeName} not found in {release.AssetName}."));

            var bundledDir = BundledBackupDirectory(dataRoot);
            bool bundledExists = File.Exists(Path.Combine(bundledDir, PlatformInfo.CoreExeName));
            if ((snapshotCurrentAsBundled || !bundledExists) && File.Exists(Path.Combine(coreDirectory, PlatformInfo.CoreExeName)))
            {
                SnapshotToBundled(coreDirectory, bundledDir);
            }

            var cache = CacheDirectory(dataRoot, release.Tag);
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
            CopyFiles(source, cache, moveAsideLocked: false);
            CopyFiles(source, coreDirectory, moveAsideLocked: true);
            // 只保留最近 3 个手动安装的版本
            PruneCache(dataRoot, keep: release.Tag, max: 3);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    /// <summary>
    /// 主程序在线更新会换回随包的核心：启动时若用户选过的版本与 core 目录里的不同，从另存的副本恢复。返回是否恢复了。
    /// </summary>
    public static bool RestoreFromCache(string? tag, string coreDirectory, string dataRoot) =>
        RestoreFromCache(tag, coreDirectory, dataRoot, pinned: true).Restored;

    /// <summary>
    /// 启动时恢复手动安装的核心版本：
    /// 若未手动锁定低版本（<paramref name="pinned"/> 为 false）且当前随包核心版本不低于缓存版本（且文件已换回随包版本），
    /// 不再降级覆盖，而是刷新随包备份并通知调用方清除手动版本记录。
    /// </summary>
    public static CoreRestoreOutcome RestoreFromCache(
        string? tag,
        string coreDirectory,
        string dataRoot,
        bool pinned,
        Func<string, string?>? versionReader = null)
    {
        versionReader ??= GetInstalledVersion;
        if (string.IsNullOrWhiteSpace(tag) || !IsSupported) return new CoreRestoreOutcome(false, false);
        var cache = CacheDirectory(dataRoot, tag);
        var coreExe = Path.Combine(coreDirectory, PlatformInfo.CoreExeName);
        var installed = versionReader(coreExe);
        var normalizedTag = NormalizeVersion(tag);
        bool cacheExists = File.Exists(Path.Combine(cache, PlatformInfo.CoreExeName));
        bool sameAsCache = cacheExists && SameFiles(cache, coreDirectory);

        if (!pinned && installed is not null && CompareVersions(installed, normalizedTag) >= 0)
        {
            if (sameAsCache)
            {
                return new CoreRestoreOutcome(false, false);
            }
            if (File.Exists(coreExe))
            {
                SnapshotToBundled(coreDirectory, BundledBackupDirectory(dataRoot));
            }
            return new CoreRestoreOutcome(false, SupersededByBundled: true);
        }

        if (!cacheExists) return new CoreRestoreOutcome(false, false);
        if (installed is not null && string.Equals(installed, normalizedTag, StringComparison.OrdinalIgnoreCase))
        {
            return new CoreRestoreOutcome(false, false);
        }
        if (sameAsCache) return new CoreRestoreOutcome(false, false);

        if (File.Exists(coreExe))
        {
            SnapshotToBundled(coreDirectory, BundledBackupDirectory(dataRoot));
        }
        CopyFiles(cache, coreDirectory, moveAsideLocked: true);
        return new CoreRestoreOutcome(true, false);
    }

    /// <summary>将之前备份的随主程序核心（<see cref="BundledBackupDirectory"/>）恢复回 <paramref name="coreDirectory"/>。</summary>
    public static bool RestoreBundled(string coreDirectory, string dataRoot)
    {
        if (!IsSupported) return false;
        var bundledDir = BundledBackupDirectory(dataRoot);
        if (!File.Exists(Path.Combine(bundledDir, PlatformInfo.CoreExeName))) return false;
        CopyFiles(bundledDir, coreDirectory, moveAsideLocked: true);
        return true;
    }

    private static void SnapshotToBundled(string coreDirectory, string bundledDir)
    {
        try
        {
            if (Directory.Exists(bundledDir)) Directory.Delete(bundledDir, recursive: true);
        }
        catch
        {
        }
        CopyFiles(coreDirectory, bundledDir, moveAsideLocked: false);
    }

    private static string? FindCoreDirectory(string root) =>
        Directory.EnumerateFiles(root, PlatformInfo.CoreExeName, SearchOption.AllDirectories).Select(Path.GetDirectoryName).FirstOrDefault();

    private static bool SameFiles(string source, string target) =>
        Directory.EnumerateFiles(source).All(f =>
        {
            var t = Path.Combine(target, Path.GetFileName(f));
            try { return File.Exists(t) && Hash(f) == Hash(t); } catch { return false; }
        });

    /// <summary>
    /// 复制 <paramref name="source"/> 下的文件（不含子目录）。内容相同的跳过；
    /// 目标被占用时（运行中的核心与它加载的 DLL）Windows 先改名为 &lt;文件名&gt;.old-&lt;时间戳&gt;（下次启动删除），Linux 先删除旧文件（运行中的进程继续用旧 inode）。
    /// </summary>
    private static void CopyFiles(string source, string target, bool moveAsideLocked)
    {
        Directory.CreateDirectory(target);
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (!IsCoreFile(name)) continue;
            var dest = Path.Combine(target, name);
            if (File.Exists(dest))
            {
                if (Hash(file) == Hash(dest)) continue;
                if (OperatingSystem.IsWindows())
                {
                    try { File.Delete(dest); }
                    catch (Exception ex) when (moveAsideLocked && ex is IOException or UnauthorizedAccessException)
                    {
                        File.Move(dest, dest + CoreRunFiles.UpdateLeftoverMarker + stamp, overwrite: true);
                    }
                }
                else
                {
                    File.Delete(dest);
                }
            }
            File.Copy(file, dest);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dest, File.GetUnixFileMode(dest) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }
    }

    /// <summary>
    /// 与打包脚本一致只装这些文件：easytier-core、easytier-cli，Windows 另含 wintun.dll、Packet.dll，win-x64 还有 WinDivert64.sys
    /// （官方 win-arm64 包里的 WinDivert64.sys 只是占位文本，WinDivert 不支持 ARM64）。easytier-web 等用不到。
    /// </summary>
    public static bool IsCoreFile(string name, string? rid = null)
    {
        rid ??= PlatformInfo.Rid;
        bool win = rid.StartsWith("win-", StringComparison.Ordinal);
        string suffix = win ? ".exe" : string.Empty;
        if (string.Equals(name, "easytier-core" + suffix, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "easytier-cli" + suffix, StringComparison.OrdinalIgnoreCase)) return true;
        if (!win) return false;
        if (string.Equals(name, "wintun.dll", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Packet.dll", StringComparison.OrdinalIgnoreCase)) return true;
        return rid == "win-x64" && string.Equals(name, "WinDivert64.sys", StringComparison.OrdinalIgnoreCase);
    }

    private static string Hash(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static void PruneCache(string dataRoot, string keep, int max)
    {
        try
        {
            var root = Path.Combine(dataRoot, "core-versions");
            foreach (var dir in new DirectoryInfo(root).GetDirectories()
                         .Where(d => !d.Name.StartsWith('.') && !string.Equals(d.Name, keep, StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(d => d.LastWriteTimeUtc)
                         .Skip(max - 1))
            {
                try { dir.Delete(true); } catch { }
            }
        }
        catch
        {
        }
    }

    private sealed class ReleaseDto
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
        [JsonPropertyName("assets")] public List<AssetDto>? Assets { get; set; }
    }

    private sealed class AssetDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("browser_download_url")] public string? DownloadUrl { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }
}
