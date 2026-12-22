using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Update;
using EasyTierExt.HostCore.Diagnostics;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;

namespace EasyTierExt.HostCore.Update;

/// <summary>
/// 增量更新：读更新仓库同名标签 Release 的 update.json，按本机 install-manifest.json 的指纹只下载 app 包与变化了的 runtime / core 包，
/// 逐个校验 SHA256 后叠加解压成与完整包结构一致的暂存目录（只含下载的组件），交给原有更新脚本。
/// 只从 GitHub（更新仓库 / 主仓库）下载，可用用户设置的加速前缀；任何一步失败都返回 null，由调用方退回完整包。
/// </summary>
public sealed partial class ClientUpdateService
{
    /// <summary>拉取 update.json 单次请求超时。</summary>
    public static TimeSpan ManifestRequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public static string UpdatesReleaseApiUrl(string tag) =>
        $"https://api.github.com/repos/{UpdatePackages.UpdatesRepo}/releases/tags/{Uri.EscapeDataString(tag)}";

    /// <summary>试做增量更新；不可行或失败时写日志并返回 null（取消除外，照常抛出）。</summary>
    private async Task<StagedClientUpdate?> TryStageIncrementalAsync(
        ClientUpdateCheckResult check,
        string? githubMirrorPrefix,
        IProgress<double>? progress,
        string targetAppDir,
        string rid,
        CancellationToken ct)
    {
        string? stagingRoot = null;
        try
        {
            UpdateManifest? manifest = null;
            try
            {
                manifest = await FetchUpdateManifestAsync(check.TagName, githubMirrorPrefix, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                ClientLog.Write($"增量更新：读取 update.json 失败，改用完整包：{ex.GetType().Name} {ex.Message}");
                return null;
            }

            var local = await Task.Run(() => LocalInstallState.Read(targetAppDir), ct).ConfigureAwait(false);
            var selection = IncrementalUpdatePlanner.Select(manifest, check.LatestVersion, rid, local);
            if (!selection.Incremental)
            {
                ClientLog.Write($"增量更新：{selection.Reason}，改用完整包");
                return null;
            }

            stagingRoot = Path.Combine(Path.GetTempPath(), $"et_client_update_{Guid.NewGuid():N}");
            var partsDir = Path.Combine(stagingRoot, "parts");
            Directory.CreateDirectory(partsDir);

            long total = Math.Max(1, selection.TotalBytes);
            long[] partBytes = new long[selection.Parts.Count];
            int lastPct = -1;
            object progressLock = new();
            void Report()
            {
                long sum = 0;
                for (int i = 0; i < partBytes.Length; i++)
                {
                    sum += Volatile.Read(ref partBytes[i]);
                }
                int pct = (int)Math.Clamp(sum * 100L / total, 0, 100);
                lock (progressLock)
                {
                    if (pct <= lastPct) return;
                    lastPct = pct;
                    progress?.Report(pct);
                }
            }

            var downloadedArray = new DownloadedUpdatePart[selection.Parts.Count];
            await Task.WhenAll(selection.Parts.Select(async (part, idx) =>
            {
                var name = Path.GetFileName(new Uri(part.Package.Url).AbsolutePath);
                var path = Path.Combine(partsDir, $"{part.Component.ToString().ToLowerInvariant()}-{name}");
                await DownloadVerifiedAsync(part.Package.Url, path, part.Package.Sha256, githubMirrorPrefix,
                    bytes =>
                    {
                        Volatile.Write(ref partBytes[idx], Math.Min(bytes, part.Package.Size));
                        Report();
                    }, ct).ConfigureAwait(false);
                Volatile.Write(ref partBytes[idx], part.Package.Size);
                Report();
                downloadedArray[idx] = new DownloadedUpdatePart(part.Component, path, part.Package.Sha256);
            })).ConfigureAwait(false);
            var downloaded = downloadedArray.ToList();

            // macOS 整体替换 .app：没下载的组件从当前安装复制进暂存目录，保证新 .app 完整
            string? fillFrom = HostOsInfo.Current == HostOs.MacOS ? targetAppDir : null;
            var staged = ComposeFromParts(downloaded, stagingRoot, check.LatestVersion, rid, fillFrom);
            return new StagedClientUpdate
            {
                StagingRootDirectory = staged.StagingRootDirectory,
                ExtractedAppRoot = staged.ExtractedAppRoot,
                TargetVersion = staged.TargetVersion,
                Incremental = true,
                DownloadedBytes = selection.TotalBytes,
                Summary = $"增量（{selection.Describe()}，{FormatMegabytes(selection.TotalBytes)}）"
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ClientLog.Write($"增量更新失败，改用完整包：{ex.GetType().Name} {ex.Message}");
            TryDeleteDirectory(stagingRoot);
            return null;
        }
        catch
        {
            TryDeleteDirectory(stagingRoot);
            throw;
        }
    }

    /// <summary>
    /// 读取更新仓库标签 <paramref name="tag"/> 的 update.json：先经 GitHub API（直连）拿到附件地址与 SHA256，
    /// 再下载附件（有 SHA256 时可走加速前缀并校验，没有时只直连）。
    /// </summary>
    public async Task<UpdateManifest> FetchUpdateManifestAsync(string tag, string? githubMirrorPrefix, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tag)) throw new InvalidDataException("没有版本标签。");

        string json;
        using (var apiCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            apiCts.CancelAfter(ManifestRequestTimeout);
            json = await _http.GetStringAsync(UpdatesReleaseApiUrl(tag.Trim()), apiCts.Token).ConfigureAwait(false);
        }
        var release = JsonSerializer.Deserialize<GitHubReleaseDto>(json, JsonOptions)
            ?? throw new InvalidDataException("更新仓库的 Release 响应为空。");
        var asset = (release.Assets ?? []).FirstOrDefault(a =>
                        string.Equals(a.Name, UpdatePackages.UpdateManifestFileName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"更新仓库 {tag} 没有 {UpdatePackages.UpdateManifestFileName}。");
        var url = asset.BrowserDownloadUrl ?? string.Empty;
        if (!IncrementalUpdatePlanner.IsAllowedUrl(url))
        {
            throw new InvalidDataException($"update.json 地址不在更新仓库：{url}");
        }
        string? sha = asset.Digest is { } d && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? d["sha256:".Length..].Trim()
            : null;

        var text = await MarketplaceService.WithMirrorAsync(url, sha is null ? null : githubMirrorPrefix, async u =>
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(ManifestRequestTimeout);
            byte[] bytes;
            try
            {
                bytes = await _http.GetByteArrayAsync(u, reqCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"请求 update.json 超时：{u}");
            }
            if (sha is not null)
            {
                var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                if (!string.Equals(actual, sha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"update.json SHA256 不符：期望 {sha}，实际 {actual}");
                }
            }
            return Encoding.UTF8.GetString(bytes);
        }, ct).ConfigureAwait(false);
        return UpdateManifest.Parse(text);
    }

