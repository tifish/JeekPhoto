using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Views;
using JeekPhoto.ViewModels;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Views;

public partial class MainWindow : Window
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(MainWindow));

    public MainWindow()
    {
        InitializeComponent();
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    public void ShowSettings() => Tabs.SelectedItem = SettingsTab;

    public void ShowSync(string? section = null)
    {
        Tabs.SelectedItem = SyncTab;
        if (Vm is { } vm)
        {
            vm.IsPhoneSyncSelected = !string.Equals(section, "pc", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnPairClicked(object? sender, RoutedEventArgs e) => ShowPairing();

    private void OnDownloadLinkClicked(object? sender, RoutedEventArgs e) => ShowDownloadLink();

    private void OnBrowseClicked(object? sender, RoutedEventArgs e) => App.ShowBrowser();

    private void OnSyncQuickClicked(object? sender, RoutedEventArgs e) => ShowSync();

    private void OnMobileDownloadClicked(object? sender, RoutedEventArgs e) => App.ShowMobileDownload(this);

    private void OnAboutClicked(object? sender, RoutedEventArgs e) => App.ShowAbout(this);

    private async void OnCopyFingerprintClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is not { FingerprintText.Length: > 0 } vm || Clipboard is not { } clipboard)
                return;
            await clipboard.SetTextAsync(vm.FingerprintText);
            if (sender is Button btn)
            {
                btn.Content = Localizer.Get(LocKeys.Common_Copied);
                Avalonia.Threading.DispatcherTimer.RunOnce(() => btn.Content = Localizer.Get(LocKeys.Main_CopyFingerprint), TimeSpan.FromSeconds(1.5));
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Copy fingerprint failed");
        }
    }

    /// <summary>Makes a new download page link and shows it as a QR code (also used by Debug MCP).</summary>
    public DownloadLinkWindow ShowDownloadLink()
    {
        var window = new DownloadLinkWindow(App.Host.Server);
        window.Show(this);
        return window;
    }

    private PairingWindow? _pairing;

    /// <summary>
    /// Opens the pairing QR code window (also used by the tray menu and Debug MCP). There is only
    /// one: the server keeps one active code, and closing a window cancels it.
    /// </summary>
    public PairingWindow ShowPairing()
    {
        if (_pairing is { } open)
        {
            open.RenewIfUnusable();
            open.Activate();
            return open;
        }

        var window = new PairingWindow(App.Host.Server);
        window.Closed += (_, _) => _pairing = null;
        _pairing = window;
        window.Show(this);
        return window;
    }

    private async void OnRevokeClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: string id } || Vm?.Devices.FirstOrDefault(d => d.Id == id) is not { } device)
                return;
            if (await Dialogs.ConfirmAsync(this, Localizer.Get(LocKeys.Main_RevokeDeviceTitle), Localizer.Get(LocKeys.Main_RevokeDevicePrompt, device.Name), Localizer.Get(LocKeys.Main_Revoke)))
                App.Host.Server.RevokeDevice(id);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Revoke device failed");
        }
    }

    private async void OnMeshPeerSyncToggleChanged(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not ToggleSwitch { Tag: MeshPeerRow peer } sw
                || !sw.IsLoaded
                || !ReferenceEquals(sw.DataContext, peer)
                || Vm is not { } vm
                || vm.IsRefreshingMeshPeers)
                return;

            var next = sw.IsChecked == true;
            if (next == peer.SyncEnabled)
                return;
            await vm.SetMeshPeerSyncEnabledAsync(peer.DeviceId, next);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Toggle mesh peer sync failed");
        }
    }

    private async void OnSyncMeshPeerClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: string id } && Vm is { } vm)
                await vm.SyncSingleMeshPeerAsync(id);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Sync mesh peer failed");
        }
    }

    private async void OnRevokeMeshPeerClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: string id } || Vm?.MeshPeers.FirstOrDefault(p => p.DeviceId == id) is not { } peer)
                return;
            if (await Dialogs.ConfirmAsync(this, Localizer.Get(LocKeys.Main_RevokeMeshTitle), Localizer.Get(LocKeys.Main_RevokeMeshPrompt, peer.Name), Localizer.Get(LocKeys.Main_Revoke)))
                App.Host.Server.RevokeDevice(id);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Revoke mesh peer failed");
        }
    }

    private void OnDeviceSyncToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: DeviceSyncRow row } sw
            || !sw.IsLoaded
            || !ReferenceEquals(sw.DataContext, row)
            || Vm is not { } vm
            || vm.IsRefreshingDevices)
            return;

        var next = sw.IsChecked == true;
        if (next == row.SyncEnabled)
            return;
        vm.SetDeviceSyncEnabled(row.DeviceId, next);
    }

    private void OnToggleEditDeviceSyncClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceSyncRow row })
        {
            if (row.IsEditing)
                Vm?.CancelEditDeviceSync(row);
            else
                row.IsEditing = true;
        }
    }

    private async void OnResetDeviceSyncToDefaultClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: DeviceSyncRow row } && Vm is { } vm)
                await vm.ResetDeviceSyncToDefaultAsync(row);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Reset device sync directory failed");
        }
    }

    private void OnCancelEditDeviceSyncClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceSyncRow row } && Vm is { } vm)
            vm.CancelEditDeviceSync(row);
    }

    private static App App => (App)Avalonia.Application.Current!;

    private async void OnBrowsePhotoRoot(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is { } vm && await PickFolderAsync(Localizer.Get(LocKeys.Main_PickPhotoRoot), vm.PhotoRoot) is { } path)
                vm.PhotoRoot = path;
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick photo root failed"); }
    }

    private async void OnBrowseCacheDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is { } vm && await PickFolderAsync(Localizer.Get(LocKeys.Main_PickCacheDir), vm.CacheDirectory) is { } path)
                vm.CacheDirectory = path;
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick cache directory failed"); }
    }

    private async void OnBrowseDefaultSyncDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is { } vm && await PickFolderAsync(Localizer.Get(LocKeys.Main_PickDefaultSyncDir), vm.SyncDirectory) is { } path)
                vm.SyncDirectory = path;
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick default sync directory failed"); }
    }

    private async void OnBrowseDevicePhotosDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: DeviceSyncRow row } && await PickFolderAsync(Localizer.Get(LocKeys.Main_PickDevicePhotosDir, row.DeviceName), row.PhotosDirectory) is { } path)
                row.PhotosDirectory = path;
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick device photos directory failed"); }
    }

    private async void OnBrowseDeviceScreenshotsDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: DeviceSyncRow row } && await PickFolderAsync(Localizer.Get(LocKeys.Main_PickDeviceScreenshotsDir, row.DeviceName), row.ScreenshotsDirectory) is { } path)
                row.ScreenshotsDirectory = path;
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick device screenshots directory failed"); }
    }

    private async void OnBrowseDeviceParentSyncDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: DeviceSyncRow row } && await PickFolderAsync(Localizer.Get(LocKeys.Main_PickDeviceParentDir, row.DeviceName), row.PhotosDirectory) is { } path)
            {
                row.PhotosDirectory = Path.Combine(path, "Camera");
                row.ScreenshotsDirectory = Path.Combine(path, "Screenshots");
            }
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick device parent sync directory failed"); }
    }

    private async void OnSaveDeviceSyncClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: DeviceSyncRow row } && Vm is { } vm)
                await vm.SaveDeviceSyncAsync(row);
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Save device sync failed"); }
    }

    private async Task<string?> PickFolderAsync(string title, string current)
    {
        var start = Directory.Exists(current)
            ? await StorageProvider.TryGetFolderFromPathAsync(current)
            : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
