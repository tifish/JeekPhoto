using Avalonia.Controls;
using Avalonia.Styling;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>The photo browser in a window of its own, following the app theme.</summary>
public sealed class BrowserWindow : Window
{
    public BrowserWindow(BrowserViewModel browser, string title)
    {
        Title = title;
        Width = 1200;
        Height = 720;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowPlacement.Attach(this);
        DataContext = browser;
        Content = new BrowserView { Name = "Browser" };
        Closed += (_, _) => browser.Dispose();
        Closing += OnClosing;
    }

    private bool _videosStopped;
    private bool _closing;

    /// <summary>A playing video is stopped before its window goes away with this one.</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_videosStopped)
            return;
        e.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        WindowMaximizedTracker.FreezeAndFlush(this);
        try
        {
            if (Browser.Viewer is { } viewer)
                await viewer.SendTurnAsync();
            Browser.CloseViewer();
            await Task.Delay(50);
            await Controls.VideoPlayer.StopAllAsync();
        }
        catch (Exception)
        {
        }
        _videosStopped = true;
        Close();
    }

    public BrowserViewModel Browser => (BrowserViewModel)DataContext!;
}
