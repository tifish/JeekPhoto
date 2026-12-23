using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

public sealed partial class PhoneDeviceTab : ObservableObject
{
    public PhoneDeviceTab(PhonePhotoSource source, bool selected)
    {
        DeviceId = source.DeviceId;
        DeviceName = source.DeviceName;
        TotalCount = source.TotalCount;
        SyncActive = source.SyncActive;
        StatusText = source.StatusText;
        _isSelected = selected;
    }

    public string DeviceId { get; }
    public string DeviceName { get; }
    public int TotalCount { get; }
    public bool SyncActive { get; }
    public string StatusText { get; }
    public string DisplayText => TotalCount > 0 ? $"{DeviceName} · {TotalCount:N0}" : DeviceName;
    public string TooltipText => string.IsNullOrEmpty(StatusText) ? DeviceName : $"{DeviceName}（{StatusText}）";

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class PhoneCategoryTab : ObservableObject
{
    public PhoneCategoryTab(PhonePhotoCategory category, bool selected)
    {
        Category = category.Category;
        Label = category.Label;
        MediaCount = category.MediaCount;
        DirectoryExists = category.DirectoryExists;
        Revision = category.Revision;
        _isSelected = selected;
    }

    public SyncCategory Category { get; }
    public string Label { get; }
    public int MediaCount { get; }
    public bool DirectoryExists { get; }
    public long Revision { get; }
    public string DisplayText => $"{AppLocalization.CategoryLabel(Category)} · {MediaCount:N0}";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// Displays phone photos and screenshots synced to this PC, grouped by day with month-on-demand
/// loading (matching <see cref="TimelineViewModel"/>). Supports multiple synced phones, empty
/// states, and live refresh on incremental sync.
/// </summary>
public sealed partial class PhonePhotosViewModel : PageViewModel, IMediaList, IDisposable
{
    private readonly Dictionary<string, List<MediaItem>> _days = [];
    private readonly Dictionary<string, int> _loadedMonthGenerations = [];
    private readonly HashSet<string> _requested = [];
    private readonly Action _phoneChangedHandler;
    private readonly DispatcherTimer? _remotePollTimer;

    private IReadOnlyList<PhonePhotoSource> _rawDevices = [];
    private IReadOnlyList<DayBucket> _allDays = [];
    private IReadOnlyList<DayBucket> _dayList = [];
    private int[] _starts = [];
    private int _count;
    private int _generation;
    private int _loadVersion;
    private string? _loadedDeviceId;
    private SyncCategory? _loadedCategory;
    private long _loadedRevision = -1;
    private bool _disposed;
    private bool _refreshQueued;

    public PhonePhotosViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = Localizer.Get(LocKeys.Nav_PhonePhotosTitle);
        _phoneChangedHandler = () => Dispatcher.UIThread.Post(OnSourcePhonePhotosChanged);
        Source.PhonePhotosChanged += _phoneChangedHandler;

        if (!Source.IsLocal)
        {
            _remotePollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _remotePollTimer.Tick += (_, _) =>
            {
                if (!_disposed && ReferenceEquals(Browser.Page, this) && Source.Status == ConnectionStatus.Connected)
                    _ = LoadAsync(silent: true);
            };
        }
    }

    public ObservableCollection<PhoneDeviceTab> Devices { get; } = [];

    public ObservableCollection<PhoneCategoryTab> Categories { get; } = [];

    public IReadOnlyList<PhonePhotoSource> RawDevices => _rawDevices;

    public bool HasSyncAction => (Browser.SyncAction ?? Browser.SettingsAction) is not null;

    public bool CanOrganize => Browser.CanOrganizePhonePhotos;

    internal void OnCanOrganizeChanged()
    {
        OnPropertyChanged(nameof(CanOrganize));
        OnPropertyChanged(nameof(SelectionActions));
        if (!CanOrganize && OnlyBusyDays)
        {
            OnlyBusyDays = false;
            ApplyDayFilterAndEmptyState();
        }
        else if (_dayList.Count > 0)
        {
            RebuildSections();
        }
    }

    [ObservableProperty]
    private bool _onlyBusyDays;

    [ObservableProperty]
    private bool _showClearBusyFilterAction;

    [RelayCommand]
    private void ToggleBusyDays()
    {
        OnlyBusyDays = !OnlyBusyDays;
        ApplyDayFilterAndEmptyState();
    }

    [RelayCommand]
    private void ClearBusyDaysFilter()
    {
        if (!OnlyBusyDays)
            return;
        OnlyBusyDays = false;
        ApplyDayFilterAndEmptyState();
    }

    [ObservableProperty]
    private bool _hasDevices;

    [ObservableProperty]
    private bool _showConfigureSyncAction;

    [ObservableProperty]
    private string? _selectedDeviceId;

    [ObservableProperty]
    private string _selectedDeviceName = "";

    [ObservableProperty]
    private SyncCategory _selectedCategory = SyncCategory.Photos;

    [ObservableProperty]
    private bool _indexing;

    [ObservableProperty]
    private string? _statusBadge;

    [ObservableProperty]
    private bool _isStatusActive;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private IReadOnlyList<MediaSection> _sections = [];

    public override bool CanSelect => true;

    public override IReadOnlyList<PageAction> SelectionActions => BuildSelectionActions();

    public int Count => _count;

    public event Action? ItemsChanged;

    private IReadOnlyList<PageAction> BuildSelectionActions()
    {
        var list = new List<PageAction>();
        if (CanOrganize)
        {
            list.Add(new(Localizer.Get(LocKeys.Phone_OrganizeToLibrary), OrganizeSelectionAsync));
            list.Add(new(Localizer.Get(LocKeys.Phone_MoveToLibraryEllipsis), MoveSelectionAsync));
        }
        list.Add(new(Localizer.Get(LocKeys.Common_Delete), DeleteSelectionAsync, IsDanger: true));
        if (Browser.CanKeepOffline)
            list.Add(new(Localizer.Get(LocKeys.Common_KeepOffline), KeepSelectionOfflineAsync));
        return list;
    }

    protected override void SelectionChanged()
    {
        base.SelectionChanged();
        if (_dayList.Count > 0)
            RebuildSections();
    }

    public async Task OrganizeDayAsync(string day)
    {
        if (!CanOrganize)
            return;
        var items = await LoadDayAsync(day);
        if (items is null || items.Count == 0)
            return;
        if (await Browser.OrganizePhonePhotosAsync(items))
            ClearSelection();
    }

    public async Task ToggleSelectDayAsync(string day)
    {
        var items = await LoadDayAsync(day);
        if (items is null || items.Count == 0)
            return;
        var allSelected = items.All(i => Selection.Contains(i.Id));
        var next = new HashSet<long>(Selection);
        if (allSelected)
        {
            foreach (var item in items)
                next.Remove(item.Id);
        }
        else
        {
            foreach (var item in items)
                next.Add(item.Id);
        }
        SetSelection(next);
    }

    private List<MediaItem> SelectedItems() =>
        _days.Values.SelectMany(d => d).Where(i => Selection.Contains(i.Id)).Select(Session.Updates.Latest).ToList();

    private async Task OrganizeSelectionAsync()
    {
        if (await Browser.OrganizePhonePhotosAsync(SelectedItems()))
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

    private async Task KeepSelectionOfflineAsync()
    {
        var items = SelectedItems();
        if (items.Count == 0)
            return;
        var days = items.Select(i => i.TakenAt.Length >= 10 ? i.TakenAt[..10] : i.TakenAt).Distinct().Order().ToList();
        var range = days.Count == 1 ? Format.Day(days[0]) : $"{Format.Day(days[0])} ~ {Format.Day(days[^1])}";
        var prefix = string.IsNullOrEmpty(SelectedDeviceName) ? Localizer.Get(LocKeys.Nav_PhonePhotosTitle) : SelectedDeviceName;
        await Browser.KeepOfflineAsync(Remote.OfflineKind.Selection, Localizer.Get(LocKeys.Selection_OfflineTitle, prefix, items.Count), range, items);
        ClearSelection();
    }

    public async Task KeepDayOfflineAsync(string day)
    {
        var items = await LoadDayAsync(day);
        if (items is null || items.Count == 0)
            return;
        var prefix = string.IsNullOrEmpty(SelectedDeviceName) ? Localizer.Get(LocKeys.Nav_PhonePhotosTitle) : SelectedDeviceName;
        await Browser.KeepOfflineAsync(Remote.OfflineKind.Day, $"{prefix} · {Format.Day(day)}", "", items);
    }

    [RelayCommand]
    public void SelectDevice(string deviceId)
    {
        if (string.Equals(SelectedDeviceId, deviceId, StringComparison.Ordinal))
            return;
        var target = _rawDevices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        if (target is null)
            return;

        SelectedDeviceId = target.DeviceId;
        SelectedDeviceName = target.DeviceName;
        Session.Settings.LastPhoneDeviceId = target.DeviceId;
        if (!target.Categories.Any(c => c.Category == SelectedCategory) && target.Categories.Count > 0)
            SelectedCategory = target.Categories[0].Category;
        Session.Settings.LastPhoneCategory = SelectedCategory.ToString();
        Session.SaveSettings();

        ClearSelection();
        ApplyDeviceAndCategoryLists(target);
        _ = LoadSelectedDaysAsync(silent: false);
    }

    [RelayCommand]
    public void SelectCategory(SyncCategory category)
    {
        if (SelectedCategory == category && _loadedCategory == category && string.Equals(_loadedDeviceId, SelectedDeviceId, StringComparison.Ordinal))
            return;
        var device = _rawDevices.FirstOrDefault(d => string.Equals(d.DeviceId, SelectedDeviceId, StringComparison.Ordinal));
        if (device is null || !device.Categories.Any(c => c.Category == category))
            return;

        SelectedCategory = category;
        Session.Settings.LastPhoneCategory = category.ToString();
        Session.SaveSettings();

        ClearSelection();
        ApplyDeviceAndCategoryLists(device);
        _ = LoadSelectedDaysAsync(silent: false);
    }

    [RelayCommand]
    private async Task OpenSyncSettingsAsync()
    {
        if ((Browser.SyncAction ?? Browser.SettingsAction) is { } action)
            await action.Run();
    }

    public async Task RefreshAndLoadAsync()
    {
        if (_disposed)
            return;
        Loading = true;
        try
        {
            await Source.RefreshPhonePhotosAsync();
        }
        catch (Exception)
        {
            // Continue into LoadAsync which reports any source error cleanly.
        }
        await LoadAsync(silent: false);
    }

    public override async Task LoadAsync(bool silent)
    {
        var version = ++_loadVersion;
        Loading = !silent || (!HasDevices && _dayList.Count == 0 && EmptyText is null);
        try
        {
            var response = await Source.GetPhonePhotoSourcesAsync();
            if (_disposed || version != _loadVersion)
                return;

            _rawDevices = response.Devices;
            Browser.UpdatePhonePhotoSummary(_rawDevices, response.CanOrganize);
            Error = null;

            if (_rawDevices.Count == 0)
            {
                Devices.Clear();
                Categories.Clear();
                HasDevices = false;
                ShowConfigureSyncAction = (Browser.SyncAction ?? Browser.SettingsAction) is not null;
                SelectedDeviceId = null;
                SelectedDeviceName = "";
                Indexing = false;
                StatusBadge = null;
                IsStatusActive = false;
                TotalCount = 0;
                Subtitle = "";
                ClearGrid();
                EmptyText = Source.IsLocal
                    ? Localizer.Get(LocKeys.Phone_EmptyLocal)
                    : Localizer.Get(LocKeys.Phone_EmptyRemote);
                return;
            }

            HasDevices = true;
            ShowConfigureSyncAction = false;

            var chosenDevice = PickDevice(_rawDevices);
            SelectedDeviceId = chosenDevice.DeviceId;
            SelectedDeviceName = chosenDevice.DeviceName;
            SelectedCategory = PickCategory(chosenDevice);
            ApplyDeviceAndCategoryLists(chosenDevice);

            await LoadSelectedDaysCoreAsync(chosenDevice, SelectedCategory, version, silent);
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _loadVersion)
                Error = ex.Message;
        }
        finally
        {
            if (!_disposed && version == _loadVersion)
                Loading = false;
        }
    }

    private async Task LoadSelectedDaysAsync(bool silent)
    {
        var version = ++_loadVersion;
        var device = _rawDevices.FirstOrDefault(d => string.Equals(d.DeviceId, SelectedDeviceId, StringComparison.Ordinal));
        if (device is null)
            return;
        Loading = !silent;
        try
        {
            await LoadSelectedDaysCoreAsync(device, SelectedCategory, version, silent);
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _loadVersion)
                Error = ex.Message;
        }
        finally
        {
            if (!_disposed && version == _loadVersion)
                Loading = false;
        }
    }

