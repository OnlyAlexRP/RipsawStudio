global using static RipsawStudio.Loc;

using System.Globalization;

namespace RipsawStudio;

/// <summary>
/// Interface language. Texts are written in English in the code and looked up here by that
/// English text, so a string with no translation simply stays in English.
/// </summary>
internal static partial class Loc
{
    /// <summary>Codes in the order of each <see cref="Table"/> row, after English.</summary>
    private static readonly string[] Translated = { "fr", "es", "de", "ru", "zh-Hans", "zh-Hant", "ja" };

    public static readonly (string Code, string Name)[] Languages =
    {
        ("en", "English"), ("fr", "Français"), ("es", "Español"), ("de", "Deutsch"), ("ru", "Русский"),
        ("zh-Hans", "简体中文"), ("zh-Hant", "繁體中文"), ("ja", "日本語"),
    };

    public const string Auto = "auto";

    public static string Current { get; private set; } = "en";
    private static int _column = -1;

    /// <summary>"auto" follows Windows' display language, and anything not translated falls back to English.</summary>
    public static void Apply(string? setting)
    {
        string code = string.IsNullOrEmpty(setting) || setting == Auto
            ? FromWindows(CultureInfo.CurrentUICulture)
            : setting;
        _column = Array.IndexOf(Translated, code);
        Current = _column < 0 ? "en" : code;
    }

    /// <summary>
    /// Windows' language as one of our codes. Chinese is told apart by script: Traditional for
    /// Taiwan, Hong Kong and Macao (or a culture that names Hant), Simplified everywhere else.
    /// </summary>
    private static string FromWindows(CultureInfo culture)
    {
        if (culture.TwoLetterISOLanguageName != "zh") return culture.TwoLetterISOLanguageName;
        string name = culture.Name;
        if (name.Contains("Hans", StringComparison.OrdinalIgnoreCase)) return "zh-Hans";
        if (name.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-MO", StringComparison.OrdinalIgnoreCase)) return "zh-Hant";
        return "zh-Hans";
    }

    /// <summary>
    /// The interface font the current language needs, or null for Latin and Cyrillic. Segoe UI
    /// has no Chinese or Japanese, and Windows' stand-in draws Chinese with Japanese glyph shapes.
    /// </summary>
    public static string? FontFace => Current switch
    {
        "zh-Hans" => "Microsoft YaHei UI",
        "zh-Hant" => "Microsoft JhengHei UI",
        "ja" => "Yu Gothic UI",
        _ => null,
    };

    public static string Tr(string english) =>
        _column >= 0 && Table.TryGetValue(english, out var row) ? row[_column] : english;

    public static string Tr(string english, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Tr(english), args);
}
