using Avalonia.Controls;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Remote;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

public partial class OfflineView : PageView
{
    public OfflineView()
    {
        InitializeComponent();
        ChainFocus(SetsGrid);
        SetsGrid.CardInvoked += (_, e) =>
        {
            if (Page is OfflineViewModel vm && e.Card.Tag is OfflineSet set)
                vm.Open(set);
        };
        SetsGrid.CardContextRequested += (_, e) =>
        {
            if (Page is not OfflineViewModel vm || e.Card.Tag is not OfflineSet set)
                return;
            var delete = new MenuItem { Header = Localizer.Get(LocKeys.Offline_DeleteEllipsis) };
            delete.Click += async (_, _) =>
            {
                if (await Dialogs.ConfirmAsync(this, Localizer.Get(LocKeys.Offline_DeleteTitle), Localizer.Get(LocKeys.Offline_DeletePrompt, set.Title), Localizer.Get(LocKeys.Common_Delete)))
                    vm.Delete(set);
            };
            GridActions.Open(new ContextMenu { ItemsSource = new[] { delete } }, SetsGrid, e.FromKeyboard ? e.Position : null);
        };
    }

    protected override ScrollViewer? Scroller => ScrollerControl;
}
