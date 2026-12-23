using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

/// <summary>
/// Base of the page views. The page host reuses one view for pages of the same kind (folder after
/// folder), so the scroll position is kept per page model and put back when it is shown again,
/// and property changes are followed for the current model only.
/// For the keyboard: the page's grids form a chain the cursor walks through (albums, then the
/// folder's photos), the first of them takes the focus when the page shows, and an item to go
/// to (<see cref="PageViewModel.PendingJump"/>, or <see cref="PageViewModel.PendingFocus"/> when the
/// viewer closes) gets the cursor.
/// </summary>
public abstract class PageView : UserControl
{
    private PageViewModel? _page;
    private Control[] _chain = [];

    protected PageViewModel? Page => _page;

    /// <summary>The page's scroller, whose position is kept per page.</summary>
    protected abstract ScrollViewer? Scroller { get; }

    /// <summary>The grid items are found in for <see cref="PageViewModel.PendingJump"/> and <see cref="PageViewModel.PendingFocus"/>.</summary>
    protected virtual MediaGrid? MainGrid => null;

    /// <summary>Whether the page has loaded far enough to find its items.</summary>
    protected virtual bool CanLocate => MainGrid?.Sections is { Count: > 0 };

    /// <summary>Resolves the currently selected or focused media item for browse-view copy shortcuts.</summary>
    internal MediaItem? GetCopyTarget(Visual? focused)
    {
        if (Page is not { } page || MainGrid is not { } grid || !grid.IsEffectivelyVisible)
            return null;
        if (focused is CardGrid && !page.HasSelection)
            return null;
        var cursor = grid.CursorCell ?? (grid.IsFocused ? grid.FirstVisibleCellOrDefault() : null);
        return GridActions.ResolveCopyTarget(grid.Sections, cursor, page.Selection);
    }

    /// <summary>The section and index of an item in <see cref="MainGrid"/>; pages that load lazily override it.</summary>
    protected virtual Task<(int Section, int Index)?> LocateAsync(MediaItem item) =>
        Task.FromResult(MainGrid?.Sections is { } sections ? GridActions.Find(sections, item.Id) : null);

    /// <summary>The grids the keyboard cursor walks through, top to bottom.</summary>
    protected void ChainFocus(params Control[] grids)
    {
        _chain = grids;
        for (var i = 0; i < grids.Length; i++)
        {
            var at = i;
            switch (grids[i])
            {
                case MediaGrid media:
                    media.CursorExit += direction => MoveFocus(at, direction);
                    break;
                case CardGrid cards:
                    cards.CursorExit += direction => MoveFocus(at, direction);
                    break;
            }
        }
    }

    private static bool HasItems(Control grid) => grid.IsEffectivelyVisible && grid switch
    {
        MediaGrid media => media.Sections?.Any(s => s.Count > 0) == true,
        CardGrid cards => cards.Cards is { Count: > 0 },
        _ => false,
    };

    private void MoveFocus(int from, int direction)
    {
        for (var i = from + direction; i >= 0 && i < _chain.Length; i += direction)
        {
            if (!HasItems(_chain[i]))
                continue;
            switch (_chain[i])
            {
                case MediaGrid media:
                    media.FocusFrom(direction);
                    break;
                case CardGrid cards:
                    cards.FocusFrom(direction);
                    break;
            }

            return;
        }
    }

    /// <summary>Gives the keyboard to the page's first grid with something in it (unless a text box has it).</summary>
    public void FocusContent(bool force = false)
    {
        // A text box of this page (the search box) keeps the keyboard; one left behind on another page does not.
        if (!force && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox box && this.IsVisualAncestorOf(box))
            return;
        var target = _chain.FirstOrDefault(HasItems) ?? _chain.FirstOrDefault(g => g.IsEffectivelyVisible);
        target?.Focus(NavigationMethod.Directional);
    }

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
            if (!ReferenceEquals(_page, page))
                return;
            if (Scroller is { } s)
                s.Offset = offset;
            OnPageShown(page);
            if (page.Browser.Viewer is null)
                FocusContent();
            ApplyPending();
        }, DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_page is null && DataContext is PageViewModel page)
        {
            _page = page;
            page.PropertyChanged += OnPagePropertyChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_page is { } page)
        {
            page.PropertyChanged -= OnPagePropertyChanged;
            if (Scroller is { } scroller)
                page.ScrollOffset = scroller.Offset;
            _page = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _page))
            return;
        OnPageChanged(_page!, e.PropertyName);
        if (e.PropertyName is nameof(PageViewModel.PendingJump) or nameof(PageViewModel.PendingFocus) or "Sections" or "Detail")
            ApplyPending();
        if (e.PropertyName is "Sections" or "Cards" or "People" or "Groups" or "Folders")
            Dispatcher.UIThread.Post(RefocusLoaded, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Items arrived: when the focus sits on an empty grid of the page, or was lost (a grid that
    /// had it went empty and hid while the page loaded), the first grid with items takes it.
    /// Buttons and text boxes the user moved to keep it.
    /// </summary>
    private void RefocusLoaded()
    {
        if (Page?.Browser.Viewer is not null || !IsEffectivelyVisible)
            return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var lost = focused is null or TopLevel or BrowserView;
        if (lost || focused is Control control && Array.IndexOf(_chain, control) >= 0 && !HasItems(control))
            FocusContent();
    }

    private int _pendingGeneration;

    /// <summary>
    /// Goes to the pending item once the page can find it: "show in folder" scrolls it into the
    /// middle and outlines it; returning from the viewer just moves the cursor there.
    /// </summary>
    private async void ApplyPending()
    {
        try
        {
            if (Page is not { } page || MainGrid is not { } grid || !CanLocate)
                return;
            var jump = page.PendingJump is not null;
            if ((page.PendingJump ?? page.PendingFocus) is not { } item)
                return;
            var generation = ++_pendingGeneration;
            var found = await LocateAsync(item);
            if (generation != _pendingGeneration || !ReferenceEquals(Page, page))
                return;
            if (jump ? page.PendingJump != item : page.PendingFocus != item)
                return;
            if (jump)
                page.PendingJump = null;
            else
                page.PendingFocus = null;
            if (found is not { } at)
                return;
            // After the layout pass that measures the new sections.
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(Page, page))
                    return;
                grid.MoveCursorTo(at.Section, at.Index);
                if (jump)
                    grid.ScrollToItem(at.Section, at.Index, highlight: true);
                if (page.Browser.Viewer is null)
                    grid.Focus(NavigationMethod.Directional);
            }, DispatcherPriority.Loaded);
        }
        catch (Exception)
        {
        }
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