    private async Task LoadSelectedDaysCoreAsync(PhonePhotoSource device, SyncCategory category, int version, bool silent)
    {
        var categoryMeta = device.Categories.FirstOrDefault(c => c.Category == category);
        var response = await Source.GetPhonePhotoDaysAsync(device.DeviceId, category);
        if (_disposed || version != _loadVersion)
            return;

        if (response is null)
        {
            ClearGrid();
            TotalCount = 0;
            Indexing = false;
            Subtitle = "";
            EmptyText = Localizer.Get(LocKeys.Phone_CategoryUnavailable);
            return;
        }

        Indexing = response.Indexing;
        TotalCount = response.TotalCount;
        UpdateStatusBadge(device, response.Indexing);

        var sameSource = string.Equals(_loadedDeviceId, device.DeviceId, StringComparison.Ordinal)
                         && _loadedCategory == category;
        var currentRevision = categoryMeta?.Revision ?? 0;
        var daysChanged = !sameSource || !_allDays.SequenceEqual(response.Days, DayComparer.Instance);
        var revisionChanged = !sameSource || _loadedRevision != currentRevision;

        _loadedDeviceId = device.DeviceId;
        _loadedCategory = category;
        _loadedRevision = currentRevision;

        if (daysChanged || revisionChanged || !silent)
        {
            _generation++;
            _requested.Clear();
            if (!sameSource)
            {
                _days.Clear();
                _loadedMonthGenerations.Clear();
            }
            _allDays = response.Days;
            ApplyDayFilterAndEmptyState(categoryMeta, response.Indexing);
            ItemsChanged?.Invoke();
        }
        else
        {
            Subtitle = BuildSubtitle(device, categoryMeta, response.TotalCount);
            UpdateEmptyState(categoryMeta, response.Indexing);
        }
    }

