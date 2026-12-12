using System.Diagnostics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dapper;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Content;

/// <summary>
/// Search by what a photo shows. In the background every thumbnail gets a CLIP vector, stored as
/// FP16 in content_vectors and kept in memory; a search encodes the text and scans all vectors.
/// A vector belongs to the thumbnail it was computed from (thumb_stamp, image_rev), so a changed,
/// rotated or re-rendered item is recognized again. Off when the model is not installed.
/// </summary>
public sealed partial class ContentSearch : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ContentSearch));

    private const int BatchSize = 8;
    private const int MaxResults = 300;

    /// <summary>Concepts the library does not have score below this.</summary>
    private const float MinScore = 0.29f;

    /// <summary>Keeps results this close to the best one, so a rare subject is not buried under similar ones.</summary>
    private const float ScoreWindow = 0.06f;

    private static readonly TimeSpan TextIdleTimeout = TimeSpan.FromMinutes(10);

    private readonly PhotoLibrary _library;
    private readonly ImageService _images;
    private readonly IWorkloadGovernor _governor;
    private readonly ClipModel? _model;
    private Half[] _flatVectors = [];
    private long[] _ids = [];
    private int _count;
    private readonly Dictionary<long, int> _indexById = [];
    private readonly Lock _vectorsLock = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Timer _idleTimer;
    private Task _background = Task.CompletedTask;

    public ContentSearch(string modelDirectory, PhotoLibrary library, ImageService images, IWorkloadGovernor governor)
    {
        _library = library;
        _images = images;
        _governor = governor;
        if (ClipModel.IsInstalled(modelDirectory))
            _model = new ClipModel(modelDirectory);
        else
            Log.ZLogInformation($"No content search model in {modelDirectory}");
        _idleTimer = new Timer(_ => UnloadIdleText(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        library.Changed += Wake;
        library.MediaRemoved += Forget;
    }

    public bool Available => _model is not null;

    /// <summary>Set from the tray menu together with thumbnail generation.</summary>
    public bool Paused { get; set; }

    /// <summary>Where images are recognized ("DirectML" or "CPU"), or "" while idle.</summary>
    public string Device => _model?.ImageDevice ?? "";

    /// <summary>Items that have a vector and can be found.</summary>
    public int IndexedCount
    {
        get
        {
            lock (_vectorsLock)
                return _count;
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

    public void Start()
    {
        if (_model is null)
            return;
        _background = Task.Run(async () =>
        {
            try
            {
                Load();
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Could not load content vectors");
            }

            await BackgroundWork.WaitAsync(() => Paused || _governor.AllowedParallelism(1) == 0, _stop.Token);
            await BackgroundLoopAsync(_stop.Token);
        });
    }

    private const string PendingWhere = """
        m.width > 0 AND m.thumb_stamp = m.mtime AND m.thumb_error IS NULL
        AND (v.media_id IS NULL OR v.thumb_stamp != m.thumb_stamp OR v.image_rev != m.image_rev)
        """;

    /// <summary>Items whose thumbnail is ready but has no vector yet; 0 without a model.</summary>
    public int CountPending()
    {
        if (_model is null)
            return 0;
        return _library.Database.Reads.Read("Content.Count", connection => connection.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM media m LEFT JOIN content_vectors v INDEXED BY content_vectors_stamp ON v.media_id = m.id WHERE {PendingWhere}"),
            !Paused && _governor.AllowedParallelism(1) > 0);
    }

    private void Load()
    {
        var watch = Stopwatch.StartNew();
        using var connection = _library.Database.Open();
        connection.Execute("DELETE FROM content_vectors WHERE media_id NOT IN (SELECT id FROM media)");
        var rows = connection.Query<(long Id, byte[] Vector)>("SELECT media_id, vector FROM content_vectors WHERE length(vector) > 0").AsList();
        lock (_vectorsLock)
        {
            EnsureCapacityLocked(rows.Count);
            foreach (var (id, vector) in rows)
            {
                var halfSpan = MemoryMarshal.Cast<byte, Half>(vector);
                if (halfSpan.Length == ClipModel.Dimensions)
                    UpsertVectorLocked(id, halfSpan);
            }
        }

        Log.ZLogInformation($"Loaded {IndexedCount} content vectors in {watch.ElapsedMilliseconds} ms");
    }

    private sealed record PendingItem(long Id, long ThumbStamp, long ImageRev);

    private async Task BackgroundLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Full speed when the user is away, a quarter of the GPU while they use the computer.
                var allowed = Paused ? 0 : _governor.AllowedParallelism(4);
                if (allowed == 0)
                {
                    _model!.UnloadImages();
                    await WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                var pending = _library.Database.Reads.Read("Content.Batch", connection => connection.Query<PendingItem>(
                    $"SELECT m.id AS Id, m.thumb_stamp AS ThumbStamp, m.image_rev AS ImageRev FROM media m LEFT JOIN content_vectors v INDEXED BY content_vectors_stamp ON v.media_id = m.id " +
                    $"WHERE {PendingWhere} ORDER BY m.taken_at DESC LIMIT 256").AsList());

                // Thumbnails of new photos arrive after the library changes, so look again soon.
                if (pending.Count == 0)
                {
                    _model!.UnloadImages();
                    await WaitAsync(TimeSpan.FromMinutes(1), cancellationToken);
                    continue;
                }

                foreach (var batch in pending.Chunk(BatchSize))
                {
                    allowed = Paused ? 0 : _governor.AllowedParallelism(4);
                    if (allowed == 0 || cancellationToken.IsCancellationRequested)
                        break;
                    var watch = Stopwatch.StartNew();
                    Recognize(batch);
                    if (allowed < 4)
                        await Task.Delay(watch.Elapsed * 3, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Content recognition failed");
                await WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }
    }

    private void Recognize(PendingItem[] batch)
    {
        var pixels = new float[]?[batch.Length];
        Parallel.For(0, batch.Length, i =>
        {
            try
            {
                pixels[i] = ClipModel.Preprocess(_images.ThumbPathOf(batch[i].Id));
            }
            catch (Exception ex)
            {
                Log.ZLogWarning($"Could not read the thumbnail of media {batch[i].Id}: {ex.Message}");
            }
        });

        var readable = Enumerable.Range(0, batch.Length).Where(i => pixels[i] is not null).ToList();
        var vectors = new Half[]?[batch.Length];
        if (readable.Count > 0)
        {
            var encoded = _model!.EncodeImages(readable.Select(i => pixels[i]!).ToList());
            for (var k = 0; k < readable.Count; k++)
            {
                var half = new Half[ClipModel.Dimensions];
                TensorPrimitives.ConvertToHalf(encoded[k], half);
                vectors[readable[k]] = half;
            }
        }

        // An unreadable thumbnail gets an empty vector, so it is not retried until it changes.
        using (var connection = _library.Database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            connection.Execute(
                "INSERT OR REPLACE INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@Id, @ThumbStamp, @ImageRev, @Vector)",
                batch.Select((item, i) => new { item.Id, item.ThumbStamp, item.ImageRev, Vector = vectors[i] is { } v ? MemoryMarshal.AsBytes(v.AsSpan()).ToArray() : Array.Empty<byte>() }),
                transaction);
            transaction.Commit();
        }

        lock (_vectorsLock)
        {
            for (var i = 0; i < batch.Length; i++)
            {
                if (vectors[i] is { } vector)
                    UpsertVectorLocked(batch[i].Id, vector);
                else
                    RemoveVectorLocked(batch[i].Id);
            }
        }
    }

    /// <summary>
    /// Items that look like <paramref name="query"/>, best first. Date terms ("2015", "2015.7")
    /// filter by shooting date instead of going to the model, and model numbers or file names
    /// ("K100D", "IMGP0188") are dropped: CLIP scores them high on unrelated pictures.
    /// </summary>
    public IReadOnlyList<ContentMatch> Search(string query, IReadOnlySet<long>? within = null)
    {
        if (_model is null)
            return [];
        var (text, dates) = ParseQuery(query);
        if (text.Length == 0)
            return [];

        var target = _model.EncodeText(text);
        HashSet<long>? allowed = null;
        if (dates.Count > 0)
        {
            using var connection = _library.Database.Open();
            var where = string.Join(" AND ", dates.Select((_, i) => $"taken_at LIKE @d{i}"));
            var parameters = new DynamicParameters();
            for (var i = 0; i < dates.Count; i++)
                parameters.Add($"d{i}", dates[i] + "%");
            allowed = connection.Query<long>($"SELECT id FROM media WHERE {where}", parameters).ToHashSet();
        }

        long[] candidateIds;
        Half[] candidateVectors;
        int candidateCount;
        lock (_vectorsLock)
        {
            if (allowed is null && within is null)
            {
                candidateCount = _count;
                candidateIds = new long[candidateCount];
                candidateVectors = new Half[candidateCount * ClipModel.Dimensions];
                if (candidateCount > 0)
                {
                    Array.Copy(_ids, candidateIds, candidateCount);
                    Array.Copy(_flatVectors, candidateVectors, candidateCount * ClipModel.Dimensions);
                }
            }
            else
            {
                var matchedIndices = new List<int>();
                for (var i = 0; i < _count; i++)
                {
                    var id = _ids[i];
                    if ((allowed is null || allowed.Contains(id)) && (within is null || within.Contains(id)))
                        matchedIndices.Add(i);
                }

                candidateCount = matchedIndices.Count;
                candidateIds = new long[candidateCount];
                candidateVectors = new Half[candidateCount * ClipModel.Dimensions];
                for (var i = 0; i < candidateCount; i++)
                {
                    var slot = matchedIndices[i];
                    candidateIds[i] = _ids[slot];
                    _flatVectors.AsSpan(slot * ClipModel.Dimensions, ClipModel.Dimensions)
                        .CopyTo(candidateVectors.AsSpan(i * ClipModel.Dimensions, ClipModel.Dimensions));
                }
            }
        }

        if (candidateCount == 0)
            return [];

        var scores = new float[candidateCount];
        Span<float> vector = stackalloc float[ClipModel.Dimensions];
        for (var i = 0; i < candidateCount; i++)
        {
            TensorPrimitives.ConvertToSingle(candidateVectors.AsSpan(i * ClipModel.Dimensions, ClipModel.Dimensions), vector);
            scores[i] = TensorPrimitives.Dot(vector, target);
        }

        var threshold = Math.Max(MinScore, TensorPrimitives.Max(scores) - ScoreWindow);
        return Enumerable.Range(0, scores.Length)
            .Where(i => scores[i] >= threshold)
            .OrderByDescending(i => scores[i])
            .Take(MaxResults)
            .Select(i => new ContentMatch(candidateIds[i], scores[i]))
            .ToList();
    }

    /// <summary>Splits a query into the text for the model and date prefixes ("2015", "2015-07").</summary>
    internal static (string Text, List<string> Dates) ParseQuery(string query)
    {
        var words = new List<string>();
        var dates = new List<string>();
        foreach (var term in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (PhotoLibrary.NormalizeDateTerm(term) is { } date)
                dates.Add(date);
            else if (!CodeLike().IsMatch(term))
                words.Add(term);
        }

        return (string.Join(' ', words), dates);
    }

    /// <summary>Model numbers and file names: ASCII letters, digits and symbols with at least one digit.</summary>
    [GeneratedRegex(@"^(?=.*\d)[\x21-\x7E]+$")]
    private static partial Regex CodeLike();

    private void Forget(IReadOnlyCollection<long> ids)
    {
        lock (_vectorsLock)
        {
            foreach (var id in ids)
                RemoveVectorLocked(id);
        }

        using var connection = _library.Database.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var chunk in ids.Chunk(500))
            connection.Execute($"DELETE FROM content_vectors WHERE media_id IN ({string.Join(',', chunk)})", transaction: transaction);
        transaction.Commit();
    }

    private void EnsureCapacityLocked(int required)
    {
        if (required <= _ids.Length)
            return;
        var next = Math.Max(required, Math.Max(256, _ids.Length * 2));
        Array.Resize(ref _ids, next);
        Array.Resize(ref _flatVectors, next * ClipModel.Dimensions);
    }

    private void UpsertVectorLocked(long id, ReadOnlySpan<Half> vector)
    {
        if (!_indexById.TryGetValue(id, out var slot))
        {
            EnsureCapacityLocked(_count + 1);
            slot = _count++;
            _ids[slot] = id;
            _indexById[id] = slot;
        }

        vector.CopyTo(_flatVectors.AsSpan(slot * ClipModel.Dimensions, ClipModel.Dimensions));
    }

    private void RemoveVectorLocked(long id)
    {
        if (!_indexById.Remove(id, out var slot))
            return;
        var last = --_count;
        if (slot < last)
        {
            var movedId = _ids[last];
            _ids[slot] = movedId;
            _indexById[movedId] = slot;
            _flatVectors.AsSpan(last * ClipModel.Dimensions, ClipModel.Dimensions)
                .CopyTo(_flatVectors.AsSpan(slot * ClipModel.Dimensions, ClipModel.Dimensions));
        }
    }

    private void UnloadIdleText()
    {
        if (_model is { TextLoaded: true } model && DateTime.UtcNow - model.TextLastUsed > TextIdleTimeout)
            model.UnloadText();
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

    public void Dispose()
    {
        _library.Changed -= Wake;
        _library.MediaRemoved -= Forget;
        _idleTimer.Dispose();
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
            _model?.Dispose();
        }
    }
}

public sealed record ContentMatch(long Id, float Score);
