using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>
/// The whole library by day. The day list (with counts) comes first so the grid is laid out at
/// once; items are fetched a month at a time when one of the month's cells (or a viewer page)
/// first needs them.
/// </summary>
public sealed partial class TimelineViewModel : PageViewModel, IMediaList
{
    private readonly Dictionary<string, List<MediaItem>> _days = [];
    private readonly Dictionary<string, int> _loadedMonthGenerations = [];
    private readonly HashSet<string> _requested = [];
    private IReadOnlyList<DayBucket> _dayList = [];
    private int[] _starts = [];
    private int _count;
    private int _loadedChanges = -1;
    private int _generation;
    private int _loadVersion;

    public TimelineViewModel(BrowserViewModel browser, bool favoritesOnly) : base(browser)
    {
        FavoritesOnly = favoritesOnly;
        Title = Localizer.Get(LocKeys.Nav_Timeline);
    }

    public bool FavoritesOnly { get; }

    public override bool CanSelect => true;

    public override IReadOnlyList<PageAction> SelectionActions => BuildSelectionActions();

    private IReadOnlyList<PageAction> BuildSelectionActions()
    {
        var list = new List<PageAction>
        {
            new(Localizer.Get(LocKeys.Selection_ToggleFavorite), ToggleFavoriteSelectedAsync),
            new(Localizer.Get(LocKeys.Common_MoveToEllipsis), MoveSelectionAsync),
            new(Localizer.Get(LocKeys.Common_Delete), DeleteSelectionAsync, IsDanger: true),
        };
        if (Browser.CanKeepOffline)
            list.Add(new(Localizer.Get(LocKeys.Common_KeepOffline), KeepSelectionOfflineAsync));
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
            Browser.ShowToast(target
                ? Localizer.Get(LocKeys.Selection_FavoritedToast, attempted == 0 ? items.Count : succeeded)
                : Localizer.Get(LocKeys.Selection_UnfavoritedToast, attempted == 0 ? items.Count : succeeded));
        if (succeeded == attempted)
            ClearSelection();
    }

    private async Task MoveSelectionAsync()
    {
        if (await Browser.MoveMediaAsync(SelectedItems()))
            ClearSelection();
    }

    private async Task DeleteSelectionAsync()
    {
        if (await Browser.DeleteMediaAsync(SelectedItems()))
            ClearSelection();
    }

    /// <summary>Selected items: they were on screen, so their months are loaded.</summary>
    private List<MediaItem> SelectedItems() =>
        _days.Values.SelectMany(d => d).Where(i => Selection.Contains(i.Id)).Select(Session.Updates.Latest).ToList();

    private async Task KeepSelectionOfflineAsync()
    {
        var items = SelectedItems();
        if (items.Count == 0)
            return;
        var days = items.Select(i => i.TakenAt.Length >= 10 ? i.TakenAt[..10] : i.TakenAt).Distinct().Order().ToList();
        var range = days.Count == 1 ? Format.Day(days[0]) : $"{Format.Day(days[0])} ~ {Format.Day(days[^1])}";
        await Browser.KeepOfflineAsync(Remote.OfflineKind.Selection, Localizer.Get(LocKeys.Selection_OfflineTitleShort, items.Count), range, items);
        ClearSelection();
    }

    /// <summary>Keeps one day offline (its header clicked).</summary>
    public async Task KeepDayOfflineAsync(string day)
    {
        if (await LoadDayAsync(day) is { Count: > 0 } items)
            await Browser.KeepOfflineAsync(Remote.OfflineKind.Day, Format.Day(day), "", items.Select(Session.Updates.Latest).ToList());
    }

    [ObservableProperty]
    private IReadOnlyList<MediaSection> _sections = [];

    public event Action? ItemsChanged;

    public int Count => _count;

    public IReadOnlyList<DayBucket> Days => _dayList;

    public override async Task LoadAsync(bool silent)
    {
        var version = ++_loadVersion;
        Loading = !silent || _dayList.Count == 0;
        var changes = Session.Updates.FavoriteChanges;
        try
        {
            var days = await Source.GetDaysAsync(FavoritesOnly);
            if (version != _loadVersion)
                return;
            if (!days.SequenceEqual(_dayList, DayComparer.Instance))
                ShowDays(days);
            // Loaded months stay on screen and are replaced in place when they come again.
            _generation++;
            _requested.Clear();
            Error = null;
            _loadedChanges = changes;
            EmptyText = days.Count == 0 ? FavoritesOnly ? Localizer.Get(LocKeys.Timeline_EmptyFavorites) : Localizer.Get(LocKeys.Timeline_Empty) : null;
            ItemsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (version == _loadVersion && _dayList.Count == 0)
                Error = Describe(ex);
        }
        finally
        {
            if (version == _loadVersion)
                Loading = false;
        }
    }