    private void ApplyDayFilterAndEmptyState(PhonePhotoCategory? categoryMeta = null, bool? indexing = null)
    {
        var filtered = OnlyBusyDays
            ? _allDays.Where(d => d.Count >= 10).ToList()
            : _allDays;
        SetDays(filtered);
        var device = _rawDevices.FirstOrDefault(d => string.Equals(d.DeviceId, SelectedDeviceId, StringComparison.Ordinal));
        categoryMeta ??= device?.Categories.FirstOrDefault(c => c.Category == SelectedCategory);
        UpdateEmptyState(categoryMeta, indexing ?? Indexing);
        ItemsChanged?.Invoke();
    }

    private void UpdateEmptyState(PhonePhotoCategory? categoryMeta, bool indexing)
    {
        ShowClearBusyFilterAction = false;
        if (_allDays.Count == 0)
        {
            if (categoryMeta is { DirectoryExists: false })
                EmptyText = Localizer.Get(LocKeys.Phone_DirMissing);
            else if (indexing)
                EmptyText = Localizer.Get(LocKeys.Phone_Scanning);
            else
                EmptyText = Localizer.Get(LocKeys.Phone_CategoryEmpty);
        }
        else if (_dayList.Count == 0 && OnlyBusyDays)
        {
            EmptyText = Localizer.Get(LocKeys.Phone_NoBusyDays);
            ShowClearBusyFilterAction = true;
        }
        else
        {
            EmptyText = null;
        }
    }

