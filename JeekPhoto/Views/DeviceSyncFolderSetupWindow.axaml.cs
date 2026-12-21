using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Core;
using JeekPhoto.Core.Security;
using JeekPhoto.Services;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Views;

/// <summary>
/// Shown right after a LAN 2-digit pairing request is authorized, letting the user confirm or customize
/// the Photos and Screenshots sync folders (defaulting to &lt;PhotoRoot&gt;\手机照片 and &lt;PhotoRoot&gt;\手机截图).
/// </summary>
public partial class DeviceSyncFolderSetupWindow : Window
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DeviceSyncFolderSetupWindow));
    private readonly AppHost? _host;

    public DeviceSyncFolderSetupWindow()
    {
        InitializeComponent();
    }

    public DeviceSyncFolderSetupWindow(AppHost host, PairedDevice device) : this()
    {
        _host = host;
        DeviceId = device.Id;
        DeviceName = device.Name;

        SubtitleText.Text = Localizer.Get(LocKeys.FolderSetup_Subtitle, device.Name);

        var (defaultPhotos, defaultScreenshots) = LanPairingService.GetDefaultSyncFolders(host.Server.Settings.PhotoRoot);
        var existing = host.Server.Settings.DeviceSyncFolders?
            .FirstOrDefault(c => string.Equals(c.DeviceId, device.Id, StringComparison.Ordinal));
        var globalPhotos = host.Server.Settings.ResolveGlobalPhoneSyncDirectory(Core.Api.SyncCategory.Photos);
        var globalScreenshots = host.Server.Settings.ResolveGlobalPhoneSyncDirectory(Core.Api.SyncCategory.Screenshots);

        PhotosDirectoryBox.Text = !string.IsNullOrWhiteSpace(existing?.PhotosDirectory)
            ? existing.PhotosDirectory
            : !string.IsNullOrWhiteSpace(globalPhotos)
                ? globalPhotos
                : defaultPhotos;
        ScreenshotsDirectoryBox.Text = !string.IsNullOrWhiteSpace(existing?.ScreenshotsDirectory)
            ? existing.ScreenshotsDirectory
            : !string.IsNullOrWhiteSpace(globalScreenshots)
                ? globalScreenshots
                : defaultScreenshots;
    }

    public string DeviceId { get; } = "";

    public string DeviceName { get; } = "";

    public string PhotosDirectory
    {
        get => (PhotosDirectoryBox.Text ?? "").Trim();
        set => PhotosDirectoryBox.Text = value;
    }

    public string ScreenshotsDirectory
    {
        get => (ScreenshotsDirectoryBox.Text ?? "").Trim();
        set => ScreenshotsDirectoryBox.Text = value;
    }

    public bool Saved { get; private set; }

    public string? LastError { get; private set; }

    public async Task<bool> SaveAsync()
    {
        if (_host is null)
            return false;

        ErrorText.IsVisible = false;
        LastError = null;

        var photosDir = PhotosDirectory;
        var screenshotsDir = ScreenshotsDirectory;
        if (photosDir.Length == 0 && screenshotsDir.Length == 0)
        {
            ShowError(Localizer.Get(LocKeys.FolderSetup_EmptyError));
            return false;
        }

        if (photosDir.Length > 0 && !TryEnsureDirectory(photosDir, out var photosError))
        {
            ShowError(Localizer.Get(LocKeys.FolderSetup_PhotosInvalid, photosError));
            return false;
        }

        if (screenshotsDir.Length > 0 && !TryEnsureDirectory(screenshotsDir, out var screenshotsError))
        {
            ShowError(Localizer.Get(LocKeys.FolderSetup_ScreenshotsInvalid, screenshotsError));
            return false;
        }

        SaveButton.IsEnabled = false;
        try
        {
            var settings = _host.Server.Settings.Clone();
            settings.PhonePhotosDirectory = ServerSettings.NormalizePhoneSyncDirectory(
                settings.PhotoRoot, Core.Api.SyncCategory.Photos, photosDir);
            settings.PhoneScreenshotsDirectory = ServerSettings.NormalizePhoneSyncDirectory(
                settings.PhotoRoot, Core.Api.SyncCategory.Screenshots, screenshotsDir);
            settings.DeviceSyncFolders ??= [];
            settings.DeviceSyncFolders.RemoveAll(c => string.Equals(c.DeviceId, DeviceId, StringComparison.Ordinal));

            _host.Server.Devices.SetSyncEnabled(DeviceId, true);
            await Task.Run(() => _host.ApplySettingsAsync(settings));
            Saved = true;
            Close();
            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to save device sync folders for {DeviceId}");
            ShowError(Localizer.Get(LocKeys.Sync_SaveFailed, ex.Message));
            return false;
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    public void Skip() => Close();

    private void ShowError(string message)
    {
        LastError = message;
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void OnResetDefaultClicked(object? sender, RoutedEventArgs e)
    {
        var (defaultPhotos, defaultScreenshots) = LanPairingService.GetDefaultSyncFolders(_host?.Server.Settings.PhotoRoot);
        PhotosDirectoryBox.Text = defaultPhotos;
        ScreenshotsDirectoryBox.Text = defaultScreenshots;
        ErrorText.IsVisible = false;
        LastError = null;
    }

    private async void OnSaveClicked(object? sender, RoutedEventArgs e) => await SaveAsync();

    private void OnSkipClicked(object? sender, RoutedEventArgs e) => Skip();

    private async void OnBrowsePhotosClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickFolderAsync(Localizer.Get(LocKeys.FolderSetup_PickPhotos), PhotosDirectory) is { } path)
                PhotosDirectoryBox.Text = path;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Pick photos directory failed");
        }
    }

    private async void OnBrowseScreenshotsClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickFolderAsync(Localizer.Get(LocKeys.FolderSetup_PickScreenshots), ScreenshotsDirectory) is { } path)
                ScreenshotsDirectoryBox.Text = path;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Pick screenshots directory failed");
        }
    }

    private async Task<string?> PickFolderAsync(string title, string current)
    {
        var startLocation = !string.IsNullOrWhiteSpace(current) && Directory.Exists(current)
            ? await StorageProvider.TryGetFolderFromPathAsync(current)
            : null;
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = startLocation,
        });
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    private static bool TryEnsureDirectory(string path, out string error)
    {
        error = "";
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                error = Localizer.Get(LocKeys.Sync_NeedAbsPath);
                return false;
            }

            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                error = Localizer.Get(LocKeys.Sync_DriveNotFound, root ?? "");
                return false;
            }

            Directory.CreateDirectory(full);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
