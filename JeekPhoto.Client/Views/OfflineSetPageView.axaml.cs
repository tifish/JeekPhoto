using Avalonia.Controls;
using Avalonia.Interactivity;
using Jeek.Avalonia.Localization;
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
        if (!await Dialogs.ConfirmAsync(this, Localizer.Get(LocKeys.Offline_DeleteTitle), Localizer.Get(LocKeys.Offline_DeletePrompt, vm.Set.Title), Localizer.Get(LocKeys.Common_Delete)))
            return;
        vm.Session.Source.Offline?.Remove(vm.Set.Id);
        vm.Browser.GoBack();
    }
}
