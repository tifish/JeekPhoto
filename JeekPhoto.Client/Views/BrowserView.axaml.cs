using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>The browser: navigation rail, top bar, the current page, and the viewer over everything.</summary>
public partial class BrowserView : UserControl
{
    public BrowserView()
    {
        InitializeComponent();
        // Ctrl+wheel resizes the cells before the scroll viewers scroll.
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPointerPressedTunnel, RoutingStrategies.Tunnel);
    }

    private BrowserViewModel? Vm => DataContext as BrowserViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Vm is { } vm)
            vm.Confirm = (title, message, ok) => Dialogs.ConfirmAsync(this, title, message, ok);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Vm is not { Viewer: null } vm || (e.KeyModifiers & KeyModifiers.Control) == 0 || e.Delta.Y == 0)
            return;
        vm.ChangeCellSize(e.Delta.Y > 0 ? 1 : -1);
        e.Handled = true;
    }

    /// <summary>The mouse's back button goes back, like a web browser.</summary>
    private void OnPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsXButton1Pressed && Vm is { } vm)
        {
            vm.GoBack();
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Vm is not { } vm)
            return;
        if (e.Key == Key.Left && e.KeyModifiers == KeyModifiers.Alt || e.Key == Key.BrowserBack
            || e.Key == Key.Escape && vm.Viewer is null && vm.Page?.HasSelection != true)
        {
            vm.GoBack();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.Page is { HasSelection: true } page)
        {
            page.ClearSelection();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            vm.RefreshCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm?.Update is { } update)
            await update.Run();
    }

    private void OnSmallerClicked(object? sender, RoutedEventArgs e) => Vm?.ChangeCellSize(-1);

    private void OnLargerClicked(object? sender, RoutedEventArgs e) => Vm?.ChangeCellSize(1);
}
