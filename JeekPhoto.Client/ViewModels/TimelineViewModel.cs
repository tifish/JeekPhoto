using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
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
    private readonly HashSet<string> _loadedMonths = [];
    private readonly HashSet<string> _requested = [];
    private IReadOnlyList<DayBucket> _dayList = [];
    private int[] _starts = [];
    private int _count;
    private int _loadedChanges = -1;
    private int _generation;

    public TimelineViewModel(BrowserViewModel browser, bool favoritesOnly) : base(browser)
    {
        FavoritesOnly = favoritesOnly;
        Title = "时间";
    }

    public bool FavoritesOnly { get; }

    public override bool CanSelect => true;

    public override IReadOnlyList<PageAction> SelectionActions => BuildSelectionActions();

    private IReadOnlyList<PageAction> BuildSelectionActions()
    {
        var list = new List<PageAction>
        {
            new("收藏/取消收藏", ToggleFavoriteSelectedAsync),
            new("移动到…", MoveSelectionAsync),
            new("删除", DeleteSelectionAsync, IsDanger: true),
        };
        if (Browser.CanKeepOffline)
            list.Add(new("离线保存", KeepSelectionOfflineAsync));
        return list;
    }

    private async Task ToggleFavoriteSelectedAsync()
    {
        var items = SelectedItems();
        if (items.Count == 0)
            return;
        var target = items.Any(i => !i.Favorite);
        foreach (var item in items)
        {
            if (item.Favorite != target)
                await Browser.SetFavoriteAsync(item, target);
        }
        Browser.ShowToast(target ? $"已收藏 {items.Count} 项。" : $"已取消收藏 {items.Count} 项。");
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
        var days = items.Select(i => i.TakenAt[..10]).Distinct().Order().ToList();
        var range = days.Count == 1 ? Format.Day(days[0]) : $"{Format.Day(days[0])} ~ {Format.Day(days[^1])}";
        await Browser.KeepOfflineAsync(Remote.OfflineKind.Selection, $"选中的 {items.Count} 项", range, items);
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
        Loading = !silent || _dayList.Count == 0;
        var changes = Session.Updates.FavoriteChanges;
        try
        {
            var days = await Source.GetDaysAsync(FavoritesOnly);
            if (!days.SequenceEqual(_dayList, DayComparer.Instance))
                ShowDays(days);
            // Loaded months stay on screen and are replaced in place when they come again.
            _generation++;
            _requested.Clear();
            Error = null;
            _loadedChanges = changes;
            EmptyText = days.Count == 0 ? FavoritesOnly ? "还没有收藏。在大图里点星标收藏照片。" : "还没有照片。" : null;
            ItemsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (_dayList.Count == 0)
                Error = Describe(ex);
        }
        finally
        {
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
            sections.Add(new MediaSection($"{Format.Day(day.Day)}  {day.Count} 项", this, total, day.Count)
            {
                Tag = day.Day,
                ScrollLabel = Format.Month(day.Day[..7]),
            });
            total += day.Count;
        }

        _count = total;
        Subtitle = $"{total:N0} 项";
        Sections = sections;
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

    /// <summary>A day's items, or null while its month is loading (asking starts it).</summary>
    public IReadOnlyList<MediaItem>? ItemsOf(string day)
    {
        var month = day[..7];
        Request(month);
        if (!_loadedMonths.Contains(month))
            return null;
        return _days.TryGetValue(day, out var items) ? items : [];
    }

    /// <summary>Position of a day's first item in the whole timeline.</summary>
    public int StartOf(string day)
    {
        for (var i = 0; i < _dayList.Count; i++)
        {
            if (_dayList[i].Day == day)
                return _starts[i];
        }

        return -1;
    }

    /// <summary>All of a month's items, fetched when needed.</summary>
    public async Task<IReadOnlyList<MediaItem>?> LoadDayAsync(string day)
    {
        if (ItemsOf(day) is { } items)
            return items;
        try
        {
            var media = await Source.GetMonthMediaAsync(day[..7], FavoritesOnly);
            ShowMonth(day[..7], media);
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
                        ShowMonth(month, items);
                });
            }
            catch (Exception)
            {
                // Asked again the next time a cell of the month is drawn.
                Dispatcher.UIThread.Post(() => _requested.Remove(month));
            }
        });
    }

    private void ShowMonth(string month, IReadOnlyList<MediaItem> items)
    {
        foreach (var day in _days.Keys.Where(d => d.StartsWith(month, StringComparison.Ordinal)).ToList())
            _days.Remove(day);
        // Newest first within the month, so each day's slice keeps the timeline order.
        foreach (var group in items.GroupBy(i => i.TakenAt.Length >= 10 ? i.TakenAt[..10] : i.TakenAt))
            _days[group.Key] = group.ToList();
        _loadedMonths.Add(month);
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
