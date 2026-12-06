using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using JeekPhoto.Client;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Client.Views;
using JeekPhoto.Core;
using JeekPhoto.Services;
using JeekPhoto.ViewModels;
using JeekPhoto.Views;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto;

public partial class App : Application
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(App));
    private bool _exiting;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    /// <summary>Text of the tray icon tooltip, e.g. "JeekPhoto · 生成缩略图，剩余 1,234".</summary>
    public string TrayText { get; private set; } = "JeekPhoto";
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
            Program.ActivationRequested += () => Dispatcher.UIThread.Post(ShowMainWindow);
            _statusTimer.Tick += (_, _) => _ = UpdateBackgroundStateAsync();
            _statusTimer.Start();
            _ = StartServerAsync(showWindow: Host.IsFirstRun);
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
        (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;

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

        var activityPaused = status.GenerationPaused || Host.Governor.AllowedParallelism(1) == 0;
        TrayText = !status.Listening ? $"JeekPhoto · 未运行：{status.ListenError}"
            : activeSync is not null ? $"JeekPhoto · 正在同步 {activeSync.DeviceName}（{(activeSync.Total > 0 ? $"{activeSync.Done}/{activeSync.Total}" : activeSync.Phase)}）"
            : status.LastScanError is { Length: > 0 } error ? $"JeekPhoto · 扫描出错：{error}"
            : activityPaused ? $"JeekPhoto · {(status.GenerationPaused ? "后台处理已手动暂停" : Host.Governor.Describe())}"
            : status.Scanning ? "JeekPhoto · 正在扫描照片"
            : status.GenerationPaused && status.ImagesPending > 0 ? $"JeekPhoto · 已暂停，缩略图剩余 {status.ImagesPending:N0}"
            : status.ImagesPending > 0 ? $"JeekPhoto · 生成缩略图，剩余 {status.ImagesPending:N0}"
            : status.VideosPending > 0 ? $"JeekPhoto · 转换视频，剩余 {status.VideosPending:N0}"
            : status.ContentPending > 0 && !status.GenerationPaused ? $"JeekPhoto · 识别画面，剩余 {status.ContentPending:N0}"
            : status.FacesPending > 0 && !status.GenerationPaused ? $"JeekPhoto · 识别人脸，剩余 {status.FacesPending:N0}"
            : status.FacesGrouping ? "JeekPhoto · 正在给人脸分组"
            : $"JeekPhoto · 照片 {status.PhotoCount:N0}，视频 {status.VideoCount:N0}";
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
        SleepGuard.Update(false);
        DebugMcpServer.Stop();
        Desktop.MainWindow?.Close();
        Browser?.Close();
        await Host.StopAsync();
        Desktop.Shutdown();
    }

    /// <summary>Opens the management window with the pairing QR code on top.</summary>
    public PairingWindow? ShowPairing()
    {
        ShowMainWindow();
        return (Desktop.MainWindow as MainWindow)?.ShowPairing();
    }

    private void OnPairClicked(object? sender, EventArgs e) => ShowPairing();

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
                window = new BrowserWindow(new BrowserViewModel(session), DebugInstanceContext.DecorateTitle("JeekPhoto · 浏览照片"))
                {
                    Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://JeekPhoto/Assets/Icon.ico"))),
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
