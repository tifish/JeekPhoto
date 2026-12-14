using JeekTools;

namespace JeekPhoto.Core;

public sealed class ServerSettings
{
    /// <summary>Photo library root; read-only for the server.</summary>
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

    /// <summary>Default local root directory for phone photo sync (optional fallback per device).</summary>
    public string SyncDirectory { get; set; } = "";

    /// <summary>Per-device local sync directories configured on this PC.</summary>
    public List<DeviceSyncConfig> DeviceSyncFolders { get; set; } = [];

    /// <summary>
    /// Default target folder inside the photo library for organizing synced phone photos from desktop.
    /// Empty means not configured yet; "." means the photo library root (archived as Year/MMDD);
    /// otherwise a relative folder path inside the photo library.
    /// </summary>
    public string DefaultOrganizeDirectory { get; set; } = "";

    public static ServerSettings Load(AppPaths paths)
    {
        JsonSettingsFile.TryLoad(paths.SettingsFile, CoreJsonContext.Default.ServerSettings, out ServerSettings settings);
        settings.DeviceSyncFolders ??= [];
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
