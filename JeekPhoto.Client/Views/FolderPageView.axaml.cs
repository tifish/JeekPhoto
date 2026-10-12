using Avalonia.Controls;
using Avalonia.Interactivity;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

public partial class FolderPageView : PageView
{
    public FolderPageView()
    {
        InitializeComponent();
        GridActions.Attach(Grid, () => Vm);
        Folders.CardInvoked += (_, e) =>
        {
            if (Vm is { } vm && e.Card.Tag is FolderSummary folder)
                vm.Browser.PushFolder(folder.Id);
        };
    }

    private FolderPageViewModel? Vm => Page as FolderPageViewModel;

    protected override ScrollViewer? Scroller => ScrollerControl;

    protected override void OnPageShown(PageViewModel page) => Jump();

    protected override void OnPageChanged(PageViewModel page, string? property)
    {
        if (property is nameof(FolderPageViewModel.PendingJump) or nameof(FolderPageViewModel.Sections))
            Jump();
    }

    /// <summary>"Show in folder": once the folder has loaded, scroll to the item.</summary>
    private void Jump()
    {
        if (Vm is { Detail: not null } vm)
            GridActions.TryJump(Grid, vm, item => Task.FromResult(GridActions.Find(vm.Sections, item.Id)));
    }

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
