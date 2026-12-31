using System.Reflection;
using JeekTools.Update;

namespace JeekPhoto.Core;

public static class AppVersion
{
    /// <summary>The git commit count the app was built from (stored as the assembly's major version; 0 for dev builds).</summary>
    public static int Major { get; } = UpdateVersion.ReadEntryAssemblyMajor();

    /// <summary>String form of <see cref="Major"/> for existing API and MCP consumers.</summary>
    public static string Current { get; } = Major.ToString();

    public static bool IsDev => UpdateVersion.IsDevVersion(Major);

    public static DateTimeOffset? BuildTime { get; } = UpdateVersion.ReadBuildTime(Assembly.GetEntryAssembly());

    public static string? BuildTimeText { get; } = UpdateVersion.FormatBuildTime(BuildTime);

    /// <summary>Human-friendly version string: "vN" for release builds, "dev (yyyy-MM-dd HH:mm:ss)" for dev builds.</summary>
    public static string DisplayText { get; } = UpdateVersion.FormatVersionDisplay(Major, BuildTime);

    /// <summary>Tray icon brand prefix: includes dev build timestamp only on dev builds.</summary>
    public static string TrayBrandText { get; } = FormatTrayBrandText("JeekPhoto");

    /// <summary>Formats a localized tray icon brand prefix, including dev build timestamp only on dev builds.</summary>
    public static string FormatTrayBrandText(string brandName) => IsDev && !string.IsNullOrEmpty(BuildTimeText)
        ? $"{brandName} (dev {BuildTimeText})"
        : brandName;
}
