using System.Diagnostics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dapper;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Sync;
using JeekTools;
using Microsoft.Data.Sqlite;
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
    private readonly SyncedPhoneLibrary? _syncedPhones;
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

    public ContentSearch(
        string modelDirectory,
        PhotoLibrary library,
        ImageService images,
        IWorkloadGovernor governor,
        SyncedPhoneLibrary? syncedPhones = null)
    {
        _library = library;
        _images = images;
        _governor = governor;
        _syncedPhones = syncedPhones;
        if (ClipModel.IsInstalled(modelDirectory))
            _model = new ClipModel(modelDirectory);
        else
            Log.ZLogInformation($"No content search model in {modelDirectory}");
        _idleTimer = new Timer(_ => UnloadIdleText(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        library.Changed += OnMediaInventoryChanged;
        library.MediaRemoved += Forget;
        if (syncedPhones is not null)
        {
            syncedPhones.Changed += OnMediaInventoryChanged;
            syncedPhones.ImagesRendered += Wake;
            syncedPhones.MediaRemoved += Forget;
        }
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

    /// <summary>Synced phone items (negative IDs) that currently have a CLIP vector in memory.</summary>
    public int CountSyncedIndexed()
    {
        lock (_vectorsLock)
        {
            var count = 0;
            for (var i = 0; i < _count; i++)
            {
                if (_ids[i] < 0)
                    count++;
            }
            return count;
        }
    }

    public bool HasVector(long mediaId)
    {
        lock (_vectorsLock)
            return _indexById.ContainsKey(mediaId);
    }

    /// <summary>Whether the given media item (positive library ID or negative synced phone ID) still needs CLIP recognition.</summary>
    public bool IsPending(long mediaId)
    {
        using var connection = _library.Database.Open();
        if (mediaId > 0)
        {
            return connection.ExecuteScalar<long>(
                $"SELECT COUNT(*) FROM media m LEFT JOIN content_vectors v INDEXED BY content_vectors_stamp ON v.media_id = m.id WHERE m.id = @mediaId AND {PendingWhere}",
                new { mediaId }) > 0;
        }

        if (_syncedPhones is null)
            return false;
        var rendered = _syncedPhones.GetRenderedExternalMedia().FirstOrDefault(r => r.PublicId == mediaId);
        if (rendered is null)
            return false;
        var existing = connection.QuerySingleOrDefault<StampRow>(
            "SELECT thumb_stamp AS ThumbStamp, image_rev AS ImageRev FROM content_vectors WHERE media_id = @mediaId",
            new { mediaId });
        return existing is null || existing.ThumbStamp != rendered.ThumbStamp || existing.ImageRev != rendered.ImageRev;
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

    private void OnMediaInventoryChanged()
    {
        try { ApplySyncedContentVectors(); }
        catch (Exception ex) { Log.ZLogWarning(ex, $"Could not apply synced content vectors after inventory change"); }
        Wake();
    }

    public void Start()
    {
        _background = Task.Run(async () =>
        {
            try
            {
                ApplySyncedContentVectors();
                Load();
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Could not load content vectors");
            }

            if (_model is null)
                return;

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
        return CountPendingCore();
    }

    internal int CountPendingCore()
    {
        var libPending = _library.Database.Reads.Read("Content.Count", connection => connection.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM media m LEFT JOIN content_vectors v INDEXED BY content_vectors_stamp ON v.media_id = m.id WHERE {PendingWhere}"),
            !Paused && _governor.AllowedParallelism(1) > 0);
        return libPending + CountPendingSynced();
    }

    private int CountPendingSynced()
    {
        if (_syncedPhones is null)
            return 0;
        var rendered = _syncedPhones.GetRenderedExternalMedia();
        if (rendered.Count == 0)
            return 0;
        var existing = QuerySyncedStamps();
        var pending = 0;
        foreach (var item in rendered)
        {
            if (!existing.TryGetValue(item.PublicId, out var stamp) || stamp.ThumbStamp != item.ThumbStamp || stamp.ImageRev != item.ImageRev)
                pending++;
        }
        return pending;
    }

    private Dictionary<long, StampRow> QuerySyncedStamps()
    {
        using var connection = _library.Database.Open();
        return connection.Query<StampedIdRow>(
                "SELECT media_id AS Id, thumb_stamp AS ThumbStamp, image_rev AS ImageRev FROM content_vectors WHERE media_id < 0")
            .ToDictionary(r => r.Id, r => new StampRow(r.ThumbStamp, r.ImageRev));
    }

    internal void Load()
    {
        var watch = Stopwatch.StartNew();
        using var connection = _library.Database.Open();
        connection.Execute("DELETE FROM content_vectors WHERE media_id > 0 AND media_id NOT IN (SELECT id FROM media)");
        if (_syncedPhones is not null)
        {
            var validSynced = _syncedPhones.GetAllExternalPublicIds();
            var orphanSynced = connection.Query<long>("SELECT media_id FROM content_vectors WHERE media_id < 0")
                .Where(id => !validSynced.Contains(id))
                .ToList();
            if (orphanSynced.Count > 0)
            {
                using var tx = connection.BeginTransaction();
                foreach (var chunk in orphanSynced.Chunk(500))
                    connection.Execute($"DELETE FROM content_vectors WHERE media_id IN ({string.Join(',', chunk)})", transaction: tx);
                tx.Commit();
            }
        }

        var rows = connection.Query<MediaVectorRow>("SELECT media_id AS Id, vector AS Vector FROM content_vectors WHERE length(vector) > 0").AsList();
        lock (_vectorsLock)
        {
            _count = 0;
            _indexById.Clear();
            EnsureCapacityLocked(rows.Count);
            foreach (var row in rows)
            {
                var halfSpan = MemoryMarshal.Cast<byte, Half>(row.Vector);
                if (halfSpan.Length == ClipModel.Dimensions)
                    UpsertVectorLocked(row.Id, halfSpan);
            }
        }

        Log.ZLogInformation($"Loaded {IndexedCount} content vectors in {watch.ElapsedMilliseconds} ms");
    }

    internal sealed record StampRow(long ThumbStamp, long ImageRev);
    internal sealed record StampedIdRow(long Id, long ThumbStamp, long ImageRev);
    internal sealed record LibraryPendingRow(long Id, long ThumbStamp, long ImageRev);
    internal sealed record MediaVectorRow(long Id, byte[] Vector);
    internal sealed record LocalMediaRevRow(long Id, string RelPath, long Mtime, int ImageRev);
    internal sealed record VectorStampRow(long MediaId, long ThumbStamp, int ImageRev);
    private sealed record PendingItem(long Id, long ThumbStamp, long ImageRev, string ThumbPath);

    private List<PendingItem> FetchPendingBatch()
    {
        var syncedPending = FetchSyncedPending(64);
        var libLimit = Math.Max(64, 256 - syncedPending.Count);
        var libRows = _library.Database.Reads.Read($"Content.Batch.{libLimit}", connection => connection.Query<LibraryPendingRow>(
            $"SELECT m.id AS Id, m.thumb_stamp AS ThumbStamp, m.image_rev AS ImageRev FROM media m LEFT JOIN content_vectors v INDEXED BY content_vectors_stamp ON v.media_id = m.id " +
            $"WHERE {PendingWhere} ORDER BY m.taken_at DESC LIMIT {libLimit}").AsList());

        var result = new List<PendingItem>(syncedPending.Count + libRows.Count);
        result.AddRange(syncedPending);
        foreach (var row in libRows)
            result.Add(new PendingItem(row.Id, row.ThumbStamp, row.ImageRev, _images.ThumbPathOf(row.Id)));
        return result;
    }

    private List<PendingItem> FetchSyncedPending(int limit)
    {
        if (_syncedPhones is null)
            return [];
        var rendered = _syncedPhones.GetRenderedExternalMedia();
        if (rendered.Count == 0)
            return [];
        var existing = QuerySyncedStamps();
        var pending = new List<PendingItem>(Math.Min(limit, rendered.Count));
        foreach (var item in rendered)
        {
            if (existing.TryGetValue(item.PublicId, out var stamp) && stamp.ThumbStamp == item.ThumbStamp && stamp.ImageRev == item.ImageRev)
                continue;
            pending.Add(new PendingItem(item.PublicId, item.ThumbStamp, item.ImageRev, item.ThumbPath));
            if (pending.Count >= limit)
                break;
        }
        return pending;
    }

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

                var pending = FetchPendingBatch();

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
                pixels[i] = ClipModel.Preprocess(batch[i].ThumbPath);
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
        return SearchByVector(target, dates, within);
    }

    internal IReadOnlyList<ContentMatch> SearchByVector(ReadOnlySpan<float> target, IReadOnlyList<string>? dates = null, IReadOnlySet<long>? within = null)
    {
        HashSet<long>? allowed = null;
        if (dates is { Count: > 0 })
        {
            using var connection = _library.Database.Open();
            var where = string.Join(" AND ", dates.Select((_, i) => $"taken_at LIKE @d{i}"));
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT id FROM media WHERE {where}";
            for (var i = 0; i < dates.Count; i++)
                cmd.Parameters.AddWithValue($"@d{i}", dates[i] + "%");
            allowed = [];
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    allowed.Add(reader.GetInt64(0));
            }
            if (_syncedPhones is not null)
                allowed.UnionWith(_syncedPhones.FindExternalPublicIdsByDates(dates));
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

    /// <summary>
    /// Moves existing CLIP vectors from old (synced phone negative) media IDs to their new main library IDs
    /// in both SQLite and memory without re-running image recognition.
    /// </summary>
    public int MigrateMedia(IReadOnlyList<AiMediaMigration> migrations)
    {
        if (migrations.Count == 0)
            return 0;

        List<(long OldId, long NewId, byte[] Vector)> moved;
        using (var connection = _library.Database.Open())
            moved = MigrateMediaInDatabaseCore(connection, migrations);

        if (moved.Count == 0)
            return 0;

        lock (_vectorsLock)
        {
            foreach (var (oldId, newId, vector) in moved)
            {
                RemoveVectorLocked(oldId);
                var halfSpan = MemoryMarshal.Cast<byte, Half>(vector);
                if (halfSpan.Length == ClipModel.Dimensions)
                    UpsertVectorLocked(newId, halfSpan);
            }
        }

        return moved.Count;
    }

    internal static int MigrateMediaInDatabase(SqliteConnection connection, IReadOnlyList<AiMediaMigration> migrations) =>
        MigrateMediaInDatabaseCore(connection, migrations).Count;

    private static List<(long OldId, long NewId, byte[] Vector)> MigrateMediaInDatabaseCore(
        SqliteConnection connection,
        IReadOnlyList<AiMediaMigration> migrations)
    {
        var moved = new List<(long OldId, long NewId, byte[] Vector)>(migrations.Count);
        using var transaction = connection.BeginTransaction();
        foreach (var m in migrations)
        {
            var vector = connection.QuerySingleOrDefault<byte[]?>(
                "SELECT vector FROM content_vectors WHERE media_id = @OldMediaId",
                new { m.OldMediaId }, transaction);
            if (vector is null)
                continue;

            connection.Execute(
                "INSERT OR REPLACE INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@NewMediaId, @NewThumbStamp, @NewImageRev, @Vector)",
                new { m.NewMediaId, m.NewThumbStamp, m.NewImageRev, Vector = vector }, transaction);
            connection.Execute(
                "DELETE FROM content_vectors WHERE media_id = @OldMediaId",
                new { m.OldMediaId }, transaction);
            moved.Add((m.OldMediaId, m.NewMediaId, vector));
        }

        transaction.Commit();
        return moved;
    }

    internal void Forget(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
            return;

        lock (_vectorsLock)
        {
            foreach (var id in ids)
                RemoveVectorLocked(id);
        }

        using var connection = _library.Database.Open();
        ForgetInDatabase(connection, ids);
    }

    internal static void ForgetInDatabase(SqliteConnection connection, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
            return;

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

    internal sealed record MeshContentDbRow(string MediaKey, long Size, long Mtime, byte[] Vector, long UpdatedAtMs, int Deleted);

    internal sealed record MeshContentDeltaRow(string MediaKey, long Size, long Mtime, byte[] Vector, long PrevUpdatedAtMs);

    public int RefreshMeshContentRecords()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var connection = _library.Database.Open();
        var toUpsert = new List<MeshContentDbRow>();

        // 1. Fast SQLite-side delta for main library items (returns 0 rows when already up to date).
        var mainDeltas = connection.Query<MeshContentDeltaRow>("""
            SELECT m.rel_path AS MediaKey, m.size AS Size, m.mtime AS Mtime, cv.vector AS Vector, COALESCE(mcr.updated_at_ms, 0) AS PrevUpdatedAtMs
            FROM content_vectors cv
            JOIN media m ON m.id = cv.media_id AND m.width > 0
            LEFT JOIN mesh_content_records mcr ON mcr.media_key = m.rel_path
            WHERE length(cv.vector) > 0
              AND (mcr.media_key IS NULL OR mcr.deleted != 0 OR mcr.size != m.size OR mcr.mtime != m.mtime OR mcr.vector != cv.vector)
            """);
        foreach (var d in mainDeltas)
        {
            var ts = Math.Max(nowMs, d.PrevUpdatedAtMs + 1);
            toUpsert.Add(new MeshContentDbRow(d.MediaKey, d.Size, d.Mtime, d.Vector, ts, 0));
        }

        // 2. Synced phone photos (negative media IDs, small subset).
        if (_syncedPhones is not null)
        {
            var phoneMedia = new Dictionary<long, (string MediaKey, long Size, long Mtime)>();
            foreach (var info in _syncedPhones.GetAllMediaKeyInfos())
                phoneMedia[info.PublicId] = (info.MediaKey, info.Size, info.Mtime);

            if (phoneMedia.Count > 0)
            {
                var existingPhone = connection.Query<MeshContentDbRow>(
                        "SELECT media_key AS MediaKey, size AS Size, mtime AS Mtime, vector AS Vector, updated_at_ms AS UpdatedAtMs, deleted AS Deleted FROM mesh_content_records WHERE media_key LIKE 'phone%'")
                    .ToDictionary(r => r.MediaKey, StringComparer.OrdinalIgnoreCase);

                foreach (var vecRow in connection.Query<MediaVectorRow>("SELECT media_id AS Id, vector AS Vector FROM content_vectors WHERE media_id < 0 AND length(vector) > 0"))
                {
                    if (!phoneMedia.TryGetValue(vecRow.Id, out var meta))
                        continue;
                    if (existingPhone.TryGetValue(meta.MediaKey, out var existing)
                        && existing.Deleted == 0
                        && existing.Size == meta.Size
                        && existing.Mtime == meta.Mtime
                        && existing.Vector.SequenceEqual(vecRow.Vector))
                    {
                        continue;
                    }
                    var ts = Math.Max(nowMs, (existingPhone.TryGetValue(meta.MediaKey, out var prev) ? prev.UpdatedAtMs : 0L) + 1);
                    var row = new MeshContentDbRow(meta.MediaKey, meta.Size, meta.Mtime, vecRow.Vector, ts, 0);
                    existingPhone[meta.MediaKey] = row;
                    toUpsert.Add(row);
                }
            }
        }

        if (toUpsert.Count > 0)
        {
            using var tx = connection.BeginTransaction();
            connection.Execute("""
                INSERT OR REPLACE INTO mesh_content_records(media_key, size, mtime, vector, updated_at_ms, deleted)
                VALUES (@MediaKey, @Size, @Mtime, @Vector, @UpdatedAtMs, @Deleted)
                """, toUpsert, tx);
            tx.Commit();
        }

        return toUpsert.Count;
    }

    public (List<MeshContentVectorRecord> Items, long LastUpdatedAtMs, string LastMediaKey, bool HasMore) ExportSyncedContentVectorsPage(
        long afterUpdatedAtMs,
        string afterMediaKey,
        int limit,
        bool phoneOnly,
        int maxBytes = 1_000_000)
    {
        var clampedLimit = Math.Clamp(limit, 1, 1000);
        var fetchLimit = clampedLimit + 1;
        using var connection = _library.Database.Open();
        var rows = phoneOnly
            ? connection.Query<MeshContentDbRow>("""
                SELECT media_key AS MediaKey, size AS Size, mtime AS Mtime, vector AS Vector, updated_at_ms AS UpdatedAtMs, deleted AS Deleted
                FROM mesh_content_records
                WHERE media_key LIKE 'phone%'
                  AND (updated_at_ms > @AfterTs OR (updated_at_ms = @AfterTs AND media_key COLLATE NOCASE > @AfterKey))
                ORDER BY updated_at_ms ASC, media_key COLLATE NOCASE ASC
                LIMIT @FetchLimit
                """, new { AfterTs = afterUpdatedAtMs, AfterKey = afterMediaKey ?? "", FetchLimit = fetchLimit }).AsList()
            : connection.Query<MeshContentDbRow>("""
                SELECT media_key AS MediaKey, size AS Size, mtime AS Mtime, vector AS Vector, updated_at_ms AS UpdatedAtMs, deleted AS Deleted
                FROM mesh_content_records
                WHERE (updated_at_ms > @AfterTs OR (updated_at_ms = @AfterTs AND media_key COLLATE NOCASE > @AfterKey))
                ORDER BY updated_at_ms ASC, media_key COLLATE NOCASE ASC
                LIMIT @FetchLimit
                """, new { AfterTs = afterUpdatedAtMs, AfterKey = afterMediaKey ?? "", FetchLimit = fetchLimit }).AsList();

        var items = new List<MeshContentVectorRecord>(Math.Min(rows.Count, clampedLimit));
        var approxBytes = 0;
        var hasMore = false;
        var lastTs = afterUpdatedAtMs;
        var lastKey = afterMediaKey ?? "";

        foreach (var r in rows)
        {
            var est = r.MediaKey.Length + ((r.Vector.Length * 4) / 3) + 96;
            if (items.Count >= clampedLimit || (items.Count > 0 && approxBytes + est > maxBytes))
            {
                hasMore = true;
                break;
            }
            items.Add(new MeshContentVectorRecord(r.MediaKey, r.Size, r.Mtime, Convert.ToBase64String(r.Vector), r.Deleted != 0, r.UpdatedAtMs));
            approxBytes += est;
            lastTs = r.UpdatedAtMs;
            lastKey = r.MediaKey;
        }

        return (items, lastTs, lastKey, hasMore);
    }

    public List<MeshContentVectorRecord> ExportSyncedContentVectors()
    {
        RefreshMeshContentRecords();
        using var connection = _library.Database.Open();
        return connection.Query<MeshContentDbRow>(
                "SELECT media_key AS MediaKey, size AS Size, mtime AS Mtime, vector AS Vector, updated_at_ms AS UpdatedAtMs, deleted AS Deleted FROM mesh_content_records ORDER BY media_key COLLATE NOCASE")
            .Select(r => new MeshContentVectorRecord(r.MediaKey, r.Size, r.Mtime, Convert.ToBase64String(r.Vector), r.Deleted != 0, r.UpdatedAtMs))
            .ToList();
    }

    public int MergeSyncedContentVectors(IReadOnlyList<MeshContentVectorRecord>? incoming, bool applyImmediately = true)
    {
        if (incoming is null || incoming.Count == 0)
            return 0;

        var changed = 0;
        using (var connection = _library.Database.Open())
        {
            using var tx = connection.BeginTransaction();
            foreach (var rec in incoming)
            {
                if (string.IsNullOrWhiteSpace(rec.MediaKey))
                    continue;
                byte[] vecBytes;
                try { vecBytes = string.IsNullOrEmpty(rec.VectorBase64) ? [] : Convert.FromBase64String(rec.VectorBase64); }
                catch (FormatException) { vecBytes = []; }

                var row = new MeshContentDbRow(
                    rec.MediaKey,
                    rec.Size,
                    rec.Mtime,
                    vecBytes,
                    rec.UpdatedAtMs > 0 ? rec.UpdatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    rec.Deleted ? 1 : 0);

                changed += connection.Execute("""
                    INSERT INTO mesh_content_records(media_key, size, mtime, vector, updated_at_ms, deleted)
                    VALUES (@MediaKey, @Size, @Mtime, @Vector, @UpdatedAtMs, @Deleted)
                    ON CONFLICT(media_key) DO UPDATE SET
                        size = excluded.size,
                        mtime = excluded.mtime,
                        vector = excluded.vector,
                        updated_at_ms = excluded.updated_at_ms,
                        deleted = excluded.deleted
                    WHERE excluded.updated_at_ms > mesh_content_records.updated_at_ms
                    """, row, tx);
            }
            tx.Commit();
        }

        if (applyImmediately && changed > 0)
            ApplySyncedContentVectors();
        return changed;
    }

    public int ApplySyncedContentVectors()
    {
        using var connection = _library.Database.Open();
        var records = connection.Query<MeshContentDbRow>(
                "SELECT media_key AS MediaKey, size AS Size, mtime AS Mtime, vector AS Vector, updated_at_ms AS UpdatedAtMs, deleted AS Deleted FROM mesh_content_records WHERE deleted = 0 AND length(vector) > 0")
            .ToDictionary(r => r.MediaKey, StringComparer.OrdinalIgnoreCase);
        if (records.Count == 0)
            return 0;

        var localCandidates = new List<(long MediaId, string MediaKey, string? LegacyKey, long Mtime, int ImageRev)>();
        foreach (var row in connection.Query<LocalMediaRevRow>("SELECT id AS Id, rel_path AS RelPath, mtime AS Mtime, image_rev AS ImageRev FROM media WHERE width > 0"))
            localCandidates.Add((row.Id, row.RelPath, null, row.Mtime, row.ImageRev));
        if (_syncedPhones is not null)
        {
            foreach (var info in _syncedPhones.GetAllMediaKeyInfos())
                localCandidates.Add((info.PublicId, info.MediaKey, info.LegacyFacePath, info.Mtime, info.ImageRev));
        }

        var existing = connection.Query<VectorStampRow>("SELECT media_id AS MediaId, thumb_stamp AS ThumbStamp, image_rev AS ImageRev FROM content_vectors")
            .ToDictionary(r => r.MediaId);

        var applied = 0;
        using (var tx = connection.BeginTransaction())
        {
            foreach (var item in localCandidates)
            {
                if (!records.TryGetValue(item.MediaKey, out var rec)
                    && (item.LegacyKey is null || !records.TryGetValue(item.LegacyKey, out rec)))
                {
                    continue;
                }
                if (existing.TryGetValue(item.MediaId, out var cur) && cur.ThumbStamp == item.Mtime && cur.ImageRev == item.ImageRev)
                    continue;

                connection.Execute(
                    "INSERT OR REPLACE INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@MediaId, @Stamp, @Rev, @Vector)",
                    new { item.MediaId, Stamp = item.Mtime, Rev = item.ImageRev, rec.Vector },
                    tx);
                applied++;
            }
            tx.Commit();
        }

        if (applied > 0)
            Load();
        return applied;
    }

    public void Dispose()
    {
        _library.Changed -= OnMediaInventoryChanged;
        _library.MediaRemoved -= Forget;
        if (_syncedPhones is not null)
        {
            _syncedPhones.Changed -= OnMediaInventoryChanged;
            _syncedPhones.ImagesRendered -= Wake;
            _syncedPhones.MediaRemoved -= Forget;
        }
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
