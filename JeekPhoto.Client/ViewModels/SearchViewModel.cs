using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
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
    private SearchResult? _lastResult;

    public SearchViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = Localizer.Get(LocKeys.Nav_Search);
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
        _lastResult = result;
        People = (result.People ?? []).Select(p => new Card((p, false), ImageRequest.Face(p.CoverFaceId, p.CoverVersion), p.Name, Localizer.Get(LocKeys.People_PhotoCount, p.Count), Round: true)).ToList();
        Folders = result.Folders.Select(f => new Card(f, ImageRequest.Cover(f), f.Name, Localizer.Get(LocKeys.Folder_CountItems, f.TotalCount))).ToList();
        PeopleHeader = People.Count > 0 ? Localizer.Get(LocKeys.People_Header, People.Count) : null;
        FoldersHeader = Folders.Count > 0 ? Localizer.Get(LocKeys.Search_FoldersHeader, Folders.Count) : null;

        var sections = new List<MediaSection>();
        if (result.Media.Count > 0)
        {
            var photos = new FixedMediaList(result.Media);
            var more = result.MediaTotal > result.Media.Count ? Localizer.Get(LocKeys.Search_MediaMore, result.MediaTotal, result.Media.Count) : "";
            sections.Add(new MediaSection(Localizer.Get(LocKeys.Search_PhotosHeader, result.MediaTotal, more), photos, 0, 0));
            sections.AddRange(DaySections.Of(photos));
        }

        if (result.Similar is { Count: > 0 } similar)
        {
            var list = new FixedMediaList(similar);
            sections.Add(new MediaSection(Localizer.Get(LocKeys.Search_SimilarHeader, similar.Count), list, 0, similar.Count) { ScrollLabel = Localizer.Get(LocKeys.Search_SimilarScrollLabel) });
        }

        Sections = sections;
        HasResults = true;
        Subtitle = Query.Trim();
        EmptyText = People.Count + Folders.Count + sections.Count == 0 ? Localizer.Get(LocKeys.Search_NoResults) : null;
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Title = Localizer.Get(LocKeys.Nav_Search);
        if (_lastResult is { } last)
            Show(last);
    }
}
