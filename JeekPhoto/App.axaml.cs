using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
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
            McpAdapterInstaller.Install();
            DebugMcpServer.Start();
            Program.ActivationRequested += () => Dispatcher.UIThread.Post(ShowMainWindow);
            _statusTimer.Tick += (_, _) => UpdateBackgroundState();
            _statusTimer.Start();
            _ = StartServerAsync(showWindow: Host.IsFirstRun);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartServerAsync(bool showWindow)
    {
        await Host.StartAsync();
        UpdateBackgroundState();
        if (showWindow)
            ShowMainWindow();
    }

    private IClassicDesktopStyleApplicationLifetime Desktop =>
        (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;

    public void ShowMainWindow()
    {
        if (_exiting)
            return;
        if (Desktop.MainWindow is not MainWindow window)
        {
            window = new MainWindow { DataContext = new MainWindowViewModel(Host) };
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

    /// <summary>Refreshes the tray tooltip and keeps the computer awake while it is needed.</summary>
    public void UpdateBackgroundState()
    {
        var status = Host.Server.GetStatus();
        var phoneActive = Host.Server.LastPhoneRequest is { } last && DateTimeOffset.Now - last < TimeSpan.FromMinutes(10);
        SleepGuard.Update(phoneActive || status.ImageWorkers > 0 || status.Scanning);

        TrayText = !status.Listening ? $"JeekPhoto · 未运行：{status.ListenError}"
            : status.LastScanError is { Length: > 0 } error ? $"JeekPhoto · 扫描出错：{error}"
            : status.Scanning ? "JeekPhoto · 正在扫描照片"
            : status.GenerationPaused && status.ImagesPending > 0 ? $"JeekPhoto · 已暂停，缩略图剩余 {status.ImagesPending:N0}"
            : status.ImagesPending > 0 ? $"JeekPhoto · 生成缩略图，剩余 {status.ImagesPending:N0}"
            : status.VideosPending > 0 ? $"JeekPhoto · 转换视频，剩余 {status.VideosPending:N0}"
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

    private void OnTrayIconClicked(object? sender, EventArgs e) => ShowMainWindow();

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
