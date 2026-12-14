using System.Collections.Concurrent;
using Dapper;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.Security;
using JeekTools;
using JeekTools.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Sync;

#if DEBUG
public sealed record SyncedPhoneTestDevice(
    string DeviceId,
    string DeviceName,
    string? PhotosDirectory = null,
    string? ScreenshotsDirectory = null,
    bool SyncEnabled = true,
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
    private const int SchemaVersion = 1;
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
    private readonly string _cacheRoot;
    private readonly string _imagesRoot;
    private readonly string _originalsRoot;
    private readonly string _connectionString;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _renderGate = new(4, 4);
    private readonly ConcurrentDictionary<long, Lazy<Task<bool>>> _inFlight = new();
    private readonly ConcurrentDictionary<string, byte> _indexingDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reconciledDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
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
        Action<string>? sendToRecycleBin = null)
    {
        _getSettings = getSettings;
        _getDevices = getDevices;
        _sync = sync;
        _getLibrary = getLibrary;
        _inspector = inspector;
        _renderer = renderer;
        _recycleBin = sendToRecycleBin ?? RecycleBin.Send;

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

    public static bool IsSyncedId(long publicId) => publicId < 0;

    public static long ToPublicId(long rowId) => -rowId;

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
    public void SetTestDevicesForTesting(IReadOnlyList<SyncedPhoneTestDevice>? devices)
    {
        lock (_testOverrideGate)
            _testDevicesOverride = devices is null ? null : [.. devices];
        _reconciledDirs.Clear();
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
#endif

    public void StartBackgroundScan()
    {
        if (_disposed)
            return;
        _ = Task.Run(() => ReconcileAllAsync(_stop.Token), _stop.Token);
    }

    public void ReloadSources()
    {
        if (_disposed)
            return;
        NotifyChanged();
        _ = Task.Run(() => ReconcileAllAsync(_stop.Token), _stop.Token);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await ReconcileAllAsync(linked.Token);
        NotifyChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sync.DirectoryChanged -= _directoryChangedHandler;
        _sync.StatusChanged -= _statusChangedHandler;
        _stop.Cancel();
        foreach (var pair in _debounce)
            pair.Value.Cancel();
        _debounce.Clear();
        _stop.Dispose();
        _writeLock.Dispose();
        _renderGate.Dispose();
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
                dev.SyncEnabled,
                dev.SyncActive,
                dev.StatusText,
                total,
                categories));
        }

        if (needScan && !_disposed)
            _ = Task.Run(() => ReconcileAllAsync(_stop.Token), _stop.Token);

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
            _ = Task.Run(() => ReconcileDirectoryAsync(cat.Directory, _stop.Token), _stop.Token);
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
                await _renderGate.WaitAsync(cancellationToken);
                try
                {
                    if (!File.Exists(output) || File.GetLastWriteTimeUtc(output).Ticks < row.Mtime)
                        await Task.Run(() => _renderer.RenderOriginalJpeg(record, fullPath, output), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning($"Could not convert synced phone original {fullPath}: {ex.Message}");
                    return null;
                }
                finally
                {
                    _renderGate.Release();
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
        var lazy = _inFlight.GetOrAdd(row.Id, _ => new Lazy<Task<bool>>(() => RenderCoreAsync(row)));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken);
        }
        finally
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompleted)
                _inFlight.TryRemove(KeyValuePair.Create(row.Id, lazy));
        }
    }

    private async Task<bool> RenderCoreAsync(SyncedMediaRow row)
    {
        await _renderGate.WaitAsync(_stop.Token);
        try
        {
            var previewPath = PathOf(row.Id, ImageVariant.Preview, row.Hdr);
            var thumbPath = PathOf(row.Id, ImageVariant.Thumb, false);
            var hdrThumbPath = row.Hdr ? PathOf(row.Id, ImageVariant.HdrThumb, true) : null;
            var record = row.ToMediaRecord();
            await Task.Run(() => _renderer.RenderPreviewAndThumb(record, row.FullPath, previewPath, thumbPath, hdrThumbPath), _stop.Token);
            using var connection = OpenConnection();
            connection.Execute("UPDATE synced_media SET thumb_stamp = @mtime WHERE id = @id AND mtime = @mtime",
                new { id = row.Id, mtime = row.Mtime });
            return true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"Could not render synced phone media {row.FullPath}: {ex.Message}");
            return false;
        }
        finally
        {
            _renderGate.Release();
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
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            using var connection = OpenConnection();
            var rows = new List<SyncedMediaRow>(rowIds.Count);
            foreach (var chunk in rowIds.Chunk(500))
                rows.AddRange(connection.Query<SyncedMediaRow>($"SELECT {RowColumns} FROM synced_media WHERE id IN ({string.Join(',', chunk)})"));

            var removedRowIds = new List<long>(rows.Count);
            foreach (var row in rows)
            {
                if (File.Exists(row.FullPath))
                    _recycleBin(row.FullPath);
                removedRowIds.Add(row.Id);
                deletedPublicIds.Add(ToPublicId(row.Id));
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
            _writeLock.Release();
        }

        if (deletedPublicIds.Count > 0)
        {
            RefreshExternalDirectories(touchedDirs);
            await ReconcileInsideLibraryIfNeededAsync(touchedDirs, cancellationToken);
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
        RenameMediaResponse? response = null;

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

            touchedDir = row.DirPath;
            var updatedItem = GetMediaItems([publicId]).First();
            var updatedDetail = GetMediaDetail(publicId)!;
            response = new RenameMediaResponse(updatedItem, updatedDetail);
        }
        finally
        {
            _writeLock.Release();
        }

        if (touchedDir is not null)
        {
            RefreshExternalDirectories([touchedDir]);
            await ReconcileInsideLibraryIfNeededAsync([touchedDir], cancellationToken);
            NotifyChanged();
        }

        return response;
    }

    public async Task<MoveMediaResponse?> MoveToLibraryAsync(
        IReadOnlyList<long> publicIds,
        PhotoLibrary library,
        long? targetFolderId,
        string? targetRelativePath,
        CancellationToken cancellationToken = default)
    {
        var rowIds = publicIds.Where(IsSyncedId).Select(id => -id).Distinct().ToList();
        if (rowIds.Count == 0)
            return null;

        string targetRel;
        long resolvedFolderId;
        string targetDirFull;
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var movedNames = new List<string>(rowIds.Count);
        var removedRowIds = new List<long>(rowIds.Count);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            List<SyncedMediaRow> rows;
            using (var connection = OpenConnection())
            {
                rows = [];
                foreach (var chunk in rowIds.Chunk(500))
                    rows.AddRange(connection.Query<SyncedMediaRow>($"SELECT {RowColumns} FROM synced_media WHERE id IN ({string.Join(',', chunk)}) AND width > 0"));
            }
            if (rows.Count == 0)
                return null;

            await library.AcquireWriteLockAsync(cancellationToken);
            try
            {
                using var libConn = library.Database.Open();
                if (targetRelativePath is not null)
                {
                    targetRel = LibraryManager.NormalizeRelativeFolderPath(targetRelativePath);
                    targetDirFull = EnsureInsideLibraryRoot(library, library.ToFullPath(targetRel));
                    Directory.CreateDirectory(targetDirFull);
                    resolvedFolderId = library.EnsureFolderPath(libConn, targetRel);
                }
                else if (targetFolderId is { } folderId)
                {
                    resolvedFolderId = folderId == 0
                        ? libConn.ExecuteScalar<long?>("SELECT id FROM folders WHERE rel_path = ''") ?? library.EnsureFolderPath(libConn, "")
                        : folderId;
                    targetRel = libConn.ExecuteScalar<string?>("SELECT rel_path FROM folders WHERE id = @id", new { id = resolvedFolderId })
                        ?? throw new KeyNotFoundException("目标文件夹不存在。");
                    targetDirFull = EnsureInsideLibraryRoot(library, library.ToFullPath(targetRel));
                    Directory.CreateDirectory(targetDirFull);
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

            var planned = new List<(SyncedMediaRow Row, string DestFull)>(rows.Count);
            var plannedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (!File.Exists(row.FullPath))
                    throw new IOException($"源文件已不存在：{row.FileName}");
                var destFull = EnsureInsideLibraryRoot(library, Path.Combine(targetDirFull, row.FileName));
                if (!plannedNames.Add(row.FileName) || File.Exists(destFull) || Directory.Exists(destFull))
                    throw new IOException($"目标文件夹中已存在同名文件“{row.FileName}”。");
                planned.Add((row, destFull));
            }

            var completed = new List<(string From, string To)>(planned.Count);
            try
            {
                foreach (var (row, destFull) in planned)
                {
                    File.Move(row.FullPath, destFull);
                    completed.Add((row.FullPath, destFull));
                    removedRowIds.Add(row.Id);
                    touchedDirs.Add(row.DirPath);
                    movedNames.Add(row.FileName);
                }
            }
            catch
            {
                for (var i = completed.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        if (File.Exists(completed[i].To) && !File.Exists(completed[i].From))
                            File.Move(completed[i].To, completed[i].From);
                    }
                    catch { /* Best-effort rollback */ }
                }
                throw;
            }

            using (var connection = OpenConnection())
            using (var tx = connection.BeginTransaction())
            {
                foreach (var chunk in removedRowIds.Chunk(500))
                    connection.Execute($"DELETE FROM synced_media WHERE id IN ({string.Join(',', chunk)})", transaction: tx);
                tx.Commit();
            }

            foreach (var rid in removedRowIds)
                DeleteCachedFiles(rid);
        }
        finally
        {
            _writeLock.Release();
        }

        await library.ReconcileAsync([targetRel], cancellationToken, honorPause: false);
        await ReconcileInsideLibraryIfNeededAsync(touchedDirs, cancellationToken);
        RefreshExternalDirectories(touchedDirs);
        NotifyChanged();

        var movedItems = new List<MediaItem>(movedNames.Count);
        if (library.GetFolderMedia(resolvedFolderId, recursive: false, favoritesOnly: false) is { } folderItems)
        {
            // Match newly indexed items by detail or return the folder's newly added items.
            var wanted = new HashSet<string>(movedNames, StringComparer.OrdinalIgnoreCase);
            foreach (var item in folderItems)
            {
                if (library.GetMediaDetail(item.Id) is { } detail && wanted.Contains(detail.FileName))
                    movedItems.Add(item);
            }
        }

        return new MoveMediaResponse(resolvedFolderId, targetRel.Replace('\\', '/'), movedItems);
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
                        edit_count = edit_count + 1, thumb_stamp = 0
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
            _writeLock.Release();
        }

        if (touchedDir is not null)
        {
            RefreshExternalDirectories([touchedDir]);
            NotifyChanged();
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
        if (_disposed || string.IsNullOrWhiteSpace(directory))
            return;

        var fullDir = Path.GetFullPath(directory);
        var dirKey = PhotoSyncService.ComputeDirectoryKey(fullDir);
        if (!_indexingDirs.TryAdd(dirKey, 0))
            return;

        var anyChanges = false;
        try
        {
            if (!Directory.Exists(fullDir))
            {
                anyChanges = await RemoveDirectoryRowsAsync(dirKey, cancellationToken);
                _reconciledDirs.TryRemove(dirKey, out _);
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
                _writeLock.Release();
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

            var removedIds = existing.Values
                .Where(r => !seen.Contains(r.FileName))
                .Select(r => r.Id)
                .ToList();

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
                    _writeLock.Release();
                }

                foreach (var rid in removedIds)
                    DeleteCachedFiles(rid);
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
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stop.IsCancellationRequested)
        {
            // Normal shutdown or cancellation.
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to reconcile synced phone directory {fullDir}");
        }
        finally
        {
            _indexingDirs.TryRemove(dirKey, out _);
            if (anyChanges)
                NotifyChanged();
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
            _writeLock.Release();
        }
    }

    private async Task<bool> RemoveDirectoryRowsAsync(string dirKey, CancellationToken cancellationToken)
    {
        List<long> ids;
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            using var connection = OpenConnection();
            ids = connection.Query<long>("SELECT id FROM synced_media WHERE dir_key = @dirKey", new { dirKey }).AsList();
            if (ids.Count == 0)
                return false;
            connection.Execute("DELETE FROM synced_media WHERE dir_key = @dirKey", new { dirKey });
        }
        finally
        {
            _writeLock.Release();
        }

        foreach (var id in ids)
            DeleteCachedFiles(id);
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
        var fullDir = Path.GetFullPath(directory);
        var cts = new CancellationTokenSource();
        var prev = _debounce.AddOrUpdate(fullDir, cts, (_, old) =>
        {
            try { old.Cancel(); } catch { }
            return cts;
        });
        if (!ReferenceEquals(prev, cts))
        {
            try { prev.Dispose(); } catch { }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, _stop.Token);
                await Task.Delay(WatcherDebounce, linked.Token);
                await ReconcileDirectoryAsync(fullDir, linked.Token);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _debounce.TryRemove(KeyValuePair.Create(fullDir, cts));
                cts.Dispose();
            }
        });
    }

    #endregion

    #region Source Resolution

    private sealed record ResolvedCategory(SyncCategory Category, string Directory, string DirKey);

    private sealed record ResolvedDevice(
        string DeviceId,
        string DeviceName,
        bool SyncEnabled,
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
                    overridden.Add(new ResolvedDevice(d.DeviceId, d.DeviceName, d.SyncEnabled, d.SyncActive, d.StatusText, cats));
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
            return [new ResolvedDevice("__test__", "测试手机", SyncEnabled: true, SyncActive: false, StatusText: "测试同步目录", cats)];
        }