    /// <summary>下载并校验 SHA256；经加速前缀下载的内容不符时自动改为直连再试一次。</summary>
    private async Task DownloadVerifiedAsync(string url, string destination, string sha256, string? mirrorPrefix, Action<long> onBytes, CancellationToken ct)
    {
        await MarketplaceService.WithMirrorAsync(url, mirrorPrefix, async u =>
        {
            await DownloadFileAsync(_http, new Uri(u), destination, null, onBytes, ct).ConfigureAwait(false);
            var actual = MarketplaceService.ComputeSha256(destination);
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{Path.GetFileName(destination)} SHA256 校验失败：期望 {sha256}，实际 {actual}");
            }
            return true;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 校验各包 SHA256 后依次解压到 <c>&lt;暂存目录&gt;/extracted</c>（包内路径与完整包一致，叠加后即完整包的结构，只是缺少没下载的组件），
    /// 定位程序根目录（app 包里有主程序）。<paramref name="fillFromAppBaseDir"/> 不为 null 时（macOS 整体替换 .app），
    /// 按该目录 install-manifest.json 的文件清单把没下载的 runtime / core 文件复制进暂存目录。
    /// </summary>
    public static StagedClientUpdate ComposeFromParts(
        IReadOnlyList<DownloadedUpdatePart> parts,
        string stagingRoot,
        string targetVersion,
        string rid,
        string? fillFromAppBaseDir = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (!parts.Any(p => p.Component == UpdateComponent.App))
        {
            throw new InvalidDataException("增量更新缺少 app 包。");
        }
        foreach (var p in parts)
        {
            var actual = MarketplaceService.ComputeSha256(p.ArchivePath);
            if (!string.Equals(actual, p.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{Path.GetFileName(p.ArchivePath)} SHA256 校验失败：期望 {p.Sha256}，实际 {actual}");
            }
        }

        var extractDir = Path.Combine(stagingRoot, "extracted");
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
        Directory.CreateDirectory(extractDir);
        foreach (var p in parts)
        {
            ExtractArchive(p.ArchivePath, extractDir, overwriteFiles: true);
        }

        var appRoot = LocateAppRoot(extractDir, rid);
        var stagedBase = IsAppBundlePath(appRoot) ? Path.Combine(appRoot, "Contents", "MacOS") : appRoot;

        // 每个包只能含本组件的文件，防止 runtime / core 包覆盖主程序（或反过来）
        var depsPath = UpdatePackages.FindDepsJson(stagedBase)
            ?? throw new InvalidDataException("app 包中缺少 *.deps.json。");
        var runtimeFiles = UpdatePackages.ReadRuntimeFiles(depsPath);
        var downloadedComponents = parts.Select(p => p.Component).ToHashSet();
        foreach (var rel in UpdatePackages.EnumerateRelativeFiles(stagedBase))
        {
            var component = UpdatePackages.Classify(rel, runtimeFiles);
            if (!downloadedComponents.Contains(component))
            {
                throw new InvalidDataException($"增量包中出现了未下载组件（{component}）的文件：{rel}");
            }
        }

        if (fillFromAppBaseDir is not null)
        {
            FillMissingComponents(stagedBase, fillFromAppBaseDir, downloadedComponents);
        }

        EnsurePackageExecutables(appRoot, rid);
        return new StagedClientUpdate
        {
            StagingRootDirectory = stagingRoot,
            ExtractedAppRoot = appRoot,
            TargetVersion = targetVersion,
            Incremental = true
        };
    }

    private static void FillMissingComponents(string stagedBase, string installBase, HashSet<UpdateComponent> downloaded)
    {
        var local = InstallManifest.TryRead(installBase)
            ?? throw new InvalidDataException("本机没有 install-manifest.json，无法补齐未下载的组件。");
        foreach (var (component, files) in new[] { (UpdateComponent.Runtime, local.Runtime), (UpdateComponent.Core, local.Core) })
        {
            if (downloaded.Contains(component)) continue;
            foreach (var f in files.Files)
            {
                var rel = UpdatePackages.NormalizeRelativePath(f.Path);
                var srcPath = Path.Combine(installBase, rel);
                var dest = Path.Combine(stagedBase, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using (var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = File.Create(dest))
                {
                    src.CopyTo(dst);
                }
                if (!OperatingSystem.IsWindows())
                {
                    try { File.SetUnixFileMode(dest, File.GetUnixFileMode(srcPath)); } catch { }
                }
            }
        }
    }

    private static void TryDeleteDirectory(string? dir)
    {
        if (dir is null) return;
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }
}

/// <summary>已下载的增量包：组件、本地路径与期望 SHA256。</summary>
public sealed record DownloadedUpdatePart(UpdateComponent Component, string ArchivePath, string Sha256);
