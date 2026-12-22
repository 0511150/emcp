using EasyTierExt.Contracts.Update;

namespace EasyTierExt.HostCore.Update;

/// <summary>本机安装状态：install-manifest.json 记录的平台，以及逐个文件核对后仍相符的 runtime / core 指纹（不相符为 null）。</summary>
public sealed record LocalInstallState(string Rid, string? RuntimeFingerprint, string? CoreFingerprint)
{
    /// <summary>读取程序目录中的 install-manifest.json 并核对文件；没有清单（老安装）时返回 null，视为指纹未知。</summary>
    public static LocalInstallState? Read(string appBaseDirectory)
    {
        var manifest = InstallManifest.TryRead(appBaseDirectory);
        if (manifest is null) return null;
        return new LocalInstallState(
            manifest.Rid,
            InstallManifest.VerifyComponent(appBaseDirectory, manifest.Runtime),
            InstallManifest.VerifyComponent(appBaseDirectory, manifest.Core));
    }
}

public sealed record SelectedUpdatePart(UpdateComponent Component, UpdatePackageRef Package);

/// <summary>选包结果：<see cref="Incremental"/> 为 false 时下载完整包，<see cref="Reason"/> 说明原因（写入日志）。</summary>
public sealed record UpdatePartSelection(bool Incremental, IReadOnlyList<SelectedUpdatePart> Parts, string Reason)
{
    public long TotalBytes => Parts.Sum(p => p.Package.Size);

    public static UpdatePartSelection Full(string reason) => new(false, [], reason);

    /// <summary>如 "app + runtime"。</summary>
    public string Describe() => string.Join(" + ", Parts.Select(p => p.Component.ToString().ToLowerInvariant()));
}

/// <summary>按 update.json、目标版本、平台与本机指纹决定只下载哪些包；任何不满足的情况都退回完整包。</summary>
public static class IncrementalUpdatePlanner
{
    /// <summary>允许下载增量包的地址前缀：只认更新仓库与主仓库的 GitHub Release 附件。</summary>
    public static readonly string[] AllowedUrlPrefixes =
    [
        $"https://github.com/{UpdatePackages.UpdatesRepo}/releases/download/",
        $"https://github.com/{ClientUpdateService.DefaultRepo}/releases/download/"
    ];

    public static UpdatePartSelection Select(UpdateManifest? manifest, string targetVersion, string rid, LocalInstallState? local)
    {
        if (manifest is null) return UpdatePartSelection.Full("读不到 update.json");
        if (manifest.Schema != UpdatePackages.SchemaVersion) return UpdatePartSelection.Full($"update.json schema {manifest.Schema} 不支持");
        var target = targetVersion.Trim().TrimStart('v', 'V');
        if (!string.Equals(manifest.Version.Trim().TrimStart('v', 'V'), target, StringComparison.OrdinalIgnoreCase))
        {
            return UpdatePartSelection.Full($"update.json 版本 {manifest.Version} 与目标版本 {target} 不符");
        }
        if (!manifest.Rids.TryGetValue(rid, out var packages) || packages is null)
        {
            return UpdatePartSelection.Full($"update.json 没有 {rid} 的包");
        }
        foreach (var component in new[] { UpdateComponent.App, UpdateComponent.Runtime, UpdateComponent.Core })
        {
            if (Validate(packages.Get(component), component) is { } problem)
            {
                return UpdatePartSelection.Full($"{rid} 的 {component.ToString().ToLowerInvariant()} 包无效：{problem}");
            }
        }
        if (local is null) return UpdatePartSelection.Full("本机没有 install-manifest.json，指纹未知");
        if (!string.Equals(local.Rid, rid, StringComparison.OrdinalIgnoreCase))
        {
            return UpdatePartSelection.Full($"本机平台 {local.Rid} 与更新包平台 {rid} 不同");
        }

        var parts = new List<SelectedUpdatePart> { new(UpdateComponent.App, packages.App!) };
        if (!FingerprintEquals(local.RuntimeFingerprint, packages.Runtime!.Fingerprint))
        {
            parts.Add(new SelectedUpdatePart(UpdateComponent.Runtime, packages.Runtime));
        }
        if (!FingerprintEquals(local.CoreFingerprint, packages.Core!.Fingerprint))
        {
            parts.Add(new SelectedUpdatePart(UpdateComponent.Core, packages.Core));
        }
        return new UpdatePartSelection(true, parts, "增量");
    }

    private static bool FingerprintEquals(string? local, string? remote) =>
        !string.IsNullOrWhiteSpace(local) && string.Equals(local, remote, StringComparison.OrdinalIgnoreCase);

    private static string? Validate(UpdatePackageRef? p, UpdateComponent component)
    {
        if (p is null) return "缺少";
        if (!IsAllowedUrl(p.Url)) return $"地址不在更新仓库或主仓库：{p.Url}";
        if (p.Sha256.Length != 64 || !p.Sha256.All(Uri.IsHexDigit)) return "SHA256 格式不对";
        if (p.Size <= 0) return "大小无效";
        if (component != UpdateComponent.App && string.IsNullOrWhiteSpace(p.Fingerprint)) return "缺少指纹";
        return null;
    }

    public static bool IsAllowedUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        !url.Contains("..", StringComparison.Ordinal) &&
        AllowedUrlPrefixes.Any(prefix => url.StartsWith(prefix, StringComparison.Ordinal));
}
