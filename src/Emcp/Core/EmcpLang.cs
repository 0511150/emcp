using System.Globalization;

namespace Emcp.Core;

/// <summary>
/// Clean bilingual localization helper for emcp (English / Simplified Chinese).
/// Avoids mixed-language strings by selecting one consistent UI language from
/// --lang, EMCP_LANG, LANG/LC_ALL, or CurrentUICulture.
/// </summary>
public static class EmcpLang
{
    private static bool? _overrideZh;

    public static bool IsZh
    {
        get
        {
            if (_overrideZh is { } v) return v;
            var env = Environment.GetEnvironmentVariable("EMCP_LANG")
                ?? Environment.GetEnvironmentVariable("LC_ALL")
                ?? Environment.GetEnvironmentVariable("LANG");
            if (!string.IsNullOrWhiteSpace(env))
                return env.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void SetLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) { _overrideZh = null; return; }
        _overrideZh = lang.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string en, string zh) => IsZh ? zh : en;
}
