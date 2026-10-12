using Avalonia.Controls;
using Avalonia.Interactivity;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

public partial class FolderPageView : PageView
{
    public FolderPageView()
    {
        InitializeComponent();
        GridActions.Attach(Grid, () => Vm);
        ChainFocus(Folders, Grid);
        Folders.CardInvoked += (_, e) =>
        {
            if (Vm is { } vm && e.Card.Tag is FolderSummary folder)
                vm.Browser.PushFolder(folder.Id);
        };
    }

    private FolderPageViewModel? Vm => Page as FolderPageViewModel;

    protected override ScrollViewer? Scroller => ScrollerControl;

    protected override MediaGrid? MainGrid => Grid;

    /// <summary>"Show in folder" waits for the folder to load.</summary>
    protected override bool CanLocate => Vm is { Detail: not null };

    private async void OnKeepOfflineClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            await vm.KeepOfflineAsync();
    }

    private void OnCrumbClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long id } && Vm is { } vm)
            vm.Browser.OpenFolder(id);
    }
}
