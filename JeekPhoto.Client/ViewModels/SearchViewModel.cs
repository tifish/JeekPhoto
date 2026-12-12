using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>
/// Search box and recent searches; results in groups: people, folders, photos whose name,
/// camera or date matches (by day), and photos whose picture matches the words (best first).
/// </summary>
public sealed partial class SearchViewModel : PageViewModel
{
    private const int HistorySize = 20;
    private int _searchVersion;

    public SearchViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = "搜索";
        foreach (var query in browser.Session.Settings.SearchHistory)
            History.Add(query);
    }

    [ObservableProperty]
    private string _query = "";

    public ObservableCollection<string> History { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInitialHint))]
    private bool _hasResults;

    public bool ShowInitialHint => !HasResults && string.IsNullOrEmpty(Error);

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(Error))
            OnPropertyChanged(nameof(ShowInitialHint));
    }

    [ObservableProperty]
    private IReadOnlyList<Card> _people = [];

    [ObservableProperty]
    private IReadOnlyList<Card> _folders = [];

    [ObservableProperty]
    private IReadOnlyList<MediaSection> _sections = [];

    [ObservableProperty]
    private string? _peopleHeader;

    [ObservableProperty]
    private string? _foldersHeader;

    public override bool CanSelect => false;

    public override Task LoadAsync(bool silent) => Query.Length > 0 && HasResults ? SearchCoreAsync(silent) : Task.CompletedTask;

    [RelayCommand]
    public Task SearchAsync() => SearchCoreAsync(silent: false);

    private async Task SearchCoreAsync(bool silent)
    {
        var query = Query.Trim();
        if (query.Length == 0)
            return;
        if (!silent)
            Remember(query);
        var version = ++_searchVersion;
        if (!silent)
            Loading = true;
        Error = null;
        try
        {
            var result = await Source.SearchAsync(query);
            if (version != _searchVersion)
                return;
            Show(result);
        }
        catch (Exception ex)
        {
            if (version == _searchVersion)
                Error = Describe(ex);
        }
        finally
        {
            if (version == _searchVersion)
                Loading = false;
        }
    }

    [RelayCommand]
    private Task SearchForAsync(string query)
    {
        Query = query;
        return SearchAsync();
    }

    [RelayCommand]
    private void ClearHistory()
    {
        History.Clear();
        Session.Settings.SearchHistory.Clear();
        Session.SaveSettings();
    }

    private void Remember(string query)
    {
        History.Remove(query);
        History.Insert(0, query);
        while (History.Count > HistorySize)
            History.RemoveAt(History.Count - 1);
        Session.Settings.SearchHistory = History.ToList();
        Session.SaveSettings();
    }

    private void Show(SearchResult result)
    {
        People = (result.People ?? []).Select(p => new Card((p, false), ImageRequest.Face(p.CoverFaceId, p.CoverVersion), p.Name, $"{p.Count:N0} 张", Round: true)).ToList();
        Folders = result.Folders.Select(f => new Card(f, ImageRequest.Cover(f), f.Name, $"{f.TotalCount:N0} 项")).ToList();
        PeopleHeader = People.Count > 0 ? $"人物  {People.Count}" : null;
        FoldersHeader = Folders.Count > 0 ? $"文件夹  {Folders.Count}" : null;

        var sections = new List<MediaSection>();
        if (result.Media.Count > 0)
        {
            var photos = new FixedMediaList(result.Media);
            var more = result.MediaTotal > result.Media.Count ? $"（共 {result.MediaTotal:N0} 项，显示最新的 {result.Media.Count:N0} 项）" : "";
            sections.Add(new MediaSection($"照片  {result.MediaTotal:N0} 项{more}", photos, 0, 0));
            sections.AddRange(DaySections.Of(photos));
        }

        if (result.Similar is { Count: > 0 } similar)
        {
            var list = new FixedMediaList(similar);
            sections.Add(new MediaSection($"画面内容  {similar.Count:N0} 项，按相似度排列", list, 0, similar.Count) { ScrollLabel = "画面内容" });
        }

        Sections = sections;
        HasResults = true;
        Subtitle = Query.Trim();
        EmptyText = People.Count + Folders.Count + sections.Count == 0 ? "没有找到。" : null;
    }
}
