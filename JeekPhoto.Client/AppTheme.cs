using Avalonia;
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