    private void ShowDays(IReadOnlyList<DayBucket> days)
    {
        _dayList = days;
        _starts = new int[days.Count];
        var total = 0;
        var sections = new List<MediaSection>(days.Count);
        for (var i = 0; i < days.Count; i++)
        {
            _starts[i] = total;
            var day = days[i];
            sections.Add(new MediaSection(Localizer.Get(LocKeys.Timeline_DayHeader, Format.Day(day.Day), day.Count), this, total, day.Count)
            {
                Tag = day.Day,
                ScrollLabel = Format.Month(MonthOf(day.Day)),
            });
            total += day.Count;
        }

        _count = total;
        Subtitle = Localizer.Get(LocKeys.Folder_CountItems, total);
        Sections = sections;
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Title = Localizer.Get(LocKeys.Nav_Timeline);
        if (_dayList.Count > 0)
            ShowDays(_dayList);
        else if (EmptyText is not null)
            EmptyText = FavoritesOnly ? Localizer.Get(LocKeys.Timeline_EmptyFavorites) : Localizer.Get(LocKeys.Timeline_Empty);
    }

    public MediaItem? ItemAt(int index)
    {
        if (_dayList.Count == 0 || index < 0 || index >= _count)
            return null;
        var dayIndex = Array.BinarySearch(_starts, index);
        if (dayIndex < 0)
            dayIndex = ~dayIndex - 1;
        var day = _dayList[dayIndex].Day;
        var items = ItemsOf(day);
        return items is not null && index - _starts[dayIndex] < items.Count ? items[index - _starts[dayIndex]] : null;
    }

    private static string MonthOf(string day) => day.Length >= 7 ? day[..7] : day;

    /// <summary>A day's items, or null while its month is loading (asking starts it).</summary>
    public IReadOnlyList<MediaItem>? ItemsOf(string day)
    {
        var month = MonthOf(day);
        Request(month);
        if (!_loadedMonthGenerations.ContainsKey(month))
            return null;
        return _days.TryGetValue(day, out var items) ? items : [];
    }

    /// <summary>All of a month's items, fetched when needed.</summary>
    public async Task<IReadOnlyList<MediaItem>?> LoadDayAsync(string day)
    {
        var month = MonthOf(day);
        if (_loadedMonthGenerations.TryGetValue(month, out var loadedGen) && loadedGen == _generation)
            return _days.TryGetValue(day, out var items) ? items : [];
        var generation = _generation;
        try
        {
            var media = await Source.GetMonthMediaAsync(month, FavoritesOnly);
            if (generation == _generation)
                ShowMonth(month, media, generation);
            return _days.TryGetValue(day, out var loaded) ? loaded : [];
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Request(string month)
    {
        if (!_requested.Add(month))
            return;
        var generation = _generation;
        _ = Task.Run(async () =>
        {
            try
            {
                var items = await Source.GetMonthMediaAsync(month, FavoritesOnly);
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation == _generation)
                        ShowMonth(month, items, generation);
                });
            }
            catch (Exception)
            {
                // Asked again the next time a cell of the month is drawn.
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation == _generation)
                        _requested.Remove(month);
                });
            }
        });
    }

    private void ShowMonth(string month, IReadOnlyList<MediaItem> items, int generation)
    {
        foreach (var day in _days.Keys.Where(d => d.StartsWith(month, StringComparison.Ordinal)).ToList())
            _days.Remove(day);
        // Newest first within the month, so each day's slice keeps the timeline order.
        foreach (var group in items.GroupBy(i => i.TakenAt.Length >= 10 ? i.TakenAt[..10] : i.TakenAt))
            _days[group.Key] = group.ToList();
        _loadedMonthGenerations[month] = generation;
        ItemsChanged?.Invoke();
    }

    public override void OnShown()
    {
        if (FavoritesOnly && _loadedChanges >= 0 && _loadedChanges != Session.Updates.FavoriteChanges)
            _ = LoadAsync(silent: true);
    }

    private sealed class DayComparer : IEqualityComparer<DayBucket>
    {
        public static readonly DayComparer Instance = new();

        public bool Equals(DayBucket? x, DayBucket? y) => x?.Day == y?.Day && x?.Count == y?.Count;

        public int GetHashCode(DayBucket obj) => HashCode.Combine(obj.Day, obj.Count);
    }
}
