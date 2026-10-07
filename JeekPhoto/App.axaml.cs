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
            _ = StartServerAsync(showWindow: Host.IsFirstRun);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartServerAsync(bool showWindow)
    {
        await Host.StartAsync();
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

    public async Task ExitAsync()
    {
        if (_exiting)
            return;
        _exiting = true;
        Log.ZLogInformation($"Exit requested");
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
