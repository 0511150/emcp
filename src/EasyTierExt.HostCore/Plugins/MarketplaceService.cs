using EasyTierExt.HostCore.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Plugins;

public sealed class InstalledPluginInfo
{
    public required PluginManifest Manifest { get; init; }
    public required string DirectoryPath { get; init; }
    public bool Enabled { get; set; }
    public bool Running { get; set; }

    /// <summary>
    /// 清单声明的平台能否在当前平台运行（不支持时界面应禁止启用，PluginManager 拒绝启动）。
    /// 规则见 <see cref="PluginPlatforms.ResolvePackageRid"/>：win-arm64 上只声明 win-x64 的插件也可用（x64 仿真）。
    /// </summary>
    public bool IsPlatformSupported => PluginPlatforms.SupportsCurrent(Manifest.Platforms);
}

public sealed class SourcedRegistryPlugin
{
    public required RegistryPluginEntry Entry { get; init; }
    public required string SourceId { get; init; }
    public required string SourceName { get; init; }
    public required string SourceUrl { get; init; }
    public bool IsOfficial { get; init; }
}

public sealed class MarketplaceService
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _baseDirectory;
    private readonly string _pluginsRoot;
    private readonly string _rid;
    private readonly HttpClient _http;

    /// <param name="appBaseDirectory">程序目录（解析相对的本地插件源路径）。</param>
    /// <param name="userDataDirectory">数据目录，插件安装在其下的 plugins；缺省为程序目录。</param>
    /// <param name="rid">安装插件时使用的平台标识，缺省为当前平台（测试时可指定其他平台）。</param>
    public MarketplaceService(string appBaseDirectory, string? userDataDirectory = null, string? rid = null)
    {
        _baseDirectory = appBaseDirectory;
        _pluginsRoot = Path.Combine(userDataDirectory ?? appBaseDirectory, "plugins");
        _rid = string.IsNullOrWhiteSpace(rid) ? PlatformInfo.Rid : rid.Trim();
        _http = Http;
        Directory.CreateDirectory(_pluginsRoot);
    }

    public MarketplaceService(string appBaseDirectory, string? userDataDirectory, string? rid, HttpMessageHandler httpHandler)
        : this(appBaseDirectory, userDataDirectory, rid)
    {
        _http = new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(10) };
    }

    public string PluginsRoot => _pluginsRoot;

    /// <summary>安装插件时选择插件包、校验清单平台与入口文件名所用的平台标识。</summary>
    public string Rid => _rid;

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
        return client;
    }

    /// <summary>经加速前缀的请求遇到临时错误时，重试前等待的时长（测试可调短）。</summary>
    public static TimeSpan MirrorRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>HTTP 文件流单块读取停滞超时（测试可调短）。</summary>
    public static TimeSpan DownloadStallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 带 GitHub 加速前缀的请求：每次都先经加速前缀，临时错误（超时、网络、5xx）重试一次，仍失败则<b>本次</b>直连；
    /// 下一次请求照样先试加速前缀（不会因为某次失败就不再使用）。失败与改为直连写入主程序日志。
    /// 地址不是 GitHub 或没有设置前缀时直接请求。
    /// </summary>
    public static async Task<T> WithMirrorAsync<T>(string rawUrl, string? mirrorPrefix, Func<string, Task<T>> request, CancellationToken ct = default)
    {
        var mirrored = ApplyGithubMirror(rawUrl, mirrorPrefix);
        if (!string.Equals(mirrored, rawUrl, StringComparison.Ordinal))
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    return await request(mirrored).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    ClientLog.Write($"加速请求失败（第 {attempt} 次）：{mirrored}：{ex.GetType().Name} {ex.Message}");
                    if (attempt == 2 || !IsTransient(ex)) break;
                    await Task.Delay(MirrorRetryDelay, ct).ConfigureAwait(false);
                }
            }
            ClientLog.Write($"本次改为直连：{rawUrl}");
        }
        return await request(rawUrl).ConfigureAwait(false);
    }

    /// <summary>值得再试一次的错误：超时、连接失败、服务器 5xx / 429。404、内容不符等不重试。</summary>
    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException h => h.StatusCode is null || (int)h.StatusCode >= 500 || h.StatusCode == System.Net.HttpStatusCode.TooManyRequests,
        TaskCanceledException or TimeoutException or IOException => true,
        _ => false
    };

    /// <summary>读取插件源：GitHub 上的地址先经加速前缀，失败时本次直连（见 <see cref="WithMirrorAsync{T}"/>）。</summary>
    public Task<RegistryIndex> FetchRegistryAsync(string source, string? mirrorPrefix, CancellationToken ct = default) =>
        WithMirrorAsync(source, mirrorPrefix, url => FetchRegistryAsync(url, ct), ct);

    public static string ApplyGithubMirror(string url, string? mirrorPrefix)
    {
        if (string.IsNullOrWhiteSpace(mirrorPrefix) || string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return url;
        }

        var host = uri.Host;
        bool isGithub =
            host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase);

        if (!isGithub)
        {
            return url;
        }

        var prefix = mirrorPrefix.Trim().TrimEnd('/');
        if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        return $"{prefix}/{url}";
    }

    /// <summary>
    /// 插件源条目是否提供当前平台可用的插件包（schema v3 packages；win-arm64 可回退到 win-x64 包）。
    /// </summary>
    public static bool SupportsCurrentPlatform(RegistryPluginEntry entry) =>
        entry.ResolvePackage(PlatformInfo.Rid) is not null;

    /// <summary>“该插件暂不支持当前平台”的统一提示。</summary>
    public static string UnsupportedPlatformMessage(string rid) => Tr($"该插件暂不支持当前平台（{rid}）。", $"This plugin doesn't support this platform ({rid}) yet.");

    /// <summary>win-arm64 上安装 win-x64 包（以 x64 仿真运行）时的统一提示。</summary>
    public static string EmulatedPackageMessage(string rid, string packageRid) =>
        Tr($"该插件没有 {rid} 版，将安装 {packageRid} 版并以 x64 仿真运行。", $"This plugin has no {rid} build. The {packageRid} build will be installed and run under x64 emulation.");

    public static bool IsUpdateAvailable(string? installedVersion, string? remoteVersion)
    {
        if (!TryParseComparableVersion(installedVersion, out var installed) ||
            !TryParseComparableVersion(remoteVersion, out var remote))
        {
            return false;
        }
        return CompareComparableVersions(remote, installed) > 0;
    }

    private readonly record struct ComparableSemVer(Version Core, string? PreRelease);

    private static bool TryParseComparableVersion(string? raw, out ComparableSemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var plusIdx = cleaned.IndexOf('+');
        if (plusIdx >= 0)
        {
            cleaned = cleaned[..plusIdx];
        }

        var dashIdx = cleaned.IndexOf('-');
        string corePart;
        string? preRelease = null;
        if (dashIdx >= 0)
        {
            corePart = cleaned[..dashIdx];
            var rawPre = cleaned[(dashIdx + 1)..];
            if (!string.IsNullOrWhiteSpace(rawPre))
            {
                preRelease = rawPre;
            }
        }
        else
        {
            corePart = cleaned;
        }

        var parts = corePart.Split('.', StringSplitOptions.None);
        if (parts.Length is < 1 or > 4)
        {
            return false;
        }

        int[] nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]))
            {
                return false;
            }
        }

        version = new ComparableSemVer(new Version(nums[0], nums[1], nums[2], nums[3]), preRelease);
        return true;
    }

    private static int CompareComparableVersions(ComparableSemVer a, ComparableSemVer b)
    {
        var coreCmp = a.Core.CompareTo(b.Core);
        if (coreCmp != 0)
        {
            return coreCmp;
        }

        if (a.PreRelease is null && b.PreRelease is null) return 0;
        if (a.PreRelease is null) return 1;
        if (b.PreRelease is null) return -1;

        var partsA = a.PreRelease.Split('.');
        var partsB = b.PreRelease.Split('.');
        int count = Math.Min(partsA.Length, partsB.Length);
        for (int i = 0; i < count; i++)
        {
            bool numA = long.TryParse(partsA[i], NumberStyles.None, CultureInfo.InvariantCulture, out var valA);
            bool numB = long.TryParse(partsB[i], NumberStyles.None, CultureInfo.InvariantCulture, out var valB);
            int cmp;
            if (numA && numB)
            {
                cmp = valA.CompareTo(valB);
            }
            else if (numA != numB)
            {
                cmp = numA ? -1 : 1;
            }
            else
            {
                cmp = StringComparer.OrdinalIgnoreCase.Compare(partsA[i], partsB[i]);
            }
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return partsA.Length.CompareTo(partsB.Length);
    }

    public List<InstalledPluginInfo> ScanInstalledPlugins(IReadOnlyDictionary<string, bool> savedStates)
    {
        if (Interlocked.Exchange(ref _trashCleaned, 1) == 0) CleanTrash();
        var byId = new Dictionary<string, InstalledPluginInfo>(StringComparer.OrdinalIgnoreCase);
        ScanDirectory(_pluginsRoot, savedStates, byId);
        return [.. byId.Values];
    }

    private static void ScanDirectory(
        string root,
        IReadOnlyDictionary<string, bool> savedStates,
        Dictionary<string, InstalledPluginInfo> target)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var dir in Directory.GetDirectories(root))
        {
            if (Path.GetFileName(dir).StartsWith('.'))
            {
                continue;
            }
            var manifestPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath), JsonOptions);
                if (manifest is null)
                {
                    continue;
                }

                var (ok, _) = MenuNamingValidator.Validate(manifest);
                if (!ok || !IsSafePluginId(manifest.Id))
                {
                    continue;
                }

                var enabled = savedStates.TryGetValue(manifest.Id, out var state) && state;
                target[manifest.Id] = new InstalledPluginInfo
                {
                    Manifest = manifest,
                    DirectoryPath = dir,
                    Enabled = enabled
                };
            }
            catch
            {
            }
        }
    }

    public async Task<RegistryIndex> FetchRegistryAsync(string source, CancellationToken ct = default)
    {
        string json;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            using var indexCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            indexCts.CancelAfter(TimeSpan.FromSeconds(15));
            json = await _http.GetStringAsync(uri, indexCts.Token).ConfigureAwait(false);
        }
        else
        {
            var localPath = Path.IsPathRooted(source) ? source : Path.Combine(_baseDirectory, source);
            if (!File.Exists(localPath))
            {
                return new RegistryIndex();
            }
            json = await File.ReadAllTextAsync(localPath, ct).ConfigureAwait(false);
        }

        return JsonSerializer.Deserialize<RegistryIndex>(json, JsonOptions) ?? new RegistryIndex();
    }

    public async Task<List<SourcedRegistryPlugin>> FetchOfficialStoreAsync(
        MarketplaceSourceConfig officialSource,
        string? mirrorPrefix = null,
        CancellationToken ct = default)
    {
        RegistryIndex? index = null;
        string effectiveSourceUrl = officialSource.Url;
        officialSource.LastLoadFailed = false;

        bool isPlaceholder = string.IsNullOrWhiteSpace(officialSource.Url) ||
                             officialSource.Url.Contains("github-owner", StringComparison.OrdinalIgnoreCase);

        if (!isPlaceholder)
        {
            try
            {
                index = await FetchRegistryAsync(officialSource.Url, mirrorPrefix, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                officialSource.LastLoadFailed = true;
                index = null;
            }
        }
        else
        {
            officialSource.LastLoadFailed = true;
        }

        index ??= new RegistryIndex();
        officialSource.CachedPluginCount = index.Plugins.Count;
        return index.Plugins.Select(p => new SourcedRegistryPlugin
        {
            Entry = p,
            SourceId = officialSource.Id,
            SourceName = string.IsNullOrWhiteSpace(officialSource.Name) ? "官方插件商店" : officialSource.Name,
            SourceUrl = effectiveSourceUrl,
            IsOfficial = true
        }).ToList();
    }

    public async Task<List<SourcedRegistryPlugin>> FetchThirdPartyStoresAsync(
        IEnumerable<MarketplaceSourceConfig> sources,
        string? mirrorPrefix = null,
        CancellationToken ct = default)
    {
        var enabledThirdParty = sources.Where(s => !s.IsOfficial && s.Enabled && !string.IsNullOrWhiteSpace(s.Url)).ToList();
        if (enabledThirdParty.Count == 0)
        {
            return [];
        }

        var tasks = enabledThirdParty.Select(async src =>
        {
            try
            {
                var idx = await FetchRegistryAsync(src.Url, mirrorPrefix, ct).ConfigureAwait(false);
                src.CachedPluginCount = idx.Plugins.Count;
                src.LastLoadFailed = false;
                return idx.Plugins.Select(p => new SourcedRegistryPlugin
                {
                    Entry = p,
                    SourceId = src.Id,
                    SourceName = string.IsNullOrWhiteSpace(src.Name) ? src.Url : src.Name,
                    SourceUrl = src.Url,
                    IsOfficial = false
                }).ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 界面据此提示哪个插件源没加载出来，而不是只显示空列表
                src.LastLoadFailed = true;
                return new List<SourcedRegistryPlugin>();
            }
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.SelectMany(x => x).ToList();
    }

    public static Uri ResolveDownloadUri(string downloadUrl, string registrySourceUrl)
    {
        if (Uri.TryCreate(downloadUrl, UriKind.Absolute, out var absUri) &&
            (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps))
        {
            return absUri;
        }

        if (Uri.TryCreate(registrySourceUrl, UriKind.Absolute, out var regUri) &&
            (regUri.Scheme == Uri.UriSchemeHttp || regUri.Scheme == Uri.UriSchemeHttps))
        {
            return new Uri(regUri, downloadUrl);
        }

        throw new InvalidOperationException(Tr($"无法解析插件下载地址: {downloadUrl}", $"Can't parse the plugin download URL: {downloadUrl}"));
    }

    public Task<PluginManifest> InstallFromRegistryAsync(
        RegistryPluginEntry entry,
        string registrySource,
        CancellationToken ct = default)
        => InstallFromRegistryAsync(entry, registrySource, null, null, ct);

    public async Task<PluginManifest> InstallFromRegistryAsync(
        RegistryPluginEntry entry,
        string registrySource,
        string? githubMirrorPrefix,
        IProgress<double>? progress,
        CancellationToken ct = default,
        Func<PluginManifest, Task>? beforeReplace = null)
    {
        var (manifest, hashError) = await TryInstallFromRegistryAsync(entry, registrySource, githubMirrorPrefix, progress, ct, beforeReplace).ConfigureAwait(false);
        return manifest ?? throw new InvalidDataException(hashError);
    }

    /// <summary>
    /// 下载、校验并安装插件包。SHA256 与登记的不一致时不安装，返回 (null, 错误信息)；其余错误照常抛出。
    /// </summary>
    private async Task<(PluginManifest? Manifest, string? HashError)> TryInstallFromRegistryAsync(
        RegistryPluginEntry entry,
        string registrySource,
        string? githubMirrorPrefix,
        IProgress<double>? progress,
        CancellationToken ct,
        Func<PluginManifest, Task>? beforeReplace)
    {
        // 插件源 schema v3 按平台给出插件包（没有 packages 的条目不能安装）。
        // win-arm64 没有专用包时取 win-x64 包（x64 仿真运行），规则见 PluginPlatforms.ResolvePackageRid
        var package = entry.ResolvePackage(_rid)
            ?? throw new PlatformNotSupportedException(UnsupportedPlatformMessage(_rid));
        EnsureHostVersion(entry.Name, entry.MinHostVersion);
        var tempZip = Path.Combine(Path.GetTempPath(), $"et_plugin_{Guid.NewGuid():N}.zip");
        try
        {
            if ((Uri.TryCreate(package.DownloadUrl, UriKind.Absolute, out var absUri) &&
                 (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps)) ||
                (Uri.TryCreate(registrySource, UriKind.Absolute, out var regUri) &&
                 (regUri.Scheme == Uri.UriSchemeHttp || regUri.Scheme == Uri.UriSchemeHttps)))
            {
                var resolved = ResolveDownloadUri(package.DownloadUrl, registrySource);
                try
                {
                    await DownloadWithOptionalMirrorAsync(
                        resolved.ToString(),
                        tempZip,
                        githubMirrorPrefix,
                        progress,
                        ct,
                        package.SizeBytes,
                        package.Sha256).ConfigureAwait(false);
                }
                catch (InvalidDataException ex) when (!string.IsNullOrWhiteSpace(package.Sha256))
                {
                    return (null, ex.Message);
                }
            }
            else
            {
                var regPath = Path.IsPathRooted(registrySource) ? registrySource : Path.Combine(_baseDirectory, registrySource);
                var regDir = Path.GetDirectoryName(regPath) ?? _baseDirectory;
                var zipSource = Path.IsPathRooted(package.DownloadUrl)
                    ? package.DownloadUrl
                    : Path.Combine(regDir, package.DownloadUrl);
                if (!File.Exists(zipSource))
                {
                    throw new FileNotFoundException(Tr($"找不到插件包: {zipSource}", $"Plugin package not found: {zipSource}"));
                }
                File.Copy(zipSource, tempZip, overwrite: true);
                progress?.Report(100);

                if (!string.IsNullOrWhiteSpace(package.Sha256))
                {
                    var actualHash = ComputeSha256(tempZip);
                    if (!string.Equals(actualHash, package.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return (null, Tr($"SHA256 校验失败: 期望 {package.Sha256}, 实际 {actualHash}", $"SHA256 check failed: expected {package.Sha256}, got {actualHash}"));
                    }
                }
            }

            return (await InstallFromLocalZipAsync(tempZip, beforeReplace, ct, expectedPluginId: entry.Id).ConfigureAwait(false), null);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { }
            }
        }
    }

    /// <summary>
    /// 从插件源安装。插件包的 SHA256 与 <paramref name="entry"/> 登记的不一致时，重新读取该插件源，
    /// 若同一插件的条目已换成别的包（插件源在本次读取之后重新发布过，例如官方源定时重建），用新条目重试一次；
    /// 新条目给出的仍是原来的包、插件源读取失败或已没有该插件时，抛出原来的校验错误。
    /// 返回安装的清单与重试时使用的新条目（没有重试时为 null，调用方可据此刷新缓存的插件源列表）。
    /// </summary>
    public async Task<(PluginManifest Manifest, RegistryPluginEntry? RefreshedEntry)> InstallFromRegistryWithRefreshAsync(
        RegistryPluginEntry entry,
        string registrySource,
        string? githubMirrorPrefix,
        IProgress<double>? progress,
        CancellationToken ct = default,
        Func<PluginManifest, Task>? beforeReplace = null)
    {
        var (manifest, hashError) = await TryInstallFromRegistryAsync(entry, registrySource, githubMirrorPrefix, progress, ct, beforeReplace).ConfigureAwait(false);
        if (manifest is not null)
        {
            return (manifest, null);
        }

        var fresh = await TryFetchChangedEntryAsync(entry, registrySource, githubMirrorPrefix, ct).ConfigureAwait(false);
        if (fresh is null)
        {
            throw new InvalidDataException(hashError);
        }
        progress?.Report(0);
        return (await InstallFromRegistryAsync(fresh, registrySource, githubMirrorPrefix, progress, ct, beforeReplace).ConfigureAwait(false), fresh);
    }

    /// <summary>重新读取插件源；同一插件在当前平台上的包与 <paramref name="stale"/> 不同时返回新条目，否则返回 null。</summary>
    private async Task<RegistryPluginEntry?> TryFetchChangedEntryAsync(
        RegistryPluginEntry stale,
        string registrySource,
        string? githubMirrorPrefix,
        CancellationToken ct)
    {
        RegistryIndex index;
        try
        {
            index = await FetchRegistryAsync(registrySource, githubMirrorPrefix, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        var fresh = (index.Plugins ?? []).FirstOrDefault(p => p is not null && string.Equals(p.Id, stale.Id, StringComparison.OrdinalIgnoreCase));
        var stalePackage = stale.ResolvePackage(_rid);
        var freshPackage = fresh?.ResolvePackage(_rid);
        if (fresh is null || freshPackage is null || stalePackage is null)
        {
            return null;
        }
        static string Norm(string? s) => (s ?? string.Empty).Trim();
        bool samePackage =
            string.Equals(Norm(freshPackage.Sha256), Norm(stalePackage.Sha256), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Norm(freshPackage.DownloadUrl), Norm(stalePackage.DownloadUrl), StringComparison.Ordinal);
        return samePackage ? null : fresh;
    }

    public PluginManifest InstallFromLocalZip(string zipPath) =>
        InstallFromLocalZipAsync(zipPath).GetAwaiter().GetResult();

    /// <summary>
    /// 校验并安装插件包。<paramref name="beforeReplace"/> 在校验通过、即将替换插件目录前调用（通常是停止正在运行的旧版本），
    /// 这样下载与校验期间插件照常运行。旧目录先整体移走再放入新文件，失败时恢复旧版本，不会留下只删了一半的目录。
    /// </summary>
    public async Task<PluginManifest> InstallFromLocalZipAsync(
        string zipPath,
        Func<PluginManifest, Task>? beforeReplace = null,
        CancellationToken ct = default,
        string? expectedPluginId = null)
    {
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException(Tr("找不到指定的插件压缩包。", "The selected plugin package can't be found."), zipPath);
        }

        var stagingDir = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stagingDir);
            ZipFile.ExtractToDirectory(zipPath, stagingDir);

            // Support zip with root folder or flat files
            var rootDir = stagingDir;
            if (!File.Exists(Path.Combine(rootDir, "manifest.json")))
            {
                var subDirs = Directory.GetDirectories(stagingDir);
                if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "manifest.json")))
                {
                    rootDir = subDirs[0];
                }
                else
                {
                    throw new InvalidDataException(Tr("插件包内缺少 manifest.json。", "The plugin package has no manifest.json."));
                }
            }

            var manifestJson = File.ReadAllText(Path.Combine(rootDir, "manifest.json"));
            var manifest = JsonSerializer.Deserialize<PluginManifest>(manifestJson, JsonOptions)
                ?? throw new InvalidDataException(Tr("manifest.json 解析失败。", "Can't parse manifest.json."));

            var (ok, error) = MenuNamingValidator.Validate(manifest);
            if (!ok)
            {
                throw new InvalidDataException(Tr($"插件清单校验失败: {error}", $"Plugin manifest check failed: {error}"));
            }

            EnsureSafePluginId(manifest.Id);

            if (!string.IsNullOrWhiteSpace(expectedPluginId) &&
                !string.Equals(manifest.Id, expectedPluginId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Tr(
                    $"插件包内的 ID（{manifest.Id}）与插件源条目（{expectedPluginId}）不一致。",
                    $"Plugin package ID ({manifest.Id}) doesn't match registry entry ({expectedPluginId})."));
            }

            if (!PluginPlatforms.Supports(manifest.Platforms, _rid))
            {
                var declared = PluginPlatforms.DescribeDeclared(manifest.Platforms);
                throw new PlatformNotSupportedException(Tr($"“{manifest.Name}”暂不支持当前平台（{_rid}），插件声明支持：{declared}。", $"\"{manifest.Name}\" doesn't support this platform ({_rid}) yet. Supported: {declared}."));
            }

            EnsureHostVersion(manifest.Name, manifest.MinHostVersion);

            // entry 是文件名，可写 X.exe：非 Windows 平台对应包内的 X
            var entryFileName = PluginEntryResolver.ResolveRelativePath(manifest.Entry, _rid);
            var entryPath = PluginEntryResolver.ResolveFullPath(rootDir, manifest.Entry, _rid);
            if (!File.Exists(entryPath))
            {
                throw new InvalidDataException(Tr($"插件包内缺少入口程序: {entryFileName}", $"The plugin package is missing its entry program: {entryFileName}"));
            }

            if (beforeReplace is not null)
            {
                await beforeReplace(manifest).ConfigureAwait(false);
            }

            var targetDir = Path.Combine(_pluginsRoot, manifest.Id);
            await ReplacePluginDirectoryAsync(rootDir, targetDir, ct).ConfigureAwait(false);

            // zip 不保存 Unix 权限：给入口程序补上可执行位（Windows 上无操作）
            PlatformInfo.EnsureExecutable(Path.Combine(targetDir, entryFileName));

            return manifest;
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>主程序版本是否满足插件声明的 min_host_version；无法解析的版本号视为满足。</summary>
    public static bool IsHostVersionSatisfied(string? minHostVersion, string hostVersion)
    {
        if (!TryParseComparableVersion(minHostVersion, out var min) ||
            !TryParseComparableVersion(hostVersion, out var host))
        {
            return true;
        }
        return host.Core >= min.Core;
    }

    private static void EnsureHostVersion(string pluginName, string? minHostVersion)
    {
        var host = Update.ClientUpdateService.GetCurrentVersion();
        if (!IsHostVersionSatisfied(minHostVersion, host))
        {
            throw new InvalidOperationException(Tr($"“{pluginName}”需要主程序 {minHostVersion} 或更高版本（当前 {host}），请先更新主程序。", $"\"{pluginName}\" needs app version {minHostVersion} or later (current: {host}). Update the app first."));
        }
    }

    /// <summary>插件 ID 用作 plugins 下的目录名：不能为空、. 或 ..，也不能含路径分隔符或控制字符（防止安装 / 卸载到插件目录之外）。</summary>
    public static bool IsSafePluginId(string? pluginId) =>
        !string.IsNullOrWhiteSpace(pluginId) &&
        pluginId is not ("." or "..") &&
        !pluginId.Any(c => c is '/' or '\\' or ':' || char.IsControl(c));

    private static void EnsureSafePluginId(string pluginId)
    {
        if (!IsSafePluginId(pluginId))
        {
            throw new InvalidDataException(Tr($"插件清单校验失败: manifest.id 不能包含路径字符：{pluginId}", $"Plugin manifest check failed: manifest.id must not contain path characters: {pluginId}"));
        }
    }

    public void UninstallPlugin(string pluginId) => UninstallPluginAsync(pluginId).GetAwaiter().GetResult();

    public async Task UninstallPluginAsync(string pluginId, CancellationToken ct = default)
    {
        EnsureSafePluginId(pluginId);
        var targetDir = Path.Combine(_pluginsRoot, pluginId);
        if (Directory.Exists(targetDir))
        {
            // 先整体移到回收目录（文件被占用时重试），再尽量删除；删不掉的留到下次启动清理
            var trash = await MoveToTrashAsync(targetDir, ct).ConfigureAwait(false);
            TryDelete(trash);
        }
    }

    /// <summary>被替换 / 卸载的插件目录先移到这里（扫描插件时跳过），删不掉时下次启动再清理。</summary>
    private string TrashRoot => Path.Combine(_pluginsRoot, ".trash");

    /// <summary>同卷解压暂存目录（扫描插件时跳过），替换插件时可直接原子移入目标目录。</summary>
    private string StagingRoot => Path.Combine(_pluginsRoot, ".staging");

    /// <summary>文件被占用（进程刚退出、杀毒软件扫描等）时重试的总时长。</summary>
    public static TimeSpan FileBusyRetry { get; set; } = TimeSpan.FromSeconds(5);

    private static string FileBusyMessage => Tr("插件文件被占用（插件可能仍在退出，或正被杀毒软件扫描），请稍后重试。", "Plugin files are in use (the plugin may still be exiting, or antivirus is scanning them). Try again in a moment.");

    /// <summary>用 <paramref name="sourceDir"/> 替换插件目录：旧目录整体移走后优先同卷移入，跨卷失败时回退复制，失败时恢复旧目录。</summary>
    private async Task ReplacePluginDirectoryAsync(string sourceDir, string targetDir, CancellationToken ct)
    {
        string? backup = Directory.Exists(targetDir) ? await MoveToTrashAsync(targetDir, ct).ConfigureAwait(false) : null;
        try
        {
            try
            {
                Directory.Move(sourceDir, targetDir);
            }
            catch (IOException)
            {
                TryDelete(targetDir);
                CopyDirectory(sourceDir, targetDir);
            }
        }
        catch
        {
            TryDelete(targetDir);
            if (backup is not null)
            {
                try { Directory.Move(backup, targetDir); } catch { }
            }
            throw;
        }
        if (backup is not null) TryDelete(backup);
    }

    private async Task<string> MoveToTrashAsync(string dir, CancellationToken ct)
    {
        Directory.CreateDirectory(TrashRoot);
        var dest = Path.Combine(TrashRoot, $"{Path.GetFileName(dir)}-{Guid.NewGuid():N}");
        var deadline = DateTime.UtcNow + FileBusyRetry;
        while (true)
        {
            try
            {
                Directory.Move(dir, dest);
                return dest;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline) throw new IOException(FileBusyMessage, ex);
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    private int _trashCleaned;

    /// <summary>清理上次没删掉的旧插件目录及残留暂存目录。</summary>
    private void CleanTrash()
    {
        if (Directory.Exists(TrashRoot))
        {
            foreach (var dir in Directory.GetDirectories(TrashRoot)) TryDelete(dir);
        }
        if (Directory.Exists(StagingRoot))
        {
            foreach (var dir in Directory.GetDirectories(StagingRoot)) TryDelete(dir);
        }
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexStringLower(hash);
    }

    private async Task DownloadWithOptionalMirrorAsync(
        string rawUrl,
        string destinationPath,
        string? mirrorPrefix,
        IProgress<double>? progress,
        CancellationToken ct,
        long expectedSizeBytes = 0,
        string? expectedSha256 = null)
    {
        // 无校验值只直连：不经镜像下载未登记 SHA256 的包；有校验值时连同校验放进 WithMirrorAsync，脏镜像可立即回退直连
        var effectiveMirror = string.IsNullOrWhiteSpace(expectedSha256) ? null : mirrorPrefix;
        await WithMirrorAsync(rawUrl, effectiveMirror, async url =>
        {
            await DownloadFileAsync(new Uri(url), destinationPath, progress, ct, expectedSizeBytes).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                var actualHash = ComputeSha256(destinationPath);
                if (!string.Equals(actualHash, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(Tr(
                        $"SHA256 校验失败: 期望 {expectedSha256}, 实际 {actualHash}",
                        $"SHA256 check failed: expected {expectedSha256}, got {actualHash}"));
                }
            }
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(
        Uri uri,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken ct,
        long expectedSizeBytes = 0)
    {
        using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        // 服务器未返回 Content-Length 时用插件源登记的 size_bytes 估算进度
        var totalBytes = resp.Content.Headers.ContentLength ?? (expectedSizeBytes > 0 ? expectedSizeBytes : -1L);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = File.Create(destinationPath);

        var buffer = new byte[64 * 1024];
        long totalRead = 0;
        int lastPct = -1;
        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(DownloadStallTimeout);
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(Tr("下载超时：数据接收停滞。", "Download timed out: data stream stalled."));
            }
            if (read == 0) break;
            await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            totalRead += read;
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

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }
    }
}
