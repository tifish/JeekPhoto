using System.Collections.Concurrent;
using System.Security.Cryptography;
using Dapper;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Content;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Security;
using JeekTools;
using JeekTools.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Sync;

/// <summary>Rendered synced phone media item eligible for AI recognition (CLIP &amp; faces).</summary>
public sealed record SyncedAiMedia(
    long PublicId,
    long ThumbStamp,
    int ImageRev,
    bool Hdr,
    string TakenAt,
    string FacePath,
    string ThumbPath,
    string PreviewPath);

/// <summary>Cross-machine canonical identity and version metadata of one indexed synced phone item.</summary>
public sealed record SyncedMediaKeyInfo(
    long PublicId,
    string MediaKey,
    string LegacyFacePath,
    long Size,
    long Mtime,
    long ThumbStamp,
    int ImageRev);

#if DEBUG
public sealed record SyncedPhoneTestDevice(
    string DeviceId,
    string DeviceName,
    string? PhotosDirectory = null,
    string? ScreenshotsDirectory = null,
    bool SyncActive = false,
    string StatusText = "");
#endif

/// <summary>
/// Indexes and serves phone photos and screenshots synced to this PC (whether their directories
/// live outside or inside the main photo library), using its own SQLite index and on-demand
/// image cache under the cache directory. Exposed media IDs are negative (-rowId) so they never
/// collide with main library IDs across grids, caches, viewer and HTTPS media routes.
/// </summary>
public sealed class SyncedPhoneLibrary : IDisposable
{
    private const int SchemaVersion = 2;
    private const int BatchCommitSize = 200;
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(SyncedPhoneLibrary));
    private static readonly TimeSpan WatcherDebounce = TimeSpan.FromMilliseconds(300);

    private readonly Func<ServerSettings> _getSettings;
    private readonly Func<IReadOnlyList<PairedDevice>> _getDevices;
    private readonly PhotoSyncService _sync;
    private readonly Func<PhotoLibrary?> _getLibrary;
    private readonly MediaInspector _inspector;
    private readonly ImageRenderer _renderer;
    private readonly Action<string> _recycleBin;
    private readonly Func<IWorkloadGovernor> _getGovernor;
    private readonly PeopleStore? _peopleStore;
    private readonly string _cacheRoot;
    private readonly string _imagesRoot;
    private readonly string _originalsRoot;
    private readonly string _connectionString;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _renderGate = new(4, 4);
    private readonly SemaphoreSlim _renderWake = new(0, 1);
    private readonly Dictionary<long, Task<bool>> _inFlight = new();
    private readonly ConcurrentDictionary<string, Task<bool>> _indexingDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reconciledDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Task, byte> _backgroundTasks = new();
    private readonly object _lifecycleGate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _renderBackground = Task.CompletedTask;
    private int _renderStarted;
    private int _activeOperations;
    private TaskCompletionSource? _activeOperationsDrained;
    private volatile bool _disposed;

    private readonly Action<SyncDirectoryChange> _directoryChangedHandler;
    private readonly Action _statusChangedHandler;

#if DEBUG
    private readonly object _testOverrideGate = new();
    private IReadOnlyList<SyncedPhoneTestDevice>? _testDevicesOverride;
#endif

    public SyncedPhoneLibrary(
        string cacheDirectory,
        Func<ServerSettings> getSettings,
        Func<IReadOnlyList<PairedDevice>> getDevices,
        PhotoSyncService sync,
        Func<PhotoLibrary?> getLibrary,
        MediaInspector inspector,
        ImageRenderer renderer,
        Action<string>? sendToRecycleBin = null,
        Func<IWorkloadGovernor>? getGovernor = null,
        PeopleStore? peopleStore = null)
    {
        _getSettings = getSettings;
        _getDevices = getDevices;
        _sync = sync;
        _getLibrary = getLibrary;
        _inspector = inspector;
        _renderer = renderer;
        _recycleBin = sendToRecycleBin ?? RecycleBin.Send;
        _getGovernor = getGovernor ?? (static () => new FixedGovernor());
        _peopleStore = peopleStore;

        _cacheRoot = Path.Combine(Path.GetFullPath(cacheDirectory), "PhoneSync");
        _imagesRoot = Path.Combine(_cacheRoot, "Images");
        _originalsRoot = Path.Combine(_cacheRoot, "Originals");
        Directory.CreateDirectory(_cacheRoot);

        var dbPath = Path.Combine(_cacheRoot, "Index.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
        }.ToString();
        InitializeDatabase();

        _directoryChangedHandler = OnSyncDirectoryChanged;
        _statusChangedHandler = OnSyncStatusChanged;
        _sync.DirectoryChanged += _directoryChangedHandler;
        _sync.StatusChanged += _statusChangedHandler;
    }

    /// <summary>Raised when synced phone sources, counts, status, or indexed items change.</summary>
    public event Action? Changed;

    /// <summary>Raised when background or on-demand thumbnails/previews for synced phone items finish rendering.</summary>
    public event Action? ImagesRendered;

    /// <summary>Raised when synced phone items are deleted (never raised when moved into the main library with AI migration).</summary>
    public event Action<IReadOnlyCollection<long>>? MediaRemoved;

    /// <summary>Raised when synced phone items are renamed in place (publicId -&gt; new face path key).</summary>
    public event Action<IReadOnlyDictionary<long, string>>? MediaRenamed;

    /// <summary>Paused together with main library background generation (on-demand requests are still served).</summary>
    public bool Paused { get; set; }

    public static bool IsSyncedId(long publicId) => publicId < 0;

    public static long ToPublicId(long rowId) => -rowId;

    /// <summary>Legacy local-directory path key used in older People.json entries.</summary>
    public static string FacePathOf(string dirKey, string fileName) => $"phone://{dirKey}/{fileName}";

    /// <summary>Cross-machine canonical path key independent of local PC folder paths.</summary>
    public static string CanonicalFacePathOf(string deviceId, SyncCategory category, string fileName) =>
        $"phone-device://{deviceId}/{CategoryKey(category)}/{fileName}";

    public static string CategoryKey(SyncCategory category) => category switch
    {
        SyncCategory.Photos => "photos",
        SyncCategory.Screenshots => "screenshots",
        _ => category.ToString().ToLowerInvariant(),
    };

    public static bool TryToRowId(long publicId, out long rowId)
    {
        if (publicId < 0 && publicId > long.MinValue)
        {
            rowId = -publicId;
            return true;
        }
        rowId = 0;
        return false;
    }

    public static string CategoryLabel(SyncCategory category) => category switch
    {
        SyncCategory.Photos => "照片",
        SyncCategory.Screenshots => "截图",
        _ => category.ToString(),
    };

#if DEBUG
    /// <summary>
    /// Overrides the resolved synced phone sources in memory for automated testing.
    /// Pass an empty list to simulate 0 synced phones; pass null to restore real settings.
    /// </summary>
    public void SetTestDevicesForTesting(IReadOnlyList<SyncedPhoneTestDevice>? devices, bool triggerReload = true)
    {
        lock (_testOverrideGate)
            _testDevicesOverride = devices is null ? null : [.. devices];
        _reconciledDirs.Clear();
        if (triggerReload)
            ReloadSources();
    }

    public bool IsTestDevicesOverridden
    {
        get
        {
            lock (_testOverrideGate)
                return _testDevicesOverride is not null;
        }
    }

    internal IReadOnlyList<SyncedPhoneTestDevice>? GetTestDevicesForTesting()
    {
        lock (_testOverrideGate)
            return _testDevicesOverride is null ? null : [.. _testDevicesOverride];
    }