    private PhonePhotoSource PickDevice(IReadOnlyList<PhonePhotoSource> devices)
    {
        if (!string.IsNullOrEmpty(SelectedDeviceId) &&
            devices.FirstOrDefault(d => string.Equals(d.DeviceId, SelectedDeviceId, StringComparison.Ordinal)) is { } current)
            return current;

        if (!string.IsNullOrEmpty(Session.Settings.LastPhoneDeviceId) &&
            devices.FirstOrDefault(d => string.Equals(d.DeviceId, Session.Settings.LastPhoneDeviceId, StringComparison.Ordinal)) is { } saved)
            return saved;

        return devices.FirstOrDefault(d => d.TotalCount > 0) ?? devices[0];
    }

    private SyncCategory PickCategory(PhonePhotoSource device)
    {
        if (device.Categories.Any(c => c.Category == SelectedCategory))
            return SelectedCategory;
        if (Enum.TryParse<SyncCategory>(Session.Settings.LastPhoneCategory, out var saved)
            && device.Categories.Any(c => c.Category == saved))
            return saved;
        return device.Categories.FirstOrDefault()?.Category ?? SyncCategory.Photos;
    }

    private void ApplyDeviceAndCategoryLists(PhonePhotoSource selectedDevice)
    {
        Devices.Clear();
        foreach (var d in _rawDevices)
            Devices.Add(new PhoneDeviceTab(d, string.Equals(d.DeviceId, selectedDevice.DeviceId, StringComparison.Ordinal)));

        Categories.Clear();
        foreach (var c in selectedDevice.Categories)
            Categories.Add(new PhoneCategoryTab(c, c.Category == SelectedCategory));
    }

