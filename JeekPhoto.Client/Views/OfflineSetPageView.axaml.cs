using Avalonia.Controls;
using Avalonia.Interactivity;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

public partial class OfflineSetPageView : PageView
{
    public OfflineSetPageView()
    {
        InitializeComponent();
        GridActions.Attach(Grid, () => Page);
        ChainFocus(Grid);
    }

    protected override ScrollViewer? Scroller => ScrollerControl;

    protected override Controls.MediaGrid? MainGrid => Grid;

    private async void OnDeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (Page is not OfflineSetPageViewModel { } vm)
            return;
        if (!await Dialogs.ConfirmAsync(this, "删除离线内容", $"从这台电脑上删除“{vm.Set.Title}”的离线副本？服务器上的照片不受影响。", "删除"))
            return;
        vm.Session.Source.Offline?.Remove(vm.Set.Id);
        vm.Browser.GoBack();
    }
}