#endif

    private readonly struct OperationLease(SyncedPhoneLibrary owner) : IDisposable
    {
        public void Dispose() => owner?.EndOperation();
    }

    private bool TryBeginOperation(out OperationLease lease, out CancellationToken stopToken)
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                lease = default;
                stopToken = CancellationToken.None;
                return false;
            }
            _activeOperations++;
            stopToken = _stop.Token;
            lease = new OperationLease(this);
            return true;
        }
    }

    private void EndOperation()
    {
        TaskCompletionSource? drained = null;
        lock (_lifecycleGate)
        {
            if (--_activeOperations == 0 && _disposed)
                drained = _activeOperationsDrained;
        }
        drained?.TrySetResult();
    }

    private void ReleaseGate(SemaphoreSlim gate)
    {
        try
        {
            gate.Release();
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
    }

    private bool StartBackgroundWork(Func<CancellationToken, Task> work)
    {
        Task task;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return false;
            var token = _stop.Token;
            task = Task.Run(async () =>
            {
                try
                {
                    await work(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || _disposed)
                {
                }
                catch (ObjectDisposedException) when (_disposed)
                {
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning(ex, $"Synced phone background task failed");
                }
            });
            _backgroundTasks[task] = 0;
        }

        _ = task.ContinueWith(
            static (t, state) =>
            {
                if (t.IsFaulted)
                    _ = t.Exception;
                ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _);
            },
            _backgroundTasks,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return true;
    }

    public void StartBackgroundScan()
    {
        StartBackgroundWork(async token =>
        {
            await ReconcileAllAsync(token);
            WakeRender();
        });
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            if (Interlocked.Exchange(ref _renderStarted, 1) == 0)
            {
                var token = _stop.Token;
                _renderBackground = Task.Run(() => BackgroundRenderLoopAsync(token));
            }
        }
    }

    public void WakeRender()
    {
        if (_disposed)
            return;
        try
        {
            if (_renderWake.CurrentCount == 0)
                _renderWake.Release();
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
        }
    }

    public void ReloadSources()
    {
        if (_disposed)
            return;
        NotifyChanged();
        StartBackgroundWork(async token =>
        {
            await ReconcileAllAsync(token);
            WakeRender();
        });
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!TryBeginOperation(out var op, out var stopToken))
            return;
        using (op)
        {
            using var linked = cancellationToken.CanBeCanceled && cancellationToken != stopToken
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopToken)
                : null;
            var token = linked?.Token ?? stopToken;
            await ReconcileAllAsync(token);
            if (!_disposed)
            {
                NotifyChanged();
                WakeRender();
            }
        }
    }

    public void Dispose()
    {
        Task renderTask;
        Task[] pendingTasks;
        Task? activeDrainTask = null;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _sync.DirectoryChanged -= _directoryChangedHandler;
            _sync.StatusChanged -= _statusChangedHandler;
            _stop.Cancel();
            foreach (var pair in _debounce)
            {
                try { pair.Value.Cancel(); } catch { }
            }
            _debounce.Clear();
            renderTask = _renderBackground;
            pendingTasks = [.. _backgroundTasks.Keys];
            if (_activeOperations > 0)
            {
                _activeOperationsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeDrainTask = _activeOperationsDrained.Task;
            }
        }

        var waitList = new List<Task>(pendingTasks.Length + 2) { renderTask };
        waitList.AddRange(pendingTasks);
        if (activeDrainTask is not null)
            waitList.Add(activeDrainTask);
        var allTasks = waitList.ToArray();
        var allExited = false;
        try
        {
            allExited = Task.WaitAll(allTasks, TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Individual tasks may have faulted or canceled during shutdown; check completion state directly.
            allExited = allTasks.All(t => t.IsCompleted);
        }

        if (allExited)
        {
            _stop.Dispose();
            _renderWake.Dispose();
            _writeLock.Dispose();
            _renderGate.Dispose();
        }
        else
        {
            Log.ZLogWarning($"SyncedPhoneLibrary.Dispose timed out waiting for background tasks");
        }

        using var conn = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(conn);
    }

    #region Queries

    public PhonePhotoSourcesResponse GetSources()
    {
        var resolved = ResolveConfiguredDevices();
        if (resolved.Count == 0)
            return new PhonePhotoSourcesResponse([]);

        var dirKeys = resolved
            .SelectMany(d => d.Categories)
            .Select(c => c.DirKey)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var stats = QueryDirectoryStats(dirKeys);
        var devices = new List<PhonePhotoSource>(resolved.Count);
        var needScan = false;

        foreach (var dev in resolved)
        {
            var categories = new List<PhonePhotoCategory>(dev.Categories.Count);
            var total = 0;
            foreach (var cat in dev.Categories)
            {
                var exists = Directory.Exists(cat.Directory);
                if (exists && !_reconciledDirs.ContainsKey(cat.DirKey) && !_indexingDirs.ContainsKey(cat.DirKey))
                    needScan = true;
                stats.TryGetValue(cat.DirKey, out var stat);
                var count = exists ? stat.Count : 0;
                total += count;
                long revision = 0;
                if (exists)
                {
                    try { revision = _sync.Engine.GetDirectoryStatus(cat.Directory).Revision; }
                    catch { /* Best effort */ }
                }

                categories.Add(new PhonePhotoCategory(
                    cat.Category,
                    CategoryLabel(cat.Category),
                    count,
                    exists,
                    revision,
                    stat.CoverRowId is { } coverId ? ToPublicId(coverId) : null,
                    stat.CoverVersion,
                    stat.CoverHdr,
                    stat.CoverImageRev));
            }

            devices.Add(new PhonePhotoSource(
                dev.DeviceId,
                dev.DeviceName,
                dev.SyncActive,
                dev.StatusText,
                total,
                categories));
        }

        if (needScan && !_disposed)
            StartBackgroundWork(ReconcileAllAsync);

        return new PhonePhotoSourcesResponse(devices);
    }

    public PhonePhotoDaysResponse? GetDays(string deviceId, SyncCategory category)
    {
        var resolved = FindCategory(deviceId, category);
        if (resolved is null)
            return null;

        var (device, cat) = resolved.Value;
        var exists = Directory.Exists(cat.Directory);
        var indexing = _indexingDirs.ContainsKey(cat.DirKey);
        if (exists && !_reconciledDirs.ContainsKey(cat.DirKey) && !indexing && !_disposed)
        {
            indexing = true;
            var dir = cat.Directory;
            StartBackgroundWork(token => ReconcileDirectoryAsync(dir, token));
        }

        if (!exists)
            return new PhonePhotoDaysResponse(device.DeviceId, device.DeviceName, category, 0, false, []);

        using var connection = OpenConnection();
        var days = connection.Query<DayBucket>("""
            SELECT substr(taken_at, 1, 10) AS Day, COUNT(*) AS Count
            FROM synced_media
            WHERE dir_key = @dirKey AND width > 0
            GROUP BY 1
            ORDER BY 1 DESC
            """, new { dirKey = cat.DirKey }).AsList();
        var total = days.Sum(d => d.Count);
        return new PhonePhotoDaysResponse(device.DeviceId, device.DeviceName, category, total, indexing, days);
    }

    public IReadOnlyList<MediaItem>? GetMonthMedia(string deviceId, SyncCategory category, string month)
    {
        var resolved = FindCategory(deviceId, category);
        if (resolved is null)
            return null;
        var dirKey = resolved.Value.Category.DirKey;
        using var connection = OpenConnection();
        return connection.Query<SyncedMediaItemRow>($"""
            SELECT {ItemColumns}
            FROM synced_media
            WHERE dir_key = @dirKey AND taken_at >= @from AND taken_at < @to AND width > 0
            ORDER BY taken_at DESC, id DESC
            """, new { dirKey, from = month + "-01", to = month + "-32" })
            .Select(r => r.ToMediaItem())
            .ToList();
    }

    public IReadOnlyList<MediaItem>? GetAllMedia(string deviceId, SyncCategory category)
    {
        var resolved = FindCategory(deviceId, category);
        if (resolved is null)
            return null;
        var dirKey = resolved.Value.Category.DirKey;
        using var connection = OpenConnection();
        return connection.Query<SyncedMediaItemRow>($"""
            SELECT {ItemColumns}
            FROM synced_media
            WHERE dir_key = @dirKey AND width > 0
            ORDER BY taken_at DESC, id DESC
            """, new { dirKey })
            .Select(r => r.ToMediaItem())
            .ToList();
    }

    public IReadOnlyList<MediaItem> GetMediaItems(IReadOnlyList<long> publicIds)
    {
        var rowIds = new List<long>(publicIds.Count);
        foreach (var id in publicIds)
        {
            if (TryToRowId(id, out var rowId))
                rowIds.Add(rowId);
        }
        if (rowIds.Count == 0)
            return [];

        using var connection = OpenConnection();
        var items = new List<MediaItem>(rowIds.Count);
        foreach (var chunk in rowIds.Distinct().Chunk(500))
        {
            items.AddRange(connection.Query<SyncedMediaItemRow>(
                    $"SELECT {ItemColumns} FROM synced_media WHERE id IN ({string.Join(',', chunk)}) AND width > 0")
                .Select(r => r.ToMediaItem()));
        }
        return items;
    }

    public MediaDetail? GetMediaDetail(long publicId)
    {
        if (!TryToRowId(publicId, out var rowId))
            return null;
        var row = GetRow(rowId);
        if (row is null)
            return null;

        var label = DescribeSourceOfDirectory(row.DirKey) ?? "手机照片";
        var fullPath = row.FullPath;
        return new MediaDetail(
            ToPublicId(row.Id),
            row.Version,
            (MediaKind)row.Kind,
            ((MediaFormat)row.Format).ToString(),
            row.FileName,
            0,
            label,
            fullPath,
            row.Size,
            row.Width,
            row.Height,
            row.TakenAt,
            ((TakenSource)row.TakenSource).ToString(),
            row.DurationMs,
            row.Make,
            row.Model,
            row.Lens,
            row.FNumber,
            row.ExposureTime,
            row.Iso,
            row.FocalLength,
            row.Latitude,
            row.Longitude,
            null,
            row.Hdr);
    }

    public string? GetFullPath(long publicId)
    {
        if (!TryToRowId(publicId, out var rowId))
            return null;
        var row = GetRow(rowId);
        return row is null ? null : row.FullPath;
    }

    public MediaRecord? GetMediaRecord(long publicId)
    {
        if (!TryToRowId(publicId, out var rowId))
            return null;
        return GetRow(rowId)?.ToMediaRecord();
    }

    /// <summary>
    /// All rendered synced phone items in active phone sync directories, newest first.
    /// PhotoLibrary excludes phone sync directories nested inside PhotoRoot, so AI never double-indexes them.
    /// </summary>
    public IReadOnlyList<SyncedAiMedia> GetRenderedExternalMedia()
    {
        var dirOwners = BuildDirKeyOwnerMap();
        if (dirOwners.Count == 0)
            return [];

        using var connection = OpenConnection();
        var rows = connection.Query<AiCandidateRow>("""
            SELECT id AS Id, dir_key AS DirKey, file_name AS FileName, thumb_stamp AS ThumbStamp,
                   image_rev AS ImageRev, hdr AS Hdr, taken_at AS TakenAt
            FROM synced_media
            WHERE width > 0 AND thumb_stamp = mtime AND thumb_error IS NULL
            ORDER BY taken_at DESC, id DESC
            """);

        var result = new List<SyncedAiMedia>();
        foreach (var r in rows)
        {
            if (!dirOwners.TryGetValue(r.DirKey, out var owner))
                continue;
            result.Add(new SyncedAiMedia(
                ToPublicId(r.Id),
                r.ThumbStamp,
                (int)r.ImageRev,
                r.Hdr != 0,
                r.TakenAt,
                CanonicalFacePathOf(owner.DeviceId, owner.Category, r.FileName),
                PathOf(r.Id, ImageVariant.Thumb, false),
                PathOf(r.Id, ImageVariant.Preview, r.Hdr != 0)));
        }

        return result;
    }

    /// <summary>All negative public IDs currently indexed in active phone sync directories.</summary>
    public HashSet<long> GetAllExternalPublicIds()
    {
        var activeKeys = GetActiveExternalDirKeys();
        if (activeKeys.Count == 0)
            return [];

        using var connection = OpenConnection();
        var rows = connection.Query<(long Id, string DirKey)>("SELECT id, dir_key FROM synced_media WHERE width > 0");
        var result = new HashSet<long>();
        foreach (var (id, dirKey) in rows)
        {
            if (activeKeys.Contains(dirKey))
                result.Add(ToPublicId(id));
        }

        return result;
    }

    /// <summary>Returns canonical cross-machine keys and metadata for all indexed items in active phone sync directories.</summary>
    public IReadOnlyList<SyncedMediaKeyInfo> GetAllMediaKeyInfos()
    {
        var dirOwners = BuildDirKeyOwnerMap();
        if (dirOwners.Count == 0)
            return [];

        using var connection = OpenConnection();
        var rows = connection.Query<(long Id, string DirKey, string FileName, long Size, long Mtime, long ThumbStamp, int ImageRev)>(
            "SELECT id, dir_key, file_name, size, mtime, thumb_stamp, image_rev FROM synced_media WHERE width > 0");
        var result = new List<SyncedMediaKeyInfo>();
        foreach (var row in rows)
        {
            if (!dirOwners.TryGetValue(row.DirKey, out var owner))
                continue;
            result.Add(new SyncedMediaKeyInfo(
                PublicId: ToPublicId(row.Id),
                MediaKey: CanonicalFacePathOf(owner.DeviceId, owner.Category, row.FileName),
                LegacyFacePath: FacePathOf(row.DirKey, row.FileName),
                Size: row.Size,
                Mtime: row.Mtime,
                ThumbStamp: row.ThumbStamp,
                ImageRev: row.ImageRev));
        }
        return result;
    }

    /// <summary>Maps negative public IDs to their canonical PeopleStore face path keys.</summary>
    public Dictionary<long, string> GetFacePaths(IReadOnlyCollection<long> publicIds)
    {
        var aliases = GetFacePathAliases(publicIds);
        var map = new Dictionary<long, string>(aliases.Count);
        foreach (var (id, pair) in aliases)
            map[id] = pair.CanonicalPath;
        return map;
    }

    /// <summary>Maps negative public IDs to both their canonical cross-machine key and legacy dirKey path.</summary>
    public Dictionary<long, (string CanonicalPath, string LegacyPath)> GetFacePathAliases(IReadOnlyCollection<long> publicIds)
    {
        var rowIds = new List<long>(publicIds.Count);
        foreach (var id in publicIds)
        {
            if (TryToRowId(id, out var rowId))
                rowIds.Add(rowId);
        }

        var map = new Dictionary<long, (string CanonicalPath, string LegacyPath)>(rowIds.Count);
        if (rowIds.Count == 0)
            return map;

        var dirOwners = BuildDirKeyOwnerMap();
        using var connection = OpenConnection();
        foreach (var chunk in rowIds.Distinct().Chunk(500))
        {
            foreach (var (id, dirKey, fileName) in connection.Query<(long, string, string)>(
                         $"SELECT id, dir_key, file_name FROM synced_media WHERE id IN ({string.Join(',', chunk)})"))
            {
                var legacy = FacePathOf(dirKey, fileName);
                var canonical = dirOwners.TryGetValue(dirKey, out var owner)
                    ? CanonicalFacePathOf(owner.DeviceId, owner.Category, fileName)
                    : legacy;
                map[ToPublicId(id)] = (canonical, legacy);
            }
        }

        return map;
    }

    private Dictionary<string, (string DeviceId, SyncCategory Category)> BuildDirKeyOwnerMap()
    {
        var map = new Dictionary<string, (string DeviceId, SyncCategory Category)>(StringComparer.Ordinal);
        foreach (var dev in ResolveConfiguredDevices())
        {
            foreach (var cat in dev.Categories)
                map.TryAdd(cat.DirKey, (dev.DeviceId, cat.Category));
        }
        return map;
    }

    private (string CanonicalPath, string LegacyPath) ResolveFacePathsForDir(
        Dictionary<string, (string DeviceId, SyncCategory Category)> dirOwners,
        string dirKey,
        string fileName)
    {
        var legacy = FacePathOf(dirKey, fileName);
        var canonical = dirOwners.TryGetValue(dirKey, out var owner)
            ? CanonicalFacePathOf(owner.DeviceId, owner.Category, fileName)
            : legacy;
        return (canonical, legacy);
    }

    /// <summary>Negative public IDs of external synced items whose taken_at matches all given date prefixes (e.g. "2026", "2026-12").</summary>
    public HashSet<long> FindExternalPublicIdsByDates(IReadOnlyList<string> dates)
    {
        var result = new HashSet<long>();
        if (dates.Count == 0)
            return result;
        var dirKeys = GetActiveExternalDirKeys();
        if (dirKeys.Count == 0)
            return result;

        var where = string.Join(" AND ", dates.Select((_, i) => $"taken_at LIKE @d{i}"));
        var parameters = new DynamicParameters();
        for (var i = 0; i < dates.Count; i++)
            parameters.Add($"d{i}", dates[i] + "%");

        using var connection = OpenConnection();
        foreach (var (id, dirKey) in connection.Query<(long, string)>(
                     $"SELECT id, dir_key FROM synced_media WHERE width > 0 AND {where}", parameters))
        {
            if (dirKeys.Contains(dirKey))
                result.Add(ToPublicId(id));
        }

        return result;
    }

    /// <summary>Renders thumbnails and previews immediately for the specified (or all pending external) synced items.</summary>
    public async Task<int> RenderExternalMediaAsync(IReadOnlyList<long>? publicIds = null, CancellationToken cancellationToken = default)
    {
        var dirKeys = GetActiveExternalDirKeys();
        if (dirKeys.Count == 0)
            return 0;

        List<SyncedMediaRow> rows;
        using (var connection = OpenConnection())
        {
            if (publicIds is { Count: > 0 })
            {
                var rowIds = publicIds.Where(IsSyncedId).Select(id => -id).Distinct().ToList();
                rows = [];
                foreach (var chunk in rowIds.Chunk(500))
                    rows.AddRange(connection.Query<SyncedMediaRow>($"SELECT {RowColumns} FROM synced_media WHERE id IN ({string.Join(',', chunk)}) AND width > 0"));
            }
            else
            {
                rows = connection.Query<SyncedMediaRow>(
                    $"SELECT {RowColumns} FROM synced_media WHERE width > 0 AND thumb_stamp != mtime AND thumb_error IS NULL ORDER BY taken_at DESC, id DESC")
                    .AsList();
            }
        }

        var rendered = 0;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!dirKeys.Contains(row.DirKey) || !File.Exists(row.FullPath))
                continue;
            if (await EnsureRenderedAsync(row, cancellationToken))
                rendered++;
        }

        return rendered;
    }

    #endregion

    #region Images & Video

    public async Task<MediaFile?> GetImageAsync(long publicId, ImageVariant variant, CancellationToken cancellationToken)
    {
        if (!TryToRowId(publicId, out var rowId))
            return null;
        var row = GetRow(rowId);
        if (row is not { Width: > 0 })
            return null;
        if (!File.Exists(row.FullPath))
            return null;

        if (variant == ImageVariant.HdrThumb && !row.Hdr)
            variant = ImageVariant.Thumb;

        var path = PathOf(row.Id, variant, row.Hdr);
        if (row.ThumbStamp == row.Mtime && File.Exists(path))
            return new MediaFile(path, ContentTypeForImagePath(path), row.ToMediaRecord());

        var ok = await EnsureRenderedAsync(row, cancellationToken);
        if (!ok || !File.Exists(path))
            return null;
        return new MediaFile(path, ContentTypeForImagePath(path), row.ToMediaRecord());
    }

    public async Task<MediaFile?> GetOriginalAsync(long publicId, bool jpeg, CancellationToken cancellationToken)
    {
        if (!TryToRowId(publicId, out var rowId))
            return null;
        var row = GetRow(rowId);
        if (row is not { Width: > 0 })
            return null;
        var fullPath = row.FullPath;
        if (!File.Exists(fullPath))
            return null;

        var format = (MediaFormat)row.Format;
        var record = row.ToMediaRecord();
        if (MediaTypes.NeedsConvertedOriginal(format) || jpeg && format == MediaFormat.Heic)
        {
            var output = OriginalPathOf(row.Id);
            if (!File.Exists(output) || File.GetLastWriteTimeUtc(output).Ticks < row.Mtime)
            {
                if (!TryBeginOperation(out var op, out var stopToken))
                    return null;
                using (op)
                {
                    using var linked = cancellationToken.CanBeCanceled && cancellationToken != stopToken
                        ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopToken)
                        : null;
                    var token = linked?.Token ?? stopToken;
                    try
                    {
                        await _renderGate.WaitAsync(token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        return null;
                    }
                    try
                    {
                        if (!File.Exists(output) || File.GetLastWriteTimeUtc(output).Ticks < row.Mtime)
                            await Task.Run(() => _renderer.RenderOriginalJpeg(record, fullPath, output), token);
                    }
                    catch (OperationCanceledException)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            throw;
                        return null;
                    }
                    catch (Exception ex)
                    {
                        Log.ZLogWarning($"Could not convert synced phone original {fullPath}: {ex.Message}");
                        return null;
                    }
                    finally
                    {
                        ReleaseGate(_renderGate);
                    }
                }
            }
            return File.Exists(output) ? new MediaFile(output, "image/jpeg", record) : null;
        }

        return new MediaFile(fullPath, SniffImageType(fullPath) ?? MediaTypes.ContentTypeOf(format), record);
    }

    public VideoFile? GetVideo(long publicId)
    {
        if (!TryToRowId(publicId, out var rowId))
            return null;
        var row = GetRow(rowId);
        if (row is not { Kind: (int)MediaKind.Video, Width: > 0 })
            return null;
        var fullPath = row.FullPath;
        if (!File.Exists(fullPath))
            return null;
        var record = row.ToMediaRecord();
        return new VideoFile(new MediaFile(fullPath, MediaTypes.ContentTypeOf((MediaFormat)row.Format), record), null);
    }

    private async Task<bool> EnsureRenderedAsync(SyncedMediaRow row, CancellationToken cancellationToken)
    {
        Task<bool> renderTask;
        var created = false;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return false;
            if (!_inFlight.TryGetValue(row.Id, out renderTask!))
            {
                var stopToken = _stop.Token;
                renderTask = Task.Run(() => RenderCoreAsync(row, stopToken));
                _inFlight[row.Id] = renderTask;
                _backgroundTasks[renderTask] = 0;
                created = true;
            }
        }

        if (created)
        {
            var rowId = row.Id;
            _ = renderTask.ContinueWith(
                static (t, state) =>
                {
                    if (t.IsFaulted)
                        _ = t.Exception;
                    var (self, id) = ((SyncedPhoneLibrary, long))state!;
                    lock (self._lifecycleGate)
                    {
                        if (self._inFlight.TryGetValue(id, out var current) && ReferenceEquals(current, t))
                            self._inFlight.Remove(id);
                    }
                    self._backgroundTasks.TryRemove(t, out _);
                },
                (this, rowId),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return await renderTask.WaitAsync(cancellationToken);
    }

    private async Task<bool> RenderCoreAsync(SyncedMediaRow row, CancellationToken stopToken)
    {
        if (_disposed || stopToken.IsCancellationRequested)
            return false;

        try
        {
            await _renderGate.WaitAsync(stopToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (_disposed || stopToken.IsCancellationRequested)
                return false;
            var previewPath = PathOf(row.Id, ImageVariant.Preview, row.Hdr);
            var thumbPath = PathOf(row.Id, ImageVariant.Thumb, false);
            var hdrThumbPath = row.Hdr ? PathOf(row.Id, ImageVariant.HdrThumb, true) : null;
            var record = row.ToMediaRecord();
            await Task.Run(() => _renderer.RenderPreviewAndThumb(record, row.FullPath, previewPath, thumbPath, hdrThumbPath), stopToken);
            if (_disposed || stopToken.IsCancellationRequested)
                return false;
            using (var connection = OpenConnection())
            {
                connection.Execute(
                    "UPDATE synced_media SET thumb_stamp = @mtime, thumb_error = NULL WHERE id = @id AND mtime = @mtime AND edit_count = @editCount",
                    new { id = row.Id, mtime = row.Mtime, editCount = row.EditCount });
            }
            if (!_disposed)
                ImagesRendered?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested || _disposed)
        {
            return false;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"Could not render synced phone media {row.FullPath}: {ex.Message}");
            if (!_disposed && !stopToken.IsCancellationRequested)
            {
                try
                {
                    var err = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
                    using var connection = OpenConnection();
                    connection.Execute(
                        "UPDATE synced_media SET thumb_stamp = @mtime, thumb_error = @err WHERE id = @id AND mtime = @mtime AND edit_count = @editCount",
                        new { id = row.Id, mtime = row.Mtime, editCount = row.EditCount, err });
                }
                catch { /* Best effort */ }
            }
            return false;
        }
        finally
        {
            ReleaseGate(_renderGate);
        }
    }

    private async Task BackgroundRenderLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var allowed = Paused ? 0 : _getGovernor().AllowedParallelism(4);
                if (allowed == 0)
                {
                    await WaitRenderWakeAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                var dirKeys = GetActiveExternalDirKeys();
                List<SyncedMediaRow> pending = [];
                if (dirKeys.Count > 0)
                {
                    using var connection = OpenConnection();
                    pending = connection.Query<SyncedMediaRow>(
                        $"SELECT {RowColumns} FROM synced_media WHERE width > 0 AND thumb_stamp != mtime AND thumb_error IS NULL ORDER BY taken_at DESC, id DESC LIMIT 64")
                        .Where(r => dirKeys.Contains(r.DirKey))
                        .ToList();
                }

                if (pending.Count == 0)
                {
                    await WaitRenderWakeAsync(TimeSpan.FromMinutes(2), cancellationToken);
                    continue;
                }

                foreach (var row in pending)
                {
                    if (cancellationToken.IsCancellationRequested || Paused || _getGovernor().AllowedParallelism(1) == 0)
                        break;
                    if (!File.Exists(row.FullPath))
                        continue;
                    await EnsureRenderedAsync(row, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException) when (_disposed)
            {
                break;
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested || _disposed)
                    break;
                Log.ZLogWarning(ex, $"Background rendering of synced phone media failed");
                await WaitRenderWakeAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }
    }

    private async Task WaitRenderWakeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await _renderWake.WaitAsync(timeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
    }

    #endregion

    #region Mutations

    public async Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> publicIds, CancellationToken cancellationToken = default)
    {
        var rowIds = publicIds.Where(IsSyncedId).Select(id => -id).Distinct().ToList();
        if (rowIds.Count == 0)
            return new DeleteMediaResponse([]);

        var deletedPublicIds = new List<long>(rowIds.Count);
        var deletedFacePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!TryBeginOperation(out var op, out _))
            throw new ObjectDisposedException(nameof(SyncedPhoneLibrary));
        using (op)
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                using var connection = OpenConnection();
                var rows = new List<SyncedMediaRow>(rowIds.Count);
                foreach (var chunk in rowIds.Chunk(500))
                    rows.AddRange(connection.Query<SyncedMediaRow>($"SELECT {RowColumns} FROM synced_media WHERE id IN ({string.Join(',', chunk)})"));

                var dirOwners = BuildDirKeyOwnerMap();
                var removedRowIds = new List<long>(rows.Count);
                foreach (var row in rows)
                {
                    if (File.Exists(row.FullPath))
                        _recycleBin(row.FullPath);
                    removedRowIds.Add(row.Id);
                    deletedPublicIds.Add(ToPublicId(row.Id));
                    var (canonical, legacy) = ResolveFacePathsForDir(dirOwners, row.DirKey, row.FileName);
                    deletedFacePaths.Add(canonical);
                    deletedFacePaths.Add(legacy);
                    touchedDirs.Add(row.DirPath);
                }

                if (removedRowIds.Count > 0)
                {
                    using var tx = connection.BeginTransaction();
                    foreach (var chunk in removedRowIds.Chunk(500))
                        connection.Execute($"DELETE FROM synced_media WHERE id IN ({string.Join(',', chunk)})", transaction: tx);
                    tx.Commit();

                    foreach (var rid in removedRowIds)
                        DeleteCachedFiles(rid);
                }
            }
            finally
            {
                ReleaseGate(_writeLock);
            }
        }

        if (deletedPublicIds.Count > 0)
        {
            _peopleStore?.RemovePaths(deletedFacePaths);
            MediaRemoved?.Invoke(deletedPublicIds);
            RefreshExternalDirectories(touchedDirs);
            NotifyChanged();
        }

        return new DeleteMediaResponse(deletedPublicIds);
    }

    public async Task<RenameMediaResponse?> RenameMediaAsync(long publicId, string newName, CancellationToken cancellationToken = default)
    {
        if (!TryToRowId(publicId, out var rowId))
            return null;
        var trimmed = LibraryManager.ValidateSegment(newName, 200, "文件名", isFolder: false);
        string? touchedDir = null;
        string? oldCanonicalPath = null;
        string? newCanonicalPath = null;
        string? oldLegacyPath = null;
        string? newLegacyPath = null;
        RenameMediaResponse? response = null;

        if (!TryBeginOperation(out var op, out _))
            throw new ObjectDisposedException(nameof(SyncedPhoneLibrary));
        using (op)
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                var row = GetRow(rowId);
                if (row is null)
                    return null;

                var oldExt = Path.GetExtension(row.FileName);
                var finalName = Path.HasExtension(trimmed) ? trimmed : trimmed + oldExt;
                if (!MediaTypes.TryGetFormat(finalName, out _))
                    throw new ArgumentException($"不支持将文件重命名为扩展名“{Path.GetExtension(finalName)}”。");

                var oldFull = row.FullPath;
                if (!File.Exists(oldFull))
                    throw new IOException($"源文件已不存在：{row.FileName}");

                var newFull = Path.Combine(row.DirPath, finalName);
                if (string.Equals(row.FileName, finalName, StringComparison.Ordinal))
                {
                    var currentItem = GetMediaItems([publicId]).FirstOrDefault();
                    var currentDetail = GetMediaDetail(publicId);
                    return currentItem is null || currentDetail is null ? null : new RenameMediaResponse(currentItem, currentDetail);
                }

                var caseOnly = string.Equals(row.FileName, finalName, StringComparison.OrdinalIgnoreCase);
                if (!caseOnly && (File.Exists(newFull) || Directory.Exists(newFull)))
                    throw new IOException($"同步目录中已存在同名文件“{finalName}”。");

                MoveFileOnDisk(oldFull, newFull, caseOnly);
                var info = new FileInfo(newFull);

                using (var connection = OpenConnection())
                {
                    connection.Execute(
                        "UPDATE synced_media SET file_name = @finalName, mtime = @mtime, size = @size WHERE id = @id",
                        new { id = row.Id, finalName, mtime = info.LastWriteTimeUtc.Ticks, size = info.Length });
                }

                var dirOwners = BuildDirKeyOwnerMap();
                (oldCanonicalPath, oldLegacyPath) = ResolveFacePathsForDir(dirOwners, row.DirKey, row.FileName);
                (newCanonicalPath, newLegacyPath) = ResolveFacePathsForDir(dirOwners, row.DirKey, finalName);
                touchedDir = row.DirPath;
                var updatedItem = GetMediaItems([publicId]).First();
                var updatedDetail = GetMediaDetail(publicId)!;
                response = new RenameMediaResponse(updatedItem, updatedDetail);
            }
            finally
            {
                ReleaseGate(_writeLock);
            }
        }

        if (touchedDir is not null)
        {
            if (oldCanonicalPath is not null && newCanonicalPath is not null)
            {
                var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [oldCanonicalPath] = newCanonicalPath,
                };
                if (oldLegacyPath is not null && newLegacyPath is not null)
                    renames[oldLegacyPath] = newLegacyPath;
                _peopleStore?.RenamePaths(renames);
                MediaRenamed?.Invoke(new Dictionary<long, string> { [publicId] = newCanonicalPath });
            }
            RefreshExternalDirectories([touchedDir]);
            NotifyChanged();
        }

        return response;
    }

    public async Task<MoveMediaResponse?> MoveToLibraryAsync(
        IReadOnlyList<long> publicIds,
        PhotoLibrary library,
        long? targetFolderId,
        string? targetRelativePath,
        CancellationToken cancellationToken = default,
        ImageService? images = null,
        ContentSearch? content = null,
        PeopleService? people = null,
        PeopleStore? peopleStore = null,
        LibraryManager? libraryManager = null)
    {
        var rowIds = publicIds.Where(IsSyncedId).Select(id => -id).Distinct().ToList();
        if (rowIds.Count == 0)
            return null;

        string targetRel;
        long resolvedFolderId;
        await library.AcquireWriteLockAsync(cancellationToken);
        try
        {
            using var libConn = library.Database.Open();
            if (targetRelativePath is not null)
            {
                targetRel = LibraryManager.NormalizeRelativeFolderPath(targetRelativePath);
                EnsureInsideLibraryRoot(library, library.ToFullPath(targetRel));
                Directory.CreateDirectory(library.ToFullPath(targetRel));
                resolvedFolderId = library.EnsureFolderPath(libConn, targetRel);
            }
            else if (targetFolderId is { } folderId)
            {
                resolvedFolderId = folderId == 0
                    ? libConn.ExecuteScalar<long?>("SELECT id FROM folders WHERE rel_path = ''") ?? library.EnsureFolderPath(libConn, "")
                    : folderId;
                targetRel = libConn.ExecuteScalar<string?>("SELECT rel_path FROM folders WHERE id = @id", new { id = resolvedFolderId })
                    ?? throw new KeyNotFoundException("目标文件夹不存在。");
                EnsureInsideLibraryRoot(library, library.ToFullPath(targetRel));
                Directory.CreateDirectory(library.ToFullPath(targetRel));
            }
            else
            {
                throw new ArgumentException("请指定目标文件夹。");
            }
        }
        finally
        {
            library.ReleaseWriteLock();
        }

        var result = await MoveRowsToLibraryCoreAsync(
            rowIds,
            library,
            _ => targetRel,
            autoRenameOnConflict: false,
            images,
            content,
            people,
            peopleStore ?? _peopleStore,
            libraryManager,
            cancellationToken);
        if (result is null)
            return null;

        return new MoveMediaResponse(resolvedFolderId, targetRel.Replace('\\', '/'), result.Moved);
    }

    public async Task<OrganizePhonePhotosResponse?> OrganizeToLibraryAsync(
        IReadOnlyList<long> publicIds,
        PhotoLibrary library,
        string? year = null,
        string? folderName = null,
        ImageService? images = null,
        ContentSearch? content = null,
        PeopleService? people = null,
        PeopleStore? peopleStore = null,
        LibraryManager? libraryManager = null,
        CancellationToken cancellationToken = default)
    {
        if (library.Root.Length == 0)
            throw new InvalidOperationException(PhotoOrganizeRules.PhotoRootNotConfiguredMessage);

        string? explicitTargetWindows = null;
        if (!string.IsNullOrWhiteSpace(year) || !string.IsNullOrWhiteSpace(folderName))
            explicitTargetWindows = PhotoOrganizeRules.ResolveExplicitTargetRelativePath(year, folderName).Replace('/', '\\');

        var rowIds = publicIds.Where(IsSyncedId).Select(id => -id).Distinct().ToList();
        if (rowIds.Count == 0)
            return null;

        Directory.CreateDirectory(library.Root);
        var result = await MoveRowsToLibraryCoreAsync(
            rowIds,
            library,
            row => explicitTargetWindows ?? PhotoOrganizeRules.ResolveAutoTargetRelativePath(library.Root, row.TakenAt).Replace('/', '\\'),
            autoRenameOnConflict: true,
            images,
            content,
            people,
            peopleStore ?? _peopleStore,
            libraryManager,
            cancellationToken);
        if (result is null)
            return null;

        return new OrganizePhonePhotosResponse(
            result.TargetPaths,
            result.Moved,
            result.MigratedContentVectors,
            result.MigratedFacePhotos);
    }

    private sealed record MoveCoreResult(
        IReadOnlyList<string> TargetPaths,
        IReadOnlyList<MediaItem> Moved,
        int MigratedContentVectors,
        int MigratedFacePhotos);

    private sealed record PlannedExternalMove(
        SyncedMediaRow Row,
        string TargetRelWindows,
        string DestFileName,
        string DestFull,
        bool IsDuplicate);

    private sealed record MovedLibraryRow(long Id, long Mtime, long ImageRev, long Hdr);

    private async Task<MoveCoreResult?> MoveRowsToLibraryCoreAsync(
        IReadOnlyList<long> rowIds,
        PhotoLibrary library,
        Func<SyncedMediaRow, string> resolveTargetRelWindows,
        bool autoRenameOnConflict,
        ImageService? images,
        ContentSearch? content,
        PeopleService? people,
        PeopleStore? peopleStore,
        LibraryManager? libraryManager,
        CancellationToken cancellationToken)
    {
        if (!TryBeginOperation(out var op, out _))
            throw new ObjectDisposedException(nameof(SyncedPhoneLibrary));
        using var operationScope = op;

        List<SyncedMediaRow> rows;
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            using var connection = OpenConnection();
            rows = [];
            foreach (var chunk in rowIds.Chunk(500))
                rows.AddRange(connection.Query<SyncedMediaRow>($"SELECT {RowColumns} FROM synced_media WHERE id IN ({string.Join(',', chunk)}) AND width > 0"));
        }
        finally
        {
            ReleaseGate(_writeLock);
        }

        if (rows.Count == 0)
            return null;

        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetPathsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetPathsOrdered = new List<string>();
        var movedItems = new List<MediaItem>(rows.Count);
        var insideRemovedRowIds = new List<long>();
        var migratedVectors = 0;
        var migratedFacePhotos = 0;

        // Partition rows that are already inside PhotoLibrary.Root (and already indexed in PhotoLibrary)
        // so we can relocate them in-place via LibraryManager without creating duplicates or re-running AI.
        var externalRows = new List<SyncedMediaRow>(rows.Count);
        var insideByTarget = new Dictionary<string, List<(SyncedMediaRow Row, long LibId)>>(StringComparer.OrdinalIgnoreCase);

        if (libraryManager is not null)
        {
            using var libConn = library.Database.Open();
            foreach (var row in rows)
            {
                if (TryGetRelativePathInsideLibrary(library, row.FullPath, out var existingRel))
                {
                    var existingLibId = libConn.ExecuteScalar<long?>(
                        "SELECT id FROM media WHERE rel_path = @existingRel COLLATE NOCASE AND width > 0",
                        new { existingRel });
                    if (existingLibId is { } libId)
                    {
                        var targetRel = LibraryManager.NormalizeRelativeFolderPath(resolveTargetRelWindows(row));
                        if (!insideByTarget.TryGetValue(targetRel, out var list))
                            insideByTarget[targetRel] = list = [];
                        list.Add((row, libId));
                        continue;
                    }
                }
                externalRows.Add(row);
            }
        }
        else
        {
            externalRows.AddRange(rows);
        }

        foreach (var (targetRel, group) in insideByTarget)
        {
            var moved = await libraryManager!.MoveMediaAsync(
                group.Select(g => g.LibId).ToList(),
                targetFolderId: null,
                targetRelativePath: targetRel,
                cancellationToken);
            if (moved is not null)
            {
                if (targetPathsSet.Add(moved.TargetPath))
                    targetPathsOrdered.Add(moved.TargetPath);
                movedItems.AddRange(moved.Moved);
            }
            foreach (var (row, _) in group)
            {
                insideRemovedRowIds.Add(row.Id);
                touchedDirs.Add(row.DirPath);
            }
        }

        if (insideRemovedRowIds.Count > 0)
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                DeleteSyncedRowsLocked(insideRemovedRowIds);
                foreach (var rid in insideRemovedRowIds)
                    DeleteCachedFiles(rid);
            }
            finally
            {
                ReleaseGate(_writeLock);
            }
        }

        if (externalRows.Count > 0)
        {
            var movedIds = new List<long>(externalRows.Count);

            await _writeLock.WaitAsync(cancellationToken);
            var completedOnDisk = new List<(string From, string To)>(externalRows.Count);
            var externalRemovedRowIds = new List<long>(externalRows.Count);
            try
            {
                var planned = new List<PlannedExternalMove>(externalRows.Count);
                var plannedDestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var row in externalRows)
                {
                    if (!File.Exists(row.FullPath))
                        throw new IOException($"源文件已不存在：{row.FileName}");

                    var targetRel = LibraryManager.NormalizeRelativeFolderPath(resolveTargetRelWindows(row));
                    var targetDirFull = EnsureInsideLibraryRoot(library, library.ToFullPath(targetRel));
                    Directory.CreateDirectory(targetDirFull);

                    var (destName, destFull, isDuplicate) = await PlanDestinationAsync(
                        row.FullPath,
                        targetDirFull,
                        row.FileName,
                        autoRenameOnConflict,
                        plannedDestPaths,
                        cancellationToken);
                    EnsureInsideLibraryRoot(library, destFull);
                    planned.Add(new PlannedExternalMove(row, targetRel, destName, destFull, isDuplicate));
                }

                try
                {
                    foreach (var p in planned)
                    {
                        if (p.IsDuplicate)
                        {
                            if (File.Exists(p.Row.FullPath))
                                _recycleBin(p.Row.FullPath);
                        }
                        else
                        {
                            File.Move(p.Row.FullPath, p.DestFull);
                            completedOnDisk.Add((p.Row.FullPath, p.DestFull));
                        }
                        externalRemovedRowIds.Add(p.Row.Id);
                        touchedDirs.Add(p.Row.DirPath);
                        var displayTarget = p.TargetRelWindows.Replace('\\', '/');
                        if (targetPathsSet.Add(displayTarget))
                            targetPathsOrdered.Add(displayTarget);
                    }
                }
                catch
                {
                    for (var i = completedOnDisk.Count - 1; i >= 0; i--)
                    {
                        try
                        {
                            if (File.Exists(completedOnDisk[i].To) && !File.Exists(completedOnDisk[i].From))
                                File.Move(completedOnDisk[i].To, completedOnDisk[i].From);
                        }
                        catch { /* Best-effort rollback */ }
                    }
                    throw;
                }

                // Delete moved/recycled rows from synced_media BEFORE migrating AI records or firing
                // library.NotifyChanged() so background ContentSearch / PeopleService threads can never
                // pick up the old negative IDs after their AI records are migrated or old cache deleted.
                // Old cached files are kept on disk until TryMigrateCachedImages finishes copying them below.
                if (externalRemovedRowIds.Count > 0)
                    DeleteSyncedRowsLocked(externalRemovedRowIds);

                // Atomically index moved files into PhotoLibrary and migrate cached images + AI data
                // under PhotoLibrary's write lock BEFORE firing library.Changed so background AI loops
                // never see an unmigrated row or re-run recognition.
                var contentMigrations = new List<AiMediaMigration>(planned.Count);
                var faceMigrations = new List<AiMediaMigration>(planned.Count);
                var duplicateContentForgetIds = new List<long>();
                var duplicateFaceForgetIds = new List<long>();
                var duplicateOldFacePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                await library.AcquireWriteLockAsync(cancellationToken);
                try
                {
                    using var libConn = library.Database.Open();
                    var folderIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

                    foreach (var p in planned)
                    {
                        if (!folderIds.TryGetValue(p.TargetRelWindows, out var folderId))
                        {
                            folderId = library.EnsureFolderPath(libConn, p.TargetRelWindows);
                            folderIds[p.TargetRelWindows] = folderId;
                        }

                        var newRelWindows = PhotoLibrary.CombineRelPath(p.TargetRelWindows, p.DestFileName);
                        MovedLibraryRow? libRow;
                        if (p.IsDuplicate)
                        {
                            libRow = libConn.QuerySingleOrDefault<MovedLibraryRow>(
                                "SELECT id AS Id, mtime AS Mtime, image_rev AS ImageRev, hdr AS Hdr FROM media WHERE rel_path = @newRelWindows COLLATE NOCASE",
                                new { newRelWindows });
                            if (libRow is null && File.Exists(p.DestFull))
                                libRow = UpsertMovedFileIntoLibrary(libConn, library, folderId, p.TargetRelWindows, newRelWindows, p.DestFull);
                        }
                        else
                        {
                            libRow = UpsertMovedFileIntoLibrary(libConn, library, folderId, p.TargetRelWindows, newRelWindows, p.DestFull);
                        }

                        var oldPublicId = ToPublicId(p.Row.Id);
                        var dirOwners = BuildDirKeyOwnerMap();
                        var (oldFacePath, oldLegacyFacePath) = ResolveFacePathsForDir(dirOwners, p.Row.DirKey, p.Row.FileName);

                        if (libRow is null)
                        {
                            if (p.IsDuplicate)
                            {
                                duplicateContentForgetIds.Add(oldPublicId);
                                duplicateFaceForgetIds.Add(oldPublicId);
                                duplicateOldFacePaths.Add(oldFacePath);
                                duplicateOldFacePaths.Add(oldLegacyFacePath);
                            }
                            continue;
                        }

                        movedIds.Add(libRow.Id);

                        var migration = new AiMediaMigration(
                            OldMediaId: oldPublicId,
                            NewMediaId: libRow.Id,
                            OldFacePath: oldFacePath,
                            NewRelPath: newRelWindows,
                            NewThumbStamp: libRow.Mtime,
                            NewImageRev: (int)libRow.ImageRev);

                        if (!p.IsDuplicate)
                        {
                            var migratedImages = images is not null && TryMigrateCachedImages(p.Row, libRow, images);
                            if (migratedImages)
                            {
                                libConn.Execute(
                                    "UPDATE media SET thumb_stamp = @Mtime, thumb_error = NULL WHERE id = @Id",
                                    new { libRow.Id, libRow.Mtime });
                            }

                            contentMigrations.Add(migration);
                            faceMigrations.Add(migration);
                        }
                        else
                        {
                            // Duplicate already existed in main library: migrate each AI modality only if
                            // the target doesn't have it yet; otherwise forget the duplicate's negative-ID
                            // entries and drop any stale phone:// path reference from People.json.
                            var targetHasContent = libConn.ExecuteScalar<long>("SELECT COUNT(*) FROM content_vectors WHERE media_id = @Id", new { libRow.Id }) > 0;
                            var targetHasFaces = libConn.ExecuteScalar<long>("SELECT COUNT(*) FROM face_scans WHERE media_id = @Id", new { libRow.Id }) > 0;

                            if (!targetHasContent)
                                contentMigrations.Add(migration);
                            else
                                duplicateContentForgetIds.Add(oldPublicId);

                            if (!targetHasFaces)
                            {
                                faceMigrations.Add(migration);
                            }
                            else
                            {
                                duplicateFaceForgetIds.Add(oldPublicId);
                                duplicateOldFacePaths.Add(oldFacePath);
                                duplicateOldFacePaths.Add(oldLegacyFacePath);
                            }
                        }
                    }

                    if (contentMigrations.Count > 0)
                    {
                        migratedVectors = content is not null
                            ? content.MigrateMedia(contentMigrations)
                            : ContentSearch.MigrateMediaInDatabase(libConn, contentMigrations);
                    }

                    if (faceMigrations.Count > 0)
                    {
                        migratedFacePhotos = people is not null
                            ? people.MigrateMedia(faceMigrations)
                            : PeopleService.MigrateMediaInDatabase(libConn, peopleStore, faceMigrations);
                    }

                    if (duplicateContentForgetIds.Count > 0)
                    {
                        if (content is not null)
                            content.Forget(duplicateContentForgetIds);
                        else
                            ContentSearch.ForgetInDatabase(libConn, duplicateContentForgetIds);
                    }

                    if (duplicateFaceForgetIds.Count > 0)
                    {
                        if (people is not null)
                            people.Forget(duplicateFaceForgetIds);
                        else
                            PeopleService.ForgetInDatabase(libConn, duplicateFaceForgetIds);
                    }

                    if (duplicateOldFacePaths.Count > 0)
                        peopleStore?.RemovePaths(duplicateOldFacePaths);

                    PhotoLibrary.RefreshFolderStatistics(libConn);
                    library.Database.Reads.Invalidate();
                }
                finally
                {
                    library.ReleaseWriteLock();
                }

                // Clean up leftover old cached files now that TryMigrateCachedImages has finished copying them.
                foreach (var rid in externalRemovedRowIds)
                    DeleteCachedFiles(rid);
            }
            finally
            {
                ReleaseGate(_writeLock);
            }

            if (movedIds.Count > 0)
                movedItems.AddRange(library.GetMediaItems(movedIds));

            library.NotifyChanged();
        }

        RefreshExternalDirectories(touchedDirs);
        NotifyChanged();

        return new MoveCoreResult(targetPathsOrdered, movedItems, migratedVectors, migratedFacePhotos);
    }

    private void DeleteSyncedRowsLocked(IReadOnlyList<long> rowIds)
    {
        if (rowIds.Count == 0)
            return;
        using var connection = OpenConnection();
        using var tx = connection.BeginTransaction();
        foreach (var chunk in rowIds.Chunk(500))
            connection.Execute($"DELETE FROM synced_media WHERE id IN ({string.Join(',', chunk)})", transaction: tx);
        tx.Commit();
    }

    private MovedLibraryRow? UpsertMovedFileIntoLibrary(
        SqliteConnection libConn,
        PhotoLibrary library,
        long folderId,
        string targetRelWindows,
        string newRelWindows,
        string destFull)
    {
        if (!MediaTypes.TryGetFormat(Path.GetFileName(destFull), out var format))
            return null;
        var fileInfo = new FileInfo(destFull);
        var mtime = fileInfo.LastWriteTimeUtc.Ticks;
        var pending = new PhotoLibrary.PendingFile(
            newRelWindows,
            destFull,
            folderId,
            targetRelWindows,
            format,
            fileInfo.Length,
            mtime,
            Companion: null);
        var info = _inspector.Inspect(destFull, format);
        var mediaRow = MediaRow.Create(pending, info, library.FolderDate(targetRelWindows));
        libConn.Execute(MediaRow.UpsertSql, mediaRow);
        return libConn.QuerySingleOrDefault<MovedLibraryRow>(
            "SELECT id AS Id, mtime AS Mtime, image_rev AS ImageRev, hdr AS Hdr FROM media WHERE rel_path = @newRelWindows COLLATE NOCASE",
            new { newRelWindows });
    }

    private bool TryMigrateCachedImages(SyncedMediaRow sourceRow, MovedLibraryRow targetRow, ImageService images)
    {
        if (sourceRow.ThumbStamp != sourceRow.Mtime)
            return false;

        var srcThumb = PathOf(sourceRow.Id, ImageVariant.Thumb, false);
        var srcPreview = PathOf(sourceRow.Id, ImageVariant.Preview, sourceRow.Hdr);
        var srcHdrThumb = sourceRow.Hdr ? PathOf(sourceRow.Id, ImageVariant.HdrThumb, true) : null;

        if (!File.Exists(srcThumb) || !File.Exists(srcPreview))
            return false;
        var targetHdr = targetRow.Hdr != 0;
        if (targetHdr && (!sourceRow.Hdr || srcHdrThumb is null || !File.Exists(srcHdrThumb)))
            return false;

        try
        {
            CopyCachedFile(srcThumb, images.ThumbPathOf(targetRow.Id));
            CopyCachedFile(srcPreview, images.PreviewPathOf(targetRow.Id, targetHdr));
            if (targetHdr && srcHdrThumb is not null)
                CopyCachedFile(srcHdrThumb, images.PathOf(new MediaRecord { Id = targetRow.Id, Hdr = true }, ImageVariant.HdrThumb));

            var srcOriginal = OriginalPathOf(sourceRow.Id);
            if (File.Exists(srcOriginal))
                CopyCachedFile(srcOriginal, images.OriginalPathOf(targetRow.Id));

            return true;
        }
        catch (IOException ex)
        {
            Log.ZLogWarning($"Could not migrate cached images for synced media {sourceRow.Id} -> {targetRow.Id}: {ex.Message}");
            return false;
        }
    }

    private static void CopyCachedFile(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
    }

    private static async Task<(string FileName, string FullPath, bool IsDuplicate)> PlanDestinationAsync(
        string sourceFull,
        string targetDirFull,
        string desiredName,
        bool autoRenameOnConflict,
        HashSet<string> plannedDestPaths,
        CancellationToken cancellationToken)
    {
        var firstFull = Path.Combine(targetDirFull, desiredName);
        if (!autoRenameOnConflict)
        {
            if (!plannedDestPaths.Add(firstFull) || File.Exists(firstFull) || Directory.Exists(firstFull))
                throw new IOException($"目标文件夹中已存在同名文件“{desiredName}”。");
            return (desiredName, firstFull, false);
        }

        var stem = Path.GetFileNameWithoutExtension(desiredName);
        var ext = Path.GetExtension(desiredName);
        var srcSize = new FileInfo(sourceFull).Length;
        string? srcHash = null;

        for (var attempt = 1; attempt <= 9999; attempt++)
        {
            var candidateName = attempt == 1 ? desiredName : $"{stem}_{attempt}{ext}";
            var candidateFull = Path.Combine(targetDirFull, candidateName);
            if (!plannedDestPaths.Contains(candidateFull) && !File.Exists(candidateFull) && !Directory.Exists(candidateFull))
            {
                plannedDestPaths.Add(candidateFull);
                return (candidateName, candidateFull, false);
            }

            if (File.Exists(candidateFull) && new FileInfo(candidateFull).Length == srcSize)
            {
                srcHash ??= await ComputeSha256Async(sourceFull, cancellationToken);
                var existingHash = await ComputeSha256Async(candidateFull, cancellationToken);
                if (string.Equals(srcHash, existingHash, StringComparison.OrdinalIgnoreCase))
                    return (candidateName, candidateFull, true);
            }
        }

        throw new IOException($"目标目录中存在过多同名文件，无法整理“{desiredName}”。");
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        var bytes = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(bytes);
    }

    public async Task<MediaItem?> RotateAsync(long publicId, int clockwiseDegrees, CancellationToken cancellationToken = default)
    {
        if (clockwiseDegrees % 90 != 0)
            throw new ArgumentOutOfRangeException(nameof(clockwiseDegrees), "Rotation must be a multiple of 90 degrees.");
        if (!TryToRowId(publicId, out var rowId))
            return null;

        var turns = (clockwiseDegrees / 90 % 4 + 4) % 4;
        string? touchedDir = null;
        MediaItem? updated = null;

        if (!TryBeginOperation(out var op, out _))
            throw new ObjectDisposedException(nameof(SyncedPhoneLibrary));
        using (op)
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                var row = GetRow(rowId);
                if (row is not { Width: > 0 })
                    return null;
                if (turns == 0)
                    return GetMediaItems([publicId]).FirstOrDefault();
                var format = (MediaFormat)row.Format;
                if (row.Kind != (int)MediaKind.Photo || !LosslessRotation.Supports(format))
                    throw new NotSupportedException($"{format} files cannot be rotated losslessly.");

                var file = new FileInfo(row.FullPath);
                if (!file.Exists || file.Length != row.Size || file.LastWriteTimeUtc.Ticks != row.Mtime)
                    throw new IOException("The file changed since it was indexed.");

                var orientation = await Task.Run(() => LosslessRotation.RotateFile(row.FullPath, format, turns * 90), cancellationToken);
                var swap = turns % 2 == 1;
                var newSize = new FileInfo(row.FullPath).Length;

                using (var connection = OpenConnection())
                {
                    connection.Execute("""
                        UPDATE synced_media
                        SET orientation = @orientation, width = @width, height = @height, size = @size,
                            edit_count = edit_count + 1, image_rev = image_rev + 1, thumb_stamp = 0, thumb_error = NULL
                        WHERE id = @id
                        """, new
                    {
                        id = row.Id,
                        orientation,
                        width = swap ? row.Height : row.Width,
                        height = swap ? row.Width : row.Height,
                        size = newSize,
                    });
                }

                DeleteCachedFiles(row.Id);
                touchedDir = row.DirPath;
                updated = GetMediaItems([publicId]).FirstOrDefault();
            }
            finally
            {
                ReleaseGate(_writeLock);
            }
        }

        if (touchedDir is not null)
        {
            RefreshExternalDirectories([touchedDir]);
            NotifyChanged();
            WakeRender();
        }

        return updated;
    }

    #endregion

    #region Reconcile

    public async Task ReconcileAllAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return;
        var resolved = ResolveConfiguredDevices();
        var dirs = resolved
            .SelectMany(d => d.Categories)
            .Select(c => c.Directory)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var dir in dirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReconcileDirectoryAsync(dir, cancellationToken);
        }
    }

    public async Task ReconcileDirectoryAsync(string directory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || !TryBeginOperation(out var op, out var stopToken))
            return;

        using (op)
        {
            using var linked = cancellationToken.CanBeCanceled && cancellationToken != stopToken
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopToken)
                : null;
            var token = linked?.Token ?? stopToken;
            var fullDir = Path.GetFullPath(directory);
            var dirKey = PhotoSyncService.ComputeDirectoryKey(fullDir);

            try
            {
                while (true)
                {
                    if (_disposed)
                        return;
                    token.ThrowIfCancellationRequested();

                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var existing = _indexingDirs.GetOrAdd(dirKey, tcs.Task);
                    if (ReferenceEquals(existing, tcs.Task))
                    {
                        await RunReconcileDirectoryCoreAsync(fullDir, dirKey, tcs, token);
                        return;
                    }

                    var completedByOwner = await existing.WaitAsync(token);
                    if (completedByOwner || _disposed)
                        return;
                }
            }
            catch (OperationCanceledException) when (_disposed && !cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private async Task RunReconcileDirectoryCoreAsync(
        string fullDir,
        string dirKey,
        TaskCompletionSource<bool> tcs,
        CancellationToken cancellationToken)
    {
        var anyChanges = false;
        var completed = false;
        try
        {
            if (!Directory.Exists(fullDir))
            {
                anyChanges = await RemoveDirectoryRowsAsync(dirKey, cancellationToken);
                _reconciledDirs.TryRemove(dirKey, out _);
                completed = true;
                return;
            }

            // Snapshot current DB rows for this directory.
            Dictionary<string, ExistingRow> existing;
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                using var connection = OpenConnection();
                existing = connection.Query<ExistingRow>(
                        "SELECT id AS Id, file_name AS FileName, size AS Size, mtime AS Mtime FROM synced_media WHERE dir_key = @dirKey",
                        new { dirKey })
                    .ToDictionary(r => r.FileName, StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                ReleaseGate(_writeLock);
            }

            // Enumerate top-level media files (matching FileSyncEngine's IncludeSubdirectories = false).
            FileInfo[] diskFiles;
            try
            {
                diskFiles = new DirectoryInfo(fullDir).GetFiles();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.ZLogWarning($"Could not enumerate synced directory {fullDir}: {ex.Message}");
                completed = true;
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new List<PendingSyncFile>();
            foreach (var file in diskFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (MediaTypes.IsIgnoredFile(file.Name))
                    continue;
                if (!MediaTypes.TryGetFormat(file.Name, out var format))
                    continue;

                seen.Add(file.Name);
                var mtime = file.LastWriteTimeUtc.Ticks;
                if (existing.TryGetValue(file.Name, out var prev) && prev.Size == file.Length && prev.Mtime == mtime)
                    continue;

                pending.Add(new PendingSyncFile(file.Name, file.FullName, format, file.Length, mtime));
            }

            var removedRows = existing.Values
                .Where(r => !seen.Contains(r.FileName))
                .ToList();
            var removedIds = removedRows.Select(r => r.Id).ToList();

            if (removedIds.Count > 0)
            {
                await _writeLock.WaitAsync(cancellationToken);
                try
                {
                    using var connection = OpenConnection();
                    using var tx = connection.BeginTransaction();
                    foreach (var chunk in removedIds.Chunk(500))
                        connection.Execute($"DELETE FROM synced_media WHERE id IN ({string.Join(',', chunk)})", transaction: tx);
                    tx.Commit();
                }
                finally
                {
                    ReleaseGate(_writeLock);
                }

                foreach (var rid in removedIds)
                    DeleteCachedFiles(rid);
                var dirOwners = BuildDirKeyOwnerMap();
                var removedFacePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in removedRows)
                {
                    var (canonical, legacy) = ResolveFacePathsForDir(dirOwners, dirKey, r.FileName);
                    removedFacePaths.Add(canonical);
                    removedFacePaths.Add(legacy);
                }
                _peopleStore?.RemovePaths(removedFacePaths);
                MediaRemoved?.Invoke(removedIds.Select(ToPublicId).ToList());
                anyChanges = true;
            }

            if (pending.Count > 0)
            {
                // Newest files first so recent phone photos appear immediately during a large initial scan.
                pending.Sort((a, b) => b.Mtime.CompareTo(a.Mtime));
                var batch = new ConcurrentBag<SyncedUpsertRow>();
                var pendingCount = 0;

                await Parallel.ForEachAsync(
                    pending,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                    async (file, ct) =>
                    {
                        var info = _inspector.Inspect(file.FullPath, file.Format);
                        var fileTime = new DateTime(file.Mtime, DateTimeKind.Utc).ToLocalTime();
                        var (taken, source) = MediaRow.ResolveTaken(info, file.FileName, PartialDate.None, fileTime);
                        batch.Add(new SyncedUpsertRow
                        {
                            DirKey = dirKey,
                            DirPath = fullDir,
                            FileName = file.FileName,
                            Format = (int)file.Format,
                            Kind = (int)MediaTypes.KindOf(file.Format),
                            Size = file.Size,
                            Mtime = file.Mtime,
                            Width = info.Width,
                            Height = info.Height,
                            Orientation = info.Orientation,
                            TakenAt = taken.ToString(MediaRow.TakenFormat),
                            TakenSource = (int)source,
                            DurationMs = info.DurationMs,
                            Make = info.Make,
                            Model = info.Model,
                            Lens = info.Lens,
                            FNumber = info.FNumber,
                            ExposureTime = info.ExposureTime,
                            Iso = info.Iso,
                            FocalLength = info.FocalLength,
                            Latitude = info.Latitude,
                            Longitude = info.Longitude,
                            VideoCodec = info.VideoCodec,
                            AudioCodec = info.AudioCodec,
                            Hdr = info.Hdr,
                        });

                        if (Interlocked.Increment(ref pendingCount) % BatchCommitSize == 0)
                        {
                            await FlushBatchAsync(batch, ct);
                            anyChanges = true;
                            NotifyChanged();
                        }
                    });

                if (!batch.IsEmpty)
                {
                    await FlushBatchAsync(batch, cancellationToken);
                    anyChanges = true;
                }
            }

            _reconciledDirs[dirKey] = 0;
            completed = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed)
        {
            // Normal shutdown or cancellation.
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to reconcile synced phone directory {fullDir}");
            completed = true;
        }
        finally
        {
            _indexingDirs.TryRemove(KeyValuePair.Create(dirKey, tcs.Task));
            tcs.TrySetResult(completed);
            if (anyChanges && !_disposed)
            {
                NotifyChanged();
                WakeRender();
            }
        }
    }

    private async Task FlushBatchAsync(ConcurrentBag<SyncedUpsertRow> bag, CancellationToken cancellationToken)
    {
        var items = new List<SyncedUpsertRow>();
        while (bag.TryTake(out var item))
            items.Add(item);
        if (items.Count == 0)
            return;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            using var connection = OpenConnection();
            using var tx = connection.BeginTransaction();
            connection.Execute(SyncedUpsertSql, items, tx);
            tx.Commit();
        }
        finally
        {
            ReleaseGate(_writeLock);
        }
    }

    private async Task<bool> RemoveDirectoryRowsAsync(string dirKey, CancellationToken cancellationToken)
    {
        List<(long Id, string FileName)> removed;
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            using var connection = OpenConnection();
            removed = connection.Query<(long, string)>("SELECT id, file_name FROM synced_media WHERE dir_key = @dirKey", new { dirKey }).AsList();
            if (removed.Count == 0)
                return false;
            connection.Execute("DELETE FROM synced_media WHERE dir_key = @dirKey", new { dirKey });
        }
        finally
        {
            ReleaseGate(_writeLock);
        }

        foreach (var (id, _) in removed)
            DeleteCachedFiles(id);
        MediaRemoved?.Invoke(removed.Select(r => ToPublicId(r.Id)).ToList());
        return true;
    }

    private void OnSyncDirectoryChanged(SyncDirectoryChange change)
    {
        if (_disposed || string.IsNullOrWhiteSpace(change.NormalizedDirectory))
            return;
        ScheduleDirectoryReconcile(change.NormalizedDirectory);
    }

    private void OnSyncStatusChanged()
    {
        if (_disposed)
            return;
        NotifyChanged();
    }

    private void ScheduleDirectoryReconcile(string directory)
    {
        if (_disposed)
            return;
        var fullDir = Path.GetFullPath(directory);
        var cts = new CancellationTokenSource();
        CancellationTokenSource? oldCts = null;
        _debounce.AddOrUpdate(fullDir, cts, (_, old) =>
        {
            oldCts = old;
            return cts;
        });
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { }
        }

        if (!StartBackgroundWork(async stopToken =>
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, stopToken);
                await Task.Delay(WatcherDebounce, linked.Token);
                await ReconcileDirectoryAsync(fullDir, linked.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                _debounce.TryRemove(KeyValuePair.Create(fullDir, cts));
                cts.Dispose();
            }
        }))
        {
            _debounce.TryRemove(KeyValuePair.Create(fullDir, cts));
            cts.Dispose();
        }
    }

    #endregion

    #region Source Resolution

    private sealed record ResolvedCategory(SyncCategory Category, string Directory, string DirKey);

    private sealed record ResolvedDevice(
        string DeviceId,
        string DeviceName,
        bool SyncActive,
        string StatusText,
        IReadOnlyList<ResolvedCategory> Categories);

    private IReadOnlyList<ResolvedDevice> ResolveConfiguredDevices()
    {
#if DEBUG
        IReadOnlyList<SyncedPhoneTestDevice>? testDevices;
        lock (_testOverrideGate)
            testDevices = _testDevicesOverride;
        if (testDevices is not null)
        {
            var overridden = new List<ResolvedDevice>(testDevices.Count);
            foreach (var d in testDevices)
            {
                var cats = new List<ResolvedCategory>(2);
                if (!string.IsNullOrWhiteSpace(d.PhotosDirectory))
                {
                    var full = Path.GetFullPath(d.PhotosDirectory);
                    cats.Add(new ResolvedCategory(SyncCategory.Photos, full, PhotoSyncService.ComputeDirectoryKey(full)));
                }
                if (!string.IsNullOrWhiteSpace(d.ScreenshotsDirectory))
                {
                    var full = Path.GetFullPath(d.ScreenshotsDirectory);
                    cats.Add(new ResolvedCategory(SyncCategory.Screenshots, full, PhotoSyncService.ComputeDirectoryKey(full)));
                }
                if (cats.Count > 0)
                    overridden.Add(new ResolvedDevice(d.DeviceId, d.DeviceName, d.SyncActive, d.StatusText, cats));
            }
            return overridden;
        }

        if (_sync.IsSyncRootOverridden && _sync.SyncRootOverride is { } testRoot)
        {
            var cats = new List<ResolvedCategory>(2);
            foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
            {
                var dir = Path.GetFullPath(Path.Combine(testRoot, PhotoSyncService.CategorySubfolder(category)));
                cats.Add(new ResolvedCategory(category, dir, PhotoSyncService.ComputeDirectoryKey(dir)));
            }
            return [new ResolvedDevice("__test__", "测试手机", SyncActive: false, StatusText: "测试同步目录", cats)];
        }
#endif

        var settings = _getSettings();
        if (!settings.PhoneSyncEnabled)
            return [];

        var paired = _getDevices();
        var pairedById = paired.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var statusesById = _sync.GetStatuses().ToDictionary(s => s.DeviceId, StringComparer.Ordinal);

        var result = new List<ResolvedDevice>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var coveredDirSignatures = new HashSet<string>(StringComparer.Ordinal);

        // 1. Explicit per-device configured sync folders first (preserve user configuration order).
        foreach (var cfg in settings.DeviceSyncFolders ?? [])
        {
            if (string.IsNullOrWhiteSpace(cfg.DeviceId))
                continue;
            if (string.IsNullOrWhiteSpace(cfg.PhotosDirectory) && string.IsNullOrWhiteSpace(cfg.ScreenshotsDirectory))
                continue;
            if (!seenIds.Add(cfg.DeviceId))
                continue;

            pairedById.TryGetValue(cfg.DeviceId, out var device);
            statusesById.TryGetValue(cfg.DeviceId, out var status);
            var name = !string.IsNullOrWhiteSpace(device?.Name)
                ? device.Name
                : !string.IsNullOrWhiteSpace(status?.DeviceName)
                    ? status.DeviceName
                    : cfg.DeviceId;

            var cats = BuildCategoriesForDevice(cfg.DeviceId, name, onlyExisting: false);
            if (cats.Count > 0)
            {
                coveredDirSignatures.Add(BuildCategorySignature(cats));
                result.Add(new ResolvedDevice(
                    cfg.DeviceId,
                    name,
                    status?.Active ?? false,
                    FormatStatusText(status),
                    cats));
            }
        }

        // 2. Paired phone devices using global/default sync directories (under PhotoRoot or custom global paths):
        //    include only categories that exist on disk, and deduplicate phones sharing the exact same directories.
        foreach (var device in paired
                     .Where(d => string.Equals(d.Role, "phone", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(d => statusesById.ContainsKey(d.Id))
                     .ThenByDescending(d => d.LastSeenAt ?? d.CreatedAt)
                     .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(d => d.Id, StringComparer.Ordinal))
        {
            if (!seenIds.Add(device.Id))
                continue;

            var cats = BuildCategoriesForDevice(device.Id, device.Name, onlyExisting: true);
            if (cats.Count == 0)
                continue;
            if (!coveredDirSignatures.Add(BuildCategorySignature(cats)))
                continue;

            statusesById.TryGetValue(device.Id, out var status);
            result.Add(new ResolvedDevice(
                device.Id,
                string.IsNullOrWhiteSpace(device.Name) ? device.Id : device.Name,
                status?.Active ?? false,
                FormatStatusText(status),
                cats));
        }

        return result;
    }

    private static string BuildCategorySignature(IReadOnlyList<ResolvedCategory> cats) =>
        string.Join("|", cats.OrderBy(c => c.Category).Select(c => $"{(int)c.Category}:{c.DirKey}"));

    private List<ResolvedCategory> BuildCategoriesForDevice(string deviceId, string deviceName, bool onlyExisting)
    {
        var settings = _getSettings();
        var cats = new List<ResolvedCategory>(2);
        foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
        {
            var isExplicit = settings.GetExplicitDevicePhoneSyncDirectory(deviceId, category).Length > 0;
            var dir = _sync.ResolveDirectory(deviceId, deviceName, category, createFallbackIfRootExists: false);
            var requireExisting = onlyExisting || !isExplicit;
            if (!string.IsNullOrWhiteSpace(dir) && (!requireExisting || Directory.Exists(dir)))
            {
                var full = Path.GetFullPath(dir);
                cats.Add(new ResolvedCategory(category, full, PhotoSyncService.ComputeDirectoryKey(full)));
            }
        }
        return cats;
    }

    private (ResolvedDevice Device, ResolvedCategory Category)? FindCategory(string deviceId, SyncCategory category)
    {
        foreach (var dev in ResolveConfiguredDevices())
        {
            if (!string.Equals(dev.DeviceId, deviceId, StringComparison.Ordinal))
                continue;
            foreach (var cat in dev.Categories)
            {
                if (cat.Category == category)
                    return (dev, cat);
            }
        }
        return null;
    }

    private string? DescribeSourceOfDirectory(string dirKey)
    {
        foreach (var dev in ResolveConfiguredDevices())
        {
            foreach (var cat in dev.Categories)
            {
                if (string.Equals(cat.DirKey, dirKey, StringComparison.Ordinal))
                    return $"{dev.DeviceName} · {CategoryLabel(cat.Category)}";
            }
        }
        return null;
    }

    private static string FormatStatusText(DeviceSyncStatus? status)
    {
        if (status is { Active: true })
            return status.Total > 0 ? $"正在同步 {status.Done}/{status.Total}" : "正在同步…";
        if (status is { Error.Length: > 0 })
            return $"上次同步出错：{status.Error}";
        if (status is { LastCompletedAt: { } completed })
            return $"上次同步 {completed:MM-dd HH:mm}";
        return "已就绪";
    }

    #endregion

    #region Helpers & SQLite

    private void InitializeDatabase()
    {
        using var connection = OpenConnection();
        var version = connection.ExecuteScalar<int>("PRAGMA user_version;");
        if (version == SchemaVersion)
            return;

        if (version == 1)
        {
            using var upgrade = connection.BeginTransaction();
            connection.Execute("ALTER TABLE synced_media ADD COLUMN thumb_error TEXT; PRAGMA user_version = 2;", transaction: upgrade);
            upgrade.Commit();
            return;
        }

        connection.Execute("""
            DROP TABLE IF EXISTS synced_media;
            CREATE TABLE synced_media (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                dir_key       TEXT NOT NULL,
                dir_path      TEXT NOT NULL,
                file_name     TEXT NOT NULL,
                format        INTEGER NOT NULL,
                kind          INTEGER NOT NULL,
                size          INTEGER NOT NULL,
                mtime         INTEGER NOT NULL,
                width         INTEGER NOT NULL,
                height        INTEGER NOT NULL,
                orientation   INTEGER NOT NULL,
                taken_at      TEXT NOT NULL,
                taken_source  INTEGER NOT NULL,
                duration_ms   INTEGER NOT NULL,
                make          TEXT,
                model         TEXT,
                lens          TEXT,
                f_number      REAL,
                exposure_time TEXT,
                iso           INTEGER,
                focal_length  REAL,
                latitude      REAL,
                longitude     REAL,
                video_codec   TEXT,
                audio_codec   TEXT,
                hdr           INTEGER NOT NULL,
                thumb_stamp   INTEGER NOT NULL DEFAULT 0,
                thumb_error   TEXT,
                edit_count    INTEGER NOT NULL DEFAULT 0,
                image_rev     INTEGER NOT NULL DEFAULT 0,
                UNIQUE(dir_key, file_name)
            );
            CREATE INDEX synced_media_dir_taken ON synced_media(dir_key, taken_at DESC, id DESC);
            """);
        connection.Execute($"PRAGMA user_version = {SchemaVersion};");
    }

    private HashSet<string> GetActiveExternalDirKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dev in ResolveConfiguredDevices())
        {
            foreach (var cat in dev.Categories)
                keys.Add(cat.DirKey);
        }

        return keys;
    }

    private static bool TryGetRelativePathInsideLibrary(PhotoLibrary library, string fullPath, out string relPath)
    {
        if (string.IsNullOrWhiteSpace(library.Root))
        {
            relPath = "";
            return false;
        }
        var libraryRoot = Path.GetFullPath(library.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = libraryRoot + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(fullPath);
        if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            relPath = full[rootPrefix.Length..];
            return true;
        }

        relPath = "";
        return false;
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=10000;");
        return connection;
    }

    private Dictionary<string, DirStats> QueryDirectoryStats(IReadOnlyList<string> dirKeys)
    {
        var map = new Dictionary<string, DirStats>(StringComparer.Ordinal);
        if (dirKeys.Count == 0)
            return map;

        using var connection = OpenConnection();
        foreach (var dirKey in dirKeys)
        {
            var count = connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM synced_media WHERE dir_key = @dirKey AND width > 0",
                new { dirKey });
            if (count == 0)
            {
                map[dirKey] = default;
                continue;
            }
            var cover = connection.QuerySingleOrDefault<CoverRow>("""
                SELECT id AS Id, mtime / 10000000 + edit_count AS Version, hdr AS Hdr, image_rev AS ImageRev
                FROM synced_media
                WHERE dir_key = @dirKey AND width > 0
                ORDER BY taken_at DESC, id DESC
                LIMIT 1
                """, new { dirKey });
            map[dirKey] = new DirStats(count, cover?.Id, cover?.Version ?? 0, cover?.Hdr ?? false, cover?.ImageRev ?? 0);
        }

        return map;
    }

    private SyncedMediaRow? GetRow(long rowId)
    {
        using var connection = OpenConnection();
        return connection.QuerySingleOrDefault<SyncedMediaRow>($"SELECT {RowColumns} FROM synced_media WHERE id = @rowId", new { rowId });
    }

    private string PathOf(long rowId, ImageVariant variant, bool hdr) => variant switch
    {
        ImageVariant.Thumb => Path.Combine(_imagesRoot, Bucket(rowId), $"{rowId}.t.webp"),
        ImageVariant.HdrThumb => Path.Combine(_imagesRoot, Bucket(rowId), $"{rowId}.t.jpg"),
        _ => Path.Combine(_imagesRoot, Bucket(rowId), hdr ? $"{rowId}.p.jpg" : $"{rowId}.p.webp"),
    };

    private string OriginalPathOf(long rowId) => Path.Combine(_originalsRoot, Bucket(rowId), $"{rowId}.jpg");

    private static string Bucket(long rowId) => (rowId % 1000).ToString("D3");

    private static string ContentTypeForImagePath(string path) =>
        path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "image/webp";

    private void DeleteCachedFiles(long rowId)
    {
        foreach (var path in new[]
                 {
                     PathOf(rowId, ImageVariant.Thumb, false),
                     PathOf(rowId, ImageVariant.HdrThumb, true),
                     PathOf(rowId, ImageVariant.Preview, false),
                     PathOf(rowId, ImageVariant.Preview, true),
                     OriginalPathOf(rowId),
                 })
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { /* Best effort */ }
        }
    }

    private void RefreshExternalDirectories(IEnumerable<string> directories)
    {
        foreach (var dir in directories)
        {
            if (Directory.Exists(dir))
            {
                try { _sync.Engine.GetManifest(dir, sinceRevision: null, forceRefresh: true); }
                catch { /* Best effort */ }
            }
        }
    }

    private static string EnsureInsideLibraryRoot(PhotoLibrary library, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(library.Root))
            throw new InvalidOperationException(PhotoOrganizeRules.PhotoRootNotConfiguredMessage);
        var full = Path.GetFullPath(fullPath);
        var rootWithSep = library.Root.EndsWith(Path.DirectorySeparatorChar) ? library.Root : library.Root + Path.DirectorySeparatorChar;
        if (!full.Equals(library.Root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("路径不能超出照片库根目录。");
        return full;
    }

    private static void MoveFileOnDisk(string oldFull, string newFull, bool caseOnly)
    {
        if (!caseOnly)
        {
            File.Move(oldFull, newFull);
            return;
        }
        var temp = Path.Combine(Path.GetDirectoryName(oldFull)!, $".jeek_rename_{Guid.NewGuid():N}.tmp");
        File.Move(oldFull, temp);
        try
        {
            File.Move(temp, newFull);
        }
        catch
        {
            if (File.Exists(temp) && !File.Exists(oldFull))
                File.Move(temp, oldFull);
            throw;
        }
    }

    private static string? SniffImageType(string path)
    {
        Span<byte> header = stackalloc byte[12];
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                return null;
        }
        catch (IOException) { return null; }

        if (header[0] == 0x89 && header[1] == (byte)'P' && header[2] == (byte)'N' && header[3] == (byte)'G')
            return "image/png";
        if (header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'8')
            return "image/gif";
        if (header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
            && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
            return "image/webp";
        if (header[0] == (byte)'B' && header[1] == (byte)'M')
            return "image/bmp";
        return null;
    }

    private void NotifyChanged()
    {
        if (!_disposed)
            Changed?.Invoke();
    }

    private readonly record struct DirStats(int Count, long? CoverRowId, long CoverVersion, bool CoverHdr, int CoverImageRev);

    internal sealed record CoverRow(long Id, long Version, bool Hdr, int ImageRev);

    internal sealed record AiCandidateRow(long Id, string DirKey, string FileName, long ThumbStamp, long ImageRev, long Hdr, string TakenAt);

    internal sealed record ExistingRow(long Id, string FileName, long Size, long Mtime);

    private sealed record PendingSyncFile(string FileName, string FullPath, MediaFormat Format, long Size, long Mtime);

    private const string ItemColumns = """
        id AS Id, kind AS Kind, width AS Width, height AS Height, taken_at AS TakenAt, duration_ms AS DurationMs,
        mtime / 10000000 + edit_count AS Version, hdr AS Hdr, size AS Size, image_rev AS ImageRev
        """;

    private const string RowColumns = """
        id AS Id, dir_key AS DirKey, dir_path AS DirPath, file_name AS FileName, format AS Format, kind AS Kind,
        size AS Size, mtime AS Mtime, width AS Width, height AS Height, orientation AS Orientation, taken_at AS TakenAt,
        taken_source AS TakenSource, duration_ms AS DurationMs, make AS Make, model AS Model, lens AS Lens,
        f_number AS FNumber, exposure_time AS ExposureTime, iso AS Iso, focal_length AS FocalLength,
        latitude AS Latitude, longitude AS Longitude, thumb_stamp AS ThumbStamp,
        video_codec AS VideoCodec, audio_codec AS AudioCodec, hdr AS Hdr, image_rev AS ImageRev, edit_count AS EditCount
        """;

    private const string SyncedUpsertSql = """
        INSERT INTO synced_media(dir_key, dir_path, file_name, format, kind, size, mtime, width, height, orientation,
                                 taken_at, taken_source, duration_ms, make, model, lens, f_number, exposure_time, iso,
                                 focal_length, latitude, longitude, video_codec, audio_codec, hdr)
        VALUES (@DirKey, @DirPath, @FileName, @Format, @Kind, @Size, @Mtime, @Width, @Height, @Orientation,
                @TakenAt, @TakenSource, @DurationMs, @Make, @Model, @Lens, @FNumber, @ExposureTime, @Iso,
                @FocalLength, @Latitude, @Longitude, @VideoCodec, @AudioCodec, @Hdr)
        ON CONFLICT(dir_key, file_name) DO UPDATE SET
            dir_path = excluded.dir_path, format = excluded.format, kind = excluded.kind, size = excluded.size,
            mtime = excluded.mtime, width = excluded.width, height = excluded.height, orientation = excluded.orientation,
            taken_at = excluded.taken_at, taken_source = excluded.taken_source, duration_ms = excluded.duration_ms,
            make = excluded.make, model = excluded.model, lens = excluded.lens, f_number = excluded.f_number,
            exposure_time = excluded.exposure_time, iso = excluded.iso, focal_length = excluded.focal_length,
            latitude = excluded.latitude, longitude = excluded.longitude, video_codec = excluded.video_codec,
            audio_codec = excluded.audio_codec,
            thumb_stamp = CASE WHEN synced_media.hdr = excluded.hdr THEN synced_media.thumb_stamp ELSE 0 END,
            thumb_error = NULL,
            hdr = excluded.hdr
        """;

    internal sealed class SyncedMediaItemRow
    {
        public long Id { get; init; }
        public int Kind { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public string TakenAt { get; init; } = "";
        public long DurationMs { get; init; }
        public long Version { get; init; }
        public bool Hdr { get; init; }
        public long Size { get; init; }
        public int ImageRev { get; init; }

        public MediaItem ToMediaItem() => new()
        {
            Id = ToPublicId(Id),
            Kind = (MediaKind)Kind,
            Width = Width,
            Height = Height,
            TakenAt = TakenAt,
            DurationMs = DurationMs,
            Version = Version,
            Hdr = Hdr,
            Size = Size,
            ImageRev = ImageRev,
            Favorite = false,
        };
    }

    internal sealed class SyncedMediaRow
    {
        public long Id { get; init; }
        public string DirKey { get; init; } = "";
        public string DirPath { get; init; } = "";
        public string FileName { get; init; } = "";
        public int Format { get; init; }
        public int Kind { get; init; }
        public long Size { get; init; }
        public long Mtime { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int Orientation { get; init; }
        public string TakenAt { get; init; } = "";
        public int TakenSource { get; init; }
        public long DurationMs { get; init; }
        public string? Make { get; init; }
        public string? Model { get; init; }
        public string? Lens { get; init; }
        public double? FNumber { get; init; }
        public string? ExposureTime { get; init; }
        public int? Iso { get; init; }
        public double? FocalLength { get; init; }
        public double? Latitude { get; init; }
        public double? Longitude { get; init; }
        public long ThumbStamp { get; init; }
        public string? VideoCodec { get; init; }
        public string? AudioCodec { get; init; }
        public bool Hdr { get; init; }
        public int ImageRev { get; init; }
        public int EditCount { get; init; }

        public string FullPath => Path.Combine(DirPath, FileName);
        public long Version => Mtime / TimeSpan.TicksPerSecond + EditCount;

        public MediaRecord ToMediaRecord() => new()
        {
            Id = ToPublicId(Id),
            FolderId = 0,
            RelPath = FileName,
            FileName = FileName,
            Format = Format,
            Kind = Kind,
            Size = Size,
            Mtime = Mtime,
            Width = Width,
            Height = Height,
            Orientation = Orientation,
            TakenAt = TakenAt,
            TakenSource = TakenSource,
            DurationMs = DurationMs,
            Make = Make,
            Model = Model,
            Lens = Lens,
            FNumber = FNumber,
            ExposureTime = ExposureTime,
            Iso = Iso,
            FocalLength = FocalLength,
            Latitude = Latitude,
            Longitude = Longitude,
            ThumbStamp = ThumbStamp,
            VideoCodec = VideoCodec,
            AudioCodec = AudioCodec,
            Hdr = Hdr,
            ImageRev = ImageRev,
            EditCount = EditCount,
        };
    }

    internal sealed class SyncedUpsertRow
    {
        public string DirKey { get; init; } = "";
        public string DirPath { get; init; } = "";
        public string FileName { get; init; } = "";
        public int Format { get; init; }
        public int Kind { get; init; }
        public long Size { get; init; }
        public long Mtime { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int Orientation { get; init; }
        public string TakenAt { get; init; } = "";
        public int TakenSource { get; init; }
        public long DurationMs { get; init; }
        public string? Make { get; init; }
        public string? Model { get; init; }
        public string? Lens { get; init; }
        public double? FNumber { get; init; }
        public string? ExposureTime { get; init; }
        public int? Iso { get; init; }
        public double? FocalLength { get; init; }
        public double? Latitude { get; init; }
        public double? Longitude { get; init; }
        public string? VideoCodec { get; init; }
        public string? AudioCodec { get; init; }
        public bool Hdr { get; init; }
    }

    #endregion
}
