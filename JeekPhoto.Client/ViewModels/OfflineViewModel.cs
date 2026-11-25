using CommunityToolkit.Mvvm.ComponentModel;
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
        Title = "离线";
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
            EmptyText = "离线保存只用于远程浏览。";
            return;
        }

        var sets = _store.Sets;
        Cards = sets.Select(set => new Card(set, set.Items.FirstOrDefault() is { } cover ? ImageRequest.Thumb(cover) : null, set.Title,
            (set.Subtitle.Length > 0 ? set.Subtitle + " · " : "") + Progress(set))).ToList();
        Activity = _store.Activity;
        EmptyText = sets.Count == 0
            ? "还没有离线保存的内容。在文件夹右上角点“离线保存”，或在时间页点日期标题、选择照片后点“离线保存”。"
            : null;
        // The size walks the folder: off the UI thread, and only the last request counts.
        var version = ++_sizeVersion;
        _ = Task.Run(() =>
        {
            var size = _store.Size();
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (version == _sizeVersion)
                    Subtitle = sets.Count == 0 ? "" : $"{sets.Count} 项内容，占用 {Format.Bytes(size)}";
            });
        });
    }

    private static string Progress(OfflineSet set) =>
        set.Done.Count >= set.Items.Count ? $"{set.Items.Count:N0} 项" : $"已下载 {set.Done.Count:N0} / {set.Items.Count:N0}";

    public void Open(OfflineSet set) => Browser.Push(new OfflineSetPageViewModel(Browser, set));

    public void Delete(OfflineSet set) => _store?.Remove(set.Id);

    /// <summary>Asks to keep items offline, telling how much it will download. Null when there is nothing to keep.</summary>
    public static string Describe(IReadOnlyCollection<MediaItem> items) =>
        $"{items.Count:N0} 项（含照片原图和视频），大约 {Format.Bytes(OfflineStore.EstimateSize(items))}";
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
        Subtitle = (Set.Subtitle.Length > 0 ? Set.Subtitle + " · " : "") + $"{Set.Items.Count:N0} 项";
    }

    public override Task LoadAsync(bool silent)
    {
        Show();
        return Task.CompletedTask;
    }
}
