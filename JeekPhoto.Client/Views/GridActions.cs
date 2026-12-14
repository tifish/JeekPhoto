using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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

    private static ContextMenu ContextMenuFor(PageViewModel page, MediaItem item)
    {
        var browser = page.Browser;
        var latest = browser.Session.Updates.Latest(item);
        var items = new List<Control>();
        var isLibraryItem = item.Id > 0;
        if (isLibraryItem && page is not FolderPageViewModel)
            items.Add(MenuItem("在文件夹中显示", () => _ = browser.ShowInFolderAsync(item)));
        if (isLibraryItem && page is not TimelineViewModel)
            items.Add(MenuItem("在时间线中显示", () => browser.ShowInTimeline(item)));
        if (page.CanSelect)
            items.Add(MenuItem(page.Selection.Contains(item.Id) ? "取消选择" : "选择", () => page.ToggleSelection(item)));
        if (isLibraryItem)
            items.Add(MenuItem(latest.Favorite ? "取消收藏" : "收藏", () => _ = browser.SetFavoriteAsync(item, !latest.Favorite)));
        if (page is not OfflineSetPageViewModel)
        {
            items.Add(new Separator());
            if (!isLibraryItem)
                items.Add(MenuItem("整理到默认目录", () => _ = browser.OrganizePhonePhotosAsync([item])));
            items.Add(MenuItem("重命名…", () => _ = browser.RenameMediaAsync(item)));
            items.Add(MenuItem("移动到…", () => _ = browser.MoveMediaAsync([item])));
            items.Add(MenuItem("移入回收站…", () => _ = browser.DeleteMediaAsync([item])));
        }
        if (browser.Session.Source.LocalPath(item.Id) is { } path)
        {
            items.Add(new Separator());
            items.Add(MenuItem("在资源管理器中显示", () => Shell.ShowInExplorer(path)));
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
