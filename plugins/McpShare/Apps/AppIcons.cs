using System.Collections.Concurrent;
using EasyTierExt.Contracts.Models;

namespace McpShare.Apps;

/// <summary>
/// 各 AI 应用的图标（Assets/Apps/&lt;应用 id&gt;.png，64px 透明背景，嵌入程序集）。
/// 来源：lobe-icons（MIT）的 DeepSeek、Claude 菊花（Claude Code）、OpenAI 标志（Codex）、Antigravity、Gemini CLI、Cursor、Windsurf、OpenCode，
/// 单色图标加深色圆角底；VS Code 取自 vscode-icons（MIT）。
/// </summary>
internal static class AppIcons
{
    private static readonly ConcurrentDictionary<string, byte[]?> Cache = new(StringComparer.Ordinal);

    /// <summary>图标 PNG 字节；没有该应用的图标时为 null。</summary>
    public static byte[]? Png(string appId) => Cache.GetOrAdd(appId, id =>
    {
        using var s = typeof(AppIcons).Assembly.GetManifestResourceStream("McpShare.Apps." + id + ".png");
        if (s is null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    });

    /// <summary>资源 id（<c>ui.putAssets</c>）。</summary>
    public static string AssetId(string appId) => "app-" + appId;

    /// <summary>界面里的图片引用：已上传为资源时用 <c>asset:</c>，否则直接给 base64。</summary>
    public static string? Ref(string appId, bool uploaded) =>
        Png(appId) is not { } png ? null : uploaded ? UiAssetRef.Of(AssetId(appId)) : Convert.ToBase64String(png);
}
