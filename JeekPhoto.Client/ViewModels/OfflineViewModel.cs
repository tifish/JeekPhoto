using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.Remote;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>Folders, days and selections kept on this computer for browsing without the server, with download progress.</summary>
public sealed partial class OfflineViewModel : PageViewModel
{
    private readonly OfflineStore? _store;

    public OfflineViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = Localizer.Get(LocKeys.Nav_Offline);
        _store = browser.Session.Source.Offline;
        if (_store is not null)
            _store.Changed += Refresh;
        Refresh();
    }

    [ObservableProperty]
    private IReadOnlyList<Card> _cards = [];

    /// <summary>What is being downloaded right now.</summary>
    [ObservableProperty]
    private string? _activity;

    private int _sizeVersion;

    public override Task LoadAsync(bool silent)
    {
        Refresh();
        return Task.CompletedTask;
    }

    private void Refresh()
    {
        if (_store is null)
        {
            EmptyText = Localizer.Get(LocKeys.Offline_RemoteOnly);
            return;
        }

        var sets = _store.Sets;
        Cards = sets.Select(set => new Card(set, set.Items.FirstOrDefault() is { } cover ? ImageRequest.Thumb(cover) : null, set.Title,
            (set.Subtitle.Length > 0 ? set.Subtitle + " · " : "") + Progress(set))).ToList();
        Activity = _store.Activity;
        EmptyText = sets.Count == 0
            ? Localizer.Get(LocKeys.Offline_Empty)
            : null;
        // The size walks the folder: off the UI thread, and only the last request counts.
        var version = ++_sizeVersion;
        _ = Task.Run(() =>
        {
            var size = _store.Size();
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (version == _sizeVersion)
                    Subtitle = sets.Count == 0 ? "" : Localizer.Get(LocKeys.Offline_Subtitle, sets.Count, Format.Bytes(size));
            });
        });
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Title = Localizer.Get(LocKeys.Nav_Offline);
        Refresh();
    }

    private static string Progress(OfflineSet set) =>
        set.Done.Count >= set.Items.Count
            ? Localizer.Get(LocKeys.Folder_CountItems, set.Items.Count)
            : Localizer.Get(LocKeys.Offline_DownloadedProgress, set.Done.Count, set.Items.Count);

    public void Open(OfflineSet set) => Browser.Push(new OfflineSetPageViewModel(Browser, set));

    public void Delete(OfflineSet set) => _store?.Remove(set.Id);

    /// <summary>Asks to keep items offline, telling how much it will download. Null when there is nothing to keep.</summary>
    public static string Describe(IReadOnlyCollection<MediaItem> items) =>
        Localizer.Get(LocKeys.Offline_Describe, items.Count, Format.Bytes(OfflineStore.EstimateSize(items)));
}

/// <summary>One kept folder, day or selection, by day, from the files on this computer.</summary>
public sealed partial class OfflineSetPageViewModel : PageViewModel
{
    public OfflineSetPageViewModel(BrowserViewModel browser, OfflineSet set) : base(browser)
    {
        Set = set;
        Title = set.Title;
        Show();
    }

    public OfflineSet Set { get; }

    [ObservableProperty]
    private IReadOnlyList<MediaSection> _sections = [];

    private void Show()
    {
        var items = new FixedMediaList(Set.Items.ToList());
        Sections = DaySections.Of(items);
        Subtitle = (Set.Subtitle.Length > 0 ? Set.Subtitle + " · " : "") + Localizer.Get(LocKeys.Folder_CountItems, Set.Items.Count);
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Show();
    }

    public override Task LoadAsync(bool silent)
    {
        Show();
        return Task.CompletedTask;
    }
}
