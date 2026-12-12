using CommunityToolkit.Mvvm.ComponentModel;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>A folder: its subfolders as album cards, then its own items as a grid. Id 0 is the library root.</summary>
public sealed partial class FolderPageViewModel : PageViewModel
{
    public FolderPageViewModel(BrowserViewModel browser, long folderId, bool favoritesOnly) : base(browser)
    {
        FolderId = folderId;
        FavoritesOnly = favoritesOnly;
        Title = folderId == 0 ? browser.Session.Source.Name : "";
    }

    public long FolderId { get; }

    public bool FavoritesOnly { get; }

    public bool CanManageFolder => FolderId > 0 && Detail is not null;

    public bool HasSubBar => Crumbs.Count > 0 || CanManageFolder || Browser.CanKeepOffline;

    public override bool CanSelect => true;

    public override bool CanSelectAll => Items.Count > 0;

    public override void SelectAll()
    {
        if (Items.Count == 0)
            return;
        if (Selection.Count >= Items.Count)
        {
            ClearSelection();
            return;
        }
        SetSelection(Enumerable.Range(0, Items.Count).Select(i => Items.ItemAt(i)?.Id).Where(id => id.HasValue).Select(id => id!.Value));
    }

    public override IReadOnlyList<PageAction> SelectionActions => BuildSelectionActions();

    private IReadOnlyList<PageAction> BuildSelectionActions()
    {
        var list = new List<PageAction>
        {
            new("收藏/取消收藏", ToggleFavoriteSelectedAsync),
            new("移动到…", MoveSelectedAsync),
            new("删除", DeleteSelectedAsync, IsDanger: true),
        };
        if (Browser.CanKeepOffline)
            list.Add(new("离线保存", KeepSelectedOfflineAsync));
        return list;
    }

    private async Task ToggleFavoriteSelectedAsync()
    {
        var items = SelectedItems();
        if (items.Count == 0)
            return;
        var target = items.Any(i => !i.Favorite);
        var succeeded = 0;
        var attempted = 0;
        foreach (var item in items)
        {
            if (item.Favorite != target)
            {
                attempted++;
                if (await Browser.SetFavoriteAsync(item, target))
                    succeeded++;
            }
        }

        if (succeeded > 0 || attempted == 0)
            Browser.ShowToast(target ? $"已收藏 {(attempted == 0 ? items.Count : succeeded)} 项。" : $"已取消收藏 {(attempted == 0 ? items.Count : succeeded)} 项。");
        if (succeeded == attempted)
            ClearSelection();
    }

    private List<MediaItem> SelectedItems() =>
        Enumerable.Range(0, Items.Count)
            .Select(Items.ItemAt)
            .Where(i => i is not null && Selection.Contains(i.Id))
            .Select(i => Session.Updates.Latest(i!))
            .ToList();

    private async Task MoveSelectedAsync()
    {
        var items = SelectedItems();
        if (await Browser.MoveMediaAsync(items))
            ClearSelection();
    }

    private async Task DeleteSelectedAsync()
    {
        var items = SelectedItems();
        if (await Browser.DeleteMediaAsync(items))
            ClearSelection();
    }

    private async Task KeepSelectedOfflineAsync()
    {
        var items = SelectedItems();
        if (items.Count == 0)
            return;
        await Browser.KeepOfflineAsync(Remote.OfflineKind.Selection, $"{Title} 选中的 {items.Count} 项", "", items);
        ClearSelection();
    }

    public Task RenameThisFolderAsync() => Detail is { } detail ? Browser.RenameFolderAsync(detail.Folder) : Task.CompletedTask;

    public Task MoveThisFolderAsync() => Detail is { } detail ? Browser.MoveFolderAsync(detail.Folder) : Task.CompletedTask;

    public Task DeleteThisFolderAsync() => Detail is { } detail ? Browser.DeleteFolderAsync(detail.Folder) : Task.CompletedTask;

    [ObservableProperty]
    private FolderDetail? _detail;

