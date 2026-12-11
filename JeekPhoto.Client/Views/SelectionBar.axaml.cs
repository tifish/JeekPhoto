using Avalonia.Controls;
using Avalonia.Interactivity;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>Shown over a grid while items are selected: how many, what to do with them, and clearing.</summary>
public partial class SelectionBar : UserControl
{
    public SelectionBar()
    {
        InitializeComponent();
    }

    private async void OnActionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PageAction action })
            await action.Run();
    }

    private void OnClearClicked(object? sender, RoutedEventArgs e) => (DataContext as PageViewModel)?.ClearSelection();

    private void OnSelectAllClicked(object? sender, RoutedEventArgs e) => (DataContext as PageViewModel)?.SelectAll();
}