#endif

        var settings = _getSettings();
        var paired = _getDevices();
        var pairedById = paired.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var statusesById = _sync.GetStatuses().ToDictionary(s => s.DeviceId, StringComparer.Ordinal);

        var result = new List<ResolvedDevice>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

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
            var syncEnabled = device?.SyncEnabled ?? true;

            var cats = BuildCategoriesForDevice(cfg.DeviceId, name);
            if (cats.Count > 0)
            {
                result.Add(new ResolvedDevice(
                    cfg.DeviceId,
                    name,
                    syncEnabled,
                    status?.Active ?? false,
                    FormatStatusText(syncEnabled, status),
                    cats));
            }
        }

        // 2. Paired phone devices falling back to global SyncDirectory: include only when at least one
        //    resolved category directory actually exists on disk (avoids cluttering with unused pairings).
        if (!string.IsNullOrWhiteSpace(settings.SyncDirectory))
        {
            foreach (var device in paired
                         .Where(d => string.Equals(d.Role, "phone", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(d => d.Id, StringComparer.Ordinal))
            {
                if (!seenIds.Add(device.Id))
                    continue;

                var cats = BuildCategoriesForDevice(device.Id, device.Name);
                if (cats.Count == 0 || !cats.Any(c => Directory.Exists(c.Directory)))
                    continue;

                statusesById.TryGetValue(device.Id, out var status);
                result.Add(new ResolvedDevice(
                    device.Id,
                    string.IsNullOrWhiteSpace(device.Name) ? device.Id : device.Name,
                    device.SyncEnabled,
                    status?.Active ?? false,
                    FormatStatusText(device.SyncEnabled, status),
                    cats));
            }
        }

        return result;
    }

    private List<ResolvedCategory> BuildCategoriesForDevice(string deviceId, string deviceName)
    {
        var cats = new List<ResolvedCategory>(2);
        foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
        {
            var dir = _sync.ResolveDirectory(deviceId, deviceName, category, createFallbackIfRootExists: false);
            if (!string.IsNullOrWhiteSpace(dir))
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

    private static string FormatStatusText(bool syncEnabled, DeviceSyncStatus? status)
    {
        if (!syncEnabled)
            return "已暂停同步";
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
                edit_count    INTEGER NOT NULL DEFAULT 0,
                image_rev     INTEGER NOT NULL DEFAULT 0,
                UNIQUE(dir_key, file_name)
            );
            CREATE INDEX synced_media_dir_taken ON synced_media(dir_key, taken_at DESC, id DESC);
            """);
        connection.Execute($"PRAGMA user_version = {SchemaVersion};");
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

    private async Task ReconcileInsideLibraryIfNeededAsync(IEnumerable<string> directories, CancellationToken cancellationToken)
    {
        var library = _getLibrary();
        if (library is null)
            return;

        var libraryRoot = Path.GetFullPath(library.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = libraryRoot + Path.DirectorySeparatorChar;
        var relDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in directories)
        {
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, libraryRoot, StringComparison.OrdinalIgnoreCase))
                relDirs.Add("");
            else if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                relDirs.Add(full[rootPrefix.Length..]);
        }

        if (relDirs.Count == 0)
            return;

        try
        {
            await library.ReconcileAsync(relDirs, cancellationToken, honorPause: false);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not reconcile library after synced phone change");
        }
    }

    private static string EnsureInsideLibraryRoot(PhotoLibrary library, string fullPath)
    {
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
