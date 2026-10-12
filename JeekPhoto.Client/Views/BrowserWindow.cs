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
    }

    public BrowserViewModel Browser => (BrowserViewModel)DataContext!;
}
