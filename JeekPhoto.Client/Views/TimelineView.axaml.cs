using Avalonia.Controls;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

public partial class TimelineView : PageView
{
    public TimelineView()
    {
        InitializeComponent();
        GridActions.Attach(Grid, () => Page);
        // A day's header keeps the day offline (remote only).
        Grid.HeaderInvoked += async (_, e) =>
        {
            if (Page is TimelineViewModel { Browser.CanKeepOffline: true } timeline && e.Section.Tag is string day)
                await timeline.KeepDayOfflineAsync(day);
        };
    }

    protected override ScrollViewer? Scroller => ScrollerControl;

    protected override void OnPageShown(PageViewModel page) => Jump();

    protected override void OnPageChanged(PageViewModel page, string? property)
    {
        if (property is nameof(TimelineViewModel.PendingJump) or nameof(TimelineViewModel.Sections))
            Jump();
    }

    /// <summary>"Show in timeline": goes to the item's day, loading its month first.</summary>
    private void Jump()
    {
        if (Page is not TimelineViewModel { Sections.Count: > 0 } timeline)
            return;
        GridActions.TryJump(Grid, timeline, async item =>
        {
            var day = item.TakenAt.Length >= 10 ? item.TakenAt[..10] : item.TakenAt;
            var section = timeline.Sections.ToList().FindIndex(s => (string?)s.Tag == day);
            if (section < 0)
                return null;
            var items = await timeline.LoadDayAsync(day);
            var index = items?.ToList().FindIndex(i => i.Id == item.Id) ?? -1;
            return (section, Math.Max(0, index));
        });
    }
}
