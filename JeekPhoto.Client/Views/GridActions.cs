using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;

namespace JeekPhoto.Client.Views;

internal enum BrowseCopyAction
{
    None,
    CopyImage,
    CopyFilePath,
}

/// <summary>What clicking a grid does on every page: open the viewer, select, or show the context menu.</summary>
internal static class GridActions
{
    private static WeakReference<ContextMenu>? _openMenu;

    internal static bool IsMenuOpen => _openMenu is { } weak && weak.TryGetTarget(out var menu) && menu.IsOpen;

    /// <summary>
    /// Decides whether a key gesture in the browser window should trigger browse-view copy.
    /// Never intercepts when the viewer is open, a text input/selectable text has focus, a popup/dialog
    /// is open, or a non-media card grid is focused without an active media selection.
    /// </summary>
    internal static BrowseCopyAction DecideBrowseCopyShortcut(
        Key key,
        KeyModifiers modifiers,
        bool isBrowsing,
        bool isTextInputFocused,
        bool hasOpenPopupOrDialog,
        bool focusedInCardGrid,
        bool hasSelection)
    {
        if (!isBrowsing || key != Key.C || isTextInputFocused || hasOpenPopupOrDialog)
            return BrowseCopyAction.None;
        if (focusedInCardGrid && !hasSelection)
            return BrowseCopyAction.None;
        if (modifiers == KeyModifiers.Control)
            return BrowseCopyAction.CopyImage;
        if (modifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            return BrowseCopyAction.CopyFilePath;
        return BrowseCopyAction.None;
    }

    /// <summary>
    /// Resolves the target item for browse-view copy shortcuts: prefers the cursor item when it belongs
    /// to the active selection, otherwise the first selected item in section order, or falls back to
    /// the focused cursor item when nothing is selected.
    /// </summary>
    internal static MediaItem? ResolveCopyTarget(
        IReadOnlyList<MediaSection>? sections,
        (int Section, int Index)? cursor,
        IReadOnlySet<long>? selection)
    {
        if (sections is not { Count: > 0 })
            return null;

        MediaItem? cursorItem = null;
        if (cursor is { } at && at.Section >= 0 && at.Section < sections.Count
            && at.Index >= 0 && at.Index < sections[at.Section].Count)
        {
            cursorItem = sections[at.Section].ItemAt(at.Index);
        }

        if (selection is { Count: > 0 })
        {
            if (cursorItem is not null && selection.Contains(cursorItem.Id))
                return cursorItem;
            for (var s = 0; s < sections.Count; s++)
            {
                var section = sections[s];
                for (var i = 0; i < section.Count; i++)
                {
                    if (section.ItemAt(i) is { } candidate && selection.Contains(candidate.Id))
                        return candidate;
                }
            }

            return null;
        }

        return cursorItem;
    }

    /// <summary>Executes a browse-view copy shortcut while honoring video and local/remote guards.</summary>
    internal static async Task<bool> ExecuteBrowseCopyAsync(
        BrowserViewModel browser,
        MediaItem? target,
        BrowseCopyAction action,
        CancellationToken cancellationToken = default)
    {
        if (target is null || action == BrowseCopyAction.None)
            return false;
        var latest = browser.Session.Updates.Latest(target);
        return action switch
        {
            BrowseCopyAction.CopyImage when latest.Kind == MediaKind.Photo =>
                await browser.CopyImageAsync(latest, cancellationToken: cancellationToken),
            BrowseCopyAction.CopyFilePath when !string.IsNullOrEmpty(browser.Session.Source.LocalPath(latest.Id)) =>
                browser.CopyFilePath(latest),
            _ => false,
        };
    }
    public static void Attach(MediaGrid grid, Func<PageViewModel?> page)
    {
        grid.ItemInvoked += (_, e) =>
        {
            if (page() is not { } vm || e.Item is null)
                return;
            if (vm.CanSelect && (e.FromCheckBadge || vm.HasSelection || (e.Modifiers & KeyModifiers.Control) != 0))
            {
                vm.ToggleSelection(e.Item);
                return;
            }

            vm.Browser.OpenViewer(e.Section.List, e.Section.Offset + e.Index);
        };
        grid.ItemContextRequested += (_, e) =>
        {
            if (page() is { } vm && e.Item is { } item)
                Open(ContextMenuFor(vm, item), grid, e.FromKeyboard ? e.Position : null);
        };
        grid.SelectionReplaced += (_, ids) =>
        {
            if (page() is { CanSelect: true } vm)
                vm.SetSelection(ids);
        };
    }

    internal static ContextMenu ContextMenuFor(PageViewModel page, MediaItem item)
    {
        var browser = page.Browser;
        var latest = browser.Session.Updates.Latest(item);
        var items = new List<Control>();
        var isLibraryItem = item.Id > 0;
        if (isLibraryItem && page is not FolderPageViewModel)
            items.Add(MenuItem(Localizer.Get(LocKeys.Grid_ShowInFolder), () => _ = browser.ShowInFolderAsync(item)));
        if (isLibraryItem && page is not TimelineViewModel)
            items.Add(MenuItem(Localizer.Get(LocKeys.Grid_ShowInTimeline), () => browser.ShowInTimeline(item)));
        if (page.CanSelect)
            items.Add(MenuItem(page.Selection.Contains(item.Id) ? Localizer.Get(LocKeys.Grid_Deselect) : Localizer.Get(LocKeys.Grid_Select), () => page.ToggleSelection(item)));
        if (isLibraryItem)
            items.Add(MenuItem(latest.Favorite ? Localizer.Get(LocKeys.Grid_Unfavorite) : Localizer.Get(LocKeys.Grid_Favorite), () => _ = browser.SetFavoriteAsync(item, !latest.Favorite)));
        if (page is not OfflineSetPageViewModel)
        {
            if (items.Count > 0)
                items.Add(new Separator());
            if (!isLibraryItem && browser.CanOrganizePhonePhotos)
                items.Add(MenuItem(Localizer.Get(LocKeys.Phone_OrganizeToLibraryEllipsis), () => _ = browser.OrganizePhonePhotosAsync([item])));
            items.Add(MenuItem(Localizer.Get(LocKeys.Common_RenameEllipsis), () => _ = browser.RenameMediaAsync(item)));
            if (isLibraryItem || browser.CanOrganizePhonePhotos)
                items.Add(MenuItem(Localizer.Get(LocKeys.Common_MoveToEllipsis), () => _ = browser.MoveMediaAsync([item])));
            items.Add(MenuItem(Localizer.Get(LocKeys.Common_MoveToRecycleBinEllipsis), () => _ = browser.DeleteMediaAsync([item])));
        }

        var canCopyImage = latest.Kind == MediaKind.Photo;
        var path = browser.Session.Source.LocalPath(item.Id);
        var hasLocalPath = !string.IsNullOrEmpty(path);
        if (canCopyImage || hasLocalPath)
        {
            if (items.Count > 0)
                items.Add(new Separator());
            if (canCopyImage)
                items.Add(new MenuItem { Name = "GridCopyImageMenuItem", Header = Localizer.Get(LocKeys.Grid_CopyImage), Command = new AsyncRelayCommand(() => browser.CopyImageAsync(latest)) });
            if (hasLocalPath)
                items.Add(new MenuItem { Name = "GridCopyFilePathMenuItem", Header = Localizer.Get(LocKeys.Grid_CopyFilePath), Command = new RelayCommand(() => browser.CopyFilePath(latest)) });
        }

        if (hasLocalPath)
        {
            items.Add(new Separator());
            items.Add(MenuItem(Localizer.Get(LocKeys.Grid_ShowInExplorer), () => Shell.ShowInExplorer(path)));
        }

        return new ContextMenu { ItemsSource = items };
    }

    /// <summary>Opens a menu at the pointer, or at a point of the target when it came from the keyboard.</summary>
    public static void Open(ContextMenu menu, Control target, Avalonia.Point? at)
    {
        menu.AddHandler(InputElement.KeyDownEvent, OnContextMenuKeyDown, RoutingStrategies.Tunnel);
        if (at is { } point)
        {
            menu.Placement = PlacementMode.Bottom;
            menu.PlacementRect = new Avalonia.Rect(point, new Avalonia.Size(1, 1));
        }
        else
        {
            menu.Placement = PlacementMode.Pointer;
        }

        _openMenu = new WeakReference<ContextMenu>(menu);
        menu.Open(target);
    }

    private static void OnContextMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || sender is not ContextMenu menu)
            return;
        var mapped = LeftHandKeys.MapMenuNavigation(e.Key, e.KeyModifiers);
        if (mapped == Key.None)
            return;
        e.Handled = true;
        var target = e.Source as Interactive ?? menu;
        target.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = mapped,
            KeyModifiers = KeyModifiers.None,
            Source = target,
        });
    }

    private static MenuItem MenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>Finds an item in sections that are already loaded (folders, people, search).</summary>
    public static (int Section, int Index)? Find(IReadOnlyList<MediaSection> sections, long id)
    {
        for (var s = 0; s < sections.Count; s++)
        {
            for (var i = 0; i < sections[s].Count; i++)
            {
                if (sections[s].ItemAt(i)?.Id == id)
                    return (s, i);
            }
        }

        return null;
    }
}
