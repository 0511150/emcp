using System.Globalization;

namespace Emcp.Core;

/// <summary>
/// Clean bilingual localization helper for emcp (English / Simplified Chinese).
/// Works reliably even with InvariantGlobalization=true (no libicu required on Linux)
/// by inspecting EMCP_LANG, LC_ALL, LC_MESSAGES, LANG, and LANGUAGE environment variables.
/// </summary>
public static class EmcpLang
{
    private static bool? _overrideZh;

    public static bool HasExplicitOverride => _overrideZh.HasValue;

    public static bool IsZh
    {
        get
        {
            if (_overrideZh is { } v) return v;
            return ResolveIsZh(Environment.GetEnvironmentVariable, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        }
    }

    internal static bool ResolveIsZh(Func<string, string?> getEnv, string uiCultureTwoLetter)
    {
        foreach (var key in new[] { "EMCP_LANG", "LC_ALL", "LC_MESSAGES", "LANG", "LANGUAGE" })
        {
            var raw = getEnv(key);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            // LANGUAGE may be a colon-separated list like "zh_CN:zh:en_US"
            var first = raw.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(first)) continue;
            if (first.Equals("C", StringComparison.OrdinalIgnoreCase)
                || first.StartsWith("C.", StringComparison.OrdinalIgnoreCase)
                || first.Equals("POSIX", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return first.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }
        return !string.IsNullOrWhiteSpace(uiCultureTwoLetter)
            && uiCultureTwoLetter.Equals("zh", StringComparison.OrdinalIgnoreCase);
    }

    public static void SetLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang))
        {
            _overrideZh = null;
        }
        else
        {
            _overrideZh = lang.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }
        EasyTierExt.Contracts.Localization.Lang.Set(IsZh ? EasyTierExt.Contracts.Localization.Lang.Zh : EasyTierExt.Contracts.Localization.Lang.En);
    }

    public static string T(string en, string zh) => IsZh ? zh : en;
}
