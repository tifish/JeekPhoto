using Avalonia.Controls;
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
            var delete = new MenuItem { Header = "删除离线内容…" };
            delete.Click += async (_, _) =>
            {
                if (await Dialogs.ConfirmAsync(this, "删除离线内容", $"从这台电脑上删除“{set.Title}”的离线副本？服务器上的照片不受影响。", "删除"))
                    vm.Delete(set);
            };
            GridActions.Open(new ContextMenu { ItemsSource = new[] { delete } }, SetsGrid, e.FromKeyboard ? e.Position : null);
        };
    }

    protected override ScrollViewer? Scroller => ScrollerControl;
}
