using JeekPhoto.Core.Api;
using JeekTools;

namespace JeekPhoto.Core;

public sealed class ServerSettings
{
    /// <summary>Default subfolder name under PhotoRoot for synced phone photos.</summary>
    public const string DefaultPhonePhotosFolderName = "手机照片";

    /// <summary>Default subfolder name under PhotoRoot for synced phone screenshots.</summary>
    public const string DefaultPhoneScreenshotsFolderName = "手机截图";

    /// <summary>Photo library root; also serves as the default root for phone sync directories.</summary>
    public string PhotoRoot { get; set; } = @"D:\Photo";

    /// <summary>Empty means the Cache folder next to the executable.</summary>
    public string CacheDirectory { get; set; } = "";

    /// <summary>Whether the HTTPS network service port is enabled (defaults to true; can be manually turned off).</summary>
    public bool ServerEnabled { get; set; } = true;

    /// <summary>HTTPS port to listen on; 0 uses the build's default port.</summary>
    public int Port { get; set; }

    /// <summary>Optional manual LAN host/IP (comma-separated, optional :port); empty auto-detects LAN IPv4 addresses.</summary>
    public string LanHost { get; set; } = "";

    /// <summary>Public host name (DDNS) written into the pairing QR code.</summary>
    public string PublicHost { get; set; } = "";

    /// <summary>Public port mapped by the router; 0 means the same as the listening port.</summary>
    public int PublicPort { get; set; }

    /// <summary>Name shown on paired phones.</summary>
    public string ServerName { get; set; } = Environment.MachineName;

    /// <summary>Image generation workers while the user is away from the computer.</summary>
    public int MaxParallelism { get; set; } = 16;

    /// <summary>Custom local directory for synced phone photos; empty uses &lt;PhotoRoot&gt;\手机照片.</summary>
    public string PhonePhotosDirectory { get; set; } = "";

    /// <summary>Custom local directory for synced phone screenshots; empty uses &lt;PhotoRoot&gt;\手机截图.</summary>
    public string PhoneScreenshotsDirectory { get; set; } = "";

    /// <summary>Optional legacy/per-device local sync directory overrides.</summary>
    public List<DeviceSyncConfig> DeviceSyncFolders { get; set; } = [];

    /// <summary>UI language preference: "" (auto/system), "en", or "zh".</summary>
    public string Language { get; set; } = "";

    /// <summary>UI theme preference: "" (follow system), "light", or "dark".</summary>
    public string Theme { get; set; } = "";

    /// <summary>Automatic update check interval in hours (6 = every 6h, 24 = daily, 168 = weekly, 0 = never).</summary>
    public int UpdateCheckIntervalHours { get; set; } = DefaultUpdateCheckIntervalHours;

    /// <summary>When true, disable Tencent CNB mirror and check/download updates from GitHub only.</summary>
    public bool DisableUpdateMirror { get; set; }

    public const int DefaultUpdateCheckIntervalHours = 6;

    public static readonly int[] SupportedUpdateCheckIntervalsHours = [6, 24, 168, 0];

    public static string NormalizeLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var trimmed = value.Trim();
        if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return "";
        if (trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return "zh";
        if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return "en";
        return "";
    }

    public static string NormalizeTheme(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var trimmed = value.Trim();
        if (trimmed.Equals("light", StringComparison.OrdinalIgnoreCase))
            return "light";
        if (trimmed.Equals("dark", StringComparison.OrdinalIgnoreCase))
            return "dark";
        return "";
    }

    public static int NormalizeUpdateCheckIntervalHours(int hours) => hours switch
    {
        0 or 6 or 24 or 168 => hours,
        < 0 => 0,
        <= 12 => 6,
        <= 72 => 24,
        _ => 168,
    };

    public static int UpdateIntervalHoursToIndex(int hours) => NormalizeUpdateCheckIntervalHours(hours) switch
    {
        6 => 0,
        24 => 1,
        168 => 2,
        0 => 3,
        _ => 0,
    };

    public static int UpdateIntervalIndexToHours(int index) => index switch
    {
        0 => 6,
        1 => 24,
        2 => 168,
        3 => 0,
        _ => DefaultUpdateCheckIntervalHours,
    };

