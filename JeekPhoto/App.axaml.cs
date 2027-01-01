using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Client.Views;
using JeekPhoto.Core;
using JeekPhoto.Services;
using JeekPhoto.ViewModels;
using JeekPhoto.Views;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto;

public partial class App : Application
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(App));
    private static readonly TimeSpan StartupUpdateCheckDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AutoUpdateClientActivityCooldown = TimeSpan.FromMinutes(2);
    private bool _exiting;
    private int _idleApplyCheckInFlight;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _companionSyncTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private readonly DispatcherTimer _updateCheckTimer = new();

    /// <summary>Text of the tray icon tooltip, e.g. "JeekPhoto · 生成缩略图，剩余 1,234" (dev builds include build timestamp).</summary>
    public string TrayText { get; private set; } = AppVersion.TrayBrandText;
    public AppHost Host { get; private set; } = null!;

    private AppPreferencesStore? _startupPreferences;

    public override void Initialize()
    {
        var paths = new JeekPhoto.Core.AppPaths(AppContext.BaseDirectory);
        _startupPreferences = new AppPreferencesStore(DebugInstanceContext.SettingsStorageAppName, legacyAppPaths: paths);
        var roaming = _startupPreferences.Roaming;
        AppLocalization.Initialize(roaming.Language);
        AvaloniaXamlLoader.Load(this);
        AppTheme.ApplyTheme(roaming.Theme);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Closing the window only hides it; the server keeps running until Exit in the tray.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Host = new AppHost(_startupPreferences);
            _startupPreferences = null;
            Host.Firewall.BeforeElevation = async () =>
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ShowMainWindow();
                    (Desktop.MainWindow as MainWindow)?.ShowSettings();
                });
            };
            McpAdapterInstaller.Install();
            DebugMcpServer.Start();
            TrayText = AppVersion.FormatTrayBrandText(AppLocalization.AppName);
            if (TrayIcon.GetIcons(this)?.FirstOrDefault() is { } trayIcon)
                trayIcon.ToolTipText = TrayText;
            Program.ActivationRequested += () => Dispatcher.UIThread.Post(ShowMainWindow);
            Localizer.LanguageChanged += OnLanguageChanged;
            Host.Updater.AvailableChanged += OnUpdateAvailableChanged;
            Host.Updater.StateChanged += OnUpdateStateChanged;
            Host.Server.SettingsChanged += OnServerSettingsChanged;
            Host.Server.Sync.StatusChanged += OnGlobalSyncStateChanged;
            Host.Server.MeshSync.Changed += OnGlobalSyncStateChanged;
            Host.Server.LanPairing.SessionRequested += session => Dispatcher.UIThread.Post(() => ShowLanPairingRequest(session));
            _statusTimer.Tick += (_, _) => _ = UpdateBackgroundStateAsync();
            _statusTimer.Start();
            _companionSyncTimer.Tick += (_, _) => _ = SyncCompanionApkQuietlyAsync();
            _companionSyncTimer.Start();
            _updateCheckTimer.Tick += (_, _) => _ = CheckForUpdatesQuietlyAsync();
            ConfigureUpdateCheckTimer();
            RefreshTrayUpdateMenuItem(Host.Updater.Snapshot);
            _ = StartServerAsync(showWindow: Host.IsFirstRun);
            _ = RunStartupUpdateCheckAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartServerAsync(bool showWindow)
    {
        // Opening the index and starting Kestrel can take many seconds on a cold disk at login;
        // on the UI thread that would leave tray clicks queued until it finishes.
        await Task.Run(Host.StartAsync);
        await UpdateBackgroundStateAsync();
        if (showWindow)
            ShowMainWindow();
    }

    private IClassicDesktopStyleApplicationLifetime Desktop =>
        ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop
            : throw new InvalidOperationException("Desktop application lifetime is not available.");

    private bool _creatingWindow;

    public void ShowMainWindow() => ShowMainWindow(selectStatusTab: false);

    public void ShowMainWindow(bool selectStatusTab)
    {
        // A blocking wait while the window is being built pumps messages and can deliver another
        // tray click here; the outer call shows the window.
        if (_exiting || _creatingWindow)
            return;
        if (Desktop.MainWindow is not MainWindow window)
        {
            _creatingWindow = true;
            try
            {
                window = new MainWindow { DataContext = new MainWindowViewModel(Host) };
                WindowMaximizedTracker.Attach(
                    window,
                    Host.Preferences.Machine.MainWindowMaximized,
                    maximized => Host.Preferences.UpdateMachine(m => m.MainWindowMaximized = maximized));
            }
            finally
            {
                _creatingWindow = false;
            }
            Desktop.MainWindow = window;
            window.Closed += (_, _) =>
            {
                (window.DataContext as IDisposable)?.Dispose();
                if (ReferenceEquals(Desktop.MainWindow, window))
                    Desktop.MainWindow = null;
                _ = EvaluateIdleAutoUpdateAsync();
            };
        }

        if (selectStatusTab)
            window.ShowStatus();
        WindowMaximizedTracker.ShowAndRestore(window);
    }

    private bool _updatingState;
    private int _syncIndicatorRefreshPosted;

    private void OnGlobalSyncStateChanged()
    {
        if (_exiting || Interlocked.Exchange(ref _syncIndicatorRefreshPosted, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _syncIndicatorRefreshPosted, 0);
            if (_exiting)
                return;
            RefreshBrowserSyncIndicator();
            _ = UpdateBackgroundStateAsync();
        });
    }

    internal void RefreshBrowserSyncIndicator()
    {
        if (Browser is not { } browser)
            return;
        var activeSessions = SyncStatusFormatter.BuildActiveSessions(
            Host.Server.Sync.GetStatuses(),
            Host.Server.MeshSync.GetActiveSyncs());
        browser.Browser.IsSyncActive = activeSessions.Count > 0;
        browser.Browser.SyncTooltip = SyncStatusFormatter.FormatBrowserSyncTooltip(activeSessions);
    }

    /// <summary>Refreshes the tray tooltip and keeps the computer awake while it is needed.</summary>
    public async Task UpdateBackgroundStateAsync()
    {
        if (_updatingState)
            return;
        _updatingState = true;
        ServerStatus status;
        try
        {
            // The status queries the index; keep that off the UI thread. SleepGuard below still
            // runs on the UI thread, as its state is per thread.
            var server = Host.Server;
            status = await Task.Run(server.GetStatus);
        }
        finally
        {
            _updatingState = false;
        }

        var phoneActive = Host.Server.LastPhoneRequest is { } last && DateTimeOffset.Now - last < TimeSpan.FromMinutes(10);
        var activeSessions = SyncStatusFormatter.BuildActiveSessions(
            Host.Server.Sync.GetStatuses(),
            Host.Server.MeshSync.GetActiveSyncs());
        if (Browser is { } browser)
        {
            browser.Browser.IsSyncActive = activeSessions.Count > 0;
            browser.Browser.SyncTooltip = SyncStatusFormatter.FormatBrowserSyncTooltip(activeSessions);
        }

        // The content model stays loaded only while there are items to recognize.
        SleepGuard.Update(phoneActive || activeSessions.Count > 0 || status.ImageWorkers > 0 || status.Scanning || status.ContentDevice.Length > 0 || status.FaceDevice.Length > 0 || status.FacesGrouping);

        var brand = AppVersion.FormatTrayBrandText(AppLocalization.AppName);
        var activityPaused = status.GenerationPaused || Host.Governor.AllowedParallelism(1) == 0;
        TrayText = !status.ServerEnabled ? Localizer.Get(LocKeys.Tray_StatusServiceDisabled, brand, status.PhotoCount, status.VideoCount)
            : !status.Listening ? Localizer.Get(LocKeys.Tray_StatusNotRunning, brand, status.ListenError)
            : activeSessions.Count > 0 ? SyncStatusFormatter.FormatTraySyncText(brand, activeSessions)
            : status.LastScanError is { Length: > 0 } error ? Localizer.Get(LocKeys.Tray_StatusScanError, brand, error)
            : activityPaused ? Localizer.Get(LocKeys.Tray_StatusPaused, brand, status.GenerationPaused ? Localizer.Get(LocKeys.Tray_StatusManualPaused) : Host.Governor.Describe())
            : status.Scanning ? Localizer.Get(LocKeys.Tray_StatusScanning, brand)
            : status.ImagesPending > 0 ? Localizer.Get(LocKeys.Tray_StatusImagesPending, brand, status.ImagesPending)
            : status.VideosPending > 0 ? Localizer.Get(LocKeys.Tray_StatusVideosPending, brand, status.VideosPending)
            : status.ContentPending > 0 ? Localizer.Get(LocKeys.Tray_StatusContentPending, brand, status.ContentPending)
            : status.FacesPending > 0 ? Localizer.Get(LocKeys.Tray_StatusFacesPending, brand, status.FacesPending)
            : status.FacesGrouping ? Localizer.Get(LocKeys.Tray_StatusFacesGrouping, brand)
            : Localizer.Get(LocKeys.Tray_StatusIdle, brand, status.PhotoCount, status.VideoCount);
        if (phoneActive)
            TrayText += Localizer.Get(LocKeys.Tray_StatusPhoneActiveSuffix);
        var updateSnapshot = Host.Updater.Snapshot;
        if (updateSnapshot.IsReadyToInstall && updateSnapshot.StagedUpdate is { } stagedUpdate)
            TrayText += Localizer.Get(LocKeys.Tray_StatusUpdateReadySuffix, stagedUpdate.DisplayVersion);
        else if (updateSnapshot.IsDownloading && updateSnapshot.Available is { } downloadingUpdate)
            TrayText += Localizer.Get(LocKeys.Tray_StatusUpdateDownloadingSuffix, downloadingUpdate.Manifest.DisplayVersion);
        else if (updateSnapshot.Available is { } availableUpdate)
            TrayText += Localizer.Get(LocKeys.Tray_StatusUpdateAvailableSuffix, availableUpdate.Manifest.DisplayVersion);
        if (TrayIcon.GetIcons(this)?.FirstOrDefault() is { } icon)
            icon.ToolTipText = TrayText;

        if (updateSnapshot.IsReadyToInstall)
            _ = EvaluateIdleAutoUpdateAsync(status, activeSessions.Count);
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_exiting)
            return;
        RefreshTrayUpdateMenuItem(Host.Updater.Snapshot);
        _ = UpdateBackgroundStateAsync();
        if (Browser is { } browser)
        {
            browser.Title = DebugInstanceContext.DecorateTitle(Localizer.Get(LocKeys.Browser_WindowTitle));
            var vm = browser.Browser;
            if (vm.SyncAction is { } sync)
                vm.SyncAction = sync with { Label = Localizer.Get(LocKeys.Nav_Sync) };
            if (vm.SettingsAction is { } settings)
                vm.SettingsAction = settings with { Label = Localizer.Get(LocKeys.Nav_Settings) };
            if (vm.MobileDownloadAction is { } mobile)
                vm.MobileDownloadAction = mobile with { Label = Localizer.Get(LocKeys.TopBar_MobileDownloadTip) };
            if (vm.AboutAction is { } about)
                vm.AboutAction = about with { Label = Localizer.Get(LocKeys.TopBar_AboutTip) };
            RefreshBrowserUpdateAction(Host.Updater.Snapshot);
            RefreshBrowserSyncIndicator();
        }
    });

    public async Task ExitAsync()
    {
        if (_exiting)
            return;
        _exiting = true;
        Log.ZLogInformation($"Exit requested");
        _statusTimer.Stop();
        _companionSyncTimer.Stop();
        _updateCheckTimer.Stop();
        Host.Server.SettingsChanged -= OnServerSettingsChanged;
        Host.Server.Sync.StatusChanged -= OnGlobalSyncStateChanged;
        Host.Server.MeshSync.Changed -= OnGlobalSyncStateChanged;
        Host.Updater.StateChanged -= OnUpdateStateChanged;
        Host.Updater.AvailableChanged -= OnUpdateAvailableChanged;
        SleepGuard.Update(false);
        DebugMcpServer.Stop();
        AboutWindow.Current?.Close();
        ServerMobileDownloadWindow.Current?.Close();
        Desktop.MainWindow?.Close();
        Browser?.Close();
        await JeekPhoto.Client.Controls.VideoPlayer.StopAllAsync();
        await Host.StopAsync();
        Desktop.Shutdown();
    }

    /// <summary>Opens the management window with the pairing QR code on top.</summary>
    public PairingWindow? ShowPairing()
    {
        ShowMainWindow();
        return (Desktop.MainWindow as MainWindow)?.ShowPairing();
    }

    internal LanPairingRequestWindow? CurrentLanPairingWindow { get; private set; }

    internal DeviceSyncFolderSetupWindow? CurrentFolderSetupWindow { get; private set; }

    /// <summary>Opens the 3-choice confirmation popup for an incoming LAN pairing request.</summary>
    public void ShowLanPairingRequest(JeekTools.Sync.LanPairingSessionSnapshot session)
    {
        if (_exiting)
            return;

        if (CurrentLanPairingWindow is { } existing)
        {
            CurrentLanPairingWindow = null;
            existing.Close();
        }

        var window = new LanPairingRequestWindow(Host.Server, session, ShowDeviceSyncFolderSetup);
        CurrentLanPairingWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(CurrentLanPairingWindow, window))
                CurrentLanPairingWindow = null;
            _ = EvaluateIdleAutoUpdateAsync();
        };
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        WindowPlacement.Clamp(window);
        window.Activate();
    }

    /// <summary>Opens the post-pairing sync folder setup prompt defaulting to root subfolders.</summary>
    public void ShowDeviceSyncFolderSetup(JeekPhoto.Core.Security.PairedDevice device)
    {
        if (_exiting)
            return;

        if (CurrentFolderSetupWindow is { } existing)
        {
            CurrentFolderSetupWindow = null;
            existing.Close();
        }

        var window = new DeviceSyncFolderSetupWindow(Host, device);
        CurrentFolderSetupWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(CurrentFolderSetupWindow, window))
                CurrentFolderSetupWindow = null;
            _ = EvaluateIdleAutoUpdateAsync();
        };
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        WindowPlacement.Clamp(window);
        window.Activate();
    }

    /// <summary>Opens the management window directly on the unified Sync tab.</summary>
    public void ShowSync(bool expandConnectPc = false, string? section = null)
    {
        ShowMainWindow();
        (Desktop.MainWindow as MainWindow)?.ShowSync(expandConnectPc, section);
    }

    /// <summary>Opens the management window directly on the unified Settings tab.</summary>
    public void ShowSettings(bool expandConnectPc = false, string? section = null)
    {
        ShowMainWindow();
        (Desktop.MainWindow as MainWindow)?.ShowSettings(expandConnectPc, section);
    }

    private WindowIcon? _appWindowIcon;

    internal WindowIcon AppWindowIcon
    {
        get
        {
            if (_appWindowIcon is not null)
                return _appWindowIcon;
            using var stream = AssetLoader.Open(new Uri("avares://JeekPhoto/Assets/Icon.ico"));
            return _appWindowIcon = new WindowIcon(stream);
        }
    }

    /// <summary>Opens the PC-hosted companion Android QR download dialog.</summary>
    public ServerMobileDownloadWindow ShowMobileDownload(Window? owner = null) =>
        ServerMobileDownloadWindow.ShowFor(
            owner ?? ActiveWindowOrNull(),
            AppWindowIcon,
            Host);

    /// <summary>Opens the About &amp; Update dialog.</summary>
    public AboutWindow ShowAbout(Window? owner = null)
    {
        var wasOpen = AboutWindow.Current is not null;
        var window = AboutWindow.ShowFor(
            owner ?? ActiveWindowOrNull(),
            AppWindowIcon,
            appName: AppLocalization.AppName,
            subtitle: Localizer.Get(LocKeys.About_SubtitleServer),
            versionDisplay: AppVersion.DisplayText,
            isDev: AppVersion.IsDev,
            buildTimeText: AppVersion.BuildTimeText,
            checkUpdateAsync: CheckUpdateForAboutAsync,
            openMobileDownload: () => ShowMobileDownload(AboutWindow.Current));
        if (!wasOpen)
            window.Closed += (_, _) => _ = EvaluateIdleAutoUpdateAsync();
        return window;
    }

    private Window? ActiveWindowOrNull() =>
        Browser is { IsVisible: true } browser ? browser
        : Desktop.MainWindow is { IsVisible: true } main ? main
        : null;

    private void OnServerSettingsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_exiting)
            return;
        AppLocalization.ApplyLanguage(Host.Server.Settings.Language);
        AppTheme.ApplyTheme(Host.Server.Settings.Theme);
        ConfigureUpdateCheckTimer();
        if (Host.Server.Settings.AutoDownloadUpdates && Host.Updater.Snapshot.IsReadyToInstall)
            _ = EvaluateIdleAutoUpdateAsync();
    });

    private void ConfigureUpdateCheckTimer()
    {
        var hours = ServerSettings.NormalizeUpdateCheckIntervalHours(Host.Server.Settings.UpdateCheckIntervalHours);
        if (hours <= 0)
        {
            _updateCheckTimer.Stop();
            return;
        }

        var interval = TimeSpan.FromHours(hours);
        if (_updateCheckTimer.Interval != interval)
            _updateCheckTimer.Interval = interval;
        if (!_updateCheckTimer.IsEnabled)
            _updateCheckTimer.Start();
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        // Always ensure local Android APK stays up to date shortly after startup,
        // even when the PC itself has no update or is a dev build.
        var companionTask = SyncCompanionApkQuietlyAsync();
        try
        {
            await Task.Delay(StartupUpdateCheckDelay);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        if (!_exiting && ServerSettings.NormalizeUpdateCheckIntervalHours(Host.Server.Settings.UpdateCheckIntervalHours) > 0)
            await CheckForUpdatesQuietlyAsync(includeCompanion: false);

        await companionTask;
    }

    private async Task CheckForUpdatesQuietlyAsync(bool includeCompanion = true)
    {
        if (_exiting)
            return;
        var hours = ServerSettings.NormalizeUpdateCheckIntervalHours(Host.Server.Settings.UpdateCheckIntervalHours);
        if (hours <= 0)
            return;

        if (includeCompanion)
        {
            var outcome = await Host.Updater.CheckWithCompanionAsync(manual: false);
            if (outcome.DesktopError is not null)
                Log.ZLogDebug($"Background update check failed: {outcome.DesktopError.Message}");
            return;
        }

        try
        {
            await Host.Updater.CheckAsync(manual: false);
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"Background update check failed: {ex.Message}");
        }
    }

    private async Task SyncCompanionApkQuietlyAsync()
    {
        try
        {
            await Host.Updater.SyncCompanionApkAsync();
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"Background companion APK sync failed: {ex.Message}");
        }
    }

    internal NativeMenuItem? FindTrayUpdateMenuItem() =>
        TrayIcon.GetIcons(this)?.FirstOrDefault()?.Menu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(i => string.Equals(i.CommandParameter as string, "update", StringComparison.Ordinal));

    private void RefreshTrayUpdateMenuItem(DesktopUpdateSnapshot snapshot)
    {
        if (FindTrayUpdateMenuItem() is not { } item)
            return;

        if (snapshot.IsChecking)
        {
            item.Header = Localizer.Get(LocKeys.Tray_CheckingUpdates);
            item.IsEnabled = false;
        }
        else if (snapshot.IsApplying)
        {
            item.Header = Localizer.Get(LocKeys.Tray_Applying);
            item.IsEnabled = false;
        }
        else if (snapshot.IsDownloading)
        {
            var progress = snapshot.DownloadProgress;
            if (progress?.TotalBytes is > 0)
            {
                var pct = (int)Math.Round(Math.Clamp((double)progress.ReceivedBytes / progress.TotalBytes.Value, 0, 1) * 100);
                item.Header = Localizer.Get(LocKeys.Tray_UpdatingPct, pct);
            }
            else
            {
                item.Header = Localizer.Get(LocKeys.Tray_Updating);
            }
            item.IsEnabled = false;
        }
        else if (snapshot.IsReadyToInstall && snapshot.StagedUpdate is { } staged)
        {
            item.Header = Localizer.Get(LocKeys.Tray_UpdateReady, staged.DisplayVersion);
            item.IsEnabled = true;
        }
        else if (snapshot.Available is { } available)
        {
            item.Header = Localizer.Get(LocKeys.Tray_UpdateAvailable, available.Manifest.DisplayVersion);
            item.IsEnabled = true;
        }
        else
        {
            item.Header = Localizer.Get(LocKeys.Tray_CheckUpdates);
            item.IsEnabled = true;
        }
    }

    private void OnUpdateStateChanged(DesktopUpdateSnapshot snapshot) => Dispatcher.UIThread.Post(() =>
    {
        if (_exiting)
            return;
        RefreshTrayUpdateMenuItem(snapshot);
        RefreshBrowserUpdateAction(snapshot);
        if (snapshot.IsReadyToInstall)
            _ = EvaluateIdleAutoUpdateAsync();
    });

    private void OnUpdateAvailableChanged(UpdateCheckResult? available) => Dispatcher.UIThread.Post(() =>
    {
        if (_exiting)
            return;
        RefreshBrowserUpdateAction(Host.Updater.Snapshot);
        _ = UpdateBackgroundStateAsync();
    });

    private void RefreshBrowserUpdateAction(DesktopUpdateSnapshot snapshot)
    {
        if (Browser?.Browser is not { } vm)
            return;
        vm.Update = CreateBrowserUpdateAction(snapshot);
    }

    private PageAction? CreateBrowserUpdateAction(DesktopUpdateSnapshot snapshot)
    {
        if (snapshot.IsReadyToInstall && snapshot.StagedUpdate is { } staged)
        {
            return new PageAction(Localizer.Get(LocKeys.Update_ActionReadyLabel, staged.DisplayVersion), () =>
            {
                _ = ApplyAvailableUpdateAsync();
                return Task.CompletedTask;
            });
        }

        if (snapshot.IsDownloading && snapshot.Available is { } downloading)
        {
            var progress = snapshot.DownloadProgress;
            var label = progress?.TotalBytes is > 0
                ? Localizer.Get(LocKeys.Tray_UpdatingPct, (int)Math.Round(Math.Clamp((double)progress.ReceivedBytes / progress.TotalBytes.Value, 0, 1) * 100))
                : Localizer.Get(LocKeys.Update_DownloadingToast, downloading.Manifest.DisplayVersion);
            return new PageAction(label, () =>
            {
                ShowMainWindow(selectStatusTab: true);
                return Task.CompletedTask;
            });
        }

        if (snapshot.Available is { } available)
        {
            return new PageAction(Localizer.Get(LocKeys.Update_ActionLabel, available.Manifest.DisplayVersion), () =>
            {
                ShowMainWindow(selectStatusTab: true);
                _ = ApplyAvailableUpdateAsync(available);
                return Task.CompletedTask;
            });
        }

        return null;
    }

    internal DesktopAutoUpdateIdleState CaptureAutoUpdateIdleState(ServerStatus status, int activeSyncCount)
    {
        var hasVisibleBrowser = Browser is { IsVisible: true }
            || Desktop.Windows.OfType<BrowserWindow>().Any(w => w.IsVisible);
        var hasVisibleInteractive = Desktop.MainWindow is { IsVisible: true }
            || AboutWindow.Current is { IsVisible: true }
            || ServerMobileDownloadWindow.Current is { IsVisible: true }
            || CurrentLanPairingWindow is { IsVisible: true }
            || CurrentFolderSetupWindow is { IsVisible: true }
            || Desktop.Windows.Any(w => w is not BrowserWindow && w.IsVisible);
        var clientActive = Host.Server.ActiveApiRequests > 0
            || (Host.Server.LastPhoneRequest is { } lastReq && DateTimeOffset.Now - lastReq < AutoUpdateClientActivityCooldown);

        return new DesktopAutoUpdateIdleState(
            AutoDownloadEnabled: Host.Server.Settings.AutoDownloadUpdates,
            IsDevBuild: AppVersion.IsDev,
            BrowserWindowOpen: hasVisibleBrowser,
            InteractiveWindowOpen: hasVisibleInteractive,
            Scanning: status.Scanning,
            ActiveImageWorkers: status.ImageWorkers,
            VideoConversionActive: Host.Server.Videos?.IsConverting == true,
            ContentIndexingActive: status.ContentDevice.Length > 0,
            FaceProcessingActive: status.FaceDevice.Length > 0 || status.FacesGrouping,
            SyncActive: activeSyncCount > 0,
            ClientRequestActive: clientActive,
            ModelInstallActive: Host.Models.Running,
            CompanionApkSyncActive: Host.Updater.IsCompanionSyncing);
    }

    internal async Task EvaluateIdleAutoUpdateAsync(ServerStatus? precomputedStatus = null, int? precomputedActiveSyncCount = null)
    {
        if (_exiting || !Host.Server.Settings.AutoDownloadUpdates || !Host.Updater.Snapshot.IsReadyToInstall)
            return;
        if (Interlocked.CompareExchange(ref _idleApplyCheckInFlight, 1, 0) != 0)
            return;

        try
        {
            var status = precomputedStatus ?? await Task.Run(Host.Server.GetStatus);
            var activeSyncCount = precomputedActiveSyncCount ?? SyncStatusFormatter.BuildActiveSessions(
                Host.Server.Sync.GetStatuses(),
                Host.Server.MeshSync.GetActiveSyncs()).Count;

            if (_exiting || !Host.Updater.Snapshot.IsReadyToInstall)
                return;

            var idleState = await Dispatcher.UIThread.InvokeAsync(() => CaptureAutoUpdateIdleState(status, activeSyncCount));
            await Host.Updater.TryAutoApplyIfIdleAsync(idleState, PrepareForSelfUpdateAsync);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Idle auto-update evaluation failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _idleApplyCheckInFlight, 0);
        }
    }

    public async Task ApplyAvailableUpdateAsync(UpdateCheckResult? specific = null)
    {
        var check = specific ?? Host.Updater.Available;
        if (check is null || Host.Updater.Snapshot.IsApplying)
            return;

        try
        {
            await Host.Updater.DownloadAndApplyAsync(check, PrepareForSelfUpdateAsync);
        }
        catch (OperationCanceledException)
        {
            Log.ZLogInformation($"Desktop update cancelled by user");
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Desktop update apply failed");
        }
    }

    public async Task ManualCheckAndUpdateAsync()
    {
        if (_exiting || Host.Updater.Snapshot.IsBusy)
            return;

        try
        {
            await Host.Updater.ManualCheckAndUpdateAsync(PrepareForSelfUpdateAsync);
        }
        catch (OperationCanceledException)
        {
            Log.ZLogInformation($"Manual desktop update cancelled by user");
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Manual desktop update failed");
        }
    }

    internal async Task TriggerTrayUpdateActionAsync(bool autoApply = true)
    {
        if (_exiting)
            return;

        ShowMainWindow(selectStatusTab: true);
        var snapshot = Host.Updater.Snapshot;
        if (snapshot.IsBusy)
            return;

        if (!autoApply)
        {
            await Host.Updater.CheckWithCompanionAsync(manual: true);
            return;
        }

        if (snapshot.Available is { } available)
        {
            await ApplyAvailableUpdateAsync(available);
            return;
        }

        await ManualCheckAndUpdateAsync();
    }

    private async Task<AboutUpdateInfo> CheckUpdateForAboutAsync(CancellationToken ct)
    {
        var outcome = await Host.Updater.CheckWithCompanionAsync(manual: true, ct);
        var companion = outcome.Companion;
        var apkNote = companion switch
        {
            { Downloaded: true } => Localizer.Get(LocKeys.Update_CompanionUpdated, companion.Release.VersionName),
            { Release: var rel } => Localizer.Get(LocKeys.Update_CompanionUpToDate, rel.VersionName),
            _ => "",
        };

        if (outcome.DesktopError is not null)
        {
            if (companion is not null)
                return new AboutUpdateInfo(false, Localizer.Get(LocKeys.Update_DesktopCheckFailedWithApk, outcome.DesktopError.Message, apkNote), null, null);
            throw outcome.DesktopError;
        }

        var check = outcome.Desktop;
        if (check is null)
            return new AboutUpdateInfo(false, string.IsNullOrEmpty(apkNote)
                ? Localizer.Get(LocKeys.Update_AlreadyLatestSimple, AppVersion.DisplayText)
                : Localizer.Get(LocKeys.Update_AlreadyLatest, AppVersion.DisplayText, apkNote), null, null);

        var sourceLabel = AppLocalization.SourceDisplayName(check.ManifestSource.Name);
        var sizeText = check.Manifest.Size > 0 ? Localizer.Get(LocKeys.Update_SizeSuffix, check.Manifest.Size / (1024.0 * 1024.0)) : "";
        var summary = AppVersion.IsDev
            ? Localizer.Get(LocKeys.Update_DevFound, check.Manifest.DisplayVersion, sourceLabel, sizeText)
            : Localizer.Get(LocKeys.Update_ReleaseFound, check.Manifest.DisplayVersion, AppVersion.DisplayText, sourceLabel, sizeText);
        return new AboutUpdateInfo(
            HasUpdate: true,
            Summary: summary,
            Notes: check.Manifest.Notes,
            ApplyAsync: (progress, applyCt) => Host.Updater.DownloadAndApplyAsync(check, PrepareForSelfUpdateAsync, progress, applyCt));
    }

    private async Task PrepareForSelfUpdateAsync()
    {
        _exiting = true;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _statusTimer.Stop();
            _companionSyncTimer.Stop();
            _updateCheckTimer.Stop();
            SleepGuard.Update(false);
            DebugMcpServer.Stop();
            AboutWindow.Current?.Close();
            ServerMobileDownloadWindow.Current?.Close();
            Desktop.MainWindow?.Close();
            Browser?.Close();
        });
        await JeekPhoto.Client.Controls.VideoPlayer.StopAllAsync();
        await Host.StopAsync();
    }

    private void OnPairClicked(object? sender, EventArgs e) => ShowPairing();

    private void OnSyncClicked(object? sender, EventArgs e) => ShowSync();

    private void OnSettingsClicked(object? sender, EventArgs e) => ShowSettings();

    private void OnMobileDownloadClicked(object? sender, EventArgs e) => ShowMobileDownload();

    private void OnCheckUpdatesClicked(object? sender, EventArgs e) => _ = TriggerTrayUpdateActionAsync();

    private void OnAboutClicked(object? sender, EventArgs e) => ShowAbout();

    /// <summary>Opens the management window with a new app download link on top.</summary>
    public DownloadLinkWindow? ShowDownloadLink()
    {
        ShowMainWindow();
        return (Desktop.MainWindow as MainWindow)?.ShowDownloadLink();
    }

    private void OnTrayIconClicked(object? sender, EventArgs e) => ShowBrowser();

    private void OnBrowseClicked(object? sender, EventArgs e) => ShowBrowser();

    private bool _creatingBrowser;

    /// <summary>The photo browser over this computer's library (in process, no network); one window.</summary>
    public BrowserWindow? Browser { get; private set; }

    public BrowserWindow? ShowBrowser()
    {
        if (_exiting || _creatingBrowser)
            return Browser;
        if (Browser is not { } window)
        {
            _creatingBrowser = true;
            try
            {
                var session = new BrowserSession(new LocalPhotoSource(Host.Server), Path.Combine(Host.Paths.DataDirectory, "Browser.json"));
                var vm = new BrowserViewModel(session)
                {
                    SyncAction = new PageAction(Localizer.Get(LocKeys.Nav_Sync), () =>
                    {
                        ShowSync();
                        return Task.CompletedTask;
                    }),
                    SettingsAction = new PageAction(Localizer.Get(LocKeys.Nav_Settings), () =>
                    {
                        ShowSettings();
                        return Task.CompletedTask;
                    }),
                    MobileDownloadAction = new PageAction(Localizer.Get(LocKeys.TopBar_MobileDownloadTip), () =>
                    {
                        ShowMobileDownload(Browser);
                        return Task.CompletedTask;
                    }),
                    AboutAction = new PageAction(Localizer.Get(LocKeys.TopBar_AboutTip), () =>
                    {
                        ShowAbout(Browser);
                        return Task.CompletedTask;
                    }),
                    Update = CreateBrowserUpdateAction(Host.Updater.Snapshot),
                };
                window = new BrowserWindow(vm, DebugInstanceContext.DecorateTitle(Localizer.Get(LocKeys.Browser_WindowTitle)))
                {
                    Icon = AppWindowIcon,
                };
                WindowMaximizedTracker.Attach(
                    window,
                    Host.Preferences.Machine.BrowserWindowMaximized,
                    maximized => Host.Preferences.UpdateMachine(m => m.BrowserWindowMaximized = maximized));
            }
            finally
            {
                _creatingBrowser = false;
            }
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(Browser, window))
                    Browser = null;
                _ = EvaluateIdleAutoUpdateAsync();
            };
            Browser = window;
            RefreshBrowserSyncIndicator();
        }

        WindowMaximizedTracker.ShowAndRestore(window);
        return window;
    }

    private void OnOpenClicked(object? sender, EventArgs e) => ShowMainWindow();

    private void OnOpenLogsClicked(object? sender, EventArgs e)
    {
        var logs = Path.Combine(AppContext.BaseDirectory, "Logs");
        Directory.CreateDirectory(logs);
        Process.Start(new ProcessStartInfo { FileName = logs, UseShellExecute = true });
    }

    private void OnExitClicked(object? sender, EventArgs e) => _ = ExitAsync();

    private void OnPauseClicked(object? sender, EventArgs e)
    {
        if (sender is NativeMenuItem item)
            SetGenerationPaused(!Host.Server.GenerationPaused, item);
    }

    /// <summary>Pauses or resumes background image generation and keeps the tray check mark in sync.</summary>
    public void SetGenerationPaused(bool paused, NativeMenuItem? item = null)
    {
        Host.Server.GenerationPaused = paused;
        item ??= TrayIcon.GetIcons(this)?.FirstOrDefault()?.Menu?.Items.OfType<NativeMenuItem>()
            .FirstOrDefault(i => i.ToggleType != default);
        if (item is not null)
            item.IsChecked = paused;
    }
}
