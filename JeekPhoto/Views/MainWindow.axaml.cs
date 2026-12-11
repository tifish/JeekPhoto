using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using JeekPhoto.ViewModels;

namespace JeekPhoto.Views;

public partial class MainWindow : Window
{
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
        if (Vm is not { FingerprintText.Length: > 0 } vm || Clipboard is not { } clipboard)
            return;
        await clipboard.SetTextAsync(vm.FingerprintText);
        if (sender is Button btn)
        {
            btn.Content = "已复制";
            Avalonia.Threading.DispatcherTimer.RunOnce(() => btn.Content = "复制指纹", TimeSpan.FromSeconds(1.5));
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
        if (sender is not Button { Tag: string id } || Vm?.Devices.FirstOrDefault(d => d.Id == id) is not { } device)
            return;
        if (await ConfirmDialog.ShowAsync(this, "吊销设备", $"吊销“{device.Name}”后，该设备将失去全网连接授权并需重新扫码配对。确定吊销吗？", "吊销"))
            App.Host.Server.RevokeDevice(id);
    }

    private async void OnMeshPeerSyncToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { Tag: MeshPeerRow peer } sw && Vm is { } vm)
        {
            var next = sw.IsChecked == true;
            if (next == peer.SyncEnabled)
                return;
            await vm.SetMeshPeerSyncEnabledAsync(peer.DeviceId, next);
        }
    }

    private async void OnSyncMeshPeerClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && Vm is { } vm)
            await vm.SyncSingleMeshPeerAsync(id);
    }

    private async void OnRevokeMeshPeerClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || Vm?.MeshPeers.FirstOrDefault(p => p.DeviceId == id) is not { } peer)
            return;
        if (await ConfirmDialog.ShowAsync(this, "吊销授权", $"吊销“{peer.Name}”后，将取消与该电脑的连接授权并同步至全部设备。确定吊销吗？", "吊销"))
            App.Host.Server.RevokeDevice(id);
    }

    private void OnDeviceSyncToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { Tag: DeviceSyncRow row } sw && Vm is { } vm)
        {
            var next = sw.IsChecked == true;
            if (next == row.SyncEnabled)
                return;
            vm.SetDeviceSyncEnabled(row.DeviceId, next);
        }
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
        if (sender is Button { Tag: DeviceSyncRow row } && Vm is { } vm)
            await vm.ResetDeviceSyncToDefaultAsync(row);
    }

    private void OnCancelEditDeviceSyncClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceSyncRow row } && Vm is { } vm)
            vm.CancelEditDeviceSync(row);
    }

    private static App App => (App)Avalonia.Application.Current!;

    private async void OnBrowsePhotoRoot(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && await PickFolderAsync("选择照片目录", vm.PhotoRoot) is { } path)
            vm.PhotoRoot = path;
    }

    private async void OnBrowseCacheDirectory(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && await PickFolderAsync("选择缓存目录", vm.CacheDirectory) is { } path)
            vm.CacheDirectory = path;
    }

    private async void OnBrowseDefaultSyncDirectory(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && await PickFolderAsync("选择默认同步根目录", vm.SyncDirectory) is { } path)
            vm.SyncDirectory = path;
    }

    private async void OnBrowseDevicePhotosDirectory(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceSyncRow row } && await PickFolderAsync($"选择“{row.DeviceName}”的照片同步目录", row.PhotosDirectory) is { } path)
            row.PhotosDirectory = path;
    }

    private async void OnBrowseDeviceScreenshotsDirectory(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceSyncRow row } && await PickFolderAsync($"选择“{row.DeviceName}”的截图同步目录", row.ScreenshotsDirectory) is { } path)
            row.ScreenshotsDirectory = path;
    }

    private async void OnBrowseDeviceParentSyncDirectory(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceSyncRow row } && await PickFolderAsync($"选择“{row.DeviceName}”的同步根目录", row.PhotosDirectory) is { } path)
        {
            row.PhotosDirectory = Path.Combine(path, "Camera");
            row.ScreenshotsDirectory = Path.Combine(path, "Screenshots");
        }
    }

    private async void OnSaveDeviceSyncClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceSyncRow row } && Vm is { } vm)
            await vm.SaveDeviceSyncAsync(row);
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