    public static string GetDefaultPhonePhotosDirectory(string? photoRoot) =>
        ResolveDefaultUnderRoot(photoRoot, DefaultPhonePhotosFolderName);

    public static string GetDefaultPhoneScreenshotsDirectory(string? photoRoot) =>
        ResolveDefaultUnderRoot(photoRoot, DefaultPhoneScreenshotsFolderName);

    public static (string PhotosDirectory, string ScreenshotsDirectory) GetDefaultPhoneSyncFolders(string? photoRoot) =>
        (GetDefaultPhonePhotosDirectory(photoRoot), GetDefaultPhoneScreenshotsDirectory(photoRoot));

    public string ResolveDefaultPhoneSyncDirectory(SyncCategory category) => category switch
    {
        SyncCategory.Photos => GetDefaultPhonePhotosDirectory(PhotoRoot),
        SyncCategory.Screenshots => GetDefaultPhoneScreenshotsDirectory(PhotoRoot),
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, null),
    };

    public string ResolveGlobalPhoneSyncDirectory(SyncCategory category)
    {
        var custom = category switch
        {
            SyncCategory.Photos => PhonePhotosDirectory,
            SyncCategory.Screenshots => PhoneScreenshotsDirectory,
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, null),
        };
        if (!string.IsNullOrWhiteSpace(custom))
            return NormalizeFullPath(custom);
        return ResolveDefaultPhoneSyncDirectory(category);
    }

    public static string NormalizePhoneSyncDirectory(string? photoRoot, SyncCategory category, string? rawPath)
    {
        var trimmed = (rawPath ?? "").Trim();
        if (trimmed.Length == 0)
            return "";
        var normalized = NormalizeFullPath(trimmed);
        var defaultPath = category switch
        {
            SyncCategory.Photos => GetDefaultPhonePhotosDirectory(photoRoot),
            SyncCategory.Screenshots => GetDefaultPhoneScreenshotsDirectory(photoRoot),
            _ => "",
        };
        if (defaultPath.Length > 0 && string.Equals(normalized, NormalizeFullPath(defaultPath), StringComparison.OrdinalIgnoreCase))
            return "";
        return normalized;
    }

    private static string ResolveDefaultUnderRoot(string? photoRoot, string subfolder)
    {
        var trimmed = (photoRoot ?? "").Trim();
        if (trimmed.Length == 0)
            return "";
        try
        {
            return Path.Combine(NormalizeFullPath(trimmed), subfolder);
        }
        catch
        {
            return Path.Combine(trimmed, subfolder);
        }
    }

    private static string NormalizeFullPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim();
        }
    }

    public static ServerSettings Load(AppPaths paths)
    {
        JsonSettingsFile.TryLoad(paths.SettingsFile, CoreJsonContext.Default.ServerSettings, out ServerSettings settings);
        settings.PhonePhotosDirectory ??= "";
        settings.PhoneScreenshotsDirectory ??= "";
        settings.DeviceSyncFolders ??= [];
        settings.Language = NormalizeLanguage(settings.Language);
        settings.Theme = NormalizeTheme(settings.Theme);
        settings.UpdateCheckIntervalHours = NormalizeUpdateCheckIntervalHours(settings.UpdateCheckIntervalHours);
        return settings;
    }

    public void Save(AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        SharedDataFile.WriteAllTextAtomic(
            paths.SettingsFile,
            JsonSettingsFile.Serialize(this, CoreJsonContext.Default.ServerSettings));
    }

    public ServerSettings Clone() => JsonSettingsFile.Clone(this, CoreJsonContext.Default.ServerSettings);
}

public sealed class DeviceSyncConfig
{
    public string DeviceId { get; set; } = "";

    /// <summary>PC local directory synced with the phone's Photos (DCIM/Camera) folder.</summary>
    public string PhotosDirectory { get; set; } = "";

    /// <summary>PC local directory synced with the phone's Screenshots folder.</summary>
    public string ScreenshotsDirectory { get; set; } = "";
}
