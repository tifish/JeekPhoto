using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Jeek.Avalonia.Localization;

namespace JeekPhoto.Client;

/// <summary>
/// Shared theme management for JeekPhoto and JeekPhotoViewer: Follow System / Light / Dark.
/// Persisted in roaming preferences and applied immediately across all windows via
/// <see cref="Application.RequestedThemeVariant"/>.
/// </summary>
public static class AppTheme
{
    public const string AutoCode = "";
    public const string LightCode = "light";
    public const string DarkCode = "dark";

    /// <summary>Persisted theme setting: "" (follow system), "light", or "dark".</summary>
    public static string SavedTheme { get; private set; } = AutoCode;

    public static event EventHandler? ThemeChanged;

    // Applies to controls and to FormattedText in both grids, even with an English UI.
    public static FontManagerOptions CreateFontOptions()
    {
        // Han (including extensions), radicals, Bopomofo, CJK punctuation and full-width forms.
        var chinese = UnicodeRange.Parse(
            "U+2E80-303F,U+3100-312F,U+31A0-31EF,U+3400-9FFF,U+F900-FAFF," +
            "U+FE10-FE1F,U+FE30-FE6F,U+FF01-FF60,U+FFE0-FFE6,U+20000-2FA1F,U+30000-33FFF");
        return new FontManagerOptions
        {
            FontFallbacks =
            [
                new FontFallback { FontFamily = new FontFamily("Microsoft YaHei UI"), UnicodeRange = chinese },
                new FontFallback { FontFamily = new FontFamily("Microsoft YaHei"), UnicodeRange = chinese },
            ],
        };
    }

    public static string NormalizeSavedTheme(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return AutoCode;
        var trimmed = value.Trim();
        if (trimmed.Equals("light", StringComparison.OrdinalIgnoreCase))
            return LightCode;
        if (trimmed.Equals("dark", StringComparison.OrdinalIgnoreCase))
            return DarkCode;
        return AutoCode;
    }

    public static ThemeVariant ResolveThemeVariant(string? savedTheme) => NormalizeSavedTheme(savedTheme) switch
    {
        LightCode => ThemeVariant.Light,
        DarkCode => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    public static int ThemeCodeToIndex(string? savedTheme) => NormalizeSavedTheme(savedTheme) switch
    {
        LightCode => 1,
        DarkCode => 2,
        _ => 0,
    };

    public static string ThemeIndexToCode(int index) => index switch
    {
        1 => LightCode,
        2 => DarkCode,
        _ => AutoCode,
    };

    public static IReadOnlyList<string> BuildThemeOptions() =>
    [
        Localizer.Get(LocKeys.Theme_Auto),
        Localizer.Get(LocKeys.Theme_Light),
        Localizer.Get(LocKeys.Theme_Dark),
    ];

    public static void ApplyTheme(string? savedTheme)
    {
        var normalized = NormalizeSavedTheme(savedTheme);
        var variant = ResolveThemeVariant(normalized);
        var changed = !string.Equals(SavedTheme, normalized, StringComparison.OrdinalIgnoreCase);
        SavedTheme = normalized;

        if (Application.Current is { } app && !Equals(app.RequestedThemeVariant, variant))
        {
            app.RequestedThemeVariant = variant;
            changed = true;
        }

        if (changed)
            ThemeChanged?.Invoke(null, EventArgs.Empty);
    }
}