    [ObservableProperty]
    private IReadOnlyList<Card> _cards = [];

    [ObservableProperty]
    private IReadOnlyList<MediaSection> _sections = [];

    [ObservableProperty]
    private FixedMediaList _items = FixedMediaList.Empty;

    /// <summary>Parent folders, root first, for the breadcrumb.</summary>
    [ObservableProperty]
    private IReadOnlyList<FolderCrumb> _crumbs = [];

    /// <summary>"N 张照片和视频" over the items when there are subfolders too.</summary>
    [ObservableProperty]
    private string? _mediaHeader;

    /// <summary><see cref="MediaUpdates.FavoriteChanges"/> at load time: a favorites-only folder reloads after later changes.</summary>
    private int _loadedChanges = -1;
    private int _loadVersion;

    public override async Task LoadAsync(bool silent)
    {
        var version = ++_loadVersion;
        Loading = !silent || Detail is null;
        var changes = Session.Updates.FavoriteChanges;
        try
        {
            var detailTask = Source.GetFolderAsync(FolderId, FavoritesOnly);
            var itemsTask = Source.GetFolderMediaAsync(FolderId, false, FavoritesOnly);
            await Task.WhenAll(detailTask, itemsTask);
            if (version != _loadVersion)
                return;
            var detail = detailTask.Result;
            var items = itemsTask.Result;
            if (detail is null || items is null)
            {
                Error = "这个文件夹已经不存在了。";
                return;
            }

            Show(detail, items);
            Error = null;
            _loadedChanges = changes;
        }
        catch (Exception ex)
        {
            if (version == _loadVersion && Detail is null)
                Error = Describe(ex);
        }
        finally
        {
            if (version == _loadVersion)
                Loading = false;
        }
    }

    private void Show(FolderDetail detail, IReadOnlyList<MediaItem> items)
    {
        Detail = detail;
        OnPropertyChanged(nameof(CanManageFolder));
        Title = FolderId == 0 ? Source.Name : detail.Folder.Name;
        Subtitle = $"{detail.Folder.TotalCount:N0} 项" + (FavoritesOnly ? "收藏" : "");
        Crumbs = detail.Path;
        OnPropertyChanged(nameof(HasSubBar));
        Cards = detail.Children.Select(child =>
        {
            var folder = Session.Updates.LatestCover(child);
            return new Card(folder, ImageRequest.Cover(folder), folder.Name, $"{folder.TotalCount:N0} 项");
        }).ToList();
        Items = new FixedMediaList(items);
        OnPropertyChanged(nameof(CanSelectAll));
        Sections = items.Count == 0 ? [] : [new MediaSection(null, Items, 0, items.Count)];
        MediaHeader = detail.Children.Count > 0 && items.Count > 0 ? $"{items.Count:N0} 张照片和视频" : null;
        EmptyText = detail.Children.Count == 0 && items.Count == 0
            ? FavoritesOnly ? "这里还没有收藏。在大图里点星标收藏照片。" : "这个文件夹是空的。"
            : null;
    }

    /// <summary>Keeps the folder (with its subfolders) offline, after asking.</summary>
    public async Task KeepOfflineAsync()
    {
        if (Detail is not { } detail)
            return;
        try
        {
            var items = await Source.GetFolderMediaAsync(FolderId, recursive: true, FavoritesOnly) ?? [];
            await Browser.KeepOfflineAsync(Remote.OfflineKind.Folder, detail.Folder.Name + (FavoritesOnly ? "（收藏）" : ""),
                Format.FolderDate(detail.Folder.Date), items.Select(Session.Updates.Latest).ToList());
        }
        catch (Exception ex)
        {
            Browser.ShowToast(Describe(ex));
        }
    }

    public override void OnShown()
    {
        if (FavoritesOnly && _loadedChanges >= 0 && _loadedChanges != Session.Updates.FavoriteChanges)
            _ = LoadAsync(silent: true);
    }
}
