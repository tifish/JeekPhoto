namespace JeekPhoto.Core;

/// <summary>
/// Shared update repository constants and self-update payload preservation rules for JeekPhoto.
/// </summary>
public static class UpdateChannels
{
    public const string GitHubRepo = "tifish/JeekPhoto";
    public const string CnbRepo = "tifish-dev/JeekPhoto";
    public const string ReleaseTag = "latest";
    public const string DesktopManifestFile = "desktop-latest.json";
    public const string DesktopPackageFile = "JeekPhoto-desktop-win-x64.zip";
    public const string ViewerManifestFile = "viewer-latest.json";
    public const string ViewerPackageFile = "JeekPhotoViewer-win-x64.zip";
    public const string AndroidManifestFile = "android-latest.json";
    public const string AndroidPackageFile = "JeekPhoto-android.apk";

    private static readonly string[] PreservedDirectories =
    [
        "data/",
        "cache/",
        "models/",
        "logs/",
        "android/",
        "windows/",
    ];

    /// <summary>Preserves runtime user data, cache, models, logs, and deployed LAN packages during self-update.</summary>
    public static bool IsDesktopPayloadFile(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var prefix in PreservedDirectories)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }
}
