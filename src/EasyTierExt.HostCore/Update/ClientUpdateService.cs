using EasyTierExt.HostCore.Diagnostics;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Update;

public sealed class ClientUpdateCheckResult
{
    public string CurrentVersion { get; init; } = "1.0.0";
    public string LatestVersion { get; init; } = string.Empty;
    public string TagName { get; init; } = string.Empty;
    public bool HasUpdate { get; init; }
    public string ReleaseName { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string HtmlUrl { get; init; } = ClientUpdateService.ReleasesPageUrl;
    public string AssetName { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public long AssetSizeBytes { get; init; }
    public string? ExpectedSha256 { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>
    /// 选中的更新包所属平台（解压时按它定位程序目录）；没有可用的包时为首选平台。
    /// Windows on ARM 上以 x64 仿真运行的客户端选中 ARM64 包时为 win-arm64（见 <see cref="Platform.PlatformInfo.ClientUpdateRids"/>）。
    /// </summary>
    public string PackageRid { get; init; } = string.Empty;
}

public sealed class StagedClientUpdate
{
    public required string StagingRootDirectory { get; init; }

    /// <summary>解压后的程序根目录；macOS 包为其中的 <c>*.app</c> 目录。</summary>
    public required string ExtractedAppRoot { get; init; }
    public required string TargetVersion { get; init; }

    /// <summary>是否为增量更新（只下载了 app，及需要时的 runtime / core 包）；暂存区只含下载的组件。</summary>
    public bool Incremental { get; init; }

    /// <summary>本次下载的字节数（增量为各包之和，完整包为包大小）。</summary>
    public long DownloadedBytes { get; init; }

    /// <summary>写入日志的说明，如 “增量（app + runtime，12.3 MB）” 或 “完整包（80.1 MB）”。</summary>
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Linux / macOS 更新脚本的复制方案。
/// </summary>
/// <param name="SourceDirectory">新版本所在目录（暂存区）。</param>
/// <param name="TargetDirectory">被更新的目录（程序目录，或 macOS 的整个 .app）。</param>
/// <param name="ReplaceWholeBundle">macOS：在 .app 旁复制出完整新包后整体替换（避免原地改写已签名的可执行文件）。</param>
/// <param name="ExecutableSubdirectory">可执行文件相对 <paramref name="TargetDirectory"/> 的子目录（"" 或 "Contents/MacOS"）。</param>
/// <param name="BundleToOpen">macOS：更新后用 open 启动的 .app；为 null 时直接后台启动可执行文件。</param>
public sealed record UpdateCopyPlan(
    string SourceDirectory,
    string TargetDirectory,
    bool ReplaceWholeBundle,
    string ExecutableSubdirectory,
    string? BundleToOpen);

public sealed partial class ClientUpdateService
{
    public const string DefaultRepo = "0511150/Easytier-With-Extension";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{DefaultRepo}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{DefaultRepo}/releases";

    /// <summary>客户端更新包文件名前缀，所有平台相同：<c>EasyTier-with-Extension-&lt;rid&gt;-v&lt;版本&gt;.zip|.tar.gz</c>。</summary>
    public const string AssetPrefix = "EasyTier-with-Extension";

    private const string MacExecutableSubdirectory = "Contents/MacOS";

    /// <summary>下载流单次读取停滞超时；超过该时长未收到任何数据时抛出 <see cref="TimeoutException"/>，以便触发重试/回退直连。</summary>
    public static TimeSpan ReadStallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly HttpClient _http;

    public ClientUpdateService() : this(Http)
    {
    }

    /// <summary>测试用：指定 HttpClient（例如模拟 GitHub 的处理器）。</summary>
    public ClientUpdateService(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EasyTierWithExtension/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static string GetCurrentVersion()
    {
        var entry = Assembly.GetEntryAssembly();
        var asm = entry is not null &&
                  string.Equals(entry.GetName().Name, "EasyTierClient", StringComparison.OrdinalIgnoreCase)
            ? entry
            : typeof(ClientUpdateService).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            var clean = (plusIdx >= 0 ? infoVer[..plusIdx] : infoVer).Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return clean;
            }
        }

        var ver = asm.GetName().Version;
        if (ver is not null)
        {
            return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
        return "1.1.0";
    }

    /// <summary>更新包扩展名：Linux 为 .tar.gz（保留可执行位），Windows 与 macOS 为 .zip。</summary>
    public static string GetPackageExtension(string rid) =>
        HostOsInfo.FromRid(rid) == HostOs.Linux ? ".tar.gz" : ".zip";

    /// <summary>
    /// 发布脚本生成的更新包文件名，如 <c>EasyTier-with-Extension-win-x64-v2.0.0.zip</c>、
    /// <c>EasyTier-with-Extension-linux-x64-v2.0.0.tar.gz</c>（与 scripts/build-dist.ps1 一致）。
    /// </summary>
    public static string GetPackageFileName(string rid, string version) =>
        $"{AssetPrefix}-{rid.Trim()}-v{version.Trim().TrimStart('v', 'V')}{GetPackageExtension(rid)}";

    /// <summary>界面提示用的更新包名称模式，如 <c>EasyTier-with-Extension-win-x64-*.zip</c>。</summary>
    public static string DescribeExpectedAsset(string rid) => $"{AssetPrefix}-{rid.Trim()}-*{GetPackageExtension(rid)}";

    public async Task<ClientUpdateCheckResult> CheckForUpdateAsync(
        string? currentVersionOverride = null,
        CancellationToken ct = default)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(15));
        var json = await _http.GetStringAsync(LatestReleaseApiUrl, reqCts.Token).ConfigureAwait(false);
        return ParseReleaseJson(json, currentVersionOverride ?? GetCurrentVersion());
    }

    public static ClientUpdateCheckResult ParseReleaseJson(string json, string currentVersion) =>
        ParseReleaseJson(json, currentVersion, PlatformInfo.ClientUpdateRids);

    /// <summary>解析 GitHub Release，按平台标识 <paramref name="rid"/> 选择客户端更新包。</summary>
    public static ClientUpdateCheckResult ParseReleaseJson(string json, string currentVersion, string rid) =>
        ParseReleaseJson(json, currentVersion, [rid]);

    /// <summary>
    /// 解析 GitHub Release，按 <paramref name="rids"/> 的顺序选择第一个有更新包的平台
    /// （Windows on ARM 上的 x64 仿真客户端为 win-arm64、win-x64，见 <see cref="PlatformInfo.ClientUpdateRids"/>）。
    /// </summary>
    public static ClientUpdateCheckResult ParseReleaseJson(string json, string currentVersion, IReadOnlyList<string> rids)
    {
        ArgumentNullException.ThrowIfNull(rids);
        if (rids.Count == 0) throw new ArgumentException(Tr("至少需要一个平台标识。", "At least one platform identifier is required."), nameof(rids));
        var dto = JsonSerializer.Deserialize<GitHubReleaseDto>(json, JsonOptions)
            ?? throw new InvalidDataException(Tr("GitHub Release 响应为空或格式无效。", "The GitHub Release response is empty or invalid."));

        var tag = dto.TagName?.Trim() ?? string.Empty;
        var latestVer = tag.TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(latestVer) && !string.IsNullOrWhiteSpace(dto.Name))
        {
            latestVer = dto.Name.Trim().TrimStart('v', 'V');
        }

        var packageRid = rids[0].Trim();
        GitHubAssetDto? clientAsset = null;
        foreach (var candidate in rids)
        {
            clientAsset = SelectClientAsset(dto.Assets ?? [], candidate);
            if (clientAsset is not null)
            {
                packageRid = candidate.Trim();
                break;
            }
        }

        string? expectedSha256 = null;
        if (!string.IsNullOrWhiteSpace(clientAsset?.Digest) &&
            clientAsset.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            expectedSha256 = clientAsset.Digest["sha256:".Length..].Trim();
        }

        return new ClientUpdateCheckResult
        {
            CurrentVersion = currentVersion,
            LatestVersion = latestVer,
            TagName = string.IsNullOrWhiteSpace(tag) ? $"v{latestVer}" : tag,
            HasUpdate = MarketplaceService.IsUpdateAvailable(currentVersion, tag),
            ReleaseName = string.IsNullOrWhiteSpace(dto.Name) ? tag : dto.Name.Trim(),
            ReleaseNotes = dto.Body?.Trim() ?? string.Empty,
            HtmlUrl = string.IsNullOrWhiteSpace(dto.HtmlUrl) ? ReleasesPageUrl : dto.HtmlUrl.Trim(),
            AssetName = clientAsset?.Name ?? string.Empty,
            DownloadUrl = clientAsset?.BrowserDownloadUrl ?? string.Empty,
            AssetSizeBytes = clientAsset?.Size ?? 0,
            ExpectedSha256 = expectedSha256,
            PublishedAt = dto.PublishedAt,
            PackageRid = packageRid
        };
    }

    private static GitHubAssetDto? SelectClientAsset(List<GitHubAssetDto> assets, string rid)
    {
        // 只认本平台的包：EasyTier-with-Extension-<rid>-*.zip（Linux 为 .tar.gz / .tgz）；找不到时返回 null，界面提示没有本平台的更新包
        var prefix = $"{AssetPrefix}-{rid.Trim()}-";
        var extensions = HostOsInfo.FromRid(rid) == HostOs.Linux ? new[] { ".tar.gz", ".tgz" } : [".zip"];
        return assets.FirstOrDefault(a =>
            !string.IsNullOrWhiteSpace(a.Name) &&
            a.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            extensions.Any(ext => a.Name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 下载更新包时实际使用的 GitHub 镜像前缀：Release 资产带 SHA256（digest）时使用用户配置的镜像（下载后校验）；
    /// 没有 SHA256 时无法校验镜像返回的内容，返回 null（只直连 GitHub 下载）。
    /// </summary>
    public static string? EffectiveMirrorPrefix(ClientUpdateCheckResult check, string? githubMirrorPrefix)
    {
        ArgumentNullException.ThrowIfNull(check);
        return string.IsNullOrWhiteSpace(check.ExpectedSha256) ? null : githubMirrorPrefix;
    }

    /// <summary>
    /// 下载并解压更新包（程序目录为 <see cref="AppContext.BaseDirectory"/>）。
    /// Linux / macOS 上先检查程序目录可写（见 <see cref="EnsureUpdateTargetWritable"/>），不可写时不下载、直接抛出提示。
    /// </summary>
    public Task<StagedClientUpdate> DownloadAndStageUpdateAsync(
        ClientUpdateCheckResult check,
        string? githubMirrorPrefix,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
        => DownloadAndStageUpdateAsync(check, githubMirrorPrefix, progress, AppContext.BaseDirectory, ct);

    /// <summary>同上，<paramref name="targetAppDir"/> 为随后传给 <see cref="LaunchUpdaterScript"/> 的程序目录。</summary>
    public async Task<StagedClientUpdate> DownloadAndStageUpdateAsync(
        ClientUpdateCheckResult check,
        string? githubMirrorPrefix,
        IProgress<double>? progress,
        string targetAppDir,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetAppDir);
        var rid = string.IsNullOrWhiteSpace(check.PackageRid) ? PlatformInfo.ClientUpdateRids[0] : check.PackageRid;
        if (string.IsNullOrWhiteSpace(check.DownloadUrl))
        {
            throw new InvalidOperationException(Tr($"该 Release 暂未附带客户端更新包（{DescribeExpectedAsset(rid)}），请前往 GitHub Releases 页面手动查看。", $"This release has no app update package yet ({DescribeExpectedAsset(rid)}). Check the GitHub Releases page manually."));
        }

        EnsureUpdateTargetWritable(targetAppDir);

        // 先试增量更新（只下载变化的组件）；任何一步失败都退回下面的完整包
        if (await TryStageIncrementalAsync(check, githubMirrorPrefix, progress, targetAppDir, rid, ct).ConfigureAwait(false) is { } incremental)
        {
            ClientLog.Write($"客户端更新 v{check.LatestVersion}：{incremental.Summary}");
            return incremental;
        }

        var stagingRoot = Path.Combine(Path.GetTempPath(), $"et_client_update_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingRoot);
        bool isTarGz = check.AssetName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                       check.AssetName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
        var packagePath = Path.Combine(stagingRoot, isTarGz ? "package.tar.gz" : "package.zip");

        try
        {
            var expectedSha = string.IsNullOrWhiteSpace(check.ExpectedSha256) ? null : check.ExpectedSha256.Trim();
            if (expectedSha is not null)
            {
                await MarketplaceService.WithMirrorAsync(check.DownloadUrl, EffectiveMirrorPrefix(check, githubMirrorPrefix), async url =>
                {
                    await DownloadFileAsync(_http, new Uri(url), packagePath, progress, null, ct).ConfigureAwait(false);
                    var actual = MarketplaceService.ComputeSha256(packagePath);
                    if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(Tr($"更新包 SHA256 校验失败: 期望 {expectedSha}，实际 {actual}", $"Update package SHA256 check failed: expected {expectedSha}, got {actual}"));
                    }
                    return true;
                }, ct).ConfigureAwait(false);
            }
            else
            {
                await DownloadWithOptionalMirrorAsync(_http, check.DownloadUrl, packagePath, null, progress, ct).ConfigureAwait(false);
            }
            var staged = StageFromArchive(packagePath, stagingRoot, check.LatestVersion, expectedSha256: null, rid);
            long size = new FileInfo(packagePath).Length;
            var full = new StagedClientUpdate
            {
                StagingRootDirectory = staged.StagingRootDirectory,
                ExtractedAppRoot = staged.ExtractedAppRoot,
                TargetVersion = staged.TargetVersion,
                Incremental = false,
                DownloadedBytes = size,
                Summary = $"完整包（{FormatMegabytes(size)}）"
            };
            ClientLog.Write($"客户端更新 v{check.LatestVersion}：{full.Summary}");
            return full;
        }
        catch
        {
            try
            {
                if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
            }
            catch
            {
            }
            throw;
        }
    }

    /// <summary>兼容旧调用：等同 <see cref="StageFromArchive"/>（按文件内容识别 zip 或 tar.gz）。</summary>
    public static StagedClientUpdate StageFromZipFile(
        string zipPath,
        string stagingRoot,
        string targetVersion,
        string? expectedSha256 = null,
        string? rid = null)
        => StageFromArchive(zipPath, stagingRoot, targetVersion, expectedSha256, rid);

    /// <summary>
    /// 校验 SHA256 并解压更新包（zip 或 tar.gz），按 <paramref name="rid"/>（缺省为当前平台）定位程序根目录：
    /// Windows / Linux 为含 EasyTierClient[.exe] 的目录（包根或唯一的子目录），macOS 为其中的 <c>*.app</c>。
    /// </summary>
    public static StagedClientUpdate StageFromArchive(
        string archivePath,
        string stagingRoot,
        string targetVersion,
        string? expectedSha256 = null,
        string? rid = null)
    {
        rid ??= PlatformInfo.Rid;
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException(Tr("找不到下载的更新压缩包。", "The downloaded update archive can't be found."), archivePath);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actual = MarketplaceService.ComputeSha256(archivePath);
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Tr($"更新包 SHA256 校验失败: 期望 {expectedSha256}，实际 {actual}", $"Update package SHA256 check failed: expected {expectedSha256}, got {actual}"));
            }
        }

        var extractDir = Path.Combine(stagingRoot, "extracted");
        if (Directory.Exists(extractDir))
        {
            Directory.Delete(extractDir, recursive: true);
        }
        ExtractArchive(archivePath, extractDir);

        var appRoot = LocateAppRoot(extractDir, rid);
        EnsurePackageExecutables(appRoot, rid);

        return new StagedClientUpdate
        {
            StagingRootDirectory = stagingRoot,
            ExtractedAppRoot = appRoot,
            TargetVersion = targetVersion
        };
    }

    /// <summary>按文件头识别格式：zip 用 ZipFile，gzip 压缩的 tar 用 System.Formats.Tar（保留 Unix 权限）。</summary>
    public static void ExtractArchive(string archivePath, string destinationDirectory) =>
        ExtractArchive(archivePath, destinationDirectory, overwriteFiles: false);

    /// <param name="overwriteFiles">解压到已有内容的目录时覆盖同名文件（增量更新把多个包叠加到同一目录）。</param>
    public static void ExtractArchive(string archivePath, string destinationDirectory, bool overwriteFiles)
    {
        Span<byte> magic = stackalloc byte[4];
        int read;
        using (var probe = File.OpenRead(archivePath))
        {
            read = probe.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        }

        if (read >= 2 && magic[0] == 0x1F && magic[1] == 0x8B)
        {
            Directory.CreateDirectory(destinationDirectory);
            using var fs = File.OpenRead(archivePath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gz, destinationDirectory, overwriteFiles: true);
            return;
        }
        if (read >= 4 && magic[0] == (byte)'P' && magic[1] == (byte)'K')
        {
            ZipFile.ExtractToDirectory(archivePath, destinationDirectory, overwriteFiles);
            return;
        }
        if (archivePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(destinationDirectory);
            TarFile.ExtractToDirectory(archivePath, destinationDirectory, overwriteFiles: true);
            return;
        }
        throw new InvalidDataException(Tr("无法识别的更新包格式（应为 .zip 或 .tar.gz）。", "Unknown update package format (expected .zip or .tar.gz)."));
    }

    private static string ClientExecutableFor(string rid) =>
        PlatformInfo.ClientExecutableBaseName + (PluginPlatforms.IsWindowsRid(rid) ? ".exe" : string.Empty);

    private static string LocateAppRoot(string extractDir, string rid)
    {
        var exeName = ClientExecutableFor(rid);
        if (HostOsInfo.FromRid(rid) == HostOs.MacOS)
        {
            // 包根下的 X.app，或包根唯一子目录下的 X.app
            var candidates = new List<string>();
            foreach (var dir in Directory.GetDirectories(extractDir))
            {
                if (IsAppBundlePath(dir))
                {
                    candidates.Add(dir);
                }
                else
                {
                    candidates.AddRange(Directory.GetDirectories(dir).Where(IsAppBundlePath));
                }
            }
            var bundles = candidates
                .Where(b => File.Exists(Path.Combine(b, "Contents", "MacOS", exeName)))
                .ToList();
            if (bundles.Count == 1)
            {
                return bundles[0];
            }
            if (bundles.Count > 1)
            {
                throw new InvalidDataException(Tr("更新压缩包内包含多个应用程序包（.app），无法确定要更新哪一个。", "The update archive contains more than one app bundle (.app), so it's unclear which one to use."));
            }
            // 没有 .app 时接受与 Linux 相同的平铺布局
            if (FindFlatRoot(extractDir, exeName) is { } flat)
            {
                return flat;
            }
            throw new InvalidDataException(Tr($"更新压缩包内缺少应用程序包（*.app/Contents/MacOS/{exeName}）。", $"The update archive has no app bundle (*.app/Contents/MacOS/{exeName})."));
        }

        return FindFlatRoot(extractDir, exeName)
            ?? throw new InvalidDataException(Tr($"更新压缩包内缺少 {exeName}。", $"The update archive has no {exeName}."));
    }

    private static string? FindFlatRoot(string extractDir, string exeName)
    {
        if (File.Exists(Path.Combine(extractDir, exeName)))
        {
            return extractDir;
        }
        var subDirs = Directory.GetDirectories(extractDir);
        if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], exeName)))
        {
            return subDirs[0];
        }
        return null;
    }

    /// <summary>非 Windows 包：给主程序与核心补上可执行位（zip 解压不保留 Unix 权限）。</summary>
    private static void EnsurePackageExecutables(string appRoot, string rid)
    {
        if (OperatingSystem.IsWindows() || PluginPlatforms.IsWindowsRid(rid))
        {
            return;
        }
        var binDir = IsAppBundlePath(appRoot) ? Path.Combine(appRoot, "Contents", "MacOS") : appRoot;
        foreach (var name in new[]
        {
            PlatformInfo.ClientExecutableBaseName,
            "easytier-core",
            Path.Combine("core", "easytier-core"),
            "easytier-cli",
            Path.Combine("core", "easytier-cli")
        })
        {
            var path = Path.Combine(binDir, name);
            if (File.Exists(path))
            {
                PlatformInfo.EnsureExecutable(path);
            }
        }
    }

    private static bool IsAppBundlePath(string path) =>
        TrimTrailingSeparators(path).EndsWith(".app", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 程序目录对应的更新目标：macOS 程序位于 <c>X.app/Contents/MacOS</c> 时为整个 <c>X.app</c>，否则就是程序目录本身。
    /// </summary>
    public static string ResolveUpdateTarget(string appBaseDirectory, HostOs os)
    {
        if (os == HostOs.MacOS)
        {
            if (PlatformInfo.GetMacAppBundleRoot(appBaseDirectory) is { } bundle)
            {
                return bundle;
            }
            if (IsAppBundlePath(appBaseDirectory))
            {
                return TrimTrailingSeparators(appBaseDirectory);
            }
        }
        return TrimTrailingSeparators(appBaseDirectory);
    }

    /// <summary>
    /// Linux / macOS：更新前确认当前用户能写入程序目录（macOS 整体替换 .app 还需要能写入 .app 所在目录）。
    /// 例如由 root 安装到 /opt 时不可写，此时抛出异常提示手动更新。Windows 上不检查（与 1.x 一致）。
    /// </summary>
    public static void EnsureUpdateTargetWritable(string appBaseDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var os = HostOsInfo.Current;
        var target = ResolveUpdateTarget(appBaseDirectory, os);
        var dirs = new List<string> { target };
        if (os == HostOs.MacOS && IsAppBundlePath(target) && Path.GetDirectoryName(target) is { Length: > 0 } parent)
        {
            dirs.Add(parent);
        }
        foreach (var dir in dirs)
        {
            if (!CanWriteDirectory(dir))
            {
                throw new InvalidOperationException(
                    Tr($"当前用户无权写入程序所在目录 {dir}（例如以 root 身份安装在 /opt 等系统目录），无法自动更新。" +
                       $"请前往 GitHub Releases 页面下载新版本手动更新：{ReleasesPageUrl}",
                       $"The current user can't write to the app folder {dir} (for example, it was installed as root in a system folder such as /opt), so automatic update isn't possible. " +
                       $"Download the new version from the GitHub Releases page and update manually: {ReleasesPageUrl}"));
            }
        }
    }

    /// <summary>尝试在目录中创建并删除一个临时文件，判断当前用户能否写入。</summary>
    public static bool CanWriteDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }
            var probe = Path.Combine(directory, $".et_update_probe_{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>更新脚本复制失败时写入的说明文件名（放在数据目录的 config 下）；主程序下次启动时读出并提示，见 <see cref="TakeUpdateFailure"/>。</summary>
    public const string UpdateFailureFileName = "update-failed.txt";

    // English text is put inside single-quoted PowerShell strings: no apostrophes
    public static string UpdateCopyFailedMessage => Tr("复制新版本文件失败，可能有文件被占用或没有写入权限，程序可能是新旧文件混合的状态。请重新下载完整的安装包覆盖安装。",
        "Copying the new version failed. Some files may be in use or not writable, and the app may now be a mix of old and new files. Download the full installer again and install over it.");
    public static string UpdateExecutableMissingMessage => Tr("新版本中找不到主程序。请重新下载完整的安装包覆盖安装。",
        "The new version has no main program. Download the full installer again and install over it.");

    /// <summary>读出并删除上次更新留下的失败说明；没有时返回 null。</summary>
    public static string? TakeUpdateFailure(string failureFilePath)
    {
        try
        {
            if (!File.Exists(failureFilePath)) return null;
            // Windows PowerShell 写入时带 BOM
            var text = File.ReadAllText(failureFilePath).Trim().Trim('﻿').Trim();
            File.Delete(failureFilePath);
            return text.Length > 0 ? text : UpdateCopyFailedMessage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <param name="failureFilePath">复制失败时写入说明的文件；为 null 时不写。</param>
    public static string BuildUpdaterPowerShellScript(
        string stagingRoot,
        string extractedAppRoot,
        string targetAppDir,
        int waitPid,
        string? failureFilePath = null)
    {
        static string Esc(string p) => p.TrimEnd('\\').Replace("'", "''");
        var src = Esc(extractedAppRoot);
        var dst = Esc(targetAppDir);
        var stage = Esc(stagingRoot);
        var marker = failureFilePath is null ? string.Empty : Esc(failureFilePath);

        return $$"""
$ErrorActionPreference = 'SilentlyContinue'
Wait-Process -Id {{waitPid}} -Timeout 30 -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

$src = '{{src}}'
$dst = '{{dst}}'
$stage = '{{stage}}'
$marker = '{{marker}}'
$stamp = Get-Date -Format 'yyyyMMddHHmmss'

# 核心与主程序解耦：更新时运行中的 easytier-core 继续运行，它和它加载的 DLL / 驱动（wintun.dll、WinDivert 等）被占用，不能覆盖。
# 内容相同的文件不复制（从暂存区删掉，robocopy 不再碰它）；内容不同且被占用的先改名为 <文件名>{{CoreRunFiles.UpdateLeftoverMarker}}<时间戳>
# （Windows 允许给运行中的程序和已加载的 DLL 改名），再复制新文件。运行中的核心继续使用旧文件，重新启动该网络后换成新核心；
# 新版主程序启动时删除已不再被占用的旧文件
function Get-Sha256([string]$path) {
    # 以共享读写删除的方式打开：运行中的程序与已加载的 DLL 也能读取
    $fs = [System.IO.File]::Open($path, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try { return [System.BitConverter]::ToString($sha.ComputeHash($fs)) } finally { $sha.Dispose() }
    } finally { $fs.Dispose() }
}
function Test-Locked([string]$path) {
    try { $fs = [System.IO.File]::Open($path, 'Open', 'ReadWrite', 'None'); $fs.Close(); return $false } catch { return $true }
}
function Move-Aside([string]$path) {
    try { Rename-Item -LiteralPath $path -NewName ((Split-Path -Leaf $path) + '{{CoreRunFiles.UpdateLeftoverMarker}}' + $stamp) -Force -ErrorAction Stop } catch { }
}
$srcCore = Join-Path $src 'core'
$dstCore = Join-Path $dst 'core'
if (Test-Path -LiteralPath $srcCore) {
    Get-ChildItem -LiteralPath $srcCore -File -Recurse | ForEach-Object {
        $rel = $_.FullName.Substring($srcCore.Length).TrimStart('\')
        $old = Join-Path $dstCore $rel
        if (Test-Path -LiteralPath $old -PathType Leaf) {
            $same = $false
            try { $same = (Get-Sha256 $_.FullName) -eq (Get-Sha256 $old) } catch { }
            if ($same) {
                Remove-Item -LiteralPath $_.FullName -Force
            } elseif (Test-Locked $old) {
                Move-Aside $old
            }
        }
    }
}

& robocopy $src $dst /E /IS /IT /R:10 /W:1 /NFL /NDL /NJH /NJS | Out-Null
$rc = $LASTEXITCODE

# x64 版换成 ARM64 版时（Windows on ARM）：新包没有 WinDivert64.sys（WinDivert 不支持 ARM64），删掉旧的 x64 驱动（仍被占用时改名，下次启动再删）
# 增量更新没有下载 core 时暂存区没有 core\，这时不动旧驱动
$oldDriver = Join-Path $dst 'core\WinDivert64.sys'
if ((Test-Path -LiteralPath $srcCore) -and -not (Test-Path -LiteralPath (Join-Path $src 'core\WinDivert64.sys')) -and (Test-Path -LiteralPath $oldDriver)) {
    Remove-Item -LiteralPath $oldDriver -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $oldDriver) { Move-Aside $oldDriver }
}

$exe = Join-Path $dst 'EasyTierClient.exe'

# robocopy 退出码 8 及以上表示有文件没能复制：留下说明，主程序启动后提示用户
$failed = $null
if ($rc -ge 8) { $failed = '{{UpdateCopyFailedMessage}}' + "{{Tr("（robocopy 退出码 $rc）", " (robocopy exit code $rc)")}}" }
elseif (-not (Test-Path -LiteralPath $exe)) { $failed = '{{UpdateExecutableMissingMessage}}' }
if ($failed -and $marker) { Set-Content -LiteralPath $marker -Value $failed -Encoding UTF8 }

# 3.0.2 起的 Windows 包：程序目录是 app 子目录，从包根目录的启动器 EasyTier.exe 启动（与用户平时双击的一致）
$launcher = Join-Path (Split-Path -Parent $dst) '{{EasyTierExt.Contracts.Update.UpdatePackages.WindowsLauncherName}}'
if ((Split-Path -Leaf $dst) -eq '{{EasyTierExt.Contracts.Update.UpdatePackages.WindowsAppSubdirectory}}') {
    $srcLauncher = Join-Path (Split-Path -Parent $src) '{{EasyTierExt.Contracts.Update.UpdatePackages.WindowsLauncherName}}'
    if (Test-Path -LiteralPath $srcLauncher -PathType Leaf) {
        if ((Test-Path -LiteralPath $launcher -PathType Leaf) -and (Test-Locked $launcher)) {
            Move-Aside $launcher
        }
        Copy-Item -LiteralPath $srcLauncher -Destination $launcher -Force -ErrorAction SilentlyContinue
    }
}
if ((Split-Path -Leaf $dst) -eq '{{EasyTierExt.Contracts.Update.UpdatePackages.WindowsAppSubdirectory}}' -and (Test-Path -LiteralPath $launcher) -and (Test-Path -LiteralPath $exe)) {
    Start-Process -FilePath $launcher -WorkingDirectory (Split-Path -Parent $dst)
}
elseif (Test-Path -LiteralPath $exe) {
    Start-Process -FilePath $exe -WorkingDirectory $dst
}

Start-Sleep -Milliseconds 500
Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
""";
    }

    /// <summary>
    /// 计算 Linux / macOS 的复制方案（<paramref name="appBaseDirectory"/> 为程序目录，即 AppContext.BaseDirectory）：
    /// <list type="bullet">
    /// <item>Linux：新版本目录覆盖到程序目录；</item>
    /// <item>macOS 新包与当前程序都是 .app：整体替换整个 .app，用 open 重启；</item>
    /// <item>macOS 其余组合：按目录覆盖（.app 一侧取 Contents/MacOS）。</item>
    /// </list>
    /// </summary>
    public static UpdateCopyPlan PlanUpdateCopy(string extractedAppRoot, string appBaseDirectory, HostOs os)
    {
        var source = TrimTrailingSeparators(extractedAppRoot);
        if (os != HostOs.MacOS)
        {
            return new UpdateCopyPlan(source, TrimTrailingSeparators(appBaseDirectory), false, string.Empty, null);
        }

        var target = ResolveUpdateTarget(appBaseDirectory, os);
        bool sourceIsBundle = IsAppBundlePath(source);
        bool targetIsBundle = IsAppBundlePath(target);
        if (sourceIsBundle && targetIsBundle)
        {
            return new UpdateCopyPlan(source, target, true, MacExecutableSubdirectory, target);
        }
        if (sourceIsBundle)
        {
            return new UpdateCopyPlan(CombineUnix(source, MacExecutableSubdirectory), target, false, string.Empty, null);
        }
        if (targetIsBundle)
        {
            return new UpdateCopyPlan(source, CombineUnix(target, MacExecutableSubdirectory), false, string.Empty, target);
        }
        return new UpdateCopyPlan(source, target, false, string.Empty, null);
    }

    /// <summary>
    /// Linux / macOS 的更新脚本（POSIX sh）：等待主程序退出 → 复制新版本（cp -R 覆盖；macOS 整体替换 .app）
    /// → 恢复可执行位 → 重启（macOS 用 open 打开 .app，Linux 用 nohup 后台启动）→ 删除暂存目录。
    /// </summary>
    public static string BuildUpdaterShellScript(
        string stagingRoot,
        string extractedAppRoot,
        string targetAppDir,
        int waitPid,
        HostOs os,
        string? failureFilePath = null)
        => BuildUpdaterShellScript(stagingRoot, PlanUpdateCopy(extractedAppRoot, targetAppDir, os), waitPid, failureFilePath);

    /// <param name="failureFilePath">复制失败时写入说明的文件；为 null 时不写。</param>
    public static string BuildUpdaterShellScript(string stagingRoot, UpdateCopyPlan plan, int waitPid, string? failureFilePath = null)
    {
        var exeNames = string.Join(' ', PlatformInfo.ClientExecutableBaseName, "easytier-core", "easytier-cli");
        var coreSubdirExeNames = string.Join(' ', "core/easytier-core", "core/easytier-cli");
        var binExpr = plan.ExecutableSubdirectory.Length == 0 ? "$dst" : $"$dst/{plan.ExecutableSubdirectory}";

        var sb = new StringBuilder();
        void L(string line = "") => sb.Append(line).Append('\n');

        L("#!/bin/sh");
        L("# EasyTier with Extension 客户端更新脚本（由主程序自动生成，完成后连同暂存目录一起删除）");
        L("trap '' HUP");
        L($"src={ShellQuote(plan.SourceDirectory)}");
        L($"dst={ShellQuote(plan.TargetDirectory)}");
        L($"stage={ShellQuote(TrimTrailingSeparators(stagingRoot))}");
        L($"pid={waitPid}");
        L($"bin=\"{binExpr}\"");
        L($"exe=\"$bin/{PlatformInfo.ClientExecutableBaseName}\"");
        L($"marker={ShellQuote(failureFilePath ?? string.Empty)}");
        L("ok=1");
        L("# 复制失败时留下说明，主程序启动后提示用户");
        L("fail() {");
        L("  if [ -n \"$marker\" ]; then printf '%s\\n' \"$1\" > \"$marker\"; fi");
        L("}");
        L();
        L("# 等待主程序退出（最多约 30 秒）");
        L("n=0");
        L("while kill -0 \"$pid\" 2>/dev/null && [ \"$n\" -lt 30 ]; do");
        L("  sleep 1");
        L("  n=$((n + 1))");
        L("done");
        L("sleep 1");
        L();
        L("# 先删除将被替换的文件再复制：新文件使用新的 inode，不会改写仍被占用或已缓存签名的旧文件");
        L("# （更新时核心继续运行：运行中的 easytier-core 仍使用已删除的旧 inode，不会因原地写入而 ETXTBSY）");
        L("overwrite() {");
        L("  (cd \"$src\" && find . ! -type d -print) | while IFS= read -r f; do");
        L("    rm -f \"$dst/$f\"");
        L("  done");
        L("  cp -R \"$src/.\" \"$dst/\"");
        L("}");
        L();

        if (plan.ReplaceWholeBundle)
        {
            L("# 在 .app 旁复制出完整的新包，再整体替换旧包；失败时恢复旧包并退回逐个文件覆盖");
            L("new=\"$dst.updating.$$\"");
            L("old=\"$dst.old.$$\"");
            L("rm -rf \"$new\" \"$old\"");
            L("replaced=0");
            L("if cp -R \"$src\" \"$new\"; then");
            L($"  for f in {exeNames}; do");
            L($"    if [ -f \"$new/{plan.ExecutableSubdirectory}/$f\" ]; then chmod +x \"$new/{plan.ExecutableSubdirectory}/$f\"; fi");
            L("  done");
            L($"  for f in {coreSubdirExeNames}; do");
            L($"    if [ -f \"$new/{plan.ExecutableSubdirectory}/$f\" ]; then chmod +x \"$new/{plan.ExecutableSubdirectory}/$f\"; fi");
            L("  done");
            L("  if mv \"$dst\" \"$old\"; then");
            L("    if mv \"$new\" \"$dst\"; then");
            L("      replaced=1");
            L("      rm -rf \"$old\"");
            L("    else");
            L("      mv \"$old\" \"$dst\"");
            L("    fi");
            L("  fi");
            L("fi");
            L("rm -rf \"$new\"");
            L("if [ \"$replaced\" -ne 1 ]; then");
            L("  overwrite || ok=0");
            L("fi");
        }
        else
        {
            L("overwrite || ok=0");
        }
        L();
        L("# 恢复可执行位（zip 包不保存 Unix 权限）");
        L($"for f in {exeNames}; do");
        L("  if [ -f \"$bin/$f\" ]; then chmod +x \"$bin/$f\"; fi");
        L("done");
        L($"for f in {coreSubdirExeNames}; do");
        L("  if [ -f \"$bin/$f\" ]; then chmod +x \"$bin/$f\"; fi");
        L("done");
        L();
        L("if [ \"$ok\" -ne 1 ]; then");
        L($"  fail {ShellQuote(UpdateCopyFailedMessage)}");
        L("elif [ ! -f \"$exe\" ]; then");
        L($"  fail {ShellQuote(UpdateExecutableMissingMessage)}");
        L("fi");
        L();
        L("# 重新启动主程序");
        if (plan.BundleToOpen is { } bundle)
        {
            L($"app={ShellQuote(bundle)}");
            L("if ! open \"$app\" >/dev/null 2>&1; then");
            L("  if [ -f \"$exe\" ]; then (cd \"$bin\" && nohup \"$exe\" >/dev/null 2>&1 &); fi");
            L("fi");
        }
        else
        {
            L("if [ -f \"$exe\" ]; then (cd \"$bin\" && nohup \"$exe\" >/dev/null 2>&1 &); fi");
        }
        L();
        L("sleep 1");
        L("rm -rf \"$stage\"");
        return sb.ToString();
    }

    /// <param name="failureFilePath">复制失败时更新脚本写入说明的文件（见 <see cref="TakeUpdateFailure"/>）；为 null 时不写。</param>
    public void LaunchUpdaterScript(StagedClientUpdate staged, string targetAppDir, int currentPid, string? failureFilePath = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            LaunchShellUpdater(staged, targetAppDir, currentPid, failureFilePath);
            return;
        }

        var scriptPath = Path.Combine(staged.StagingRootDirectory, "updater.ps1");
        var scriptContent = BuildUpdaterPowerShellScript(
            staged.StagingRootDirectory,
            staged.ExtractedAppRoot,
            targetAppDir,
            currentPid,
            failureFilePath);

        // Windows PowerShell 5.1 requires UTF-8 BOM to decode non-ASCII paths (e.g. 桌面) properly.
        File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var psExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (!File.Exists(psExe))
        {
            psExe = "powershell.exe";
        }

        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);

        Process.Start(psi);
    }

    private static void LaunchShellUpdater(StagedClientUpdate staged, string targetAppDir, int currentPid, string? failureFilePath)
    {
        var script = BuildUpdaterShellScript(
            staged.StagingRootDirectory,
            staged.ExtractedAppRoot,
            targetAppDir,
            currentPid,
            HostOsInfo.Current,
            failureFilePath);
        var scriptPath = Path.Combine(staged.StagingRootDirectory, "updater.sh");
        AtomicFile.WriteAllText(scriptPath, script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var shell = File.Exists("/bin/sh") ? "/bin/sh" : "sh";
        var psi = new ProcessStartInfo
        {
            FileName = shell,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = staged.StagingRootDirectory
        };
        psi.ArgumentList.Add(scriptPath);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Tr("无法启动更新脚本。", "Can't start the update script."));
    }

    /// <summary>POSIX sh 单引号字面量：内部的 ' 写作 '\''。</summary>
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string CombineUnix(string left, string right) => left.EndsWith('/') ? left + right : left + "/" + right;

    private static string TrimTrailingSeparators(string path)
    {
        var p = path;
        while (p.Length > 1 && (p.EndsWith('/') || (OperatingSystem.IsWindows() && p.EndsWith('\\'))))
        {
            p = p[..^1];
        }
        return p;
    }

    internal static async Task DownloadWithOptionalMirrorAsync(
        string rawUrl,
        string destinationPath,
        string? mirrorPrefix,
        IProgress<double>? progress,
        CancellationToken ct)
        // 每次都先试加速前缀，失败时本次直连（见 MarketplaceService.WithMirrorAsync）
        => await DownloadWithOptionalMirrorAsync(Http, rawUrl, destinationPath, mirrorPrefix, progress, ct).ConfigureAwait(false);

    private static async Task DownloadWithOptionalMirrorAsync(
        HttpClient http,
        string rawUrl,
        string destinationPath,
        string? mirrorPrefix,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        await MarketplaceService.WithMirrorAsync(rawUrl, mirrorPrefix, async url =>
        {
            await DownloadFileAsync(http, new Uri(url), destinationPath, progress, null, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    /// <param name="onBytes">每写入一块后回报累计字节数（增量更新按字节汇总多个包的进度）。</param>
    internal static async Task DownloadFileAsync(
        HttpClient http,
        Uri uri,
        string destinationPath,
        IProgress<double>? progress,
        Action<long>? onBytes,
        CancellationToken ct)
    {
        using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = File.Create(destinationPath);

        var buffer = new byte[64 * 1024];
        long totalRead = 0;
        int lastPct = -1;
        while (true)
        {
            int read;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(ReadStallTimeout);
                try
                {
                    read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(Tr("下载连接长时间无响应。", "The download stalled with no data received."));
                }
            }
            if (read == 0) break;
            await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            totalRead += read;
            onBytes?.Invoke(totalRead);
            if (totalBytes > 0 && progress is not null)
            {
                int pct = (int)Math.Clamp(totalRead * 100L / totalBytes, 0, 100);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    progress.Report(pct);
                }
            }
        }
        progress?.Report(100);
    }

    public static string FormatMegabytes(long bytes) =>
        (bytes / 1024.0 / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB";

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
        [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
        [JsonPropertyName("assets")] public List<GitHubAssetDto>? Assets { get; set; }
    }

    private sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }
}
