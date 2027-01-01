using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Client.Remote;

public enum OfflineKind
{
    Folder,
    Day,
    Selection,
}

/// <summary>A folder, day or selection kept on this computer: its items and how far the download is.</summary>
public sealed class OfflineSet
{
    public string Id { get; set; } = "";

    public OfflineKind Kind { get; set; }

    public string Title { get; set; } = "";

    public string Subtitle { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Newest first, as the timeline shows them.</summary>
    public List<MediaItem> Items { get; set; } = [];

    /// <summary>Items whose files are all on disk.</summary>
    public HashSet<long> Done { get; set; } = [];
}

/// <summary>
/// Offline copies, like the phone's: a set's thumbnails, previews and photo originals are
/// downloaded in the background, one item at a time and recorded as they finish, so a broken
/// connection or a restart continues where it stopped. A photo in several sets is stored once;
/// a picture already in the image cache is moved over instead of downloaded again. Files are
/// named by version (and render count), so when the server's copy changes (lookup, at most
/// hourly) the new files are fetched and the old ones dropped.
/// </summary>
public sealed class OfflineStore : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(OfflineStore));

    private readonly ServerConnection _connection;
    private readonly Func<ImageRequest, string?> _cachedFile;
    private readonly string _sets;
    private readonly string _media;
    private readonly Lock _gate = new();
    private readonly List<OfflineSet> _all = [];
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private DateTimeOffset _lastLookup;

    /// <param name="cachedFile">The image cache's file for a request, if it has one (moved over instead of downloaded).</param>
    public OfflineStore(string directory, ServerConnection connection, Func<ImageRequest, string?> cachedFile)
    {
        _connection = connection;
        _cachedFile = cachedFile;
        _sets = Path.Combine(directory, "Sets");
        _media = Path.Combine(directory, "Media");
        Directory.CreateDirectory(_sets);
        Directory.CreateDirectory(_media);
        foreach (var file in Directory.EnumerateFiles(_sets, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize(File.ReadAllText(file), OfflineStoreJsonContext.Default.OfflineSet) is { } set)
                {
                    // Older sets kept only thumbnails/previews for videos; backfill any missing files.
                    var missing = set.Items.Where(i => set.Done.Contains(i.Id) && !IsCompleteOnDisk(i)).Select(i => i.Id).ToList();
                    if (missing.Count > 0)
                    {
                        foreach (var id in missing)
                            set.Done.Remove(id);
                        Save(set);
                    }

                    _all.Add(set);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                Log.ZLogWarning($"Unreadable offline set {file}: {ex.Message}");
            }
        }

        connection.StatusChanged += OnConnectionStatusChanged;
        _worker = Task.Run(() => WorkAsync(_stop.Token));
    }

    private void OnConnectionStatusChanged()
    {
        if (_connection.Status == ConnectionStatus.Connected)
            SignalWake();
    }

    private void SignalWake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Raised on the UI thread when sets were added, removed or progressed.</summary>
    public event Action? Changed;

    /// <summary>The item being downloaded, for the progress line.</summary>
    public string? Activity { get; private set; }

    /// <summary>Whether an offline download is actively transferring media.</summary>
    public bool IsDownloading => Activity is not null;

    public IReadOnlyList<OfflineSet> Sets
    {
        get
        {
            lock (_gate)
                return _all.OrderByDescending(s => s.CreatedAt).ToList();
        }
    }

    /// <summary>Roughly what keeping these items costs: originals/videos plus about 300 KB of pictures each.</summary>
    public static long EstimateSize(IEnumerable<MediaItem> items) =>
        items.Sum(i => i.Size + 300L * 1024);

    public OfflineSet Add(OfflineKind kind, string title, string subtitle, IReadOnlyList<MediaItem> items)
    {
        var set = new OfflineSet
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Kind = kind,
            Title = title,
            Subtitle = subtitle,
            CreatedAt = DateTimeOffset.Now,
            Items = items.OrderByDescending(i => i.TakenAt, StringComparer.Ordinal).ThenByDescending(i => i.Id).ToList(),
        };
        lock (_gate)
            _all.Add(set);
        Save(set);
        Notify();
        SignalWake();
        return set;
    }

    /// <summary>Deletes a set, keeping the files other sets still use.</summary>
    public void Remove(string id)
    {
        HashSet<string> keep;
        OfflineSet? set;
        lock (_gate)
        {
            set = _all.FirstOrDefault(s => s.Id == id);
            if (set is null)
                return;
            _all.Remove(set);
            keep = _all.SelectMany(s => s.Items).SelectMany(Files).ToHashSet();
        }

        TryDelete(Path.Combine(_sets, $"{id}.json"));
        foreach (var file in set.Items.SelectMany(Files).Where(f => !keep.Contains(f)))
            TryDelete(Path.Combine(_media, file));
        Notify();
    }

    /// <summary>Space the downloaded files take.</summary>
    public long Size()
    {
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(_media).EnumerateFiles())
            {
                try
                {
                    total += file.Length;
                }
                catch (IOException)
                {
                }
            }
        }
        catch (IOException)
        {
        }

        return total;
    }

    /// <summary>The offline file for an image, if this item is kept offline in this version.</summary>
    public string? FileFor(ImageRequest request)
    {
        var name = request.Kind switch
        {
            ImageKind.Thumb => ThumbName(request.Id, request.Version, request.ImageRev),
            ImageKind.Preview => PreviewName(request.Id, request.Version, request.ImageRev),
            ImageKind.Original => OriginalName(request.Id, request.Version),
            _ => null,
        };
        if (name is null)
            return null;
        var path = Path.Combine(_media, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The offline video file, if this video is kept offline in this version.</summary>
    public string? VideoFileFor(MediaItem item)
    {
        if (item.Kind != MediaKind.Video)
            return null;
        var path = Path.Combine(_media, VideoName(item.Id, item.Version));
        return File.Exists(path) ? path : null;
    }

    private bool IsCompleteOnDisk(MediaItem item) =>
        Files(item).All(name => File.Exists(Path.Combine(_media, name)));

    private static string ThumbName(long id, long version, int rev) => $"{id}_{version}r{rev}.t";

    private static string PreviewName(long id, long version, int rev) => $"{id}_{version}r{rev}.p";

    private static string OriginalName(long id, long version) => $"{id}_{version}.o";

    private static string VideoName(long id, long version) => $"{id}_{version}.v.mp4";

    private static IEnumerable<string> Files(MediaItem item)
    {
        yield return ThumbName(item.Id, item.Version, item.ImageRev);
        yield return PreviewName(item.Id, item.Version, item.ImageRev);
        yield return item.Kind == MediaKind.Video
            ? VideoName(item.Id, item.Version)
            : OriginalName(item.Id, item.Version);
    }

    private static IEnumerable<ImageRequest> Requests(MediaItem item)
    {
        yield return ImageRequest.Thumb(item);
        yield return ImageRequest.Preview(item);
        if (item.Kind == MediaKind.Photo)
            yield return ImageRequest.Original(item);
    }

    private void Save(OfflineSet set)
    {
        string json;
        lock (_gate)
            json = JsonSerializer.Serialize(set, OfflineStoreJsonContext.Default.OfflineSet);
        SharedDataFile.WriteAllTextAtomic(Path.Combine(_sets, $"{set.Id}.json"), json);
    }

    private void Notify() => Dispatcher.UIThread.Post(() => Changed?.Invoke());

    private async Task WorkAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                if (_connection.Status != ConnectionStatus.Connected)
                    continue;
                if (DateTimeOffset.Now - _lastLookup > TimeSpan.FromHours(1))
                    await RefreshAsync(cancellationToken);
                await DownloadAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.ZLogInformation($"Offline download paused: {ex.Message}");
            }
            finally
            {
                if (Activity is not null)
                {
                    Activity = null;
                    Notify();
                }
            }
        }
    }

    /// <summary>Downloads what is missing, item by item, recording each.</summary>
    private async Task DownloadAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && NextMissing() is var (set, item, doneCount, itemCount))
        {
            Activity = Localizer.Get(LocKeys.Offline_Downloading, set.Title, doneCount + 1, itemCount);
            Notify();
            foreach (var request in Requests(item))
                await FetchAsync(request, cancellationToken);
            if (item.Kind == MediaKind.Video)
                await FetchVideoAsync(set, item, doneCount, itemCount, cancellationToken);
            List<OfflineSet> touched;
            List<string> orphaned = [];
            lock (_gate)
            {
                // The same photo done in every set that has it.
                touched = _all.Where(s => s.Items.Any(i => i.Id == item.Id && i.Version == item.Version && i.ImageRev == item.ImageRev)).ToList();
                foreach (var other in touched)
                    other.Done.Add(item.Id);
                if (touched.Count == 0)
                {
                    var keep = _all.SelectMany(s => s.Items).SelectMany(Files).ToHashSet();
                    orphaned.AddRange(Files(item).Where(f => !keep.Contains(f)));
                }
            }

            foreach (var file in orphaned)
                TryDelete(Path.Combine(_media, file));
            foreach (var s in touched)
                Save(s);
            Notify();
        }
    }

    private (OfflineSet Set, MediaItem Item, int DoneCount, int ItemCount)? NextMissing()
    {
        lock (_gate)
        {
            foreach (var set in _all.OrderBy(s => s.CreatedAt))
            {
                if (set.Items.FirstOrDefault(i => !set.Done.Contains(i.Id)) is { } item)
                    return (set, item, set.Done.Count, set.Items.Count);
            }
        }

        return null;
    }

    private async Task FetchAsync(ImageRequest request, CancellationToken cancellationToken)
    {
        if (FileFor(request) is not null)
            return;
        var name = request.Kind switch
        {
            ImageKind.Thumb => ThumbName(request.Id, request.Version, request.ImageRev),
            ImageKind.Preview => PreviewName(request.Id, request.Version, request.ImageRev),
            _ => OriginalName(request.Id, request.Version),
        };
        var target = Path.Combine(_media, name);
        // Already in the image cache: moved over, so it is not stored twice.
        if (_cachedFile(request) is { } cached)
        {
            try
            {
                File.Move(cached, target, overwrite: true);
                return;
            }
            catch (IOException)
            {
            }
        }

        using var response = await _connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + RemotePhotoSource.ImagePath(request)),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;
        response.EnsureSuccessStatusCode();
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = File.Create(temp))
                await response.Content.CopyToAsync(file, cancellationToken);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private async Task FetchVideoAsync(OfflineSet set, MediaItem item, int doneCount, int itemCount, CancellationToken cancellationToken)
    {
        var target = Path.Combine(_media, VideoName(item.Id, item.Version));
        if (File.Exists(target))
            return;
        var path = $"/api/v1/media/{item.Id}/video?v={item.Version}";
        while (!cancellationToken.IsCancellationRequested)
        {
            using var response = await _connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + path),
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return;
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                var state = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.VideoState, cancellationToken);
                if (state?.Status.StartsWith("failed", StringComparison.Ordinal) == true)
                    return;
                Activity = Localizer.Get(LocKeys.Offline_TranscodingAndDownloading, set.Title, doneCount + 1, itemCount, state?.Progress ?? 0);
                Notify();
                await Task.Delay(2000, cancellationToken);
                continue;
            }

            response.EnsureSuccessStatusCode();
            var temp = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var file = File.Create(temp))
                    await response.Content.CopyToAsync(file, cancellationToken);
                File.Move(temp, target, overwrite: true);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
            return;
        }
    }

    /// <summary>
    /// Asks the server for the current version of every kept item; changed ones are fetched
    /// again (and their old files dropped once done), items gone from the server stay as they are.
    /// </summary>
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        List<long> ids;
        lock (_gate)
            ids = _all.SelectMany(s => s.Items).Select(i => i.Id).Distinct().ToList();
        _lastLookup = DateTimeOffset.Now;
        if (ids.Count == 0)
            return;
        var current = new Dictionary<long, MediaItem>();
        foreach (var chunk in ids.Chunk(2000))
        {
            using var response = await _connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Post, host + "/api/v1/media/lookup")
            {
                Content = JsonContent.Create(new MediaLookupRequest(chunk), ApiJsonContext.Default.MediaLookupRequest),
            }, cancellationToken: cancellationToken);
            response.EnsureSuccessStatusCode();
            var items = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.MediaListResponse, cancellationToken);
            foreach (var item in items?.Items ?? [])
                current[item.Id] = item;
        }

        var stale = new List<string>();
        var changedSets = new List<OfflineSet>();
        lock (_gate)
        {
            foreach (var set in _all)
            {
                var changed = false;
                for (var i = 0; i < set.Items.Count; i++)
                {
                    var old = set.Items[i];
                    if (!current.TryGetValue(old.Id, out var now))
                        continue;
                    if (now.Version != old.Version || now.ImageRev != old.ImageRev)
                    {
                        stale.AddRange(Files(old).Except(Files(now)));
                        set.Done.Remove(old.Id);
                    }

                    if (now.Version != old.Version || now.ImageRev != old.ImageRev || now.Favorite != old.Favorite)
                    {
                        set.Items[i] = now;
                        changed = true;
                    }
                }

                if (changed)
                    changedSets.Add(set);
            }

            var inUse = _all.SelectMany(s => s.Items).SelectMany(Files).ToHashSet();
            stale.RemoveAll(inUse.Contains);
        }

        foreach (var set in changedSets)
            Save(set);
        foreach (var file in stale.Distinct())
            TryDelete(Path.Combine(_media, file));
        if (changedSets.Count > 0)
            Notify();
    }

    /// <summary>Updates kept copies of an item changed here (rotated, favorite), downloading its new pictures.</summary>
    public void Update(MediaItem item)
    {
        var touchedSets = new List<OfflineSet>();
        var stale = new List<string>();
        lock (_gate)
        {
            foreach (var set in _all)
            {
                var index = set.Items.FindIndex(i => i.Id == item.Id);
                if (index < 0)
                    continue;
                if (set.Items[index].Version != item.Version || set.Items[index].ImageRev != item.ImageRev)
                {
                    stale.AddRange(Files(set.Items[index]).Except(Files(item)));
                    set.Done.Remove(item.Id);
                }

                set.Items[index] = item;
                touchedSets.Add(set);
            }

            var inUse = _all.SelectMany(s => s.Items).SelectMany(Files).ToHashSet();
            stale.RemoveAll(inUse.Contains);
        }

        if (touchedSets.Count == 0)
            return;
        foreach (var file in stale.Distinct())
            TryDelete(Path.Combine(_media, file));
        foreach (var set in touchedSets)
            Save(set);
        Notify();
        SignalWake();
    }

    public void Dispose()
    {
        _connection.StatusChanged -= OnConnectionStatusChanged;
        Changed = null;
        _stop.Cancel();
        _ = _worker.ContinueWith(_ =>
        {
            _stop.Dispose();
            _wake.Dispose();
        }, TaskScheduler.Default);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
