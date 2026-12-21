using Avalonia.Controls;
using Avalonia.Interactivity;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

public partial class PhonePhotosView : PageView
{
    public PhonePhotosView()
    {
        InitializeComponent();
        GridActions.Attach(Grid, () => Page);
        ChainFocus(Grid);
        Grid.HeaderInvoked += async (_, e) =>
        {
            if (Page is not PhonePhotosViewModel vm || e.Section.Tag is not string day)
                return;
            if (e.FromHeaderAction)
            {
                if (vm.HasSelection)
                    await vm.ToggleSelectDayAsync(day);
                else if (vm.CanOrganize)
                    await vm.OrganizeDayAsync(day);
            }
            else if (vm.Browser.CanKeepOffline)
            {
                await vm.KeepDayOfflineAsync(day);
            }
        };
    }

    protected override ScrollViewer? Scroller => ScrollerControl;

    protected override MediaGrid? MainGrid => Grid;

    private void OnDeviceChipClicked(object? sender, RoutedEventArgs e)
    {
        if (Page is PhonePhotosViewModel vm && sender is Control { Tag: string deviceId })
            vm.SelectDevice(deviceId);
    }

    private void OnCategoryChipClicked(object? sender, RoutedEventArgs e)
    {
        if (Page is PhonePhotosViewModel vm && sender is Control { Tag: SyncCategory category })
            vm.SelectCategory(category);
    }
}
