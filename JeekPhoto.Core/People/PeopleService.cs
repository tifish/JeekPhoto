using System.Diagnostics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dapper;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Sync;
using JeekTools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.People;

/// <summary>A named person or an unnamed group as the people page shows it.</summary>
public sealed class PeopleEntry
{
    /// <summary>Person id, or the group id (its first face) as text for groups.</summary>
    public string Id { get; init; } = "";

    /// <summary>Empty for unnamed groups.</summary>
    public string Name { get; init; } = "";

    public required HashSet<long> FaceIds { get; init; }

    /// <summary>Photos and videos with this person's faces.</summary>
    public required IReadOnlyCollection<long> MediaIds { get; init; }

    public long CoverFaceId { get; init; }
    public long CoverMediaId { get; init; }
}

/// <summary>
/// People in the photos. In the background every preview gets its faces detected and encoded
/// (FaceModel); faces good enough to compare are kept in memory and grouped (FaceClustering).
/// Names come from PeopleStore: a group with a named face belongs to that person. Off when the
/// face models are not installed.
/// </summary>
public sealed class PeopleService : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PeopleService));

    /// <summary>Faces below this detection score or size are kept but neither grouped nor named.</summary>
    public const float MinScore = 0.7f;

    /// <summary>Short side in preview pixels (long side 1920).</summary>
    public const float MinSize = 40f;

    /// <summary>Unnamed groups with fewer faces are not listed (passers-by).</summary>
    private const int MinGroupFaces = 5;

    /// <summary>Faces of a person compared when a group holds faces of several people.</summary>
    private const int SeedSample = 200;

    /// <summary>New faces join the group of their most similar face; regroup everything after this many.</summary>
    private const int RegroupAfter = 2000;

    private const int Unclustered = -2;
    private const int NoGroup = -1;

    private readonly PhotoLibrary _library;
    private readonly ImageService _images;
    private readonly IWorkloadGovernor _governor;
    private readonly PeopleStore _store;
    private readonly SyncedPhoneLibrary? _syncedPhones;
    private readonly FaceModel? _model;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, FaceEntry> _faces = [];
    private readonly Dictionary<long, List<FaceEntry>> _byMedia = [];
    private readonly Dictionary<long, string> _paths = [];
    private readonly Dictionary<long, string> _legacyPaths = [];
    private readonly Dictionary<string, long> _mediaByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _syncedClusterKeyByFaceId = [];
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _regroupLock = new();
    private readonly Lock _syncApplyLock = new();
    private Task _background = Task.CompletedTask;
    private volatile Assignment _assignment = Assignment.Empty;
    private int _newSinceGrouping;
    private volatile bool _grouping;

    public PeopleService(
        string modelDirectory,
        PeopleStore store,
        PhotoLibrary library,
        ImageService images,
        IWorkloadGovernor governor,
        SyncedPhoneLibrary? syncedPhones = null)
    {
        _store = store;
        _library = library;
        _images = images;
        _governor = governor;
        _syncedPhones = syncedPhones;
        if (FaceModel.IsInstalled(modelDirectory))
            _model = new FaceModel(modelDirectory);
        else
            Log.ZLogInformation($"No face models in {modelDirectory}");
        library.Changed += OnMediaInventoryChanged;
        library.MediaRemoved += Forget;
        if (syncedPhones is not null)
        {
            syncedPhones.Changed += OnMediaInventoryChanged;
            syncedPhones.ImagesRendered += Wake;
            syncedPhones.MediaRemoved += Forget;
            syncedPhones.MediaRenamed += OnPathsRenamed;
        }
        store.Changed += Reassign;
    }

    public bool Available => _model is not null;

    /// <summary>True when either local face models are installed or synced face/people data is available.</summary>
    public bool HasPeopleData => Available || FaceCount > 0 || People.Count > 0 || Groups.Count > 0;

    /// <summary>Raised when local face scanning or grouping updates the face database.</summary>
    public event Action? FacesChanged;

    /// <summary>Set from the tray menu together with thumbnail generation.</summary>
    public bool Paused { get; set; }

    /// <summary>"DirectML" or "CPU" while detecting, "" while idle.</summary>
    public string Device => _model?.Device ?? "";

    /// <summary>Whether all faces are being grouped again right now (takes a minute or two).</summary>
    public bool Grouping => _grouping;

    public int FaceCount
    {
        get
        {
            lock (_gate)
                return _faces.Count;
        }
    }

    /// <summary>Detected good faces belonging to synced phone photos (negative media IDs).</summary>
    public int CountSyncedFaces()
    {
        lock (_gate)
            return _faces.Values.Count(f => f.MediaId < 0);
    }

    public IReadOnlyList<long> GetFaceIdsForMedia(long mediaId)
    {
        lock (_gate)
            return _byMedia.TryGetValue(mediaId, out var list) ? list.Select(f => f.Id).ToList() : [];
    }

    /// <summary>Whether the given media item (positive library ID or negative synced phone ID) still needs face scanning.</summary>
    public bool IsPending(long mediaId)
    {
        using var connection = _library.Database.Open();
        if (mediaId > 0)
        {
            return connection.ExecuteScalar<long>(
                $"SELECT COUNT(*) FROM media m LEFT JOIN face_scans s ON s.media_id = m.id WHERE m.id = @mediaId AND {PendingWhere}",
                new { mediaId }) > 0;
        }

        if (_syncedPhones is null)
            return false;
        var rendered = _syncedPhones.GetRenderedExternalMedia().FirstOrDefault(r => r.PublicId == mediaId);
        if (rendered is null)
            return false;
        var existing = connection.QuerySingleOrDefault<StampRow>(
            "SELECT thumb_stamp AS ThumbStamp, image_rev AS ImageRev FROM face_scans WHERE media_id = @mediaId",
            new { mediaId });
        return existing is null || existing.ThumbStamp != rendered.ThumbStamp || existing.ImageRev != rendered.ImageRev;
    }

    public IReadOnlyList<PeopleEntry> People => _assignment.People;

    /// <summary>Unnamed groups with enough faces, largest first.</summary>
    public IReadOnlyList<PeopleEntry> Groups => _assignment.Groups;

    public PeopleEntry? FindPerson(string id) => _assignment.People.FirstOrDefault(p => p.Id == id);

    public PeopleEntry? FindGroup(long id) => _assignment.GroupsById.GetValueOrDefault(id);

    /// <summary>Updates cached media paths after files or folders were renamed or moved in the library.</summary>
    public void OnPathsRenamed(IReadOnlyDictionary<long, string> newPaths)
    {
        if (newPaths.Count == 0)
            return;
        var changed = false;
        lock (_gate)
        {
            foreach (var (mediaId, newPath) in newPaths)
            {
                if (_paths.TryGetValue(mediaId, out var oldPath))
                {
                    _mediaByPath.Remove(oldPath);
                    if (_legacyPaths.Remove(mediaId, out var oldLegacy))
                        _mediaByPath.Remove(oldLegacy);
                    _paths[mediaId] = newPath;
                    _mediaByPath[newPath] = mediaId;
                    changed = true;
                }
            }
        }

        if (changed)
            Reassign();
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
        try
        {
            ApplySyncedFaceRecords();
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not apply synced face records after media inventory change");
        }
        Wake();
    }

    public void Start()
    {
        _background = Task.Run(async () =>
        {
            try
            {
                ApplySyncedFaceRecords();
                Load();
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Could not load faces");
            }

            if (_model is null)
                return;

            await BackgroundWork.WaitAsync(() => Paused || _governor.AllowedParallelism(1) == 0, _stop.Token);
            if (NewSinceGroupingCount() > 0)
                Regroup(_stop.Token);
            await BackgroundLoopAsync(_stop.Token);
        });
    }

    private int NewSinceGroupingCount()
    {
        lock (_gate)
            return _newSinceGrouping;
    }

    private const string PendingWhere = """
        m.width > 0 AND m.thumb_stamp = m.mtime AND m.thumb_error IS NULL
        AND (s.media_id IS NULL OR s.thumb_stamp != m.thumb_stamp OR s.image_rev != m.image_rev)
        """;

    /// <summary>Photos whose preview is ready but not yet scanned for faces; 0 without the models.</summary>
    public int CountPending()
    {
        if (_model is null)
            return 0;
        return CountPendingCore();
    }

    internal int CountPendingCore()
    {
        var libPending = _library.Database.Reads.Read("People.Count", connection => connection.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM media m LEFT JOIN face_scans s ON s.media_id = m.id WHERE {PendingWhere}"),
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
                "SELECT media_id AS Id, thumb_stamp AS ThumbStamp, image_rev AS ImageRev FROM face_scans WHERE media_id < 0")
            .ToDictionary(r => r.Id, r => new StampRow(r.ThumbStamp, r.ImageRev));
    }

    internal sealed record StampRow(long ThumbStamp, long ImageRev);
    internal sealed record StampedIdRow(long Id, long ThumbStamp, long ImageRev);
    internal sealed record MediaPathRow(long Id, string RelPath);
    internal sealed record LocalMediaKeyRow(long Id, string RelPath, long Size, long Mtime);
    internal sealed record FaceScanCountRow(long MediaId, int FaceCount);
    internal sealed record MeshFaceStampRow(string MediaKey, long UpdatedAtMs, int Deleted);
    internal sealed record LocalMediaRevRow(long Id, string RelPath, long Mtime, int ImageRev);
    internal sealed record FaceScanStampRow(long MediaId, long ThumbStamp, int ImageRev);
    internal sealed record LocalFaceBoxRow(long Id, double X, double Y, double W, double H);

    private sealed class FaceEntry
    {
        public long Id;
        public long MediaId;
        public float X, Y, W, H, Score, Size;
        public float[] Vector = [];
        public long Group;

        public float Quality => Score * Size;
    }

    internal sealed record FaceRow(long Id, long MediaId, double X, double Y, double W, double H, double Score, double Size, byte[] Embedding, long Cluster);

    internal void Load()
    {
        var watch = Stopwatch.StartNew();
        using var connection = _library.Database.Open();
        connection.Execute("DELETE FROM faces WHERE media_id > 0 AND media_id NOT IN (SELECT id FROM media); DELETE FROM face_scans WHERE media_id > 0 AND media_id NOT IN (SELECT id FROM media);");
        if (_syncedPhones is not null)
        {
            var validSynced = _syncedPhones.GetAllExternalPublicIds();
            var orphanSynced = connection.Query<long>("SELECT DISTINCT media_id FROM faces WHERE media_id < 0 UNION SELECT media_id FROM face_scans WHERE media_id < 0")
                .Where(id => !validSynced.Contains(id))
                .ToList();
            if (orphanSynced.Count > 0)
            {
                using var tx = connection.BeginTransaction();
                foreach (var chunk in orphanSynced.Chunk(500))
                    connection.Execute($"DELETE FROM faces WHERE media_id IN ({string.Join(',', chunk)}); DELETE FROM face_scans WHERE media_id IN ({string.Join(',', chunk)});", transaction: tx);
                tx.Commit();
            }
        }

        var rows = connection.Query<FaceRow>(
            "SELECT id AS Id, media_id AS MediaId, x AS X, y AS Y, w AS W, h AS H, score AS Score, size AS Size, embedding AS Embedding, cluster AS Cluster " +
            "FROM faces WHERE score >= @MinScore AND size >= @MinSize ORDER BY id", new { MinScore, MinSize });
        int newSinceGrouping;
        lock (_gate)
        {
            _faces.Clear();
            _byMedia.Clear();
            _paths.Clear();
            _legacyPaths.Clear();
            _mediaByPath.Clear();
            foreach (var row in rows)
                AddFace(ToEntry(row));
            LoadPaths(connection, _byMedia.Keys.ToList());
            _newSinceGrouping = newSinceGrouping = _faces.Values.Count(f => f.Group == Unclustered);
        }

        Log.ZLogInformation($"Loaded {FaceCount} faces in {watch.ElapsedMilliseconds} ms, {newSinceGrouping} not grouped yet");
        Reassign();
    }

    private static FaceEntry ToEntry(FaceRow row) => new()
    {
        Id = row.Id,
        MediaId = row.MediaId,
        X = (float)row.X,
        Y = (float)row.Y,
        W = (float)row.W,
        H = (float)row.H,
        Score = (float)row.Score,
        Size = (float)row.Size,
        Vector = ToSingle(MemoryMarshal.Cast<byte, Half>(row.Embedding)),
        Group = row.Cluster,
    };

    private static float[] ToSingle(ReadOnlySpan<Half> vector)
    {
        var result = new float[vector.Length];
        TensorPrimitives.ConvertToSingle(vector, result);
        return result;
    }

    private void AddFace(FaceEntry face)
    {
        _faces[face.Id] = face;
        if (!_byMedia.TryGetValue(face.MediaId, out var list))
            _byMedia[face.MediaId] = list = [];
        list.Add(face);
    }

    private void RemoveMedia(long mediaId)
    {
        if (!_byMedia.Remove(mediaId, out var list))
            return;
        foreach (var face in list)
        {
            _faces.Remove(face.Id);
            _syncedClusterKeyByFaceId.Remove(face.Id);
        }
        if (_paths.Remove(mediaId, out var path))
            _mediaByPath.Remove(path);
        if (_legacyPaths.Remove(mediaId, out var legacy))
            _mediaByPath.Remove(legacy);
    }

    private void LoadPaths(SqliteConnection connection, IReadOnlyList<long> mediaIds)
    {
        var positive = mediaIds.Where(id => id > 0).ToList();
        var negative = mediaIds.Where(id => id < 0).ToList();

        foreach (var chunk in positive.Chunk(500))
        {
            foreach (var row in connection.Query<MediaPathRow>($"SELECT id AS Id, rel_path AS RelPath FROM media WHERE id IN ({string.Join(',', chunk)})"))
            {
                _paths[row.Id] = row.RelPath;
                _mediaByPath[row.RelPath] = row.Id;
            }
        }

        if (negative.Count > 0 && _syncedPhones is not null)
        {
            foreach (var (id, pair) in _syncedPhones.GetFacePathAliases(negative))
            {
                _paths[id] = pair.CanonicalPath;
                _mediaByPath[pair.CanonicalPath] = id;
                if (!string.Equals(pair.LegacyPath, pair.CanonicalPath, StringComparison.OrdinalIgnoreCase))
                {
                    _legacyPaths[id] = pair.LegacyPath;
                    _mediaByPath.TryAdd(pair.LegacyPath, id);
                }
            }
        }
    }

    internal sealed record LibraryPendingRow(long Id, long ThumbStamp, long ImageRev, long Hdr);
    private sealed record PendingItem(long Id, long ThumbStamp, long ImageRev, string PreviewPath);

    private List<PendingItem> FetchPendingBatch()
    {
        var syncedPending = FetchSyncedPending(64);
        var libLimit = Math.Max(64, 256 - syncedPending.Count);
        var libRows = _library.Database.Reads.Read($"People.Batch.{libLimit}", connection => connection.Query<LibraryPendingRow>(
            $"SELECT m.id AS Id, m.thumb_stamp AS ThumbStamp, m.image_rev AS ImageRev, m.hdr AS Hdr FROM media m " +
            $"LEFT JOIN face_scans s ON s.media_id = m.id WHERE {PendingWhere} ORDER BY m.taken_at DESC LIMIT {libLimit}").AsList());

        var result = new List<PendingItem>(syncedPending.Count + libRows.Count);
        result.AddRange(syncedPending);
        foreach (var row in libRows)
            result.Add(new PendingItem(row.Id, row.ThumbStamp, row.ImageRev, _images.PreviewPathOf(row.Id, row.Hdr != 0)));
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
            pending.Add(new PendingItem(item.PublicId, item.ThumbStamp, item.ImageRev, item.PreviewPath));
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
                    _model!.Unload();
                    await WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                var pending = FetchPendingBatch();

                if (pending.Count == 0)
                {
                    _model!.Unload();
                    // Previews of new photos arrive after the library changes, so look again soon.
                    if (NewSinceGroupingCount() >= RegroupAfter)
                        Regroup(cancellationToken);
                    await WaitAsync(TimeSpan.FromMinutes(1), cancellationToken);
                    continue;
                }

                foreach (var batch in pending.Chunk(32))
                {
                    allowed = Paused ? 0 : _governor.AllowedParallelism(4);
                    if (allowed == 0 || cancellationToken.IsCancellationRequested)
                        break;
                    var watch = Stopwatch.StartNew();
                    Scan(batch);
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
                Log.ZLogError(ex, $"Face detection failed");
                await WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }
    }

    /// <summary>Detects and encodes the faces of a batch of photos and stores them.</summary>
    private void Scan(PendingItem[] batch)
    {
        var previews = new FacePreview?[batch.Length];
        Parallel.For(0, batch.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            try
            {
                previews[i] = FaceModel.Decode(batch[i].PreviewPath);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning($"Could not read the preview of media {batch[i].Id}: {ex.Message}");
            }
        });

        var found = new List<(int Item, DetectedFace Face)>();
        var aligned = new List<byte[]>();
        for (var i = 0; i < batch.Length; i++)
        {
            if (previews[i] is not { } preview)
                continue;
            foreach (var face in _model!.Detect(preview))
            {
                found.Add((i, face));
                aligned.Add(FaceModel.Align(preview, face.Keypoints));
            }

            previews[i] = null;
        }

        for (var start = 0; start < aligned.Count; start += FaceModel.RecognitionBatch)
        {
            var count = Math.Min(FaceModel.RecognitionBatch, aligned.Count - start);
            var vectors = _model!.Embed(aligned.GetRange(start, count));
            for (var k = 0; k < count; k++)
                found[start + k].Face.Embedding = vectors[k];
        }

        var added = new List<FaceEntry>();
        using (var connection = _library.Database.Open())
        {
            using var transaction = connection.BeginTransaction();
            var ids = batch.Select(b => b.Id).ToArray();
            if (ids.Length > 0)
                connection.Execute($"DELETE FROM faces WHERE media_id IN ({string.Join(',', ids)})", transaction: transaction);
            foreach (var (item, face) in found)
            {
                var vector = new Half[FaceModel.Dimensions];
                TensorPrimitives.ConvertToHalf(face.Embedding, vector);
                var good = face.Score >= MinScore && face.Size >= MinSize;
                var entry = new FaceEntry
                {
                    MediaId = batch[item].Id,
                    X = Round(face.X), Y = Round(face.Y), W = Round(face.W), H = Round(face.H),
                    Score = Round(face.Score), Size = MathF.Round(face.Size),
                    Vector = face.Embedding,
                    Group = good ? Unclustered : NoGroup,
                };
                entry.Id = connection.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, @X, @Y, @W, @H, @Score, @Size, @Embedding, @Group) RETURNING id",
                    new { entry.MediaId, entry.X, entry.Y, entry.W, entry.H, entry.Score, entry.Size, Embedding = MemoryMarshal.AsBytes(vector.AsSpan()).ToArray(), entry.Group },
                    transaction);
                if (good)
                    added.Add(entry);
            }

            var counts = new int[batch.Length];
            foreach (var (item, _) in found)
                counts[item]++;
            connection.Execute(
                "INSERT OR REPLACE INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @ThumbStamp, @ImageRev, @Count)",
                batch.Select((b, index) => new { b.Id, b.ThumbStamp, b.ImageRev, Count = counts[index] }), transaction);
            transaction.Commit();

            var mediaPaths = QueryPaths(connection, added.Select(f => f.MediaId).Distinct().ToList());
            FaceEntry[] grouped;
            lock (_gate)
            {
                foreach (var item in batch)
                    RemoveMedia(item.Id);
                foreach (var face in added)
                    AddFace(face);
                foreach (var (id, path) in mediaPaths)
                {
                    _paths[id] = path;
                    _mediaByPath[path] = id;
                }

                grouped = _faces.Values.Where(f => f.Group >= 0).ToArray();
            }

            JoinNearestGroups(connection, added, grouped);
        }

        if (added.Count > 0)
        {
            Reassign();
            FacesChanged?.Invoke();
        }
    }

    private List<(long Id, string Path)> QueryPaths(SqliteConnection connection, IReadOnlyList<long> mediaIds)
    {
        var result = new List<(long, string)>(mediaIds.Count);
        var positive = mediaIds.Where(id => id > 0).ToList();
        var negative = mediaIds.Where(id => id < 0).ToList();

        foreach (var chunk in positive.Chunk(500))
        {
            foreach (var row in connection.Query<MediaPathRow>($"SELECT id AS Id, rel_path AS RelPath FROM media WHERE id IN ({string.Join(',', chunk)})"))
                result.Add((row.Id, row.RelPath));
        }

        if (negative.Count > 0 && _syncedPhones is not null)
        {
            foreach (var (id, path) in _syncedPhones.GetFacePaths(negative))
                result.Add((id, path));
        }

        return result;
    }

    private static float Round(float value) => MathF.Round(value, 4);

    /// <summary>
    /// New faces join the group of their most similar grouped face, so new photos of known people
    /// show up at once; everything is grouped again after <see cref="RegroupAfter"/> new faces.
    /// </summary>
    private void JoinNearestGroups(Microsoft.Data.Sqlite.SqliteConnection connection, List<FaceEntry> added, FaceEntry[] grouped)
    {
        if (added.Count == 0)
            return;
        if (grouped.Length == 0)
        {
            lock (_gate)
                _newSinceGrouping += added.Count;
            return;
        }

        var groups = new long[added.Count];
        for (var i = 0; i < added.Count; i++)
        {
            // Unmatched faces stay "not grouped yet", so they count towards the next regrouping across restarts.
            var best = FaceClustering.Threshold;
            long group = Unclustered;
            var vector = added[i].Vector;
            for (var j = 0; j < grouped.Length; j++)
            {
                var similarity = TensorPrimitives.Dot(vector, grouped[j].Vector);
                if (similarity >= best)
                {
                    best = similarity;
                    group = grouped[j].Group;
                }
            }

            groups[i] = group;
        }

        using (var transaction = connection.BeginTransaction())
        {
            connection.Execute("UPDATE faces SET cluster = @Group WHERE id = @Id",
                added.Select((f, i) => new { Group = groups[i], f.Id }), transaction);
            transaction.Commit();
        }

        lock (_gate)
        {
            for (var i = 0; i < added.Count; i++)
                added[i].Group = groups[i];
            _newSinceGrouping += added.Count;
        }
    }

    private static float[] ToMatrix(IReadOnlyList<FaceEntry> faces)
    {
        var matrix = new float[faces.Count * FaceModel.Dimensions];
        for (var i = 0; i < faces.Count; i++)
            faces[i].Vector.CopyTo(matrix, i * FaceModel.Dimensions);
        return matrix;
    }

    /// <summary>Groups all good faces again (FaceClustering) and stores the groups; a minute or two.</summary>
    public void Regroup(CancellationToken cancellationToken)
    {
        lock (_regroupLock)
        {
            FaceEntry[] faces;
            lock (_gate)
                faces = _faces.Values.OrderBy(f => f.Id).ToArray();
            if (faces.Length == 0)
                return;

            _grouping = true;
            try
            {
                var watch = Stopwatch.StartNew();
                var labels = FaceClustering.Cluster(ToMatrix(faces), faces.Length, FaceModel.Dimensions, Math.Max(1, Environment.ProcessorCount / 2), cancellationToken,
                    () => BackgroundWork.Wait(() => Paused || _governor.AllowedParallelism(1) == 0, cancellationToken));
                using var connection = _library.Database.Open();
                using var transaction = connection.BeginTransaction();
                var groups = labels.Select(label => label >= 0 ? faces[label].Id : NoGroup).ToArray();
                connection.Execute("UPDATE faces SET cluster = @Group WHERE id = @Id", faces.Select((f, i) => new { Group = groups[i], f.Id }), transaction);
                transaction.Commit();
                lock (_gate)
                {
                    for (var i = 0; i < faces.Length; i++)
                        faces[i].Group = groups[i];
                    _newSinceGrouping = _faces.Values.Count(f => f.Group == Unclustered);
                }

                Log.ZLogInformation($"Grouped {faces.Length} faces into {groups.Where(g => g >= 0).Distinct().Count()} groups in {watch.Elapsed.TotalSeconds:F0}s");
            }
            finally
            {
                _grouping = false;
            }

            Reassign();
            FacesChanged?.Invoke();
        }
    }

    private sealed class Assignment
    {
        public static readonly Assignment Empty = new() { People = [], Groups = [], GroupsById = [] };

        public required IReadOnlyList<PeopleEntry> People { get; init; }
        public required IReadOnlyList<PeopleEntry> Groups { get; init; }
        public required Dictionary<long, PeopleEntry> GroupsById { get; init; }
    }

    private sealed class RemoteSeedFace
    {
        public required float[] Vector { get; init; }
        public required string ClusterKey { get; init; }
    }

    internal sealed record MeshFaceDbRow(
        string MediaKey,
        long Size,
        long Mtime,
        int FaceCount,
        string FacesJson,
        long UpdatedAtMs,
        int Deleted);

    /// <summary>
    /// Works out who is who: faces the family named belong to that person, the rest of a group
    /// follows the named faces in it (to the most similar person when it holds several), faces
    /// said not to be someone never go to them, and groups without a name stay unnamed.
    /// Also consults synced mesh_face_records for named faces whose files live on another PC
    /// (e.g., PC-A's PhotoRoot) so PC-B (phone-only) still classifies its local phone photos.
    /// </summary>
    private void Reassign()
    {
        var people = _store.Snapshot();
        var remoteFaceIndex = LoadSyncedFaceIndexForMissingRefs(people);
        lock (_gate)
        {
            var owner = new Dictionary<long, int>();
            var seeds = people.Select(_ => new List<FaceEntry>()).ToArray();
            var remoteSeeds = people.Select(_ => new List<RemoteSeedFace>()).ToArray();
            var rejected = people.Select(_ => new HashSet<long>()).ToArray();
            for (var p = 0; p < people.Count; p++)
            {
                foreach (var faceRef in people[p].Faces)
                {
                    if (Resolve(faceRef) is { } localFace)
                    {
                        owner[localFace.Id] = p;
                        seeds[p].Add(localFace);
                    }
                    else if (TryResolveRemoteSeed(faceRef, remoteFaceIndex) is { } remoteSeed)
                    {
                        remoteSeeds[p].Add(remoteSeed);
                    }
                }

                foreach (var face in people[p].NotFaces.Select(Resolve).OfType<FaceEntry>())
                    rejected[p].Add(face.Id);
            }

            foreach (var p in Enumerable.Range(0, people.Count))
            {
                foreach (var id in rejected[p])
                {
                    if (owner.TryGetValue(id, out var o) && o == p)
                        owner.Remove(id);
                }
            }

            // Map remote cluster keys owned by a named person so local synced faces sharing that cluster key follow them.
            var remoteClusterOwners = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            for (var p = 0; p < people.Count; p++)
            {
                foreach (var rs in remoteSeeds[p])
                {
                    if (string.IsNullOrEmpty(rs.ClusterKey))
                        continue;
                    if (!remoteClusterOwners.TryGetValue(rs.ClusterKey, out var set))
                        remoteClusterOwners[rs.ClusterKey] = set = [];
                    set.Add(p);
                }
            }

            var unnamed = new List<List<FaceEntry>>();
            foreach (var group in _faces.Values.Where(f => f.Group >= 0).GroupBy(f => f.Group))
            {
                var members = group.ToList();
                var namedSet = new HashSet<int>(members.Where(f => owner.ContainsKey(f.Id)).Select(f => owner[f.Id]));
                foreach (var f in members)
                {
                    if (_syncedClusterKeyByFaceId.TryGetValue(f.Id, out var cKey)
                        && remoteClusterOwners.TryGetValue(cKey, out var remoteOwners))
                    {
                        namedSet.UnionWith(remoteOwners);
                    }
                }

                var named = namedSet.ToList();
                if (named.Count == 0)
                {
                    unnamed.Add(members);
                    continue;
                }

                var samples = named.ToDictionary(p => p, p => SampleVectors(seeds[p], remoteSeeds[p]));
                foreach (var face in members)
                {
                    if (owner.ContainsKey(face.Id))
                        continue;
                    var candidates = named.Where(p => !rejected[p].Contains(face.Id)).ToList();
                    if (candidates.Count == 0)
                        continue;
                    if (candidates.Count == 1)
                    {
                        owner[face.Id] = candidates[0];
                        continue;
                    }

                    var best = candidates[0];
                    var bestSimilarity = float.MinValue;
                    foreach (var p in candidates)
                    {
                        foreach (var seedVec in samples[p])
                        {
                            if (seedVec.Length != face.Vector.Length)
                                continue;
                            var similarity = TensorPrimitives.Dot(face.Vector, seedVec);
                            if (similarity > bestSimilarity)
                            {
                                bestSimilarity = similarity;
                                best = p;
                            }
                        }
                    }

                    owner[face.Id] = best;
                }
            }

            // Also match any remaining unassigned local faces (e.g. single synced phone photo on a rootless PC)
            // against remote seeds by cluster key or ArcFace embedding similarity >= FaceClustering.Threshold.
            var hasRemoteSeeds = remoteSeeds.Any(s => s.Count > 0);
            if (hasRemoteSeeds)
            {
                var allRemoteSamples = new Dictionary<int, List<float[]>>();
                for (var p = 0; p < people.Count; p++)
                {
                    if (remoteSeeds[p].Count > 0)
                        allRemoteSamples[p] = SampleVectors(seeds[p], remoteSeeds[p]);
                }

                foreach (var face in _faces.Values)
                {
                    if (owner.ContainsKey(face.Id))
                        continue;

                    if (_syncedClusterKeyByFaceId.TryGetValue(face.Id, out var cKey)
                        && remoteClusterOwners.TryGetValue(cKey, out var cOwners))
                    {
                        var valid = cOwners.Where(p => !rejected[p].Contains(face.Id)).ToList();
                        if (valid.Count == 1)
                        {
                            owner[face.Id] = valid[0];
                            continue;
                        }
                    }

                    var bestPerson = -1;
                    var bestSim = FaceClustering.Threshold;
                    foreach (var (p, vectors) in allRemoteSamples)
                    {
                        if (rejected[p].Contains(face.Id))
                            continue;
                        foreach (var seedVec in vectors)
                        {
                            if (seedVec.Length != face.Vector.Length)
                                continue;
                            var sim = TensorPrimitives.Dot(face.Vector, seedVec);
                            if (sim >= bestSim)
                            {
                                bestSim = sim;
                                bestPerson = p;
                            }
                        }
                    }

                    if (bestPerson >= 0)
                        owner[face.Id] = bestPerson;
                }

                unnamed = unnamed
                    .Select(members => members.Where(f => !owner.ContainsKey(f.Id)).ToList())
                    .Where(members => members.Count > 0)
                    .ToList();
            }

            var byPerson = owner.GroupBy(o => o.Value).ToDictionary(g => g.Key, g => g.Select(o => _faces[o.Key]).ToList());
            var entries = people.Select((person, p) => ToEntry(person.Id, person.Name, byPerson.GetValueOrDefault(p) ?? []))
                .OrderByDescending(e => e.MediaIds.Count).ToList();
            var groups = unnamed.Select(members => ToEntry(members.Min(f => f.Id).ToString(), "", members)).ToList();
            _assignment = new Assignment
            {
                People = entries,
                Groups = groups.Where(g => g.FaceIds.Count >= MinGroupFaces).OrderByDescending(g => g.MediaIds.Count).ThenBy(g => long.Parse(g.Id)).ToList(),
                GroupsById = groups.ToDictionary(g => long.Parse(g.Id)),
            };
        }
    }

    private Dictionary<string, List<MeshFaceBoxDto>> LoadSyncedFaceIndexForMissingRefs(IReadOnlyList<PersonRecord> people)
    {
        var result = new Dictionary<string, List<MeshFaceBoxDto>>(StringComparer.OrdinalIgnoreCase);
        if (people.Count == 0)
            return result;

        var neededPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var person in people)
            {
                foreach (var faceRef in person.Faces)
                {
                    if (!_mediaByPath.ContainsKey(faceRef.Path))
                        neededPaths.Add(faceRef.Path);
                }
            }
        }

        if (neededPaths.Count == 0)
            return result;

        try
        {
            using var connection = _library.Database.Open();
            foreach (var chunk in neededPaths.Chunk(200))
            {
                using var cmd = connection.CreateCommand();
                var placeholders = new string[chunk.Length];
                for (var i = 0; i < chunk.Length; i++)
                {
                    var name = $"@k{i}";
                    placeholders[i] = name;
                    cmd.Parameters.AddWithValue(name, chunk[i]);
                }
                cmd.CommandText = $"SELECT media_key, faces_json FROM mesh_face_records WHERE deleted = 0 AND media_key IN ({string.Join(',', placeholders)})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var mediaKey = reader.GetString(0);
                    var facesJson = reader.GetString(1);
                    var boxes = DeserializeFaceBoxes(facesJson);
                    if (boxes.Count > 0)
                        result[mediaKey] = boxes;
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not read synced mesh_face_records for remote face seed resolution");
        }

        return result;
    }

    private static RemoteSeedFace? TryResolveRemoteSeed(FaceRef faceRef, Dictionary<string, List<MeshFaceBoxDto>> remoteIndex)
    {
        if (!remoteIndex.TryGetValue(faceRef.Path, out var boxes) || boxes.Count == 0)
            return null;
        var best = boxes
            .Select(b => (Box: b, Overlap: faceRef.Iou(b.X, b.Y, b.W, b.H)))
            .Where(x => x.Overlap >= 0.5f)
            .MaxBy(x => x.Overlap)
            .Box;
        if (best is null || string.IsNullOrEmpty(best.EmbeddingBase64))
            return null;
        var vec = DecodeHalfVector(best.EmbeddingBase64);
        if (vec.Length == 0)
            return null;
        return new RemoteSeedFace { Vector = vec, ClusterKey = best.ClusterKey ?? "" };
    }

    private static List<float[]> SampleVectors(List<FaceEntry> local, List<RemoteSeedFace> remote)
    {
        var vectors = new List<float[]>(Math.Min(SeedSample, local.Count + remote.Count));
        foreach (var f in Sample(local))
            vectors.Add(f.Vector);
        var remaining = SeedSample - vectors.Count;
        if (remaining > 0)
        {
            foreach (var r in remote.Take(remaining))
                vectors.Add(r.Vector);
        }
        return vectors;
    }

    /// <summary>
    /// Exports all known face detection records (both local media and previously synced records for
    /// files on other PCs) keyed by cross-machine canonical media keys.
    /// </summary>
    public List<MeshMediaFaceRecord> ExportSyncedFaceRecords(string selfServerId)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var connection = _library.Database.Open();

        // 1. Read existing persisted mesh_face_records (preserves records for files this PC does not store).
        var byKey = connection.Query<MeshFaceDbRow>(
                "SELECT media_key AS MediaKey, size AS Size, mtime AS Mtime, face_count AS FaceCount, faces_json AS FacesJson, updated_at_ms AS UpdatedAtMs, deleted AS Deleted FROM mesh_face_records")
            .ToDictionary(r => r.MediaKey, StringComparer.OrdinalIgnoreCase);

        // 2. Gather local scanned media (main library + active synced phone directories).
        var localMedia = new Dictionary<long, (string MediaKey, long Size, long Mtime)>();
        foreach (var row in connection.Query<LocalMediaKeyRow>(
                     "SELECT id AS Id, rel_path AS RelPath, size AS Size, mtime AS Mtime FROM media WHERE width > 0"))
        {
            localMedia[row.Id] = (row.RelPath, row.Size, row.Mtime);
        }
        if (_syncedPhones is not null)
        {
            foreach (var info in _syncedPhones.GetAllMediaKeyInfos())
                localMedia[info.PublicId] = (info.MediaKey, info.Size, info.Mtime);
        }

        var scans = connection.Query<FaceScanCountRow>("SELECT media_id AS MediaId, face_count AS FaceCount FROM face_scans").AsList();
        var facesByMedia = connection.Query<FaceRow>(
                "SELECT id AS Id, media_id AS MediaId, x AS X, y AS Y, w AS W, h AS H, score AS Score, size AS Size, embedding AS Embedding, cluster AS Cluster FROM faces ORDER BY id")
            .GroupBy(f => f.MediaId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Map local cluster IDs to stable cluster keys (preferring synced cluster keys or person IDs).
        var clusterKeys = new Dictionary<long, string>();
        var currentPeople = _assignment.People;
        foreach (var person in currentPeople)
        {
            lock (_gate)
            {
                foreach (var fid in person.FaceIds)
                {
                    if (_faces.TryGetValue(fid, out var fe) && fe.Group >= 0)
                        clusterKeys.TryAdd(fe.Group, $"person:{person.Id}");
                }
            }
        }
        lock (_gate)
        {
            foreach (var (fid, ck) in _syncedClusterKeyByFaceId)
            {
                if (!string.IsNullOrEmpty(ck) && _faces.TryGetValue(fid, out var fe) && fe.Group >= 0)
                    clusterKeys.TryAdd(fe.Group, ck);
            }
        }

        var toUpsert = new List<MeshFaceDbRow>();
        foreach (var (mediaId, faceCount) in scans)
        {
            if (!localMedia.TryGetValue(mediaId, out var meta))
                continue;
            var faceRows = facesByMedia.GetValueOrDefault(mediaId) ?? [];
            var boxes = new List<MeshFaceBoxDto>(faceRows.Count);
            foreach (var fr in faceRows)
            {
                string ck = "";
                if (fr.Cluster >= 0)
                {
                    if (!clusterKeys.TryGetValue(fr.Cluster, out ck!))
                    {
                        ck = $"cluster:{selfServerId}:{fr.Cluster}";
                        clusterKeys[fr.Cluster] = ck;
                    }
                }
                boxes.Add(new MeshFaceBoxDto(
                    X: (float)fr.X,
                    Y: (float)fr.Y,
                    W: (float)fr.W,
                    H: (float)fr.H,
                    Score: (float)fr.Score,
                    Size: (float)fr.Size,
                    EmbeddingBase64: Convert.ToBase64String(fr.Embedding),
                    ClusterKey: ck));
            }

            var json = SerializeFaceBoxes(boxes);
            if (byKey.TryGetValue(meta.MediaKey, out var existing)
                && existing.Deleted == 0
                && existing.Size == meta.Size
                && existing.Mtime == meta.Mtime
                && existing.FaceCount == faceCount
                && string.Equals(existing.FacesJson, json, StringComparison.Ordinal))
            {
                continue;
            }

            var updatedTs = Math.Max(nowMs, (byKey.TryGetValue(meta.MediaKey, out var prev) ? prev.UpdatedAtMs : 0L) + 1);
            var row = new MeshFaceDbRow(meta.MediaKey, meta.Size, meta.Mtime, faceCount, json, updatedTs, 0);
            byKey[meta.MediaKey] = row;
            toUpsert.Add(row);
        }

        if (toUpsert.Count > 0)
        {
            using var tx = connection.BeginTransaction();
            connection.Execute("""
                INSERT OR REPLACE INTO mesh_face_records(media_key, size, mtime, face_count, faces_json, updated_at_ms, deleted)
                VALUES (@MediaKey, @Size, @Mtime, @FaceCount, @FacesJson, @UpdatedAtMs, @Deleted)
                """, toUpsert, tx);
            tx.Commit();
        }

        return byKey.Values
            .OrderBy(r => r.MediaKey, StringComparer.OrdinalIgnoreCase)
            .Select(r => new MeshMediaFaceRecord(
                r.MediaKey,
                r.Size,
                r.Mtime,
                r.FaceCount,
                DeserializeFaceBoxes(r.FacesJson),
                r.Deleted != 0,
                r.UpdatedAtMs))
            .ToList();
    }

    /// <summary>
    /// Merges incoming cross-desktop face records using LWW by MediaKey without ever erasing
    /// records for files absent on this PC, then materializes matching local media immediately.
    /// </summary>
    public int MergeSyncedFaceRecords(IReadOnlyList<MeshMediaFaceRecord>? incoming)
    {
        if (incoming is null || incoming.Count == 0)
            return 0;

        var changed = 0;
        using (var connection = _library.Database.Open())
        {
            var existing = connection.Query<MeshFaceStampRow>(
                    "SELECT media_key AS MediaKey, updated_at_ms AS UpdatedAtMs, deleted AS Deleted FROM mesh_face_records")
                .ToDictionary(r => r.MediaKey, StringComparer.OrdinalIgnoreCase);

            var toWrite = new List<MeshFaceDbRow>();
            foreach (var rec in incoming)
            {
                if (string.IsNullOrWhiteSpace(rec.MediaKey))
                    continue;
                if (existing.TryGetValue(rec.MediaKey, out var cur) && rec.UpdatedAtMs <= cur.UpdatedAtMs)
                    continue;

                var json = SerializeFaceBoxes(rec.Faces ?? []);
                toWrite.Add(new MeshFaceDbRow(
                    rec.MediaKey,
                    rec.Size,
                    rec.Mtime,
                    rec.FaceCount,
                    json,
                    rec.UpdatedAtMs > 0 ? rec.UpdatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    rec.Deleted ? 1 : 0));
                changed++;
            }

            if (toWrite.Count > 0)
            {
                using var tx = connection.BeginTransaction();
                connection.Execute("""
                    INSERT OR REPLACE INTO mesh_face_records(media_key, size, mtime, face_count, faces_json, updated_at_ms, deleted)
                    VALUES (@MediaKey, @Size, @Mtime, @FaceCount, @FacesJson, @UpdatedAtMs, @Deleted)
                    """, toWrite, tx);
                tx.Commit();
            }
        }

        if (changed > 0)
            ApplySyncedFaceRecords();

        return changed;
    }

    /// <summary>
    /// Materializes any synced <c>mesh_face_records</c> matching currently indexed local media
    /// (main library or synced phone directories) into local <c>faces</c> and <c>face_scans</c>.
    /// </summary>
    public int ApplySyncedFaceRecords()
    {
        lock (_syncApplyLock)
        {
            using var connection = _library.Database.Open();
            var records = connection.Query<MeshFaceDbRow>(
                    "SELECT media_key AS MediaKey, size AS Size, mtime AS Mtime, face_count AS FaceCount, faces_json AS FacesJson, updated_at_ms AS UpdatedAtMs, deleted AS Deleted FROM mesh_face_records WHERE deleted = 0")
                .AsList();
            if (records.Count == 0)
                return 0;

            var byKey = records.ToDictionary(r => r.MediaKey, StringComparer.OrdinalIgnoreCase);
            var localCandidates = new List<(long MediaId, string MediaKey, string? LegacyKey, long Mtime, int ImageRev)>();

            foreach (var row in connection.Query<LocalMediaRevRow>(
                         "SELECT id AS Id, rel_path AS RelPath, mtime AS Mtime, image_rev AS ImageRev FROM media WHERE width > 0"))
            {
                localCandidates.Add((row.Id, row.RelPath, null, row.Mtime, row.ImageRev));
            }
            if (_syncedPhones is not null)
            {
                foreach (var info in _syncedPhones.GetAllMediaKeyInfos())
                    localCandidates.Add((info.PublicId, info.MediaKey, info.LegacyFacePath, info.Mtime, info.ImageRev));
            }

            if (localCandidates.Count == 0)
                return 0;

            var existingScans = connection.Query<FaceScanStampRow>(
                    "SELECT media_id AS MediaId, thumb_stamp AS ThumbStamp, image_rev AS ImageRev FROM face_scans")
                .ToDictionary(r => r.MediaId);

            var clusterIdByKey = new Dictionary<string, long>(StringComparer.Ordinal);
            var applied = 0;
            var newClusterKeyAssignments = new List<(long FaceId, string ClusterKey)>();

            using (var tx = connection.BeginTransaction())
            {
                foreach (var item in localCandidates)
                {
                    if (!byKey.TryGetValue(item.MediaKey, out var rec)
                        && (item.LegacyKey is null || !byKey.TryGetValue(item.LegacyKey, out rec)))
                    {
                        continue;
                    }

                    // Do not overwrite an already-scanned local item with matching mtime/rev.
                    if (existingScans.TryGetValue(item.MediaId, out var scan)
                        && scan.ThumbStamp == item.Mtime
                        && scan.ImageRev == item.ImageRev)
                    {
                        // Still hydrate synced cluster key mapping in memory if needed.
                        var boxesExisting = DeserializeFaceBoxes(rec.FacesJson);
                        if (boxesExisting.Count > 0)
                        {
                            var localRows = connection.Query<LocalFaceBoxRow>(
                                "SELECT id AS Id, x AS X, y AS Y, w AS W, h AS H FROM faces WHERE media_id = @MediaId",
                                new { item.MediaId }, tx).AsList();
                            foreach (var b in boxesExisting)
                            {
                                if (string.IsNullOrEmpty(b.ClusterKey)) continue;
                                var fRef = new FaceRef(item.MediaKey, b.X, b.Y, b.W, b.H);
                                var match = localRows
                                    .Select(l => (l.Id, Overlap: fRef.Iou((float)l.X, (float)l.Y, (float)l.W, (float)l.H)))
                                    .Where(x => x.Overlap >= 0.5f)
                                    .MaxBy(x => x.Overlap);
                                if (match.Overlap >= 0.5f)
                                    newClusterKeyAssignments.Add((match.Id, b.ClusterKey));
                            }
                        }
                        continue;
                    }

                    var boxes = DeserializeFaceBoxes(rec.FacesJson);
                    connection.Execute("DELETE FROM faces WHERE media_id = @MediaId", new { item.MediaId }, tx);
                    foreach (var box in boxes)
                    {
                        var embedding = string.IsNullOrEmpty(box.EmbeddingBase64)
                            ? Array.Empty<byte>()
                            : DecodeBase64Safe(box.EmbeddingBase64);
                        var good = box.Score >= MinScore && box.Size >= MinSize && embedding.Length > 0;
                        long cluster = good ? Unclustered : NoGroup;
                        if (good && !string.IsNullOrEmpty(box.ClusterKey) && clusterIdByKey.TryGetValue(box.ClusterKey, out var assignedCluster))
                            cluster = assignedCluster;

                        var faceId = connection.ExecuteScalar<long>(
                            "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, @X, @Y, @W, @H, @Score, @Size, @Embedding, @Cluster) RETURNING id",
                            new
                            {
                                item.MediaId,
                                box.X,
                                box.Y,
                                box.W,
                                box.H,
                                box.Score,
                                box.Size,
                                Embedding = embedding,
                                Cluster = cluster,
                            },
                            tx);

                        if (good && !string.IsNullOrEmpty(box.ClusterKey))
                        {
                            if (!clusterIdByKey.TryGetValue(box.ClusterKey, out assignedCluster))
                            {
                                assignedCluster = faceId;
                                clusterIdByKey[box.ClusterKey] = assignedCluster;
                                connection.Execute("UPDATE faces SET cluster = @Cluster WHERE id = @Id",
                                    new { Cluster = assignedCluster, Id = faceId }, tx);
                            }
                            newClusterKeyAssignments.Add((faceId, box.ClusterKey));
                        }
                    }

                    connection.Execute(
                        "INSERT OR REPLACE INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@MediaId, @Stamp, @Rev, @Count)",
                        new { item.MediaId, Stamp = item.Mtime, Rev = item.ImageRev, Count = rec.FaceCount },
                        tx);
                    applied++;
                }

                tx.Commit();
            }

            if (newClusterKeyAssignments.Count > 0)
            {
                lock (_gate)
                {
                    foreach (var (faceId, clusterKey) in newClusterKeyAssignments)
                        _syncedClusterKeyByFaceId[faceId] = clusterKey;
                }
            }

            if (applied > 0)
            {
                Load();
            }
            else if (newClusterKeyAssignments.Count > 0)
            {
                Reassign();
            }

            return applied;
        }
    }

    private static string SerializeFaceBoxes(IReadOnlyList<MeshFaceBoxDto> boxes) =>
        JsonSerializer.Serialize(boxes is List<MeshFaceBoxDto> list ? list : boxes.ToList(), CoreJsonContext.Default.ListMeshFaceBoxDto);

    private static List<MeshFaceBoxDto> DeserializeFaceBoxes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.ListMeshFaceBoxDto) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static byte[] DecodeBase64Safe(string base64)
    {
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return []; }
    }

    private static float[] DecodeHalfVector(string base64)
    {
        var bytes = DecodeBase64Safe(base64);
        if (bytes.Length == 0 || bytes.Length % 2 != 0)
            return [];
        return ToSingle(MemoryMarshal.Cast<byte, Half>(bytes));
    }

    private static List<FaceEntry> Sample(List<FaceEntry> faces) =>
        faces.Count <= SeedSample ? faces : faces.OrderByDescending(f => f.Quality).Take(SeedSample).ToList();

    private static PeopleEntry ToEntry(string id, string name, List<FaceEntry> faces)
    {
        var cover = faces.MaxBy(f => f.Quality);
        return new PeopleEntry
        {
            Id = id,
            Name = name,
            FaceIds = faces.Select(f => f.Id).ToHashSet(),
            MediaIds = faces.Select(f => f.MediaId).ToHashSet(),
            CoverFaceId = cover?.Id ?? 0,
            CoverMediaId = cover?.MediaId ?? 0,
        };
    }

    /// <summary>The good face at a recorded place: same photo, boxes overlapping by half or more.</summary>
    private FaceEntry? Resolve(FaceRef face)
    {
        if (!_mediaByPath.TryGetValue(face.Path, out var mediaId) || !_byMedia.TryGetValue(mediaId, out var faces))
            return null;
        return faces.Select(f => (Face: f, Overlap: face.Iou(f.X, f.Y, f.W, f.H))).Where(f => f.Overlap >= 0.5f).MaxBy(f => f.Overlap).Face;
    }

    private FaceRef? TryToRef(FaceEntry face) =>
        _paths.TryGetValue(face.MediaId, out var path) ? new(path, face.X, face.Y, face.W, face.H) : null;

    private static bool SameFace(FaceRef a, FaceRef b) =>
        string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) && a.Iou(b.X, b.Y, b.W, b.H) >= 0.5f;

    /// <summary>Names an unnamed group; a name that already exists adds the group to that person. Null when the group is gone.</summary>
    public PeopleEntry? NameGroup(long groupId, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || FindGroup(groupId) is not { } group)
            return null;
        List<FaceRef> faces;
        lock (_gate)
            faces = group.FaceIds.Where(_faces.ContainsKey).Select(id => TryToRef(_faces[id])).OfType<FaceRef>().ToList();
        var id = _store.Update(people =>
        {
            var person = people.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (person is null)
            {
                person = new PersonRecord { Id = Guid.NewGuid().ToString("N")[..12], Name = name };
                people.Add(person);
            }

            person.NotFaces.RemoveAll(n => faces.Any(f => SameFace(f, n)));
            person.Faces.AddRange(faces.Where(f => !person.Faces.Any(e => SameFace(e, f))));
            return person.Id;
        });
        return FindPerson(id);
    }

    /// <summary>Renames a person; the name of another person merges the two. Null when there is no such person.</summary>
    public PeopleEntry? Rename(string id, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return null;
        var result = _store.Update(people =>
        {
            var person = people.FirstOrDefault(p => p.Id == id);
            if (person is null)
                return null;
            var other = people.FirstOrDefault(p => p != person && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (other is null)
            {
                person.Name = name;
                return person.Id;
            }

            other.NotFaces.RemoveAll(n => person.Faces.Any(f => SameFace(f, n)));
            other.Faces.AddRange(person.Faces.Where(f => !other.Faces.Any(e => SameFace(e, f))));
            other.NotFaces.AddRange(person.NotFaces.Where(n => !other.Faces.Any(e => SameFace(e, n)) && !other.NotFaces.Any(e => SameFace(e, n))));
            people.Remove(person);
            return other.Id;
        });
        return result is null ? null : FindPerson(result);
    }

    /// <summary>The person's faces in these photos are not them. Null when there is no such person.</summary>
    public PeopleEntry? Remove(string id, IReadOnlyCollection<long> mediaIds)
    {
        if (FindPerson(id) is not { } entry)
            return null;
        List<FaceRef> faces;
        lock (_gate)
        {
            faces = mediaIds.SelectMany(m => _byMedia.GetValueOrDefault(m) ?? []).Where(f => entry.FaceIds.Contains(f.Id)).Select(TryToRef).OfType<FaceRef>().ToList();
        }

        _store.Update(people =>
        {
            if (people.FirstOrDefault(p => p.Id == id) is not { } person)
                return 0;
            person.Faces.RemoveAll(f => faces.Any(n => SameFace(f, n)));
            person.NotFaces.AddRange(faces.Where(f => !person.NotFaces.Any(e => SameFace(e, f))));
            return 0;
        });
        return FindPerson(id);
    }

    /// <summary>Forgets a person's name; their faces go back to unnamed groups.</summary>
    public bool Forget(string id) => _store.Update(people => people.RemoveAll(p => p.Id == id) > 0);

    /// <summary>
    /// People a search finds: names containing the query or one of its words. Words that are a
    /// whole name are taken out of the query and limit the rest to that person's photos.
    /// </summary>
    public (IReadOnlyList<PeopleEntry> Matches, string Remaining, IReadOnlySet<long>? Within) MatchQuery(string query)
    {
        var people = _assignment.People;
        if (people.Count == 0)
            return ([], query, null);
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var whole = query.Trim();
        var matches = people.Where(p => p.Name.Contains(whole, StringComparison.OrdinalIgnoreCase)
                                        || terms.Any(t => string.Equals(t, p.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        HashSet<long>? within = null;
        var rest = new List<string>();
        foreach (var term in terms)
        {
            if (people.FirstOrDefault(p => string.Equals(p.Name, term, StringComparison.OrdinalIgnoreCase)) is { } person)
            {
                if (within is null)
                    within = [.. person.MediaIds];
                else
                    within.IntersectWith(person.MediaIds);
            }
            else
                rest.Add(term);
        }

        return (matches, string.Join(' ', rest), within);
    }

    /// <summary>Where a face is (any face, also those too small to group), for cropping it out of the preview.</summary>
    public (long MediaId, float X, float Y, float W, float H)? FindFace(long faceId)
    {
        using var connection = _library.Database.Open();
        return connection.QuerySingleOrDefault<FaceBox>(
            "SELECT media_id AS MediaId, x AS X, y AS Y, w AS W, h AS H FROM faces WHERE id = @faceId", new { faceId }) is { } f
            ? (f.MediaId, (float)f.X, (float)f.Y, (float)f.W, (float)f.H)
            : null;
    }

    internal sealed record FaceBox(long MediaId, double X, double Y, double W, double H);

    /// <summary>
    /// Moves existing face detections, embeddings, cluster assignments, scan stamps and People.json face refs
    /// from synced phone negative IDs to their new main library IDs &amp; relative paths without re-scanning.
    /// </summary>
    public int MigrateMedia(IReadOnlyList<AiMediaMigration> migrations)
    {
        if (migrations.Count == 0)
            return 0;

        int migrated;
        using (var connection = _library.Database.Open())
            migrated = MigrateMediaInDatabaseCore(connection, migrations);

        var pathRenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var memoryChanged = false;
        lock (_gate)
        {
            foreach (var m in migrations)
            {
                if (!string.IsNullOrEmpty(m.OldFacePath))
                    pathRenames[m.OldFacePath] = m.NewRelPath;

                if (_byMedia.Remove(m.OldMediaId, out var faces))
                {
                    foreach (var face in faces)
                        face.MediaId = m.NewMediaId;
                    if (_byMedia.TryGetValue(m.NewMediaId, out var existing))
                        existing.AddRange(faces);
                    else
                        _byMedia[m.NewMediaId] = faces;
                    memoryChanged = true;
                }

                if (_paths.Remove(m.OldMediaId, out var oldPath))
                {
                    _mediaByPath.Remove(oldPath);
                    _paths[m.NewMediaId] = m.NewRelPath;
                    _mediaByPath[m.NewRelPath] = m.NewMediaId;
                    memoryChanged = true;
                }
                else if (_byMedia.ContainsKey(m.NewMediaId))
                {
                    _paths[m.NewMediaId] = m.NewRelPath;
                    _mediaByPath[m.NewRelPath] = m.NewMediaId;
                    memoryChanged = true;
                }
            }
        }

        var storeChanged = _store.RenamePaths(pathRenames);
        if (memoryChanged && !storeChanged)
            Reassign();

        return migrated;
    }

    internal static int MigrateMediaInDatabase(SqliteConnection connection, PeopleStore? store, IReadOnlyList<AiMediaMigration> migrations)
    {
        var count = MigrateMediaInDatabaseCore(connection, migrations);
        if (store is not null && migrations.Count > 0)
        {
            var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in migrations)
            {
                if (!string.IsNullOrEmpty(m.OldFacePath))
                    renames[m.OldFacePath] = m.NewRelPath;
            }
            store.RenamePaths(renames);
        }
        return count;
    }

    private static int MigrateMediaInDatabaseCore(SqliteConnection connection, IReadOnlyList<AiMediaMigration> migrations)
    {
        var migrated = 0;
        using var transaction = connection.BeginTransaction();
        foreach (var m in migrations)
        {
            var faceCount = connection.QuerySingleOrDefault<int?>(
                "SELECT face_count FROM face_scans WHERE media_id = @OldMediaId",
                new { m.OldMediaId }, transaction);
            var updatedFaces = connection.Execute(
                "UPDATE faces SET media_id = @NewMediaId WHERE media_id = @OldMediaId",
                new { m.NewMediaId, m.OldMediaId }, transaction);

            if (faceCount is not null)
            {
                connection.Execute(
                    "INSERT OR REPLACE INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@NewMediaId, @NewThumbStamp, @NewImageRev, @FaceCount)",
                    new { m.NewMediaId, m.NewThumbStamp, m.NewImageRev, FaceCount = faceCount.Value }, transaction);
                connection.Execute(
                    "DELETE FROM face_scans WHERE media_id = @OldMediaId",
                    new { m.OldMediaId }, transaction);
                migrated++;
            }
            else if (updatedFaces > 0)
            {
                connection.Execute(
                    "INSERT OR REPLACE INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@NewMediaId, @NewThumbStamp, @NewImageRev, @FaceCount)",
                    new { m.NewMediaId, m.NewThumbStamp, m.NewImageRev, FaceCount = updatedFaces }, transaction);
                migrated++;
            }
        }

        transaction.Commit();
        return migrated;
    }

    internal void Forget(IReadOnlyCollection<long> mediaIds)
    {
        if (mediaIds.Count == 0)
            return;

        lock (_gate)
        {
            foreach (var id in mediaIds)
                RemoveMedia(id);
        }

        using (var connection = _library.Database.Open())
            ForgetInDatabase(connection, mediaIds);

        Reassign();
    }

    internal static void ForgetInDatabase(SqliteConnection connection, IReadOnlyCollection<long> mediaIds)
    {
        if (mediaIds.Count == 0)
            return;

        using var transaction = connection.BeginTransaction();
        foreach (var chunk in mediaIds.Chunk(500))
            connection.Execute($"DELETE FROM faces WHERE media_id IN ({string.Join(',', chunk)}); DELETE FROM face_scans WHERE media_id IN ({string.Join(',', chunk)});", transaction: transaction);
        transaction.Commit();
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
        _library.Changed -= OnMediaInventoryChanged;
        _library.MediaRemoved -= Forget;
        if (_syncedPhones is not null)
        {
            _syncedPhones.Changed -= OnMediaInventoryChanged;
            _syncedPhones.ImagesRendered -= Wake;
            _syncedPhones.MediaRemoved -= Forget;
            _syncedPhones.MediaRenamed -= OnPathsRenamed;
        }
        _store.Changed -= Reassign;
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
