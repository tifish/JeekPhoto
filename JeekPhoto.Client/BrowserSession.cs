using JeekPhoto.Client.Imaging;
using JeekPhoto.Client.Models;
using JeekTools;

namespace JeekPhoto.Client;

/// <summary>The browser's own settings, remembered between runs.</summary>
public sealed class BrowserSettings
{
    /// <summary>Wanted grid cell width; Ctrl+wheel changes it in every grid.</summary>
    public double CellSize { get; set; } = 180;

    /// <summary>The page shown at start: the last one chosen.</summary>
    public string LastTab { get; set; } = "Folders";

    /// <summary>Last selected synced phone device id in the PhonePhotos tab.</summary>
    public string LastPhoneDeviceId { get; set; } = "";

    /// <summary>Last selected synced phone category ("Photos" or "Screenshots").</summary>
    public string LastPhoneCategory { get; set; } = "Photos";

    /// <summary>Whether the viewer's top toolbar is visible (remembered across runs).</summary>
    public bool ViewerToolbarVisible { get; set; } = true;

    public List<string> SearchHistory { get; set; } = [];
}

/// <summary>
/// One browser over one source: its image loader, the items changed in this run and the
/// settings. Shared by every page and the viewer of a window.
/// </summary>
public sealed class BrowserSession : IDisposable
{
    public static readonly double[] CellSizes = [96, 128, 160, 200, 260, 340];

    private readonly string _settingsPath;

    public BrowserSession(IPhotoSource source, string settingsPath)
    {
        Source = source;
        _settingsPath = settingsPath;
        JsonSettingsFile.TryLoad(settingsPath, ClientJsonContext.Default.BrowserSettings, out BrowserSettings settings);
        Settings = settings;
        Images = new ImageLoader(source, source.IsLocal ? 6 : 8);
    }

    public IPhotoSource Source { get; }

    public ImageLoader Images { get; }

    public MediaUpdates Updates { get; } = new();

    public BrowserSettings Settings { get; }

    public void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            SharedDataFile.WriteAllTextAtomic(
                _settingsPath,
                JsonSettingsFile.Serialize(Settings, ClientJsonContext.Default.BrowserSettings));
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        Images.Dispose();
        Source.Dispose();
    }
}
