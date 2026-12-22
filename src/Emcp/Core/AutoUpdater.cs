using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Emcp.Core;

public sealed record UpdateInfo(string CurrentVersion, string LatestVersion, string DownloadUrl, string ReleaseUrl);

/// <summary>
/// Checks GitHub Releases for newer emcp Linux binaries and performs atomic self-update.
/// </summary>
public static class AutoUpdater
{
    public const string Repo = "0511150/emcp";
    private const string LatestApiUrl = $"https://api.github.com/repos/{Repo}/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("emcp", Program.AppVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string CurrentAssetName =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "emcp-linux-arm64"
            : "emcp-linux-x64";

    public static bool IsNewer(string latestTag, string currentVersion)
    {
        if (!TryParseVersion(latestTag, out var latest)) return false;
        if (!TryParseVersion(currentVersion, out var current)) return false;
        return latest > current;
    }

    private static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = raw.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        return Version.TryParse(clean, out version!);
    }

    public static async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(LatestApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag) || !IsNewer(tag, Program.AppVersion))
                return null;

            var htmlUrl = root.TryGetProperty("html_url", out var hu) ? hu.GetString() ?? $"https://github.com/{Repo}/releases/latest" : $"https://github.com/{Repo}/releases/latest";
            var assetName = CurrentAssetName;
            string? downloadUrl = null;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.Equals(name, assetName, StringComparison.Ordinal))
                    {
                        downloadUrl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        break;
                    }
                }
            }

            downloadUrl ??= $"https://github.com/{Repo}/releases/download/{tag}/{assetName}";
            return new UpdateInfo(Program.AppVersion, tag.TrimStart('v', 'V'), downloadUrl, htmlUrl);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<(bool Ok, string Message)> ApplyUpdateAsync(UpdateInfo info, CancellationToken ct = default)
    {
        var targetPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(targetPath) || Path.GetFileNameWithoutExtension(targetPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (false, EmcpLang.T(
                $"Update v{info.LatestVersion} available ({info.ReleaseUrl}), but running via dotnet host — please reinstall with install.sh.",
                $"发现新版本 v{info.LatestVersion}（{info.ReleaseUrl}），当前为源码运行模式，请使用 install.sh 更新。"));
        }

        var dir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(dir))
            return (false, EmcpLang.T("Cannot determine executable directory.", "无法确定程序所在目录。"));

        var tmpPath = Path.Combine(dir, $".emcp.update.{Guid.NewGuid():N}");
        try
        {
            using var resp = await Http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(tmpPath))
            {
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }

            if (new FileInfo(tmpPath).Length < 1024 * 100)
                throw new InvalidDataException("Downloaded binary looks incomplete.");

            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(tmpPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            // Atomic replace on Linux (safe even while current binary is running)
            File.Move(tmpPath, targetPath, overwrite: true);
            return (true, EmcpLang.T(
                $"Updated to v{info.LatestVersion}. Restart emcp to use the new version.",
                $"已更新至 v{info.LatestVersion}，重新启动 emcp 即可生效。"));
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return (false, EmcpLang.T($"Update failed: {ex.Message}", $"更新失败：{ex.Message}"));
        }
    }
}
