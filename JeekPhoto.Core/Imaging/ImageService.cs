using System.Collections.Concurrent;
using System.Diagnostics;
using Dapper;
using JeekPhoto.Core.Library;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Imaging;

/// <summary>Decides how many background generation workers may run right now.</summary>
public interface IWorkloadGovernor
{
    /// <summary>0 pauses background work; requests from phones are always served.</summary>
    int AllowedParallelism(int configuredMaximum);
    /// <summary>Exclude an owned converter from external load measurements.</summary>
    void TrackBackgroundProcess(int processId, bool active) { }
}

public sealed class FixedGovernor : IWorkloadGovernor
{
    public int AllowedParallelism(int configuredMaximum) => configuredMaximum;
}

public enum ImageVariant
{
    Thumb,
    Preview,

    /// <summary>Ultra HDR JPEG thumbnail of an HDR photo, for phones that show HDR in the grid.</summary>
    HdrThumb,
}

/// <summary>
/// Generated images of one library: background generation newest-first, on-demand generation
/// for requests that arrive before the background reached them, and cleanup of removed items.
/// An item's images belong to the file version (mtime) recorded in thumb_stamp; rotating a file
/// keeps its mtime, so rotation resets thumb_stamp itself.
/// </summary>
public sealed class ImageService : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ImageService));

    private readonly PhotoLibrary _library;
    private readonly ImageRenderer _renderer;
    private readonly IWorkloadGovernor _governor;
    private readonly Func<int> _maxParallelism;
    private readonly ConcurrentDictionary<long, Lazy<Task<bool>>> _inFlight = new();
    private readonly ConcurrentDictionary<long, Lazy<Task<string>>> _originalsInFlight = new();
    private readonly SemaphoreSlim _onDemand = new(6, 6);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task _background = Task.CompletedTask;
    private long _generated;
    private long _failed;
    private int _running;

    public ImageService(string cacheDirectory, PhotoLibrary library, ImageRenderer renderer, IWorkloadGovernor governor, Func<int> maxParallelism)
    {
        Root = Path.Combine(cacheDirectory, "Images");
        OriginalsRoot = Path.Combine(cacheDirectory, "Originals");
        _library = library;
        _renderer = renderer;
        _governor = governor;
        _maxParallelism = maxParallelism;
        library.Changed += Wake;
        library.MediaRemoved += DeleteGenerated;
    }

    public string Root { get; }

    public string OriginalsRoot { get; }

    /// <summary>Set from the tray menu; on-demand requests are still served.</summary>
    public bool Paused { get; set; }

    public long GeneratedCount => Interlocked.Read(ref _generated);

    public long FailedCount => Interlocked.Read(ref _failed);

    public int RunningWorkers => Volatile.Read(ref _running);

    public void Start() => _background = Task.Run(async () =>
    {
        await BackgroundWork.WaitAsync(() => Paused || _governor.AllowedParallelism(1) == 0, _stop.Token);
        DeleteObsoleteOriginals();
        await BackgroundLoopAsync(_stop.Token);
    });

    /// <summary>BMP originals used to be converted too; only RAW and HEIC ones are cached now.</summary>
    private void DeleteObsoleteOriginals()
    {
        if (!Directory.Exists(OriginalsRoot))
            return;
        using var connection = _library.Database.Open();
        var keep = connection.Query<long>(
            "SELECT id FROM media WHERE format IN (@raw, @heic)",
            new { raw = (int)MediaFormat.Raw, heic = (int)MediaFormat.Heic }).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(OriginalsRoot, "*.jpg", SearchOption.AllDirectories))
        {
            BackgroundWork.Wait(() => Paused || _governor.AllowedParallelism(1) == 0, _stop.Token);
            if (long.TryParse(Path.GetFileNameWithoutExtension(file), out var id) && !keep.Contains(id))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    public void Wake()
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

    /// <summary>Renders one item's images again now (as after a change in rendering); true when it worked.</summary>
    public async Task<bool> RerenderAsync(long id)
    {
        // A render already running may have read the item before the change; let it finish first.
        if (_inFlight.TryGetValue(id, out var running))
            await running.Value;
        using (var connection = _library.Database.Open())
            connection.Execute("UPDATE media SET thumb_stamp = 0 WHERE id = @id", new { id });
        return await GenerateAsync(id);
    }

    /// <summary>Deletes the converted original of a RAW file whose content changed without its time changing.</summary>
    public void ForgetConvertedOriginal(long id) => TryDelete(OriginalPathOf(id));

    /// <summary>
    /// Thumbnails and SDR previews are WebP; previews of Ultra HDR photos are Ultra HDR JPEGs, and
    /// those photos also get an Ultra HDR JPEG thumbnail next to the WebP one.
    /// </summary>
    public string PathOf(MediaRecord media, ImageVariant variant) => PathOf(media.Id, variant, media.Hdr);

    private string PathOf(long id, ImageVariant variant, bool hdr) => variant switch
    {
        ImageVariant.Thumb => Path.Combine(Root, Bucket(id), $"{id}.t.webp"),
        ImageVariant.HdrThumb => Path.Combine(Root, Bucket(id), $"{id}.t.jpg"),
        _ => Path.Combine(Root, Bucket(id), hdr ? $"{id}.p.jpg" : $"{id}.p.webp"),
    };

    /// <summary>The preview: an Ultra HDR JPEG for HDR photos, WebP otherwise.</summary>
    public string PreviewPathOf(long id, bool hdr) => PathOf(id, ImageVariant.Preview, hdr);

    /// <summary>The WebP thumbnail, which every rendered item has.</summary>
    public string ThumbPathOf(long id) => PathOf(id, ImageVariant.Thumb, false);

    public string OriginalPathOf(long id) => Path.Combine(OriginalsRoot, Bucket(id), $"{id}.jpg");

    private static string Bucket(long id) => (id % 1000).ToString("D3");

    /// <summary>Items whose images are missing or belong to an older version of the file.</summary>
    public int CountPending() => _library.Database.Reads.Read("Images.Count", connection =>
        connection.ExecuteScalar<int>("SELECT COUNT(*) FROM media WHERE thumb_stamp != mtime AND width > 0"),
        !Paused && _governor.AllowedParallelism(1) > 0);

    /// <summary>Path of a generated image, generating it first when needed; null when the item cannot be rendered.</summary>
    public async Task<string?> GetImageAsync(MediaRecord media, ImageVariant variant, CancellationToken cancellationToken)
    {
        var path = PathOf(media, variant);
        if (media.ThumbStamp == media.Mtime && File.Exists(path))
            return path;

        await _onDemand.WaitAsync(cancellationToken);
        try
        {
            var ok = await GenerateAsync(media.Id);
            return ok && File.Exists(path) ? path : null;
        }
        finally
        {
            _onDemand.Release();
        }
    }

    /// <summary>Full-size JPEG of a RAW (or, for PC clients, HEIC) original, converted on first request.</summary>
    public async Task<string> GetConvertedOriginalAsync(MediaRecord media, string fullPath, CancellationToken cancellationToken = default)
    {
        var path = OriginalPathOf(media.Id);
        if (File.Exists(path) && File.GetLastWriteTimeUtc(path).Ticks >= media.Mtime)
            return path;

        var lazy = _originalsInFlight.GetOrAdd(media.Id, _ => new Lazy<Task<string>>(() => ConvertOriginalCoreAsync(media, fullPath, path), LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;
        _ = task.ContinueWith(_ => _originalsInFlight.TryRemove(new KeyValuePair<long, Lazy<Task<string>>>(media.Id, lazy)), TaskScheduler.Default);
        return await task.WaitAsync(cancellationToken);
    }

    private async Task<string> ConvertOriginalCoreAsync(MediaRecord media, string fullPath, string path)
    {
        await _onDemand.WaitAsync();
        try
        {
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path).Ticks >= media.Mtime)
                return path;
            await Task.Run(() => _renderer.RenderOriginalJpeg(media, fullPath, path));
            return path;
        }
        finally
        {
            _onDemand.Release();
        }
    }

    /// <summary>Generates one item's images once even when several callers ask at the same time.</summary>
    private Task<bool> GenerateAsync(long id)
    {
        var lazy = _inFlight.GetOrAdd(id, key => new Lazy<Task<bool>>(() => Task.Run(() => GenerateCore(key)), LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;
        _ = task.ContinueWith(_ => _inFlight.TryRemove(new KeyValuePair<long, Lazy<Task<bool>>>(id, lazy)), TaskScheduler.Default);
        return task;
    }

    private bool GenerateCore(long id)
    {
        var media = _library.GetMediaRecord(id);
        if (media is null)
            return false;
        if (media.ThumbStamp == media.Mtime && File.Exists(PathOf(media, ImageVariant.Thumb)) && File.Exists(PathOf(media, ImageVariant.Preview))
            && (!media.Hdr || File.Exists(PathOf(media, ImageVariant.HdrThumb))))
            return true;

        var watch = Stopwatch.StartNew();
        string? error = null;
        // Rendering again over earlier output (a new way of rendering, a rebuilt cache, a fixed
        // error) may change the images without the file changing: counting it in image_rev gives
        // them new URLs, so phones fetch them instead of keeping their cached copies.
        var rerender = File.Exists(PathOf(media, ImageVariant.Thumb)) || File.Exists(PathOf(media.Id, ImageVariant.Preview, false))
            || File.Exists(PathOf(media.Id, ImageVariant.Preview, true));
        try
        {
            _renderer.RenderPreviewAndThumb(media, _library.ToFullPath(media.RelPath), PathOf(media, ImageVariant.Preview), PathOf(media, ImageVariant.Thumb),
                media.Hdr ? PathOf(media, ImageVariant.HdrThumb) : null);
            // A photo that became (or stopped being) HDR leaves the other preview behind.
            TryDelete(PathOf(media.Id, ImageVariant.Preview, !media.Hdr));
            if (!media.Hdr)
                TryDelete(PathOf(media, ImageVariant.HdrThumb));
            Interlocked.Increment(ref _generated);
        }
        catch (Exception ex)
        {
            error = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            Interlocked.Increment(ref _failed);
            Log.ZLogWarning($"Could not render {media.RelPath}: {error}");
        }

        using var connection = _library.Database.Open();
        // Only mark the version that was rendered: the file may have changed (or been rotated) meanwhile.
        connection.Execute(
            "UPDATE media SET thumb_stamp = @Mtime, thumb_error = @error, image_rev = image_rev + @bump WHERE id = @Id AND mtime = @Mtime AND edit_count = @EditCount",
            new { media.Id, media.Mtime, media.EditCount, error, bump = rerender && error is null ? 1 : 0 });
        if (watch.ElapsedMilliseconds > 10000)
            Log.ZLogInformation($"Rendering {media.RelPath} took {watch.ElapsedMilliseconds} ms");
        return error is null;
    }

    private async Task BackgroundLoopAsync(CancellationToken cancellationToken)
    {
        var workers = new List<Task>();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var allowed = Paused ? 0 : _governor.AllowedParallelism(Math.Max(1, _maxParallelism()));
                if (allowed == 0)
                {
                    await WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                var batch = _library.Database.Reads.Read($"Images.Batch.{allowed}", connection => connection.Query<long>(
                        "SELECT id FROM media WHERE thumb_stamp != mtime AND width > 0 ORDER BY taken_at DESC LIMIT @limit",
                        new { limit = allowed * 8 }).AsList());

                if (batch.Count == 0)
                {
                    await WaitAsync(TimeSpan.FromMinutes(5), cancellationToken);
                    continue;
                }

                var queue = new ConcurrentQueue<long>(batch);
                workers.Clear();
                for (var i = 0; i < Math.Min(allowed, batch.Count); i++)
                {
                    workers.Add(Task.Run(async () =>
                    {
                        Interlocked.Increment(ref _running);
                        try
                        {
                            while (!cancellationToken.IsCancellationRequested && !Paused && _governor.AllowedParallelism(1) > 0 && queue.TryDequeue(out var id))
                                await GenerateAsync(id);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _running);
                        }
                    }, cancellationToken));
                }

                await Task.WhenAll(workers);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Background generation failed");
                await WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }
    }

    private async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await _wake.WaitAsync(timeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void DeleteGenerated(IReadOnlyCollection<long> ids)
    {
        foreach (var id in ids)
        {
            foreach (var path in new[] { PathOf(id, ImageVariant.Thumb, false), PathOf(id, ImageVariant.HdrThumb, true), PathOf(id, ImageVariant.Preview, false), PathOf(id, ImageVariant.Preview, true), OriginalPathOf(id) })
                TryDelete(path);
        }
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

    public void Dispose()
    {
        _library.Changed -= Wake;
        _library.MediaRemoved -= DeleteGenerated;
        _stop.Cancel();
        var stopped = false;
        try
        {
            stopped = _background.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            stopped = true;
        }

        if (stopped)
        {
            _stop.Dispose();
            _wake.Dispose();
            _onDemand.Dispose();
        }
    }
}