    private void UpdateStatusBadge(PhonePhotoSource device, bool indexing)
    {
        if (device.SyncActive)
        {
            StatusBadge = string.IsNullOrWhiteSpace(device.StatusText) ? Localizer.Get(LocKeys.Phone_StatusSyncing) : device.StatusText;
            IsStatusActive = true;
        }
        else if (indexing)
        {
            StatusBadge = Localizer.Get(LocKeys.Phone_StatusIndexing);
            IsStatusActive = true;
        }
        else if (!string.IsNullOrWhiteSpace(device.StatusText))
        {
            StatusBadge = device.StatusText;
            IsStatusActive = false;
        }
        else
        {
            StatusBadge = null;
            IsStatusActive = false;
        }
    }

    private static string BuildSubtitle(PhonePhotoSource device, PhonePhotoCategory? category, int count)
    {
        var catLabel = category is not null ? AppLocalization.CategoryLabel(category.Category) : Localizer.Get(LocKeys.Sync_CatPhotos);
        return Localizer.Get(LocKeys.Phone_Subtitle, device.DeviceName, catLabel, count);
    }

    private void ClearGrid()
    {
        _generation++;
        _requested.Clear();
        _days.Clear();
        _loadedMonthGenerations.Clear();
        _allDays = [];
        _dayList = [];
        _starts = [];
        _count = 0;
        _loadedDeviceId = null;
        _loadedCategory = null;
        _loadedRevision = -1;
        ShowClearBusyFilterAction = false;
        Sections = [];
        ItemsChanged?.Invoke();
    }

    private void SetDays(IReadOnlyList<DayBucket> days)
    {
        _dayList = days;
        _starts = new int[days.Count];
        var total = 0;
        for (var i = 0; i < days.Count; i++)
        {
            _starts[i] = total;
            total += days[i].Count;
        }

        _count = total;
        var device = _rawDevices.FirstOrDefault(d => string.Equals(d.DeviceId, SelectedDeviceId, StringComparison.Ordinal));
        var cat = device?.Categories.FirstOrDefault(c => c.Category == SelectedCategory);
        Subtitle = device is not null ? BuildSubtitle(device, cat, total) : Localizer.Get(LocKeys.Folder_CountItems, total);
        RebuildSections();
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Title = Localizer.Get(LocKeys.Nav_PhonePhotosTitle);
        var device = _rawDevices.FirstOrDefault(d => string.Equals(d.DeviceId, SelectedDeviceId, StringComparison.Ordinal));
        if (device is not null)
        {
            ApplyDeviceAndCategoryLists(device);
            var cat = device.Categories.FirstOrDefault(c => c.Category == SelectedCategory);
            Subtitle = BuildSubtitle(device, cat, _count);
            UpdateStatusBadge(device, Indexing);
            UpdateEmptyState(cat, Indexing);
            if (_dayList.Count > 0)
                RebuildSections();
        }
        else if (!HasDevices && EmptyText is not null)
        {
            EmptyText = Source.IsLocal
                ? Localizer.Get(LocKeys.Phone_EmptyLocal)
                : Localizer.Get(LocKeys.Phone_EmptyRemote);
        }
    }

