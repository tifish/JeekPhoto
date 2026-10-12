using Avalonia.Controls;
using Avalonia.Styling;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>The photo browser in a window of its own, dark like the phone's viewer.</summary>
public sealed class BrowserWindow : Window
{
    public BrowserWindow(BrowserViewModel browser, string title)
    {
        Title = title;
        Width = 1320;
        Height = 880;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        RequestedThemeVariant = ThemeVariant.Dark;
        DataContext = browser;
        Content = new BrowserView { Name = "Browser" };
        Closed += (_, _) => browser.Dispose();
        Closing += OnClosing;
    }

    private bool _videosStopped;

    /// <summary>A playing video is stopped before its window goes away with this one.</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_videosStopped)
            return;
        e.Cancel = true;
        Browser.CloseViewer();
        await Task.Delay(50);
        await Controls.VideoPlayer.StopAllAsync();
        _videosStopped = true;
        Close();
    }

    public BrowserViewModel Browser => (BrowserViewModel)DataContext!;
}
