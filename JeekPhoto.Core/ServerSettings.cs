using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekTools;

namespace JeekPhoto.Core;

public sealed class ServerSettings
{
    /// <summary>Default subfolder name under PhotoRoot for synced phone photos.</summary>
    public const string DefaultPhonePhotosFolderName = "手机照片";

    /// <summary>Default subfolder name under PhotoRoot for synced phone screenshots.</summary>
    public const string DefaultPhoneScreenshotsFolderName = "手机截图";

    /// <summary>Photo library root; may be empty to run in phone-sync-only mode without syncing a root directory.</summary>
    public string PhotoRoot { get; set; } = @"D:\Photo";

    /// <summary>Whether phone directory sync is enabled on this desktop node (independent of PhotoRoot).</summary>
    public bool PhoneSyncEnabled { get; set; } = true;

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

    /// <summary>Per-device local sync directory overrides (each phone may specify its own Photos/Screenshots paths).</summary>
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
            return NormalizePhotoRoot(custom);
        return ResolveDefaultPhoneSyncDirectory(category);
    }

    /// <summary>
    /// Returns the explicit per-device override for a specific phone and category, or empty if unset.
    /// </summary>
    public string GetExplicitDevicePhoneSyncDirectory(string? deviceId, SyncCategory category)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return "";
        var perDevice = DeviceSyncFolders?.FirstOrDefault(d =>
            string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        if (perDevice is null)
            return "";
        var explicitPath = category switch
        {
            SyncCategory.Photos => perDevice.PhotosDirectory,
            SyncCategory.Screenshots => perDevice.ScreenshotsDirectory,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(explicitPath) ? "" : NormalizePhotoRoot(explicitPath);
    }

    /// <summary>
    /// Resolves the effective local directory for a specific phone and category:
    /// per-device override for that category first, falling back independently to the global/default rule.
    /// </summary>
    public string ResolvePhoneSyncDirectory(string? deviceId, SyncCategory category)
    {
        var explicitPath = GetExplicitDevicePhoneSyncDirectory(deviceId, category);
        if (explicitPath.Length > 0)
            return explicitPath;

        return ResolveGlobalPhoneSyncDirectory(category);
    }

    /// <summary>
    /// Updates per-device sync folder overrides for <paramref name="deviceId"/>.
    /// Empty values or paths equal to the current global/default directory clear that category's override.
    /// </summary>
    public void SetDevicePhoneSyncFolders(string deviceId, string? rawPhotosDirectory, string? rawScreenshotsDirectory)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("设备 ID 不能为空。", nameof(deviceId));

        var photos = NormalizePerDeviceSyncDirectory(SyncCategory.Photos, rawPhotosDirectory);
        var screenshots = NormalizePerDeviceSyncDirectory(SyncCategory.Screenshots, rawScreenshotsDirectory);

        DeviceSyncFolders ??= [];
        DeviceSyncFolders.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        if (photos.Length > 0 || screenshots.Length > 0)
        {
            DeviceSyncFolders.Add(new DeviceSyncConfig
            {
                DeviceId = deviceId,
                PhotosDirectory = photos,
                ScreenshotsDirectory = screenshots,
            });
        }
    }

    private string NormalizePerDeviceSyncDirectory(SyncCategory category, string? rawPath)
    {
        var trimmed = (rawPath ?? "").Trim();
        if (trimmed.Length == 0)
            return "";
        var normalized = NormalizePhotoRoot(trimmed);
        if (normalized.Length == 0)
            throw new ArgumentException("手机同步目录无效，请使用完整的绝对路径。", nameof(rawPath));
        var globalPath = ResolveGlobalPhoneSyncDirectory(category);
        if (globalPath.Length > 0 && string.Equals(normalized, globalPath, StringComparison.OrdinalIgnoreCase))
            return "";
        return normalized;
    }

    /// <summary>
    /// Returns all configured phone sync directories (global defaults + all per-device overrides),
    /// normalized and deduplicated case-insensitively.
    /// </summary>
    public IReadOnlyList<string> GetAllConfiguredPhoneSyncDirectories()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
        {
            var global = ResolveGlobalPhoneSyncDirectory(category);
            if (global.Length > 0)
                dirs.Add(global);
        }

        foreach (var cfg in DeviceSyncFolders ?? [])
        {
            var photos = NormalizePhotoRoot(cfg.PhotosDirectory);
            if (photos.Length > 0)
                dirs.Add(photos);
            var shots = NormalizePhotoRoot(cfg.ScreenshotsDirectory);
            if (shots.Length > 0)
                dirs.Add(shots);
        }

        return dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Returns normalized forward-slash relative directory prefixes (relative to <see cref="PhotoRoot"/>)
    /// for every configured phone sync directory that lies strictly inside <see cref="PhotoRoot"/>.
    /// Used to exclude phone directories from PhotoRoot indexing and desktop-to-desktop root sync.
    /// </summary>
    public IReadOnlyList<string> GetExcludedPhoneRelativeDirectories()
    {
        var root = NormalizePhotoRoot(PhotoRoot);
        if (root.Length == 0)
            return [];

        var rootPrefix = root + Path.DirectorySeparatorChar;
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in GetAllConfiguredPhoneSyncDirectories())
        {
            if (!dir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var rel = dir[rootPrefix.Length..].Replace('\\', '/').Trim('/');
            if (rel.Length > 0)
                excluded.Add(rel);
        }

        return excluded.OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Boundary-safe, case-insensitive check whether <paramref name="relativePath"/> equals or lies
    /// under any directory in <paramref name="excludedRelativeDirs"/> (never matches sibling prefixes
    /// such as "手机照片备份" when "手机照片" is excluded).
    /// </summary>
    public static bool IsRelativePathExcluded(string? relativePath, IReadOnlyList<string> excludedRelativeDirs)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || excludedRelativeDirs.Count == 0)
            return false;

        var norm = relativePath.Replace('\\', '/').Trim('/');
        if (norm.Length == 0)
            return false;

        for (var i = 0; i < excludedRelativeDirs.Count; i++)
        {
            var prefix = excludedRelativeDirs[i].Replace('\\', '/').Trim('/');
            if (prefix.Length == 0)
                continue;
            if (norm.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
            if (norm.Length > prefix.Length
                && norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && norm[prefix.Length] == '/')
                return true;
        }

        return false;
    }

    public static string NormalizePhoneSyncDirectory(string? photoRoot, SyncCategory category, string? rawPath)
    {
        var trimmed = (rawPath ?? "").Trim();
        if (trimmed.Length == 0)
            return "";
        var normalized = NormalizePhotoRoot(trimmed);
        if (normalized.Length == 0)
            throw new ArgumentException("手机同步目录无效，请使用完整的绝对路径。", nameof(rawPath));
        var defaultPath = category switch
        {
            SyncCategory.Photos => GetDefaultPhonePhotosDirectory(photoRoot),
            SyncCategory.Screenshots => GetDefaultPhoneScreenshotsDirectory(photoRoot),
            _ => "",
        };
        if (string.Equals(normalized, defaultPath, StringComparison.OrdinalIgnoreCase))
            return "";
        return normalized;
    }

    /// <summary>Returns an absolute library path or an empty string. Never resolve against the working directory.</summary>
    public static string NormalizePhotoRoot(string? photoRoot)
    {
        var path = photoRoot?.Trim();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
            return "";
        try
        {
            var full = Path.GetFullPath(path);
            // Validate the UNC server/share too, and exclude device paths (\\.\ and \\?\).
            var unc = full.StartsWith(@"\\", StringComparison.Ordinal);
            var components = unc ? full[2..] : full[Path.GetPathRoot(full)!.Length..];
            var names = components.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (unc && names.Length < 2)
                return "";
            foreach (var name in names)
                PhotoImporter.ValidateSegment(name, 255, "根目录", nameof(photoRoot));
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return "";
        }
    }

    private static string ResolveDefaultUnderRoot(string? photoRoot, string subfolder)
    {
        var root = NormalizePhotoRoot(photoRoot);
        return root.Length == 0 ? "" : Path.Combine(root, subfolder);
    }

    public static ServerSettings Load(AppPaths paths)
    {
        JsonSettingsFile.TryLoad(paths.SettingsFile, CoreJsonContext.Default.ServerSettings, out ServerSettings settings);
        settings.PhotoRoot ??= "";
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
