using Avalonia.Controls;
using Avalonia.Interactivity;
using Jeek.Avalonia.Localization;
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
        Folders.CardContextRequested += (_, e) =>
        {
            if (Vm is not { } vm || e.Card.Tag is not FolderSummary folder || folder.Id <= 0)
                return;
            var rename = new MenuItem { Header = Localizer.Get(LocKeys.Folder_CtxRename) };
            rename.Click += (_, _) => _ = vm.Browser.RenameFolderAsync(folder);
            var move = new MenuItem { Header = Localizer.Get(LocKeys.Folder_CtxMove) };
            move.Click += (_, _) => _ = vm.Browser.MoveFolderAsync(folder);
            var delete = new MenuItem { Header = Localizer.Get(LocKeys.Common_MoveToRecycleBinEllipsis) };
            delete.Click += (_, _) => _ = vm.Browser.DeleteFolderAsync(folder);
            var menu = new ContextMenu { ItemsSource = new Control[] { rename, move, new Separator(), delete } };
            GridActions.Open(menu, Folders, e.FromKeyboard ? e.Position : null);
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

    private async void OnRenameFolderClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            await vm.RenameThisFolderAsync();
    }

    private async void OnMoveFolderClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            await vm.MoveThisFolderAsync();
    }

    private async void OnDeleteFolderClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            await vm.DeleteThisFolderAsync();
    }

    private void OnCrumbClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long id } && Vm is { } vm)
            vm.Browser.OpenFolder(id);
    }
}
