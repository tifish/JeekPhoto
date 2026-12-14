using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using JeekPhoto.Core;
using JeekPhoto.Core.Security;
using JeekPhoto.Services;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Views;

/// <summary>
/// Shown right after a LAN 2-digit pairing request is authorized, letting the user confirm or customize
/// the device's Photos and Screenshots sync folders (defaulting to Desktop\照片 and Desktop\截图).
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

        SubtitleText.Text = $"已授权“{device.Name}”连接。请确认照片和截图的保存位置（默认使用桌面上的“照片”和“截图”文件夹）。";

        var (defaultPhotos, defaultScreenshots) = LanPairingService.GetDefaultDesktopSyncFolders();
        var existing = host.Server.Settings.DeviceSyncFolders?
            .FirstOrDefault(c => string.Equals(c.DeviceId, device.Id, StringComparison.Ordinal));
        PhotosDirectoryBox.Text = !string.IsNullOrWhiteSpace(existing?.PhotosDirectory)
            ? existing.PhotosDirectory
            : defaultPhotos;
        ScreenshotsDirectoryBox.Text = !string.IsNullOrWhiteSpace(existing?.ScreenshotsDirectory)
            ? existing.ScreenshotsDirectory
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
            ShowError("请至少填写照片或截图文件夹路径，或点击“稍后设置”。");
            return false;
        }

        if (photosDir.Length > 0 && !TryEnsureDirectory(photosDir, out var photosError))
        {
            ShowError($"照片文件夹无效：{photosError}");
            return false;
        }

        if (screenshotsDir.Length > 0 && !TryEnsureDirectory(screenshotsDir, out var screenshotsError))
        {
            ShowError($"截图文件夹无效：{screenshotsError}");
            return false;
        }

        SaveButton.IsEnabled = false;
        try
        {
            var settings = _host.Server.Settings.Clone();
            settings.DeviceSyncFolders ??= [];
            settings.DeviceSyncFolders.RemoveAll(c => string.Equals(c.DeviceId, DeviceId, StringComparison.Ordinal));
            settings.DeviceSyncFolders.Add(new DeviceSyncConfig
            {
                DeviceId = DeviceId,
                PhotosDirectory = photosDir,
                ScreenshotsDirectory = screenshotsDir,
            });

            _host.Server.Devices.SetSyncEnabled(DeviceId, true);
            await Task.Run(() => _host.ApplySettingsAsync(settings));
            Saved = true;
            Close();
            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to save device sync folders for {DeviceId}");
            ShowError($"保存失败：{ex.Message}");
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
        var (defaultPhotos, defaultScreenshots) = LanPairingService.GetDefaultDesktopSyncFolders();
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
            if (await PickFolderAsync("选择照片文件夹", PhotosDirectory) is { } path)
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
            if (await PickFolderAsync("选择截图文件夹", ScreenshotsDirectory) is { } path)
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
                error = "请使用完整的绝对路径。";
                return false;
            }

            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                error = $"磁盘或根目录不存在：{root}";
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
