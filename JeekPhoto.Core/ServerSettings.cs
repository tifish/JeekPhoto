using JeekTools;

namespace JeekPhoto.Core;

public sealed class ServerSettings
{
    /// <summary>Photo library root; read-only for the server.</summary>
    public string PhotoRoot { get; set; } = @"D:\Photo";

    /// <summary>Empty means the Cache folder next to the executable.</summary>
    public string CacheDirectory { get; set; } = "";

    /// <summary>HTTPS port to listen on; 0 uses the build's default port.</summary>
    public int Port { get; set; }

    /// <summary>Public host name (DDNS) written into the pairing QR code.</summary>
    public string PublicHost { get; set; } = "";

    /// <summary>Public port mapped by the router; 0 means the same as the listening port.</summary>
    public int PublicPort { get; set; }

    /// <summary>Name shown on paired phones.</summary>
    public string ServerName { get; set; } = Environment.MachineName;

    /// <summary>Image generation workers while the user is away from the computer.</summary>
    public int MaxParallelism { get; set; } = 16;

    public static ServerSettings Load(AppPaths paths)
    {
        JsonSettingsFile.TryLoad(paths.SettingsFile, out ServerSettings settings);
        return settings;
    }

    public void Save(AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        SharedDataFile.WriteAllTextAtomic(paths.SettingsFile, JsonSettingsFile.Serialize(this));
    }

    public ServerSettings Clone() => JsonSettingsFile.Clone(this);
}
