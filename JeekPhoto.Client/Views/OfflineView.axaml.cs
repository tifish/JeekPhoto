using Avalonia.Controls;

namespace JeekPhoto.Client.Views;

public partial class OfflineView : PageView
{
    public OfflineView()
    {
        InitializeComponent();
    }

    protected override ScrollViewer? Scroller => ScrollerControl;
}
