using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

public enum BrowserTab
{
    Folders,
    Timeline,
    People,
    Search,
    PhonePhotos,
    Offline,
    Settings,
}

/// <summary>
/// The browser window: the tabs, a stack of pages opened on top of the current tab (folders,
/// people), the viewer over everything, and the favorites filter of folders and the timeline.
/// </summary>
public sealed partial class BrowserViewModel : ObservableObject, IDisposable
{
    // Folder and timeline pages are kept per filter, so switching it back returns to the same place.
    private readonly Dictionary<(long Folder, bool Favorites), FolderPageViewModel> _folders = [];
    private readonly Dictionary<bool, TimelineViewModel> _timelines = [];
    private PeopleViewModel? _people;
    private SearchViewModel? _search;
    private PhonePhotosViewModel? _phonePhotos;
    private OfflineViewModel? _offlinePage;

    private readonly Action _statusHandler;
    private readonly Action _phoneChangedHandler;
    private bool _disposed;

    public BrowserViewModel(BrowserSession session)
    {
        Session = session;
        _statusHandler = () => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                OnStatusChanged();
        });
        _phoneChangedHandler = () => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                _ = RefreshPhoneSummaryAsync();
                _ = RefreshPhoneOrganizeConfigAsync();
            }
        });
        session.Source.StatusChanged += _statusHandler;
        session.Source.PhonePhotosChanged += _phoneChangedHandler;
        CellSize = session.Settings.CellSize;
        var tab = Enum.TryParse<BrowserTab>(session.Settings.LastTab, out var last) && last != BrowserTab.Settings ? last : BrowserTab.Folders;
        if (tab == BrowserTab.Offline && session.Source.IsLocal)
            tab = BrowserTab.Folders;
        SelectTab(tab);
        _ = RefreshPhoneSummaryAsync();
        _ = RefreshPhoneOrganizeConfigAsync();
    }

    public BrowserSession Session { get; }

    public string Name => Session.Source.Name;

    public bool IsLocal => Session.Source.IsLocal;

    public bool IsRemote => !Session.Source.IsLocal;

    [ObservableProperty]
    private BrowserTab _tab;

    /// <summary>The tab's root page and the pages opened on top of it; the last one is shown.</summary>
    public ObservableCollection<PageViewModel> Stack { get; } = [];

    [ObservableProperty]
    private PageViewModel? _page;

    [ObservableProperty]
    private bool _canGoBack;

    [ObservableProperty]
    private bool _favoritesOnly;

    /// <summary>The favorites filter applies to folders and the timeline.</summary>
    [ObservableProperty]
    private bool _canFilterFavorites;

    /// <summary>Pages with a media thumbnail grid show the grid size controls.</summary>
    [ObservableProperty]
    private bool _canResizeGrid;

    [ObservableProperty]
    private double _cellSize;

    [ObservableProperty]
    private ViewerViewModel? _viewer;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private bool _offline;

    [ObservableProperty]
    private int _syncedPhoneCount;

    [ObservableProperty]
    private bool _isPhoneSyncActive;

    [ObservableProperty]
    private string _phonePhotosTooltip = "手机照片（Ctrl+5）";

    [ObservableProperty]
    private bool _defaultOrganizeConfigured;

    [ObservableProperty]
    private string _defaultOrganizeDirectory = "";

    [ObservableProperty]
    private string _defaultOrganizeDisplayPath = "未指定";

    internal void ApplyPhoneOrganizeConfig(PhoneOrganizeConfigResponse config)
    {
        DefaultOrganizeConfigured = config.Configured;
        DefaultOrganizeDirectory = config.DefaultDirectory;
        DefaultOrganizeDisplayPath = config.DisplayPath;
    }

    public async Task RefreshPhoneOrganizeConfigAsync()
    {
        try
        {
            var config = await Session.Source.GetPhoneOrganizeConfigAsync();
            if (!_disposed)
                ApplyPhoneOrganizeConfig(config);
        }
        catch (Exception)
        {
            // Best-effort refresh.
        }
    }

    internal void UpdatePhonePhotoSummary(IReadOnlyList<PhonePhotoSource> devices)
    {
        SyncedPhoneCount = devices.Count;
        IsPhoneSyncActive = devices.Any(d => d.SyncActive);
        if (devices.Count == 0)
        {
            PhonePhotosTooltip = "手机照片（Ctrl+5）\n尚未配置已同步到本机的手机目录";
            return;
        }
        var total = devices.Sum(d => d.TotalCount);
        var names = string.Join("、", devices.Select(d => d.DeviceName));
        PhonePhotosTooltip = $"手机照片（Ctrl+5）\n{names} · 共 {total:N0} 项";
    }

    private async Task RefreshPhoneSummaryAsync()
    {
        try
        {
            var response = await Session.Source.GetPhonePhotoSourcesAsync();
            if (!_disposed)
                UpdatePhonePhotoSummary(response.Devices);
        }
        catch (Exception)
        {
            // Best-effort nav tooltip summary.
        }
    }

    /// <summary>A newer version of this program to install, offered in the top bar (the PC client's self-update).</summary>
    [ObservableProperty]
    private PageAction? _update;

    /// <summary>Opens the sync configuration/status view (local host).</summary>
    [ObservableProperty]
    private PageAction? _syncAction;

    /// <summary>Opens the settings view (local host).</summary>
    [ObservableProperty]
    private PageAction? _settingsAction;

    /// <summary>Opens the companion Android QR download dialog (CNB vs GitHub speed test).</summary>
    [ObservableProperty]
    private PageAction? _mobileDownloadAction;

    /// <summary>Opens the About &amp; Update dialog.</summary>
    [ObservableProperty]
    private PageAction? _aboutAction;

    /// <summary>Asks the user (title, message, OK button); set by the view. Without one, everything is confirmed.</summary>
    public Func<string, string, string, Task<bool>> Confirm { get; set; } = (_, _, _) => Task.FromResult(true);

    /// <summary>Asks the user for a single line of text (title, message, initial, OK button); set by the view.</summary>
    public Func<string, string, string, string, Task<string?>> Prompt { get; set; } = (_, _, initial, _) => Task.FromResult<string?>(initial);

    /// <summary>Lets the user choose a target folder (existing id or relative path); set by the view.</summary>
    public Func<string, string, IReadOnlyList<FolderOption>, string, long?, string, Task<Views.FolderPickResult?>> PickFolder { get; set; } =
        (_, _, _, _, _, _) => Task.FromResult<Views.FolderPickResult?>(null);

    /// <summary>Remote only: whether items can be kept on this computer.</summary>
    public bool CanKeepOffline => Session.Source.Offline is not null;

    /// <summary>Keeps items on this computer after asking, telling how much will be downloaded.</summary>
    public async Task KeepOfflineAsync(Remote.OfflineKind kind, string title, string subtitle, IReadOnlyList<MediaItem> items)
    {
        if (Session.Source.Offline is not { } store || items.Count == 0)
            return;
        if (!await Confirm("离线保存", $"把“{title}”的 {OfflineViewModel.Describe(items)} 下载到这台电脑上，没有网络时也能看？", "下载"))
            return;
        store.Add(kind, title, subtitle, items);
        ShowToast($"已开始离线保存“{title}”，进度在“离线”页。");
    }

    /// <summary>A short message at the bottom (rotation failed, saved offline...), cleared after a few seconds.</summary>
    [ObservableProperty]
    private string? _toast;

    private int _toastVersion;

    public void ShowToast(string message)
    {
        Toast = message;
        var version = ++_toastVersion;
        DispatcherTimer.RunOnce(() =>
        {
            if (version == _toastVersion)
                Toast = null;
        }, TimeSpan.FromSeconds(4));
    }

    private void OnStatusChanged()
    {
        var status = Session.Source.Status;
        Offline = status == ConnectionStatus.Offline;
        StatusText = status switch
        {
            ConnectionStatus.Connected => "",
            ConnectionStatus.Connecting => "正在连接…",
            _ => $"无法连接服务器 {Name}",
        };
        if (status == ConnectionStatus.Connected)
        {
            Session.Images.RetryFailed();
            _ = RefreshPhoneSummaryAsync();
            // Pages that failed, or show the offline copy, come again from the server.
            foreach (var page in Stack.Where(p => p.Error is not null))
                _ = page.LoadAsync(silent: true);
        }
    }

    [RelayCommand]
    private void Reconnect() => Session.Source.Reconnect();

    [RelayCommand]
    public void SelectTab(BrowserTab tab)
    {
        Tab = tab;
        if (tab != BrowserTab.Settings)
        {
            Session.Settings.LastTab = tab.ToString();
            Session.SaveSettings();
        }

        Stack.Clear();
        Stack.Add(RootPage(tab));
        ShowTop();
    }

    private PageViewModel RootPage(BrowserTab tab) => tab switch
    {
        BrowserTab.Folders => Folder(0),
        BrowserTab.Timeline => Timeline(FavoritesOnly),
        BrowserTab.People => _people ??= Loaded(new PeopleViewModel(this)),
        BrowserTab.Search => _search ??= new SearchViewModel(this),
        BrowserTab.PhonePhotos => _phonePhotos ??= Loaded(new PhonePhotosViewModel(this)),
        BrowserTab.Offline => _offlinePage ??= new OfflineViewModel(this),
        _ => new SettingsViewModel(this),
    };

    private T Loaded<T>(T page) where T : PageViewModel
    {
        _ = page.LoadAsync(silent: false);
        return page;
    }

    private FolderPageViewModel Folder(long id)
    {
        if (!_folders.TryGetValue((id, FavoritesOnly), out var page))
            _folders[(id, FavoritesOnly)] = page = Loaded(new FolderPageViewModel(this, id, FavoritesOnly));
        return page;
    }

    private TimelineViewModel Timeline(bool favorites)
    {
        if (!_timelines.TryGetValue(favorites, out var page))
            _timelines[favorites] = page = Loaded(new TimelineViewModel(this, favorites));
        return page;
    }

    private void ShowTop()
    {
        Page = Stack[^1];
        CanGoBack = Stack.Count > 1;
        CanFilterFavorites = Page is FolderPageViewModel or TimelineViewModel;
        CanResizeGrid = Page is FolderPageViewModel or TimelineViewModel or PersonPageViewModel or SearchViewModel or PhonePhotosViewModel or OfflineSetPageViewModel;
        Page.OnShown();
        if (Page.ConsumeDirty())
            _ = Page.LoadAsync(silent: true);
    }

    public void Push(PageViewModel page)
    {
        Stack.Add(page);
        ShowTop();
    }

    [RelayCommand]
    public void GoBack()
    {
        if (Viewer is not null)
        {
            CloseViewer();
            return;
        }

        if (Stack.Count <= 1)
            return;
        Stack.RemoveAt(Stack.Count - 1);
        ShowTop();
    }

    /// <summary>Goes back to one of the folders in the breadcrumb (or opens it on top of the root).</summary>
    public void OpenFolder(long id)
    {
        if (Tab != BrowserTab.Folders)
            SelectTab(BrowserTab.Folders);
        var index = Stack.ToList().FindIndex(p => p is FolderPageViewModel f && f.FolderId == id);
        if (index >= 0)
        {
            while (Stack.Count > index + 1)
                Stack.RemoveAt(Stack.Count - 1);
            ShowTop();
            return;
        }

        Push(Folder(id));
    }

    /// <summary>Opens a folder found elsewhere (search results), on top of the current page.</summary>
    public void PushFolder(long id) => Push(Folder(id));

    public void OpenPerson(PersonSummary person, bool isGroup) => Push(Loaded(new PersonPageViewModel(this, person, isGroup)));

    [RelayCommand]
    private void ToggleFavorites()
    {
        FavoritesOnly = !FavoritesOnly;
        // The same places with the other filter: folders keep their stack, each with its own model.
        var pages = Stack.Select(page => page switch
        {
            FolderPageViewModel folder => Folder(folder.FolderId),
            TimelineViewModel => Timeline(FavoritesOnly),
            _ => page,
        }).ToList();
        Stack.Clear();
        foreach (var page in pages)
            Stack.Add(page);
        ShowTop();
    }

    /// <summary>Ctrl+wheel: one step bigger or smaller cells in every grid.</summary>
    public void ChangeCellSize(int steps)
    {
        var sizes = BrowserSession.CellSizes;
        var index = Array.FindIndex(sizes, s => s >= CellSize - 1);
        index = Math.Clamp((index < 0 ? sizes.Length - 1 : index) + steps, 0, sizes.Length - 1);
        CellSize = sizes[index];
        Session.Settings.CellSize = CellSize;
        Session.SaveSettings();
    }

    public void OpenViewer(IMediaList list, int index)
    {
        Viewer?.Dispose();
        Viewer = new ViewerViewModel(this, list, index);
    }

    /// <summary>Opens one item by id in the viewer (Debug MCP).</summary>
    public async Task OpenMediaAsync(long id)
    {
        var items = await Session.Source.LookupMediaAsync([id]);
        if (items.Count > 0)
            OpenViewer(new FixedMediaList(items), 0);
    }

    [RelayCommand]
    public void CloseViewer()
    {
        if (Viewer is not { } viewer)
            return;
        Viewer = null;
        viewer.Dispose();
        Page?.OnShown();
        // The keyboard cursor goes to the photo looked at last.
        if (Page is { } page && viewer.Item is { } item)
            page.PendingFocus = item;
    }

    /// <summary>Opens the folder an item is in and scrolls to it.</summary>
    public async Task ShowInFolderAsync(MediaItem item)
    {
        MediaDetail? detail;
        try
        {
            detail = await Session.Source.GetMediaDetailAsync(item.Id);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
            return;
        }

        if (detail is null)
            return;
        CloseViewer();
        // A filter that would hide the item is turned off.
        if (FavoritesOnly && !Session.Updates.Latest(item).Favorite)
            FavoritesOnly = false;
        SelectTab(BrowserTab.Folders);
        var folder = Folder(detail.FolderId);
        if (folder.FolderId != 0)
            Push(folder);
        folder.PendingJump = item;
    }

    /// <summary>Switches to the timeline and scrolls to an item.</summary>
    public void ShowInTimeline(MediaItem item)
    {
        CloseViewer();
        if (FavoritesOnly && !Session.Updates.Latest(item).Favorite)
            FavoritesOnly = false;
        SelectTab(BrowserTab.Timeline);
        Page!.PendingJump = item;
    }

    /// <summary>Marks or unmarks a favorite; the change shows at once and is undone when the server refuses.</summary>
    public async Task<bool> SetFavoriteAsync(MediaItem item, bool favorite)
    {
        var latest = Session.Updates.Latest(item);
        Session.Updates.Put(Copy(latest, favorite), favoriteChanged: true);
        try
        {
            if (await Session.Source.SetFavoriteAsync(item.Id, favorite) is { } updated)
            {
                Session.Updates.Put(updated);
                Session.Source.Offline?.Update(updated);
            }

            return true;
        }
        catch (Exception ex)
        {
            Session.Updates.Put(latest, favoriteChanged: true);
            ShowToast(favorite ? $"收藏失败：{ex.Message}" : $"取消收藏失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>Renames one photo or video on the server and refreshes the current page.</summary>
    public async Task<RenameMediaResponse?> RenameMediaAsync(MediaItem item)
    {
        try
        {
            var detail = await Session.Source.GetMediaDetailAsync(item.Id);
            if (detail is null)
            {
                ShowToast("找不到这个文件。");
                return null;
            }

            var newName = await Prompt("重命名文件", "输入新文件名（保留原扩展名或省略扩展名自动保留）：", detail.FileName, "重命名");
            if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), detail.FileName, StringComparison.Ordinal))
                return null;

            var renamed = await Session.Source.RenameMediaAsync(item.Id, newName.Trim());
            if (renamed is null)
            {
                ShowToast("找不到这个文件。");
                return null;
            }

            Session.Updates.Put(renamed.Item);
            ShowToast($"已重命名为“{renamed.Detail.FileName}”。");
            await ReloadAfterMutationAsync();
            return renamed;
        }
        catch (Exception ex)
        {
            ShowToast($"重命名失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>Moves one or more photos/videos to another folder.</summary>
    public async Task<bool> MoveMediaAsync(IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0)
            return false;
        try
        {
            var folders = await Session.Source.GetAllFoldersAsync();
            var label = items.Count == 1 ? "这 1 项" : $"选中的 {items.Count} 项";
            var initial = "";
            if (items[0].Id > 0 && await Session.Source.GetMediaDetailAsync(items[0].Id) is { } detail)
            {
                var norm = detail.Path.Replace('\\', '/');
                var slash = norm.LastIndexOf('/');
                if (slash > 0)
                    initial = norm[..slash];
            }

            var picked = await PickFolder("移动到文件夹", $"选择要将{label}移动到的目标文件夹（也可输入新路径）：", folders, initial, null, "移动");
            if (picked is null)
                return false;

            var moved = await Session.Source.MoveMediaAsync(items.Select(i => i.Id).ToList(), picked.FolderId, picked.RelativePath);
            if (moved is null)
            {
                ShowToast("找不到要移动的文件。");
                return false;
            }

            var destLabel = string.IsNullOrEmpty(moved.TargetPath) ? "根目录" : moved.TargetPath;
            ShowToast($"已将 {moved.Moved.Count} 项移动到“{destLabel}”。");
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast($"移动失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>Opens the folder picker to set or change the server's default organize directory for phone photos.</summary>
    public async Task<PhoneOrganizeConfigResponse?> ConfigureDefaultOrganizeDirectoryAsync(
        string? title = null,
        string? message = null,
        string okText = "保存")
    {
        try
        {
            var config = await Session.Source.GetPhoneOrganizeConfigAsync();
            ApplyPhoneOrganizeConfig(config);
            var folders = await Session.Source.GetAllFoldersAsync();
            var initial = config.Configured && config.DefaultDirectory != "." ? config.DefaultDirectory : "";
            var picked = await PickFolder(
                title ?? "设置默认整理目录",
                message ?? "选择照片库中的默认整理目录（留空或选根目录表示照片库根目录，普通目录和根目录将按“年份/日期”规则自动归档）：",
                folders,
                initial,
                null,
                okText);
            if (picked is null)
                return null;

            string chosen;
            if (picked.FolderId is { } fid)
            {
                var matched = folders.FirstOrDefault(f => f.Id == fid);
                chosen = matched is null || string.IsNullOrWhiteSpace(matched.RelPath) ? "." : matched.RelPath;
            }
            else
            {
                chosen = string.IsNullOrWhiteSpace(picked.RelativePath) ? "." : picked.RelativePath.Trim();
            }

            var saved = await Session.Source.UpdatePhoneOrganizeConfigAsync(chosen);
            ApplyPhoneOrganizeConfig(saved);
            if (title is null)
                ShowToast($"默认整理目录已设为“{saved.DisplayPath}”。");
            return saved;
        }
        catch (Exception ex)
        {
            ShowToast($"设置默认整理目录失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Organizes one or more synced phone photos into the configured default library directory.
    /// If no default directory is configured yet, guides the user to choose and save one first,
    /// then continues organizing seamlessly.
    /// </summary>
    public async Task<bool> OrganizePhonePhotosAsync(IReadOnlyList<MediaItem> items)
    {
        var phoneItems = items.Where(i => i.Id < 0).ToList();
        if (phoneItems.Count == 0)
            return false;

        try
        {
            var config = await Session.Source.GetPhoneOrganizeConfigAsync();
            ApplyPhoneOrganizeConfig(config);
            if (!config.Configured)
            {
                var configured = await ConfigureDefaultOrganizeDirectoryAsync(
                    "设置默认整理目录",
                    "尚未指定手机照片的默认整理目录。\n请先选择照片库中的一个目录（选择根目录或普通目录将按“年份/日期”规则自动归档），保存后将立即继续整理：",
                    "保存并继续整理");
                if (configured is null || !configured.Configured)
                    return false;
            }

            var organized = await Session.Source.OrganizePhonePhotosAsync(phoneItems.Select(i => i.Id).ToList());
            if (organized is null || organized.Moved.Count == 0)
            {
                ShowToast("找不到要整理的手机照片。");
                return false;
            }

            var targetDesc = organized.TargetPaths.Count switch
            {
                0 => DefaultOrganizeDisplayPath,
                1 => string.IsNullOrEmpty(organized.TargetPaths[0]) ? "根目录" : organized.TargetPaths[0],
                _ => $"{organized.TargetPaths[0]} 等 {organized.TargetPaths.Count} 个目录",
            };
            ShowToast($"已将 {organized.Moved.Count} 项整理到“{targetDesc}”。");
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast($"整理失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>Moves one or more photos/videos to the Windows Recycle Bin after confirmation.</summary>
    public async Task<bool> DeleteMediaAsync(IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0)
            return false;
        var label = items.Count == 1 ? "这 1 项照片/视频" : $"选中的 {items.Count} 项照片/视频";
        if (!await Confirm("移入回收站", $"将{label}移入电脑的回收站？（可在 Windows 回收站中恢复）", "删除"))
            return false;
        try
        {
            var deleted = await Session.Source.DeleteMediaAsync(items.Select(i => i.Id).ToList());
            ShowToast($"已将 {deleted.DeletedIds.Count} 项移入回收站。");
            await ReloadAfterMutationAsync();
            return deleted.DeletedIds.Count > 0;
        }
        catch (Exception ex)
        {
            ShowToast($"删除失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>Renames a folder on disk and refreshes open pages.</summary>
    public async Task<bool> RenameFolderAsync(FolderSummary folder)
    {
        if (folder.Id <= 0)
            return false;
        var newName = await Prompt("重命名文件夹", "输入新的文件夹名称：", folder.Name, "重命名");
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), folder.Name, StringComparison.Ordinal))
            return false;
        try
        {
            var updated = await Session.Source.RenameFolderAsync(folder.Id, newName.Trim());
            if (updated is null)
            {
                ShowToast("找不到这个文件夹。");
                return false;
            }

            ShowToast($"文件夹已重命名为“{updated.Name}”。");
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast($"重命名失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>Moves a folder under another parent folder.</summary>
    public async Task<bool> MoveFolderAsync(FolderSummary folder)
    {
        if (folder.Id <= 0)
            return false;
        try
        {
            var folders = await Session.Source.GetAllFoldersAsync();
            var self = folders.FirstOrDefault(f => f.Id == folder.Id);
            var parentRel = "";
            if (self is not null)
            {
                var slash = self.RelPath.LastIndexOf('/');
                if (slash > 0)
                    parentRel = self.RelPath[..slash];
            }

            var picked = await PickFolder("移动文件夹", $"选择“{folder.Name}”的新上级文件夹（留空为根目录）：", folders, parentRel, folder.Id, "移动");
            if (picked is null)
                return false;

            var updated = await Session.Source.MoveFolderAsync(folder.Id, picked.FolderId, picked.RelativePath);
            if (updated is null)
            {
                ShowToast("找不到这个文件夹。");
                return false;
            }

            ShowToast($"已移动文件夹“{updated.Name}”。");
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast($"移动失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>Moves a folder and all its contents to the Windows Recycle Bin after confirmation.</summary>
    public async Task<bool> DeleteFolderAsync(FolderSummary folder)
    {
        if (folder.Id <= 0)
            return false;
        if (!await Confirm("删除文件夹", $"将文件夹“{folder.Name}”（共 {folder.TotalCount:N0} 项）移入电脑的回收站？", "删除"))
            return false;
        try
        {
            var deleted = await Session.Source.DeleteFolderAsync(folder.Id);
            if (deleted is null)
            {
                ShowToast("找不到这个文件夹。");
                return false;
            }

            ShowToast($"已将文件夹“{folder.Name}”移入回收站。");
            await ReloadAfterMutationAsync(removedFolderId: folder.Id);
            return true;
        }
        catch (Exception ex)
        {
            ShowToast($"删除失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>Refreshes cached pages after a library mutation, popping a deleted folder off the stack.</summary>
    public async Task ReloadAfterMutationAsync(long? removedFolderId = null)
    {
        if (removedFolderId is { } goneId)
        {
            foreach (var key in _folders.Keys.Where(k => k.Folder == goneId).ToList())
                _folders.Remove(key);
            while (Stack.Count > 1 && Stack[^1] is FolderPageViewModel f && f.FolderId == goneId)
                Stack.RemoveAt(Stack.Count - 1);
            ShowTop();
        }

        // Reload only the active page immediately; mark other cached pages dirty so they reload lazily when shown.
        if (Page is { } current)
        {
            current.ConsumeDirty();
            await current.LoadAsync(silent: true);
        }

        foreach (var page in _folders.Values.Cast<PageViewModel>().Concat(_timelines.Values))
        {
            if (!ReferenceEquals(page, Page))
                page.MarkDirty();
        }

        if (_people is not null && !ReferenceEquals(_people, Page))
            _people.MarkDirty();
        if (_phonePhotos is not null && !ReferenceEquals(_phonePhotos, Page))
            _phonePhotos.MarkDirty();
    }

    private static MediaItem Copy(MediaItem item, bool favorite) => new()
    {
        Id = item.Id,
        Kind = item.Kind,
        Width = item.Width,
        Height = item.Height,
        TakenAt = item.TakenAt,
        DurationMs = item.DurationMs,
        Version = item.Version,
        Hdr = item.Hdr,
        Size = item.Size,
        ImageRev = item.ImageRev,
        Favorite = favorite,
    };

    /// <summary>Loads the shown page again.</summary>
    [RelayCommand]
    private Task RefreshAsync()
    {
        Session.Updates.Clear();
        Page?.ConsumeDirty();
        if (Page is PhonePhotosViewModel phonePhotos)
            return phonePhotos.RefreshAndLoadAsync();
        return Page?.LoadAsync(silent: false) ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Session.Source.StatusChanged -= _statusHandler;
        Session.Source.PhonePhotosChanged -= _phoneChangedHandler;
        _phonePhotos?.Dispose();
        Viewer?.Dispose();
        Session.Dispose();
    }
}
