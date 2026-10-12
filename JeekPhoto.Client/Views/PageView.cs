using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>
/// Base of the page views. The page host reuses one view for pages of the same kind (folder after
/// folder), so the scroll position is kept per page model and put back when it is shown again,
/// and property changes are followed for the current model only.
/// </summary>
public abstract class PageView : UserControl
{
    private PageViewModel? _page;

    protected PageViewModel? Page => _page;

    /// <summary>The page's scroller, whose position is kept per page.</summary>
    protected abstract ScrollViewer? Scroller { get; }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_page is { } old)
        {
            old.PropertyChanged -= OnPagePropertyChanged;
            if (Scroller is { } scroller)
                old.ScrollOffset = scroller.Offset;
        }

        _page = DataContext as PageViewModel;
        if (_page is not { } page)
            return;
        page.PropertyChanged += OnPagePropertyChanged;
        var offset = page.ScrollOffset;
        // After the layout pass that measures the new page.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_page, page) && Scroller is { } s)
                s.Offset = offset;
            OnPageShown(page);
        }, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_page is { } page && Scroller is { } scroller)
            page.ScrollOffset = scroller.Offset;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _page))
            OnPageChanged(_page!, e.PropertyName);
    }

    /// <summary>The page is shown and scrolled back to where it was.</summary>
    protected virtual void OnPageShown(PageViewModel page)
    {
    }

    /// <summary>A property of the shown page changed.</summary>
    protected virtual void OnPageChanged(PageViewModel page, string? property)
    {
    }
}
