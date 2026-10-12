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
    private OfflineViewModel? _offlinePage;

    public BrowserViewModel(BrowserSession session)
    {
        Session = session;
        session.Source.StatusChanged += () => Dispatcher.UIThread.Post(OnStatusChanged);
        CellSize = session.Settings.CellSize;
        var tab = Enum.TryParse<BrowserTab>(session.Settings.LastTab, out var last) && last != BrowserTab.Settings ? last : BrowserTab.Folders;
        if (tab == BrowserTab.Offline && session.Source.IsLocal)
            tab = BrowserTab.Folders;
        SelectTab(tab);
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

    [ObservableProperty]
    private double _cellSize;

    [ObservableProperty]
    private ViewerViewModel? _viewer;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private bool _offline;

    /// <summary>A newer version of this program to install, offered in the top bar (the PC client's self-update).</summary>
    [ObservableProperty]
    private PageAction? _update;

    /// <summary>Asks the user (title, message, OK button); set by the view. Without one, everything is confirmed.</summary>
    public Func<string, string, string, Task<bool>> Confirm { get; set; } = (_, _, _) => Task.FromResult(true);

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
        Page.OnShown();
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
    public async Task SetFavoriteAsync(MediaItem item, bool favorite)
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
        }
        catch (Exception ex)
        {
            Session.Updates.Put(latest, favoriteChanged: true);
            ShowToast(favorite ? $"收藏失败：{ex.Message}" : $"取消收藏失败：{ex.Message}");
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
    private Task RefreshAsync() => Page?.LoadAsync(silent: false) ?? Task.CompletedTask;

    public void Dispose()
    {
        Viewer?.Dispose();
        Session.Dispose();
    }
}
