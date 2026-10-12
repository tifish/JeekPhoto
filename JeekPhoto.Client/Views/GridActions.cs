using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

/// <summary>What clicking a grid does on every page: open the viewer, select, or show the context menu.</summary>
internal static class GridActions
{
    public static void Attach(MediaGrid grid, Func<PageViewModel?> page)
    {
        grid.ItemInvoked += (_, e) =>
        {
            if (page() is not { } vm || e.Item is null)
                return;
            if (vm.CanSelect && (vm.HasSelection || (e.Modifiers & KeyModifiers.Control) != 0))
            {
                vm.ToggleSelection(e.Item);
                return;
            }

            vm.Browser.OpenViewer(e.Section.List, e.Section.Offset + e.Index);
        };
        grid.ItemContextRequested += (_, e) =>
        {
            if (page() is { } vm && e.Item is { } item)
                ContextMenuFor(vm, item).Open(grid);
        };
    }

    private static ContextMenu ContextMenuFor(PageViewModel page, MediaItem item)
    {
        var browser = page.Browser;
        var latest = browser.Session.Updates.Latest(item);
        var items = new List<Control>();
        if (page is not FolderPageViewModel)
            items.Add(MenuItem("在文件夹中显示", () => _ = browser.ShowInFolderAsync(item)));
        if (page is not TimelineViewModel)
            items.Add(MenuItem("在时间线中显示", () => browser.ShowInTimeline(item)));
        if (page.CanSelect)
            items.Add(MenuItem(page.Selection.Contains(item.Id) ? "取消选择" : "选择", () => page.ToggleSelection(item)));
        items.Add(MenuItem(latest.Favorite ? "取消收藏" : "收藏", () => _ = browser.SetFavoriteAsync(item, !latest.Favorite)));
        if (browser.Session.Source.LocalPath(item.Id) is { } path)
        {
            items.Add(new Separator());
            items.Add(MenuItem("在资源管理器中显示", () => Shell.ShowInExplorer(path)));
        }

        return new ContextMenu { ItemsSource = items, Placement = PlacementMode.Pointer };
    }

    private static MenuItem MenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>
    /// Scrolls to <see cref="PageViewModel.PendingJump"/> once the grid has laid out the item's
    /// section; <paramref name="locate"/> finds its section and index (loading what it needs).
    /// </summary>
    public static async void TryJump(MediaGrid grid, PageViewModel? page, Func<MediaItem, Task<(int Section, int Index)?>> locate)
    {
        if (page?.PendingJump is not { } item)
            return;
        var found = await locate(item);
        if (page.PendingJump != item)
            return;
        page.PendingJump = null;
        if (found is not { } at)
            return;
        // After the layout pass that measures the new sections.
        Dispatcher.UIThread.Post(() => grid.ScrollToItem(at.Section, at.Index, highlight: true), DispatcherPriority.Loaded);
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
