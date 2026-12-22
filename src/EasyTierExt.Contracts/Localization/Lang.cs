using System.Globalization;

namespace EasyTierExt.Contracts.Localization;

/// <summary>
/// 界面语言（主程序 3.0.3 起）：简体中文或 English。界面文字在调用处成对书写：<c>Tr("中文", "English")</c>
/// （<c>using static EasyTierExt.Contracts.Localization.Lang;</c>），不另建词典。
/// 主程序启动时按设置调用 <see cref="Set"/>，并通过环境变量 <see cref="EnvVar"/> 把语言传给插件进程；
/// 插件进程读取该变量（没有时为中文，旧主程序启动的插件保持中文）。测试进程默认中文。
/// </summary>
public static class Lang
{
    /// <summary>主程序传给插件进程的语言（<c>zh</c> / <c>en</c>）。</summary>
    public const string EnvVar = "EASYTIER_LANG";

    public const string Zh = "zh";
    public const string En = "en";
    /// <summary>设置值：跟随系统（系统界面语言为中文时用中文，否则 English）。</summary>
    public const string Auto = "auto";

    private static volatile bool _english = string.Equals(Environment.GetEnvironmentVariable(EnvVar), En, StringComparison.OrdinalIgnoreCase);

    /// <summary>当前是否为 English。</summary>
    public static bool IsEnglish => _english;

    /// <summary>当前语言：<see cref="Zh"/> 或 <see cref="En"/>。</summary>
    public static string Current => _english ? En : Zh;

    /// <summary>设置当前语言（<see cref="Zh"/> / <see cref="En"/> / <see cref="Auto"/>，其他值按 <see cref="Auto"/>）。</summary>
    public static void Set(string? language) => _english = Resolve(language) == En;

    /// <summary>把设置值换成实际语言：<see cref="Auto"/> 或未知值按系统界面语言。</summary>
    public static string Resolve(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        Zh => Zh,
        En => En,
        _ => CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? Zh : En
    };

    /// <summary>按当前语言选择文字。</summary>
    public static string Tr(string zh, string en) => _english ? en : zh;

    /// <summary>English 时用 <paramref name="en"/>（为空时退回 <paramref name="zh"/>），用于插件清单等可选的英文字段。</summary>
    public static string Pick(string zh, string? en) => _english && !string.IsNullOrWhiteSpace(en) ? en : zh;

    /// <summary>插件分类、标签等约定词的英文；未知的原样返回。</summary>
    public static string Term(string zh)
    {
        if (!_english) return zh;
        return zh switch
        {
            "公用网络" => "Public network",
            "专用网络" => "Private network",
            "无需内网" or "无需网络" => "No network required",
            "扩展工具" => "Extensions",
            "效率工具" => "Productivity",
            "远程协作" => "Collaboration",
            "网络工具" => "Network tools",
            "全部分类" => "All categories",
            _ => zh
        };
    }
}
