using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Imaging;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;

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
    private readonly EventHandler _languageChangedHandler;
    private IReadOnlyList<PhonePhotoSource> _lastPhoneDevices = [];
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
                _ = RefreshPhoneSummaryAsync();
        });
        _languageChangedHandler = (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                OnLanguageChanged();
        });
        session.Source.StatusChanged += _statusHandler;
        session.Source.PhonePhotosChanged += _phoneChangedHandler;
        Localizer.LanguageChanged += _languageChangedHandler;
        CellSize = session.Settings.CellSize;
        var tab = Enum.TryParse<BrowserTab>(session.Settings.LastTab, out var last) && last != BrowserTab.Settings ? last : BrowserTab.Folders;
        if (tab == BrowserTab.Offline && session.Source.IsLocal)
            tab = BrowserTab.Folders;
        SelectTab(tab);
        _ = RefreshPhoneSummaryAsync();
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
    private bool _canOrganizePhonePhotos;

    partial void OnCanOrganizePhonePhotosChanged(bool value)
    {
        _phonePhotos?.OnCanOrganizeChanged();
        Viewer?.RefreshOrganizeAvailability();
    }

    [ObservableProperty]
    private string _phonePhotosTooltip = Localizer.Get(LocKeys.Nav_PhonePhotosTipDefault);

    internal void UpdatePhonePhotoSummary(IReadOnlyList<PhonePhotoSource> devices, bool? canOrganize = null)
    {
        if (canOrganize is { } can)
            CanOrganizePhonePhotos = can;
        _lastPhoneDevices = devices;
        SyncedPhoneCount = devices.Count;
        IsPhoneSyncActive = devices.Any(d => d.SyncActive);
        if (devices.Count == 0)
        {
            PhonePhotosTooltip = Localizer.Get(LocKeys.Nav_PhonePhotosTipUnconfigured);
            return;
        }
        var total = devices.Sum(d => d.TotalCount);
        var names = string.Join(AppLocalization.ListSeparator, devices.Select(d => d.DeviceName));
        PhonePhotosTooltip = Localizer.Get(LocKeys.Nav_PhonePhotosTipSummary, names, total);
    }

    private void OnLanguageChanged()
    {
        UpdatePhonePhotoSummary(_lastPhoneDevices);
        OnStatusChanged();
        var visited = new HashSet<PageViewModel>(ReferenceEqualityComparer.Instance);
        foreach (var p in Stack)
        {
            if (visited.Add(p))
                p.OnLanguageChanged();
        }
        foreach (var p in _folders.Values)
        {
            if (visited.Add(p))
                p.OnLanguageChanged();
        }
        foreach (var p in _timelines.Values)
        {
            if (visited.Add(p))
                p.OnLanguageChanged();
        }
        if (_people is not null && visited.Add(_people)) _people.OnLanguageChanged();
        if (_search is not null && visited.Add(_search)) _search.OnLanguageChanged();
        if (_phonePhotos is not null && visited.Add(_phonePhotos)) _phonePhotos.OnLanguageChanged();
        if (_offlinePage is not null && visited.Add(_offlinePage)) _offlinePage.OnLanguageChanged();
        Viewer?.OnLanguageChanged();
    }

    private async Task RefreshPhoneSummaryAsync()
    {
        try
        {
            var response = await Session.Source.GetPhonePhotoSourcesAsync();
            if (!_disposed)
                UpdatePhonePhotoSummary(response.Devices, response.CanOrganize);
        }
        catch (Exception)
        {
            // Best-effort nav tooltip summary.
        }
    }

    /// <summary>A newer version of this program to install, offered in the top bar (the PC client's self-update).</summary>
    [ObservableProperty]
    private PageAction? _update;

    /// <summary>Opens the settings view (local host).</summary>
    [ObservableProperty]
    private PageAction? _settingsAction;

    /// <summary>Opens the unified Sync view in the management window (local host only).</summary>
    [ObservableProperty]
    private PageAction? _syncAction;

    /// <summary>Whether any sync session (phone or PC-to-PC mesh) is currently active (local host only).</summary>
    [ObservableProperty]
    private bool _isSyncActive;

    /// <summary>Tooltip for the left-rail Sync button (shows peer name and direction when syncing).</summary>
    [ObservableProperty]
    private string _syncTooltip = Localizer.Get(LocKeys.Nav_SyncTip);

    /// <summary>Opens the companion Android QR download dialog (CNB vs GitHub speed test).</summary>
    [ObservableProperty]
    private PageAction? _mobileDownloadAction;

    /// <summary>Opens the About &amp; Update dialog.</summary>
    [ObservableProperty]
    private PageAction? _aboutAction;

    /// <summary>Asks the user (title, message, OK button); set by the view. Without one, everything is confirmed.</summary>
    public Func<string, string, string, Task<bool>> Confirm { get; set; } = (_, _, _) => Task.FromResult(true);

    /// <summary>Shows a single-button modal notice (title, message, OK button); set by the view.</summary>
    public Func<string, string, string, Task> Notify { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary>Asks the user for a single line of text (title, message, initial, OK button); set by the view.</summary>
    public Func<string, string, string, string, Task<string?>> Prompt { get; set; } = (_, _, initial, _) => Task.FromResult<string?>(initial);

    /// <summary>Lets the user choose a target folder (existing id or relative path); set by the view.</summary>
    public Func<string, string, IReadOnlyList<FolderOption>, string, long?, string, Task<Views.FolderPickResult?>> PickFolder { get; set; } =
        (_, _, _, _, _, _) => Task.FromResult<Views.FolderPickResult?>(null);

    /// <summary>
    /// Mobile-consistent organize target dialog (Year/MMDD[.Location][.Note] with existing-folder auto-selection);
    /// set by the view.
    /// </summary>
    public Func<IReadOnlyList<MediaItem>, Func<string, string?, Task<ImportFoldersResponse>>, Task<Views.OrganizePickResult?>> PickOrganizeTarget { get; set; } =
        (_, _) => Task.FromResult<Views.OrganizePickResult?>(null);

    /// <summary>Remote only: whether items can be kept on this computer.</summary>
    public bool CanKeepOffline => Session.Source.Offline is not null;

    /// <summary>Keeps items on this computer after asking, telling how much will be downloaded.</summary>
    public async Task KeepOfflineAsync(Remote.OfflineKind kind, string title, string subtitle, IReadOnlyList<MediaItem> items)
    {
        if (Session.Source.Offline is not { } store || items.Count == 0)
            return;
        if (!await Confirm(Localizer.Get(LocKeys.Common_KeepOffline), Localizer.Get(LocKeys.Browser_KeepOfflineConfirm, title, OfflineViewModel.Describe(items)), Localizer.Get(LocKeys.Common_Download)))
            return;
        store.Add(kind, title, subtitle, items);
        ShowToast(Localizer.Get(LocKeys.Browser_KeepOfflineStarted, title));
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
            ConnectionStatus.Connecting => Localizer.Get(LocKeys.Browser_Connecting),
            _ => Localizer.Get(LocKeys.Browser_CannotConnect, Name),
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
            ShowToast(favorite ? Localizer.Get(LocKeys.Browser_FavoriteFailed, ex.Message) : Localizer.Get(LocKeys.Browser_UnfavoriteFailed, ex.Message));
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
                ShowToast(Localizer.Get(LocKeys.Browser_FileNotFound));
                return null;
            }

            var newName = await Prompt(Localizer.Get(LocKeys.Browser_RenameFileTitle), Localizer.Get(LocKeys.Browser_RenameFilePrompt), detail.FileName, Localizer.Get(LocKeys.Common_Rename));
            if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), detail.FileName, StringComparison.Ordinal))
                return null;

            var renamed = await Session.Source.RenameMediaAsync(item.Id, newName.Trim());
            if (renamed is null)
            {
                ShowToast(Localizer.Get(LocKeys.Browser_FileNotFound));
                return null;
            }

            Session.Updates.Put(renamed.Item);
            ShowToast(Localizer.Get(LocKeys.Browser_RenamedToast, renamed.Detail.FileName));
            await ReloadAfterMutationAsync();
            return renamed;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_RenameFailed, ex.Message));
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
            var label = items.Count == 1 ? Localizer.Get(LocKeys.Browser_SingleItemLabel) : Localizer.Get(LocKeys.Browser_SelectedItemsLabel, items.Count);
            var initial = "";
            if (items[0].Id > 0 && await Session.Source.GetMediaDetailAsync(items[0].Id) is { } detail)
            {
                var norm = detail.Path.Replace('\\', '/');
                var slash = norm.LastIndexOf('/');
                if (slash > 0)
                    initial = norm[..slash];
            }

            var picked = await PickFolder(Localizer.Get(LocKeys.Browser_MoveToFolderTitle), Localizer.Get(LocKeys.Browser_MoveToFolderPrompt, label), folders, initial, null, Localizer.Get(LocKeys.Common_Move));
            if (picked is null)
                return false;

            var moved = await Session.Source.MoveMediaAsync(items.Select(i => i.Id).ToList(), picked.FolderId, picked.RelativePath);
            if (moved is null)
            {
                ShowToast(Localizer.Get(LocKeys.Browser_MoveNotFound));
                return false;
            }

            var destLabel = string.IsNullOrEmpty(moved.TargetPath) ? Localizer.Get(LocKeys.Common_RootFolder) : moved.TargetPath;
            ShowToast(Localizer.Get(LocKeys.Browser_MovedToast, moved.Moved.Count, destLabel));
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_MoveFailed, ex.Message));
            return false;
        }
    }

    /// <summary>
    /// Organizes one or more synced phone photos into the server's photo directory using the same
    /// Year/MMDD[.Location][.Note] dialog and existing-folder auto-matching rules as mobile.
    /// Available only when the server has a valid photo root configured.
    /// </summary>
    public async Task<bool> OrganizePhonePhotosAsync(IReadOnlyList<MediaItem> items)
    {
        var phoneItems = items.Where(i => i.Id < 0).ToList();
        if (phoneItems.Count == 0 || !CanOrganizePhonePhotos)
            return false;

        try
        {
            var status = await Session.Source.GetStatusAsync();
            if (status is { PhotoRootConfigured: false })
            {
                CanOrganizePhonePhotos = false;
                ShowToast(Localizer.Get(LocKeys.Browser_ServerNoPhotoRootToast));
                return false;
            }

            var picked = await PickOrganizeTarget(
                phoneItems,
                (year, prefix) => Session.Source.GetImportFoldersAsync(year, prefix));
            if (picked is null)
                return false;

            var organized = await Session.Source.OrganizePhonePhotosAsync(
                phoneItems.Select(i => i.Id).ToList(),
                picked.Year,
                picked.FolderName);
            if (organized is null || organized.Moved.Count == 0)
            {
                ShowToast(Localizer.Get(LocKeys.Browser_OrganizeNotFound));
                return false;
            }

            var targetDesc = organized.TargetPaths.Count switch
            {
                0 => $"{picked.Year}/{picked.FolderName}",
                1 => string.IsNullOrEmpty(organized.TargetPaths[0]) ? Localizer.Get(LocKeys.Common_RootFolder) : organized.TargetPaths[0],
                _ => Localizer.Get(LocKeys.Browser_OrganizeMultiTarget, organized.TargetPaths[0], organized.TargetPaths.Count),
            };
            ShowToast(Localizer.Get(LocKeys.Browser_OrganizedToast, organized.Moved.Count, targetDesc));
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_OrganizeFailed, ex.Message));
            return false;
        }
    }

    /// <summary>Moves one or more photos/videos to the Windows Recycle Bin after confirmation.</summary>
    public async Task<bool> DeleteMediaAsync(IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0)
            return false;
        var label = items.Count == 1 ? Localizer.Get(LocKeys.Browser_DeleteSingleLabel) : Localizer.Get(LocKeys.Browser_DeleteMultiLabel, items.Count);
        if (!await Confirm(Localizer.Get(LocKeys.Browser_MoveToRecycleBinTitle), Localizer.Get(LocKeys.Browser_MoveToRecycleBinPrompt, label), Localizer.Get(LocKeys.Common_Delete)))
            return false;
        try
        {
            var deleted = await Session.Source.DeleteMediaAsync(items.Select(i => i.Id).ToList());
            ShowToast(Localizer.Get(LocKeys.Browser_MovedToRecycleBinToast, deleted.DeletedIds.Count));
            await ReloadAfterMutationAsync();
            return deleted.DeletedIds.Count > 0;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_DeleteFailed, ex.Message));
            return false;
        }
    }

    /// <summary>Renames a folder on disk and refreshes open pages.</summary>
    public async Task<bool> RenameFolderAsync(FolderSummary folder)
    {
        if (folder.Id <= 0)
            return false;
        var newName = await Prompt(Localizer.Get(LocKeys.Browser_RenameFolderTitle), Localizer.Get(LocKeys.Browser_RenameFolderPrompt), folder.Name, Localizer.Get(LocKeys.Common_Rename));
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), folder.Name, StringComparison.Ordinal))
            return false;
        try
        {
            var updated = await Session.Source.RenameFolderAsync(folder.Id, newName.Trim());
            if (updated is null)
            {
                ShowToast(Localizer.Get(LocKeys.Browser_FolderNotFound));
                return false;
            }

            ShowToast(Localizer.Get(LocKeys.Browser_FolderRenamedToast, updated.Name));
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_RenameFailed, ex.Message));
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

            var picked = await PickFolder(Localizer.Get(LocKeys.Browser_MoveFolderTitle), Localizer.Get(LocKeys.Browser_MoveFolderPrompt, folder.Name), folders, parentRel, folder.Id, Localizer.Get(LocKeys.Common_Move));
            if (picked is null)
                return false;

            var updated = await Session.Source.MoveFolderAsync(folder.Id, picked.FolderId, picked.RelativePath);
            if (updated is null)
            {
                ShowToast(Localizer.Get(LocKeys.Browser_FolderNotFound));
                return false;
            }

            ShowToast(Localizer.Get(LocKeys.Browser_FolderMovedToast, updated.Name));
            await ReloadAfterMutationAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_MoveFailed, ex.Message));
            return false;
        }
    }

    /// <summary>Moves a folder and all its contents to the Windows Recycle Bin after confirmation.</summary>
    public async Task<bool> DeleteFolderAsync(FolderSummary folder)
    {
        if (folder.Id <= 0)
            return false;
        if (!await Confirm(Localizer.Get(LocKeys.Browser_DeleteFolderTitle), Localizer.Get(LocKeys.Browser_DeleteFolderPrompt, folder.Name, folder.TotalCount), Localizer.Get(LocKeys.Common_Delete)))
            return false;
        try
        {
            var deleted = await Session.Source.DeleteFolderAsync(folder.Id);
            if (deleted is null)
            {
                ShowToast(Localizer.Get(LocKeys.Browser_FolderNotFound));
                return false;
            }

            ShowToast(Localizer.Get(LocKeys.Browser_FolderDeletedToast, folder.Name));
            await ReloadAfterMutationAsync(removedFolderId: folder.Id);
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_DeleteFailed, ex.Message));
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

    /// <summary>System clipboard writer; replaceable in unit tests.</summary>
    internal IClipboardService Clipboard { get; set; } = WindowsClipboard.Instance;

    /// <summary>Image decoder/encoder for clipboard copies; replaceable in unit tests without an Avalonia render backend.</summary>
    internal Func<byte[], int, ClipboardImageData> ImageEncoder { get; set; } = ClipboardImageEncoder.DecodeAndEncode;

    /// <summary>Copies the item's local full file path to the clipboard when available on this computer.</summary>
    public bool CopyFilePath(MediaItem item)
    {
        if (Session.Source.LocalPath(item.Id) is not { Length: > 0 } path)
            return false;
        try
        {
            Clipboard.SetText(path);
            ShowToast(Localizer.Get(LocKeys.Browser_FilePathCopiedToast));
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_CopyFilePathFailed, ex.Message));
            return false;
        }
    }

    /// <summary>
    /// Decodes a photo (preferring the original and falling back to preview), applies EXIF orientation
    /// and any unsaved clockwise rotation, and writes PNG + CF_DIB payloads to the Windows clipboard.
    /// </summary>
    public async Task<bool> CopyImageAsync(MediaItem item, int clockwiseTurnDegrees = 0, CancellationToken cancellationToken = default)
    {
        var latest = Session.Updates.Latest(item);
        if (latest.Kind != MediaKind.Photo)
            return false;
        try
        {
            Stream? stream = null;
            Exception? originalError = null;
            try
            {
                stream = await Session.Source.OpenImageAsync(ImageRequest.Original(latest), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                originalError = ex;
            }

            stream ??= await Session.Source.OpenImageAsync(ImageRequest.Preview(latest), cancellationToken);
            if (stream is null)
            {
                if (originalError is not null)
                    throw originalError;
                ShowToast(Localizer.Get(LocKeys.Browser_FileNotFound));
                return false;
            }

            await using (stream)
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);
                var bytes = buffer.ToArray();
                var imageData = await Task.Run(() => ImageEncoder(bytes, clockwiseTurnDegrees), cancellationToken);
                Clipboard.SetImage(imageData);
            }

            ShowToast(Localizer.Get(LocKeys.Browser_ImageCopiedToast));
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            ShowToast(Localizer.Get(LocKeys.Browser_CopyImageFailed, ex.Message));
            return false;
        }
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
        Localizer.LanguageChanged -= _languageChangedHandler;
        _phonePhotos?.Dispose();
        Viewer?.Dispose();
        Session.Dispose();
    }
}