    private void RebuildSections()
    {
        var selecting = HasSelection;
        var sections = new List<MediaSection>(_dayList.Count);
        for (var i = 0; i < _dayList.Count; i++)
        {
            var day = _dayList[i];
            string? actionLabel;
            if (selecting)
            {
                var loaded = _days.TryGetValue(day.Day, out var items) && items.Count > 0 && items.All(item => Selection.Contains(item.Id));
                actionLabel = loaded ? Localizer.Get(LocKeys.Phone_DeselectDay) : Localizer.Get(LocKeys.Phone_SelectDay);
            }
            else
            {
                actionLabel = CanOrganize ? Localizer.Get(LocKeys.Phone_OrganizeToLibrary) : null;
            }

            sections.Add(new MediaSection(Localizer.Get(LocKeys.Timeline_DayHeader, Format.Day(day.Day), day.Count), this, _starts[i], day.Count)
            {
                Tag = day.Day,
                ScrollLabel = Format.Month(MonthOf(day.Day)),
                ActionLabel = actionLabel,
            });
        }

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

    private static string MonthOf(string day) => day.Length >= 7 ? day[..7] : day;

    public IReadOnlyList<MediaItem>? ItemsOf(string day)
    {
        var month = MonthOf(day);
        Request(month);
        if (!_loadedMonthGenerations.ContainsKey(month))
            return null;
        return _days.TryGetValue(day, out var items) ? items : [];
    }

    public async Task<IReadOnlyList<MediaItem>?> LoadDayAsync(string day)
    {
        if (string.IsNullOrEmpty(SelectedDeviceId))
            return null;
        var month = MonthOf(day);
        if (_loadedMonthGenerations.TryGetValue(month, out var loadedGen) && loadedGen == _generation)
            return _days.TryGetValue(day, out var items) ? items : [];
        var generation = _generation;
        var deviceId = SelectedDeviceId;
        var category = SelectedCategory;
        try
        {
            var media = await Source.GetPhonePhotoMonthMediaAsync(deviceId, category, month);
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
        if (string.IsNullOrEmpty(SelectedDeviceId) || !_requested.Add(month))
            return;
        var generation = _generation;
        var deviceId = SelectedDeviceId;
        var category = SelectedCategory;
        _ = Task.Run(async () =>
        {
            try
            {
                var items = await Source.GetPhonePhotoMonthMediaAsync(deviceId, category, month);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && generation == _generation)
                        ShowMonth(month, items, generation);
                });
            }
            catch (Exception)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && generation == _generation)
                        _requested.Remove(month);
                });
            }
        });
    }

    private void ShowMonth(string month, IReadOnlyList<MediaItem> items, int generation)
    {
        foreach (var day in _days.Keys.Where(d => d.StartsWith(month, StringComparison.Ordinal)).ToList())
            _days.Remove(day);
        foreach (var group in items.GroupBy(i => i.TakenAt.Length >= 10 ? i.TakenAt[..10] : i.TakenAt))
            _days[group.Key] = group.ToList();
        _loadedMonthGenerations[month] = generation;
        ItemsChanged?.Invoke();
    }

    private void OnSourcePhonePhotosChanged()
    {
        if (_disposed)
            return;
        if (!ReferenceEquals(Browser.Page, this))
        {
            MarkDirty();
            return;
        }

        if (_refreshQueued)
            return;
        _refreshQueued = true;
        DispatcherTimer.RunOnce(() =>
        {
            _refreshQueued = false;
            if (!_disposed && ReferenceEquals(Browser.Page, this))
                _ = LoadAsync(silent: true);
            else if (!_disposed)
                MarkDirty();
        }, TimeSpan.FromMilliseconds(150));
    }

    public override void OnShown()
    {
        if (_remotePollTimer is not null && !_remotePollTimer.IsEnabled)
            _remotePollTimer.Start();
        if (HasDevices || _dayList.Count > 0)
            _ = LoadAsync(silent: true);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Source.PhonePhotosChanged -= _phoneChangedHandler;
        _remotePollTimer?.Stop();
    }

    private sealed class DayComparer : IEqualityComparer<DayBucket>
    {
        public static readonly DayComparer Instance = new();

        public bool Equals(DayBucket? x, DayBucket? y) => x?.Day == y?.Day && x?.Count == y?.Count;

        public int GetHashCode(DayBucket obj) => HashCode.Combine(obj.Day, obj.Count);
    }
}
