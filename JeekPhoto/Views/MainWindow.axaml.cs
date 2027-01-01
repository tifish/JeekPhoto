using Avalonia.Controls;
using Avalonia.Input;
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
        WindowPlacement.Attach(this);
        DataContextChanged += OnDataContextChanged;
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.ConfirmStorageSwitchAsync = ConfirmStorageSwitchAsync;
            vm.ResolveStorageConflictAsync = ResolveStorageConflictAsync;
        }
    }

    private async Task<StorageSwitchConfirmation> ConfirmStorageSwitchAsync(bool leavingPortable, string destConfigDir)
    {
        if (leavingPortable)
        {
            var choice = await Dialogs.ChooseAsync(
                this,
                Localizer.Get(LocKeys.Settings_StorageLeavePortableTitle),
                Localizer.Get(LocKeys.Settings_StorageLeavePortablePrompt, destConfigDir),
                [
                    ("cancel", Localizer.Get(LocKeys.Common_Cancel), false, false),
                    ("delete", Localizer.Get(LocKeys.Settings_StorageBtnDeletePortable), false, true),
                    ("move", Localizer.Get(LocKeys.Settings_StorageBtnMove), true, false),
                ]);
            return choice switch
            {
                "move" => StorageSwitchConfirmation.MoveFiles,
                "delete" => StorageSwitchConfirmation.DeletePortableAndSwitch,
                _ => StorageSwitchConfirmation.Cancel,
            };
        }

        var normalChoice = await Dialogs.ChooseAsync(
            this,
            Localizer.Get(LocKeys.Settings_StorageMoveTitle),
            Localizer.Get(LocKeys.Settings_StorageMovePrompt, destConfigDir),
            [
                ("cancel", Localizer.Get(LocKeys.Common_Cancel), false, false),
                ("use_new", Localizer.Get(LocKeys.Settings_StorageBtnUseNew), false, false),
                ("move", Localizer.Get(LocKeys.Settings_StorageBtnMove), true, false),
            ]);
        return normalChoice switch
        {
            "move" => StorageSwitchConfirmation.MoveFiles,
            "use_new" => StorageSwitchConfirmation.UseNewWithoutMoving,
            _ => StorageSwitchConfirmation.Cancel,
        };
    }

    private async Task<ConfigFileConflictChoice> ResolveStorageConflictAsync(string sourceFile, string destFile)
    {
        var name = Path.GetFileName(destFile);
        var choice = await Dialogs.ChooseAsync(
            this,
            Localizer.Get(LocKeys.Settings_StorageConflictTitle),
            Localizer.Get(LocKeys.Settings_StorageConflictPrompt, name),
            [
                ("cancel", Localizer.Get(LocKeys.Common_Cancel), false, false),
                ("keep_dest", Localizer.Get(LocKeys.Settings_StorageConflictKeepDest), false, false),
                ("use_source", Localizer.Get(LocKeys.Settings_StorageConflictUseSource), true, false),
            ]);
        return choice switch
        {
            "use_source" => ConfigFileConflictChoice.UseSource,
            "keep_dest" => ConfigFileConflictChoice.KeepDestination,
            _ => ConfigFileConflictChoice.Cancel,
        };
    }

    public string ActiveTabName =>
        SyncTab.IsChecked == true ? "Sync"
        : SettingsTab.IsChecked == true ? "Settings"
        : "Status";

    public void ShowStatus() => StatusTab.IsChecked = true;

    public void ShowSync(bool expandConnectPc = false, string? section = null)
    {
        SyncTab.IsChecked = true;
        if (expandConnectPc && Vm is { } vm)
            vm.IsConnectPcExpanded = true;
        Control? target = section?.ToLowerInvariant() switch
        {
            "activity" or "active" => ActiveSyncCard,
            "mesh" or "pc" => MeshSyncCard,
            "phone" or "phone_sync" => PhoneSyncCard,
            _ => expandConnectPc ? MeshSyncCard : null,
        };
        if (target is not null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => SyncScrollViewer.Offset = new(0, target.Bounds.Y),
                Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    public void ShowSettings(bool expandConnectPc = false, string? section = null)
    {
        var normalized = section?.ToLowerInvariant();
        if (expandConnectPc || normalized is "sync" or "phone_sync" or "mesh" or "pc")
        {
            ShowSync(expandConnectPc, normalized);
            return;
        }

        SettingsTab.IsChecked = true;
        Control? target = normalized switch
        {
            "appearance" => AppearanceCard,
            "storage" => StorageCard,
            "root" => RootDirectoryCard,
            "pairing" => PairingCard,
            "network" => CacheNetworkCard,
            "system" => SystemCard,
            _ => null,
        };
        if (target is not null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => ScrollToSection(target),
                Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    private Control? _alignedSection;

    private void OnSectionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: Control section })
            ScrollToSection(section);
    }

    private void ScrollToSection(Control section)
    {
        // All anchors share the stack's coordinates. Its outer margin stays above the target.
        _alignedSection = section;
        SettingsScrollViewer.Offset = new(0, section.Bounds.Y);
    }

    private void OnSettingsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!SettingsScrollViewer.IsVisible || SettingsScrollViewer.Viewport.Height <= 0)
            return;

        // Preserve a jump through reflow, but release it as soon as the user scrolls away.
        if (_alignedSection is { } target)
        {
            if (e.ViewportDelta != default || e.ExtentDelta != default)
                ScrollToSection(target);
            else if (Math.Abs(SettingsScrollViewer.Offset.Y - target.Bounds.Y) > 1)
                _alignedSection = null;
        }

        // Only clicks navigate. Updating the check mark cannot trigger another jump.
        var threshold = SettingsScrollViewer.Offset.Y + SettingsSections.Spacing / 2;
        for (var i = SettingsNavigation.Children.Count - 1; i >= 0; i--)
        {
            if (SettingsNavigation.Children[i] is RadioButton { Tag: Control section } item
                && section.Bounds.Y <= threshold)
            {
                if (item.IsChecked != true)
                    item.IsChecked = true;
                break;
            }
        }
    }

    private void OnPairClicked(object? sender, RoutedEventArgs e) => ShowPairing();

    private void OnDownloadLinkClicked(object? sender, RoutedEventArgs e) => ShowDownloadLink();

    private void OnBrowseClicked(object? sender, RoutedEventArgs e) => App.ShowBrowser();

    private void OnSyncQuickClicked(object? sender, RoutedEventArgs e) => ShowSync();

    private void OnConnectPcFromSettingsClicked(object? sender, RoutedEventArgs e) => ShowSync(expandConnectPc: true, section: "pc");

    private void OnSettingsQuickClicked(object? sender, RoutedEventArgs e) => ShowSettings();

    private void OnMobileDownloadClicked(object? sender, RoutedEventArgs e) => App.ShowMobileDownload(this);

    private void OnAboutClicked(object? sender, RoutedEventArgs e) => App.ShowAbout(this);

    private async void OnApplyUpdateClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            await App.ApplyAvailableUpdateAsync(this);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Apply update from management window failed");
        }
    }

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
            WindowPlacement.Clamp(open, this);
            open.Activate();
            return open;
        }

        var window = new PairingWindow(App.Host.Server);
        window.Closed += (_, _) => _pairing = null;
        _pairing = window;
        window.Show(this);
        return window;
    }

    private async void OnRevokeDeviceClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: PairedDeviceItem item })
                return;
            var title = item.IsPcPeer ? Localizer.Get(LocKeys.Main_RevokeMeshTitle) : Localizer.Get(LocKeys.Main_RevokeDeviceTitle);
            var prompt = item.IsPcPeer
                ? Localizer.Get(LocKeys.Main_RevokeMeshPrompt, item.Name)
                : Localizer.Get(LocKeys.Main_RevokeDevicePrompt, item.Name);
            if (await Dialogs.ConfirmAsync(this, title, prompt, Localizer.Get(LocKeys.Main_Revoke)))
                App.Host.Server.RevokeDevice(item.Id);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Revoke device failed");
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

    private async void OnBrowseDevicePhonePhotosDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: DevicePhoneSyncFolderEditor editor })
            {
                var start = !string.IsNullOrWhiteSpace(editor.PhotosDirectory)
                    ? editor.PhotosDirectory
                    : Vm?.PhotoRoot ?? "";
                if (await PickFolderAsync(Localizer.Get(LocKeys.Settings_PickPhonePhotosDir), start) is { } path)
                    editor.PhotosDirectory = path;
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Pick per-device phone photos directory failed");
        }
    }

    private async void OnBrowseDevicePhoneScreenshotsDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: DevicePhoneSyncFolderEditor editor })
            {
                var start = !string.IsNullOrWhiteSpace(editor.ScreenshotsDirectory)
                    ? editor.ScreenshotsDirectory
                    : Vm?.PhotoRoot ?? "";
                if (await PickFolderAsync(Localizer.Get(LocKeys.Settings_PickPhoneScreenshotsDir), start) is { } path)
                    editor.ScreenshotsDirectory = path;
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Pick per-device phone screenshots directory failed");
        }
    }

    private static App App => (App)Avalonia.Application.Current!;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (Vm is { } vm)
            _ = vm.CommitPhotoRootAsync(PhotoRootBox.Text ?? "");
        base.OnClosing(e);
    }

    private async void OnBrowsePhotoRoot(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is { } vm && await PickFolderAsync(Localizer.Get(LocKeys.Main_PickPhotoRoot), vm.PhotoRoot) is { } path)
                await vm.ApplyPhotoRootAsync(path);
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick photo root failed"); }
    }

    private async void OnPhotoRootKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        try
        {
            if (Vm is { } vm)
                await vm.CommitPhotoRootAsync(PhotoRootBox.Text ?? "");
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Save photo root failed"); }
    }

    private async void OnPhotoRootLostFocus(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is { } vm)
                await vm.CommitPhotoRootAsync(PhotoRootBox.Text ?? "");
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Save photo root failed"); }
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

    private async void OnBrowseCustomConfigDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is { } vm && await PickFolderAsync(Localizer.Get(LocKeys.Settings_StoragePickCustomDir), vm.CustomConfigDirectory) is { } path)
                vm.CustomConfigDirectory = path;
        }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Pick custom settings directory failed"); }
    }

    private async Task<string?> PickFolderAsync(string title, string current)
    {
        var start = !string.IsNullOrWhiteSpace(current) && Directory.Exists(current)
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
