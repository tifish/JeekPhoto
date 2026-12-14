using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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
    private bool _exiting;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _companionSyncTimer = new() { Interval = TimeSpan.FromMinutes(30) };

    /// <summary>Text of the tray icon tooltip, e.g. "JeekPhoto · 生成缩略图，剩余 1,234" (dev builds include build timestamp).</summary>
    public string TrayText { get; private set; } = AppVersion.TrayBrandText;
    public AppHost Host { get; private set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Closing the window only hides it; the server keeps running until Exit in the tray.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Host = new AppHost();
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
            if (TrayIcon.GetIcons(this)?.FirstOrDefault() is { } trayIcon)
                trayIcon.ToolTipText = TrayText;
            Program.ActivationRequested += () => Dispatcher.UIThread.Post(ShowMainWindow);
            Host.Updater.AvailableChanged += OnUpdateAvailableChanged;
            Host.Server.LanPairing.SessionRequested += session => Dispatcher.UIThread.Post(() => ShowLanPairingRequest(session));
            _statusTimer.Tick += (_, _) => _ = UpdateBackgroundStateAsync();
            _statusTimer.Start();
            _companionSyncTimer.Tick += (_, _) => _ = SyncCompanionApkQuietlyAsync();
            _companionSyncTimer.Start();
            _ = StartServerAsync(showWindow: Host.IsFirstRun);
            _ = CheckForUpdatesQuietlyAsync();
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

    public void ShowMainWindow()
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
            };
        }

        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private bool _updatingState;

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
        var activeSync = Host.Server.Sync.GetStatuses().FirstOrDefault(s => s.Active);
        // The content model stays loaded only while there are items to recognize.
        SleepGuard.Update(phoneActive || activeSync is not null || status.ImageWorkers > 0 || status.Scanning || status.ContentDevice.Length > 0 || status.FaceDevice.Length > 0 || status.FacesGrouping);

        var brand = AppVersion.TrayBrandText;
        var activityPaused = status.GenerationPaused || Host.Governor.AllowedParallelism(1) == 0;
        TrayText = !status.ServerEnabled ? $"{brand} · 照片 {status.PhotoCount:N0}，视频 {status.VideoCount:N0}（服务端口已关闭）"
            : !status.Listening ? $"{brand} · 未运行：{status.ListenError}"
            : activeSync is not null ? $"{brand} · 正在同步 {activeSync.DeviceName}（{(activeSync.Total > 0 ? $"{activeSync.Done}/{activeSync.Total}" : activeSync.Phase)}）"
            : status.LastScanError is { Length: > 0 } error ? $"{brand} · 扫描出错：{error}"
            : activityPaused ? $"{brand} · {(status.GenerationPaused ? "后台处理已手动暂停" : Host.Governor.Describe())}"
            : status.Scanning ? $"{brand} · 正在扫描照片"
            : status.ImagesPending > 0 ? $"{brand} · 生成缩略图，剩余 {status.ImagesPending:N0}"
            : status.VideosPending > 0 ? $"{brand} · 转换视频，剩余 {status.VideosPending:N0}"
            : status.ContentPending > 0 ? $"{brand} · 识别画面，剩余 {status.ContentPending:N0}"
            : status.FacesPending > 0 ? $"{brand} · 识别人脸，剩余 {status.FacesPending:N0}"
            : status.FacesGrouping ? $"{brand} · 正在给人脸分组"
            : $"{brand} · 照片 {status.PhotoCount:N0}，视频 {status.VideoCount:N0}";
        if (phoneActive)
            TrayText += "（手机正在访问）";
        if (TrayIcon.GetIcons(this)?.FirstOrDefault() is { } icon)
            icon.ToolTipText = TrayText;
    }

    public async Task ExitAsync()
    {
        if (_exiting)
            return;
        _exiting = true;
        Log.ZLogInformation($"Exit requested");
        _statusTimer.Stop();
        _companionSyncTimer.Stop();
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
    public void ShowLanPairingRequest(JeekPhoto.Core.Security.LanPairingSessionSnapshot session)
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
        };
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>Opens the post-pairing sync folder setup prompt defaulting to Desktop\照片 and Desktop\截图.</summary>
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
        };
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>Opens the management window directly on the Sync tab.</summary>
    public void ShowSync(string? section = null)
    {
        ShowMainWindow();
        (Desktop.MainWindow as MainWindow)?.ShowSync(section);
    }

    /// <summary>Opens the management window directly on the Settings tab.</summary>
    public void ShowSettings()
    {
        ShowMainWindow();
        (Desktop.MainWindow as MainWindow)?.ShowSettings();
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
    public AboutWindow ShowAbout(Window? owner = null) =>
        AboutWindow.ShowFor(
            owner ?? ActiveWindowOrNull(),
            AppWindowIcon,
            appName: "JeekPhoto",
            subtitle: "私人照片库服务与本机浏览端",
            versionDisplay: AppVersion.DisplayText,
            isDev: AppVersion.IsDev,
            buildTimeText: AppVersion.BuildTimeText,
            checkUpdateAsync: CheckUpdateForAboutAsync,
            openMobileDownload: () => ShowMobileDownload(AboutWindow.Current));

    private Window? ActiveWindowOrNull() =>
        Browser is { IsVisible: true } browser ? browser
        : Desktop.MainWindow is { IsVisible: true } main ? main
        : null;

    private async Task CheckForUpdatesQuietlyAsync()
    {
        // Always ensure local Android APK stays up to date at install/update/startup,
        // even when the PC itself has no update or is a dev build.
        var companionTask = SyncCompanionApkQuietlyAsync();
        try
        {
            await Host.Updater.CheckAsync(manual: false);
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"Background update check failed: {ex.Message}");
        }
        await companionTask;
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

    private void OnUpdateAvailableChanged(UpdateCheckResult? available)
    {
        if (available is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Browser?.Browser is { } vm)
                vm.Update = CreateBrowserUpdateAction(available);
        });
    }

    private PageAction CreateBrowserUpdateAction(UpdateCheckResult check) =>
        new($"更新到 {check.Manifest.DisplayVersion}", () =>
        {
            ShowAbout(Browser);
            return Task.CompletedTask;
        });

    private async Task<AboutUpdateInfo> CheckUpdateForAboutAsync(CancellationToken ct)
    {
        var companionTask = TrySyncCompanionApkAsync(ct);
        UpdateCheckResult? check = null;
        Exception? desktopError = null;
        try
        {
            check = await Host.Updater.CheckAsync(manual: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            desktopError = ex;
        }

        var companion = await companionTask;
        var apkNote = companion switch
        {
            { Downloaded: true } => $"本地手机端安装包已自动更新到 {companion.Release.VersionName}。",
            { Release: var rel } => $"本地手机端安装包已是最新 {rel.VersionName}。",
            _ => "",
        };

        if (desktopError is not null)
        {
            if (companion is not null)
                return new AboutUpdateInfo(false, $"PC 端检查更新失败（{desktopError.Message}）。{apkNote}", null, null);
            throw desktopError;
        }

        if (check is null)
            return new AboutUpdateInfo(false, $"已是最新版本（当前 {AppVersion.DisplayText}）。{apkNote}", null, null);

        var sourceLabel = CompanionDownloadResolver.SourceDisplayName(check.ManifestSource.Name);
        var sizeText = check.Manifest.Size > 0 ? $"，大小 {check.Manifest.Size / (1024.0 * 1024.0):0.0} MB" : "";
        var summary = AppVersion.IsDev
            ? $"检测到线上最新版本 {check.Manifest.DisplayVersion}（来源：{sourceLabel}{sizeText}）。当前为开发版，点击下方按钮可覆盖升级到正式版。"
            : $"发现新版本 {check.Manifest.DisplayVersion}（当前 {AppVersion.DisplayText}，来源：{sourceLabel}{sizeText}）。";
        return new AboutUpdateInfo(
            HasUpdate: true,
            Summary: summary,
            Notes: check.Manifest.Notes,
            ApplyAsync: (progress, applyCt) => Host.Updater.DownloadAndApplyAsync(check, PrepareForSelfUpdateAsync, progress, applyCt));
    }

    private async Task<CompanionSyncResult?> TrySyncCompanionApkAsync(CancellationToken ct)
    {
        try
        {
            return await Host.Updater.SyncCompanionApkAsync(cancellationToken: ct);
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"Companion APK sync during manual check failed: {ex.Message}");
            return null;
        }
    }

    private async Task PrepareForSelfUpdateAsync()
    {
        _exiting = true;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _statusTimer.Stop();
            _companionSyncTimer.Stop();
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

    private void OnMobileDownloadClicked(object? sender, EventArgs e) => ShowMobileDownload();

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
                    SyncAction = new PageAction("同步", () =>
                    {
                        ShowSync();
                        return Task.CompletedTask;
                    }),
                    SettingsAction = new PageAction("设置", () =>
                    {
                        ShowSettings();
                        return Task.CompletedTask;
                    }),
                    MobileDownloadAction = new PageAction("扫码下载手机端", () =>
                    {
                        ShowMobileDownload(Browser);
                        return Task.CompletedTask;
                    }),
                    AboutAction = new PageAction("关于与检查更新", () =>
                    {
                        ShowAbout(Browser);
                        return Task.CompletedTask;
                    }),
                    Update = Host.Updater.Available is { } available && !AppVersion.IsDev
                        ? CreateBrowserUpdateAction(available)
                        : null,
                    ApplyPhotoRootDirectory = async dir =>
                    {
                        if (!Directory.Exists(dir))
                            throw new DirectoryNotFoundException($"照片目录不存在：{dir}");
                        var updated = Host.Server.Settings.Clone();
                        updated.PhotoRoot = dir;
                        await Task.Run(() => Host.ApplySettingsAsync(updated));
                    },
                };
                window = new BrowserWindow(vm, DebugInstanceContext.DecorateTitle("JeekPhoto · 浏览照片"))
                {
                    Icon = AppWindowIcon,
                };
                vm.PickPhotoRootDirectory = async title =>
                {
                    var current = Host.Server.Settings.PhotoRoot;
                    var start = !string.IsNullOrWhiteSpace(current) && Directory.Exists(current)
                        ? await window.StorageProvider.TryGetFolderFromPathAsync(current)
                        : null;
                    var picked = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        Title = title,
                        AllowMultiple = false,
                        SuggestedStartLocation = start,
                    });
                    return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
                };
            }
            finally
            {
                _creatingBrowser = false;
            }
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(Browser, window))
                    Browser = null;
            };
            Browser = window;
        }

        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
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
            .FirstOrDefault(i => i.Header == "暂停后台生成");
        if (item is not null)
            item.IsChecked = paused;
    }
}
