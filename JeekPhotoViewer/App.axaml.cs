using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Remote;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Client.Views;
using JeekPhoto.Core;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhotoViewer;

/// <summary>
/// The standalone client: the browser over the paired server, or the pairing page until there
/// is one. "Pair again" in the settings goes back to the pairing page.
/// </summary>
public partial class App : Application
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(App));

    public override void Initialize()
    {
        AppLocalization.Initialize(RemoteConfig.ReadLanguage(ConfigPath));
        AvaloniaXamlLoader.Load(this);
        AppTheme.ApplyTheme(RemoteConfig.ReadTheme(ConfigPath));
    }

    private IClassicDesktopStyleApplicationLifetime Desktop =>
        ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop
            : throw new InvalidOperationException("Desktop application lifetime is not available.");

    /// <summary>The browser window, while paired.</summary>
    public BrowserWindow? Browser { get; private set; }

    /// <summary>The pairing window, while not paired.</summary>
    public Window? PairWindow { get; private set; }

    public PairViewModel? Pair { get; private set; }

    /// <summary>Self-update of the paired browser.</summary>
    internal ViewerUpdater? Updater { get; private set; }

    public RemotePhotoSource? Source => Browser?.Browser.Session.Source as RemotePhotoSource;

    private static string ConfigPath => RemotePhotoSource.ConfigPath(Program.DataDirectory);

    private readonly LocalWindowPreferencesStore _windowPreferences =
        new(new SettingsStorage(Program.SettingsStorageAppName).MachineSettingsPath);

    private static WindowIcon? _cachedIcon;

    private static WindowIcon Icon
    {
        get
        {
            if (_cachedIcon is not null)
                return _cachedIcon;
            using var stream = AssetLoader.Open(new Uri("avares://JeekPhotoViewer/Assets/Icon.ico"));
            return _cachedIcon = new WindowIcon(stream);
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            ProtocolRegistration.Register();
            new ViewerUpdater(null, null).CleanUp();
            DebugMcpServer.Start();
            Localizer.LanguageChanged += OnLanguageChanged;
            Program.MessageReceived += message => Dispatcher.UIThread.Post(() => OnMessage(message));
            if (RemoteConfig.Load(ConfigPath) is { } config)
                ShowBrowser(config);
            else
                ShowPairing();
            if (Program.StartLink is { } link)
                OnMessage(link);
            if (Program.StartPicture is { } picture)
                _ = PairFromPictureAsync(picture);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>A second launch: a pairing link pairs (again), anything else brings the window forward.</summary>
    private void OnMessage(string message)
    {
        if (PairingLink.Find(message) is not null)
        {
            ShowPairing();
            _ = Pair!.PairWithAsync(message);
            return;
        }

        var window = (Window?)Browser ?? PairWindow;
        if (window is null)
            return;
        WindowMaximizedTracker.RestoreIfMinimized(window);
        WindowPlacement.Clamp(window);
        window.Activate();
    }

    private async Task PairFromPictureAsync(string path)
    {
        ShowPairing();
        try
        {
            using var bitmap = new Avalonia.Media.Imaging.Bitmap(path);
            await Pair!.PairWithPictureAsync(bitmap);
        }
        finally
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    public void ShowBrowser(RemoteConfig config, bool manualPinned = false)
    {
        var source = new RemotePhotoSource(config, Program.DataDirectory, manualPinnedForCurrentNetwork: manualPinned);
        source.UnpairRequested += () => Dispatcher.UIThread.Post(() => _ = UnpairAsync());
        source.SwitchServerRequested += (next, isManual) => Dispatcher.UIThread.Post(() => _ = OnPairedAsync(next, manualPinned: isManual, preserveCache: true));
        var session = new BrowserSession(source, Path.Combine(Program.DataDirectory, "Browser.json"));
        var title = FormatBrowserTitle(source.Name);
        var browser = new BrowserViewModel(session);
        source.Connection.SetCanAutoSwitchWhenConnected(() => browser.Viewer is null);
        browser.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BrowserViewModel.Viewer) && browser.Viewer is null)
                source.Connection.CheckPreferLanIfNeeded();
        };
        var window = new BrowserWindow(browser, title) { Icon = Icon };
        WindowMaximizedTracker.Attach(
            window,
            _windowPreferences.BrowserWindowMaximized,
            _windowPreferences.SetBrowserWindowMaximized);
        Browser = window;
        var updater = Updater = new ViewerUpdater(source, browser, CaptureIdleState);
        source.AutoDownloadUpdatesChanged += enabled => updater.SetAutoDownloadUpdates(enabled);
        source.Offline.Changed += () => _ = updater.TryAutoApplyIfIdleAsync();
        browser.MobileDownloadAction = new PageAction(Localizer.Get(LocKeys.Tray_MobileDownload), () =>
        {
            MobileDownloadWindow.ShowFor(window, Icon, ViewerUpdater.CreateMobileDownloadResolver());
            return Task.CompletedTask;
        });
        browser.AboutAction = new PageAction(Localizer.Get(LocKeys.TopBar_AboutTip), () =>
        {
            ShowAbout(window, updater);
            return Task.CompletedTask;
        });
        // Check once after first connect and periodically every 6h; Debug/dev builds only when asked.
        var skipAutoCheck = Program.IsDebugBuild || ViewerUpdater.IsDev;
        var checkedForUpdate = skipAutoCheck;
        DispatcherTimer? updateTimer = null;
        if (!skipAutoCheck)
        {
            updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
            updateTimer.Tick += (_, _) => _ = updater.CheckAsync();
            updateTimer.Start();
        }
        source.StatusChanged += () =>
        {
            if (checkedForUpdate || source.Status != ConnectionStatus.Connected)
                return;
            checkedForUpdate = true;
            Dispatcher.UIThread.Post(() => _ = updater.CheckAsync());
        };
        window.Closed += (_, _) =>
        {
            updateTimer?.Stop();
            if (ReferenceEquals(Browser, window))
                Browser = null;
        };
        WindowMaximizedTracker.ShowAndRestore(window);
        Desktop.MainWindow = window;
    }

    public void ShowPairing()
    {
        if (PairWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            WindowPlacement.Clamp(open);
            open.Activate();
            return;
        }

        Pair = new PairViewModel(config => OnPairedAsync(config), () => RemoteConfig.GetOrCreateClientDeviceId(Program.DataDirectory));
        var window = new Window
        {
            Title = Localizer.Get(LocKeys.Pair_WindowTitle) + (Program.IsDebugBuild ? $" [Debug {Program.InstanceId}]" : ""),
            Width = 680,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Icon = Icon,
            Content = new PairView { DataContext = Pair },
        };
        WindowPlacement.Attach(window);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(PairWindow, window))
            {
                PairWindow = null;
                Pair = null;
            }
        };
        PairWindow = window;
        window.Show();
        Desktop.MainWindow = window;
    }

    private async Task OnPairedAsync(RemoteConfig config, bool manualPinned = false, bool preserveCache = false)
    {
        Log.ZLogInformation($"Paired with {config.ServerName} as device {config.DeviceId}");
        // Pairing anew replaces the old server: its cached pictures belong to another library.
        var old = RemoteConfig.Load(ConfigPath);
        Desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            if (Browser is { } oldBrowser)
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                oldBrowser.Closed += (_, _) => closed.TrySetResult();
                oldBrowser.Close();
                await closed.Task;
            }

            if (!preserveCache && old is not null && old.Fingerprint != config.Fingerprint)
                DeleteCache();
            config.CacheLimitGb = old?.CacheLimitGb ?? config.CacheLimitGb;
            config.Language = old?.Language ?? config.Language;
            config.Theme = old?.Theme ?? config.Theme;
            config.AutoDownloadUpdates = old?.AutoDownloadUpdates ?? config.AutoDownloadUpdates;
            config.Save(ConfigPath);
            RemoteConfig.SaveClientDeviceId(Program.DataDirectory, config.DeviceId);
            ShowBrowser(config, manualPinned: manualPinned);
            PairWindow?.Close();
        }
        finally
        {
            Desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
        }
    }

    private ViewerAutoUpdateIdleState CaptureIdleState()
    {
        var hasBrowser = Browser is { IsVisible: true }
            || Desktop.Windows.OfType<BrowserWindow>().Any(w => w.IsVisible);
        var hasOtherDialog = PairWindow is { IsVisible: true }
            || AboutWindow.Current is { IsVisible: true }
            || Desktop.Windows.Any(w => w is not BrowserWindow && w.IsVisible);
        var offlineDownloading = Source?.Offline.IsDownloading == true;
        var videoPlaying = JeekPhoto.Client.Controls.VideoPlayer.HasActivePlayback;
        return new ViewerAutoUpdateIdleState(
            AutoDownloadEnabled: Source?.Config.AutoDownloadUpdates ?? true,
            IsDevBuild: ViewerUpdater.IsDev,
            BrowserWindowOpen: hasBrowser,
            PairOrDialogWindowOpen: hasOtherDialog,
            OfflineDownloadActive: offlineDownloading,
            VideoPlaybackActive: videoPlaying);
    }

    private static string FormatBrowserTitle(string serverName) =>
        $"{AppLocalization.ViewerAppName} · {serverName}" + (Program.IsDebugBuild ? $" [Debug {Program.InstanceId}]" : "");

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (PairWindow is { } pairWindow)
            pairWindow.Title = Localizer.Get(LocKeys.Pair_WindowTitle) + (Program.IsDebugBuild ? $" [Debug {Program.InstanceId}]" : "");
        if (Browser is { } browser)
        {
            if (Source is { } source)
                browser.Title = FormatBrowserTitle(source.Name);
            var vm = browser.Browser;
            if (vm.MobileDownloadAction is { } mobileDl)
                vm.MobileDownloadAction = mobileDl with { Label = Localizer.Get(LocKeys.Tray_MobileDownload) };
            if (vm.AboutAction is { } about)
                vm.AboutAction = about with { Label = Localizer.Get(LocKeys.TopBar_AboutTip) };
            Updater?.RefreshActionLabel();
        }
    });

    private void ShowAbout(Window owner, ViewerUpdater updater) =>
        AboutWindow.ShowFor(
            owner,
            Icon,
            appName: AppLocalization.ViewerAppName,
            subtitle: Localizer.Get(LocKeys.About_SubtitleViewer),
            versionDisplay: ViewerUpdater.DisplayVersion,
            isDev: ViewerUpdater.IsDev,
            buildTimeText: ViewerUpdater.BuildTimeText,
            checkUpdateAsync: async ct =>
            {
                var found = await updater.CheckAsync(manual: true, ct);
                if (found is null)
                    return new AboutUpdateInfo(false, Localizer.Get(LocKeys.Update_AlreadyLatestSimple, ViewerUpdater.DisplayVersion), null, null);
                var via = updater.AvailableOnline is { } online
                    ? AppLocalization.SourceDisplayName(online.ManifestSource.Name)
                    : Localizer.Get(LocKeys.Update_SourcePairedServer);
                var summary = Localizer.Get(LocKeys.Update_ViewerFound, found.VersionCode, ViewerUpdater.DisplayVersion, via);
                return new AboutUpdateInfo(
                    HasUpdate: true,
                    Summary: summary,
                    Notes: updater.AvailableOnline?.Manifest.Notes,
                    ApplyAsync: (progress, applyCt) => updater.InstallAvailableAsync(progress, applyCt));
            },
            openMobileDownload: () => MobileDownloadWindow.ShowFor(AboutWindow.Current ?? owner, Icon, ViewerUpdater.CreateMobileDownloadResolver()));

    private async Task UnpairAsync()
    {
        if (Browser is not { } browser)
            return;
        if (!await Dialogs.ConfirmAsync(browser, Localizer.Get(LocKeys.RemoteSettings_RepaireTitle), Localizer.Get(LocKeys.RemoteSettings_RepairePrompt), Localizer.Get(LocKeys.RemoteSettings_RepaireBtn)))
            return;
        // The browser stays open behind the pairing window until a new pairing replaces it.
        ShowPairing();
    }

    private static void DeleteCache()
    {
        try
        {
            var cache = Path.Combine(Program.DataDirectory, "Cache");
            if (Directory.Exists(cache))
                Directory.Delete(cache, recursive: true);
        }
        catch (IOException ex)
        {
            Log.ZLogWarning($"Could not delete the old cache: {ex.Message}");
        }
    }
}
