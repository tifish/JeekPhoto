using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Client.Imaging;

/// <summary>
/// Decoded images for the grids, loaded in the background and kept in memory up to a budget,
/// least recently used out first. Grids ask with <see cref="Get"/> while drawing; what is
/// missing is queued, the latest request first (the cells on screen after scrolling), and
/// <see cref="Loaded"/> tells them to draw again.
/// </summary>
public sealed class ImageLoader : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ImageLoader));

    /// <summary>Requests beyond this many are dropped, oldest first: they scrolled away long ago.</summary>
    private const int MaxQueued = 600;

    private readonly IPhotoSource _source;
    private readonly long _budgetBytes;
    private readonly Lock _gate = new();
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _cache = [];
    private readonly LinkedList<(string Key, ImageRequest Request, int Size)> _queue = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, ImageRequest Request, int Size)>?> _queued = [];
    private readonly HashSet<string> _failed = [];
    private readonly SemaphoreSlim _work = new(0);
    private readonly CancellationTokenSource _stop = new();
    private long _bytes;
    private bool _notifyPosted;
    private bool _disposed;
    private readonly List<Task> _workers = [];

    public ImageLoader(IPhotoSource source, int parallelism, long budgetBytes = 384L << 20)
    {
        _source = source;
        _budgetBytes = budgetBytes;
        for (var i = 0; i < parallelism; i++)
            _workers.Add(Task.Run(WorkAsync));
    }

    /// <summary>Raised on the UI thread (at most once per frame) after images arrived.</summary>
    public event Action? Loaded;

    private sealed record Entry(string Key, Bitmap Bitmap, long Bytes);

    /// <summary>
    /// The image decoded so that its shorter side is at least <paramref name="size"/> pixels
    /// (never larger than the stored image), or null while it loads.
    /// </summary>
    public Bitmap? Get(ImageRequest request, int size)
    {
        size = Bucket(size);
        var key = request.Key + "@" + size;
        var shouldRelease = false;
        lock (_gate)
        {
            if (_disposed)
                return null;
            if (_cache.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Bitmap;
            }

            if (_failed.Contains(key))
                return null;
            if (_queued.TryGetValue(key, out var queuedNode))
            {
                // Seen again: move it to the front, it is on screen now. (Null: being loaded.)
                if (queuedNode is not null)
                {
                    _queue.Remove(queuedNode);
                    _queue.AddFirst(queuedNode);
                }

                return null;
            }

            _queued[key] = _queue.AddFirst((key, request, size));
            var trimmed = false;
            while (_queue.Count > MaxQueued)
            {
                _queued.Remove(_queue.Last!.Value.Key);
                _queue.RemoveLast();
                trimmed = true;
            }

            shouldRelease = !trimmed;
        }

        if (shouldRelease)
        {
            try
            {
                _work.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        return null;
    }

    /// <summary>True when the image could not be loaded (the item cannot be rendered); grids then stop asking.</summary>
    public bool HasFailed(ImageRequest request, int size)
    {
        lock (_gate)
            return _failed.Contains(request.Key + "@" + Bucket(size));
    }

    /// <summary>Forgets failures, e.g. after the connection came back.</summary>
    public void RetryFailed()
    {
        lock (_gate)
            _failed.Clear();
    }

    /// <summary>Sizes are rounded up so a few column widths share decoded images.</summary>
    private static int Bucket(int size) => Math.Clamp((size + 63) / 64 * 64, 64, 1024);

    private async Task WorkAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await _work.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            (string Key, ImageRequest Request, int Size) next;
            lock (_gate)
            {
                if (_queue.First is not { } first)
                    continue;
                next = first.Value;
                _queue.RemoveFirst();
                _queued[next.Key] = null;
            }

            Bitmap? bitmap = null;
            try
            {
                await using var stream = await _source.OpenImageAsync(next.Request, token);
                if (stream is not null)
                    bitmap = await Task.Run(() => Decode(stream, next.Size), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.ZLogDebug($"Could not load {next.Key}: {ex.Message}");
            }

            lock (_gate)
            {
                if (_disposed || token.IsCancellationRequested)
                {
                    bitmap?.Dispose();
                    return;
                }

                _queued.Remove(next.Key);
                if (bitmap is null)
                {
                    _failed.Add(next.Key);
                }
                else
                {
                    var bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
                    _cache[next.Key] = _lru.AddFirst(new Entry(next.Key, bitmap, bytes));
                    _bytes += bytes;
                    // Bitmaps leaving the cache may still be on screen until the next frame; they
                    // are left to the finalizer rather than disposed under a renderer.
                    while (_bytes > _budgetBytes && _lru.Last is { } last && last != _lru.First)
                    {
                        _lru.RemoveLast();
                        _cache.Remove(last.Value.Key);
                        _bytes -= last.Value.Bytes;
                    }
                }

                if (_notifyPosted)
                    continue;
                _notifyPosted = true;
            }

            Dispatcher.UIThread.Post(() =>
            {
                lock (_gate)
                {
                    _notifyPosted = false;
                    if (_disposed)
                        return;
                }
                Loaded?.Invoke();
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>Decodes so the shorter side is at least <paramref name="size"/>, scaled down when the image is larger.</summary>
    internal static Bitmap Decode(Stream stream, int size)
    {
        // Thumbnails are small: decode them whole, then keep a copy scaled to what the cells need.
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        buffer.Position = 0;
        var full = new Bitmap(buffer);
        var (width, height) = (full.PixelSize.Width, full.PixelSize.Height);
        if (Math.Min(width, height) <= size)
            return full;
        var scale = (double)size / Math.Min(width, height);
        try
        {
            return full.CreateScaledBitmap(new PixelSize(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale))),
                BitmapInterpolationMode.MediumQuality);
        }
        finally
        {
            full.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _cache.Clear();
            _lru.Clear();
            _queue.Clear();
            _queued.Clear();
            _failed.Clear();
            _bytes = 0;
        }
        Loaded = null;
        _stop.Cancel();
        _ = Task.WhenAll(_workers).ContinueWith(_ =>
        {
            _stop.Dispose();
            _work.Dispose();
        }, TaskScheduler.Default);
    }
}
