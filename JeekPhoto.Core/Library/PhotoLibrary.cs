using System.Diagnostics;
using Dapper;
using JeekPhoto.Core.Imaging;
using JeekTools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Library;

/// <summary>
/// The index of one photo root. Reconciles the database with the file system by path, size and
/// modification time: unchanged files are only stat-ed, new or changed files are inspected.
/// Creates the configured root before the first scan. Reconciliation itself only reads the library.
/// </summary>
public sealed partial class PhotoLibrary : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoLibrary));

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly MediaInspector _inspector;
    private readonly Func<IReadOnlyList<string>>? _getExcludedRelativeDirs;
    private readonly string? _rootError;
    private LibraryWatcher? _watcher;
    private volatile bool _disposed;
    private readonly CancellationTokenSource _stop = new();
    public Func<bool> BackgroundPaused { get; set; } = () => false;

    public PhotoLibrary(
        string root,
        LibraryDatabase database,
        MediaInspector inspector,
        FavoriteStore? favorites = null,
        Func<IReadOnlyList<string>>? getExcludedRelativeDirs = null)
    {
        Root = ServerSettings.NormalizePhotoRoot(root);
        _getExcludedRelativeDirs = getExcludedRelativeDirs;
        if (Root.Length == 0)
            _rootError = string.IsNullOrWhiteSpace(root) ? null : "照片根目录无效，请使用完整的绝对路径。";
        else
        {
            try
            {
                System.IO.Directory.CreateDirectory(Root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the server and settings available even when the configured drive is offline.
                _rootError = $"无法创建照片根目录 {Root}：{ex.Message}";
            }
        }
        Database = database;
        _inspector = inspector;
        if (favorites is not null)
            LoadFavorites(favorites);
    }

    public string Root { get; }

    /// <summary>True when a non-empty photo library directory is configured and currently exists on disk.</summary>
    public bool HasValidRoot => !string.IsNullOrWhiteSpace(Root) && System.IO.Directory.Exists(Root);

    public LibraryDatabase Database { get; }

    public ScanState State { get; } = new();

    /// <summary>Raised after media rows were deleted, so generated images can be removed.</summary>
    public event Action<IReadOnlyCollection<long>>? MediaRemoved;

    /// <summary>Raised after a reconcile changed anything.</summary>
    public event Action? Changed;

    public int InspectParallelism { get; set; } = 8;

    public void StartWatching()
    {
        _watcher?.Dispose();
        _watcher = new LibraryWatcher(Root, directories => ReconcileAsync(directories, CancellationToken.None));
    }

    /// <summary>Full reconcile of the whole root.</summary>
    public Task ScanAsync(CancellationToken cancellationToken = default) => ReconcileAsync(null, cancellationToken);

    /// <summary>
    /// Reconciles the given directories (relative to the root, each with its subtree), or the
    /// whole root when null. Set <paramref name="honorPause"/> to false for user-initiated imports.
    /// </summary>
    public async Task ReconcileAsync(IReadOnlyCollection<string>? relativeDirectories, CancellationToken cancellationToken, bool honorPause = true)
    {
        if (_disposed)
            return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        cancellationToken = linked.Token;
        Func<bool> paused = honorPause ? BackgroundPaused : static () => false;
        await BackgroundWork.WaitAsync(paused, cancellationToken);
        await _writeLock.WaitAsync(cancellationToken);
        var watch = Stopwatch.StartNew();
        State.Begin(relativeDirectories is null);
        try
        {
            if (!HasValidRoot)
            {
                if (string.IsNullOrWhiteSpace(Root) && _rootError is null)
                {
                    // PhotoRoot intentionally unconfigured (phone-sync-only mode): clear stale root rows without error.
                    using var emptyConn = Database.Open();
                    var removedIds = emptyConn.Query<long>("SELECT id FROM media").AsList();
                    var hadFolders = emptyConn.ExecuteScalar<long>("SELECT COUNT(*) FROM folders") > 0;
                    if (removedIds.Count > 0 || hadFolders)
                    {
                        using var tx = emptyConn.BeginTransaction();
                        emptyConn.Execute("DELETE FROM media; DELETE FROM folders;", transaction: tx);
                        tx.Commit();
                    }

                    State.Finish(0, removedIds.Count, 0, null);
                    if (removedIds.Count > 0)
                        MediaRemoved?.Invoke(removedIds);
                    if (removedIds.Count > 0 || hadFolders)
                        Changed?.Invoke();
                    return;
                }

                State.Finish(0, 0, 0, _rootError ?? $"照片根目录不可用：{Root}");
                return;
            }

            await BackgroundWork.WaitAsync(paused, cancellationToken);
            using var connection = Database.Open();
            var plan = PlanReconcile(connection, relativeDirectories, paused, cancellationToken);
            await BackgroundWork.WaitAsync(paused, cancellationToken);
            ApplyRemovals(connection, plan);
            await InspectAndStoreAsync(connection, plan.Pending, paused, cancellationToken);
            await BackgroundWork.WaitAsync(paused, cancellationToken);
            if (plan.HasChanges)
                UpdateFolderStatistics(connection);

            State.Finish(plan.Pending.Count, plan.RemovedMedia.Count, plan.FilesSeen, null);
            Log.ZLogInformation($"Reconciled {(relativeDirectories is null ? "library" : string.Join(", ", relativeDirectories))} in {watch.ElapsedMilliseconds} ms: {plan.FilesSeen} files, {plan.Pending.Count} inspected, {plan.RemovedMedia.Count} removed");
            if (plan.RemovedMedia.Count > 0)
                MediaRemoved?.Invoke(plan.RemovedMedia);
            if (plan.HasChanges)
                Changed?.Invoke();
        }
        catch (OperationCanceledException)
        {
            State.Finish(0, 0, 0, "已取消");
            throw;
        }
        catch (Exception ex)
        {
            State.Finish(0, 0, 0, ex.Message);
            Log.ZLogError(ex, $"Reconcile failed");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    #region Planning

    internal sealed record FolderRow(long Id, long? ParentId, string RelPath);

    internal sealed record ExistingMedia(long Id, string RelPath, long Size, long Mtime, string? Companion);

    internal sealed record FolderParentRow(long Id, long? ParentId);

    internal sealed record FolderDirectStatsRow(long FolderId, long Count, string? First, string? Last);

    internal sealed record FolderCoverRow(long FolderId, long MediaId, string Taken);

    internal sealed record PendingFile(
        string RelPath,
        string FullPath,
        long FolderId,
        string FolderRelPath,
        MediaFormat Format,
        long Size,
        long Mtime,
        string? Companion);

    private sealed class ReconcilePlan
    {
        public List<PendingFile> Pending { get; } = [];
        public List<long> RemovedMedia { get; } = [];
        public List<long> RemovedFolders { get; } = [];
        public List<(long Id, string? Companion)> CompanionUpdates { get; } = [];
        public bool FoldersAdded { get; set; }
        public int FilesSeen { get; set; }

        public bool HasChanges => Pending.Count > 0 || RemovedMedia.Count > 0 || RemovedFolders.Count > 0
                                  || CompanionUpdates.Count > 0 || FoldersAdded;
    }

    private ReconcilePlan PlanReconcile(SqliteConnection connection, IReadOnlyCollection<string>? relativeDirectories, Func<bool> paused, CancellationToken cancellationToken)
    {
        var plan = new ReconcilePlan();
        var excludedDirs = _getExcludedRelativeDirs?.Invoke() ?? [];
        var folders = connection.Query<FolderRow>("SELECT id, parent_id AS ParentId, rel_path AS RelPath FROM folders")
            .ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedDirs = new List<string>();

        foreach (var start in NormalizeStarts(relativeDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ServerSettings.IsRelativePathExcluded(start, excludedDirs))
            {
                var fullStart = ToFullPath(start);
                if (System.IO.Directory.Exists(fullStart))
                {
                    EnsureFolder(connection, folders, start, plan);
                    Walk(connection, folders, start, visited, failedDirs, excludedDirs, plan, paused, cancellationToken);
                }
            }

            // Folders below the start that no longer exist on disk or are now excluded phone sync folders
            // (skip subtrees whose parent failed to list).
            foreach (var folder in folders.Values.Where(f => IsSameOrBelow(f.RelPath, start)
                                                             && !visited.Contains(f.RelPath)
                                                             && !failedDirs.Any(failed => IsSameOrBelow(f.RelPath, failed))).ToList())
            {
                plan.RemovedFolders.Add(folder.Id);
                plan.RemovedMedia.AddRange(connection.Query<long>("SELECT id FROM media WHERE folder_id = @id", new { id = folder.Id }));
                folders.Remove(folder.RelPath);
            }
        }

        return plan;
    }

    private void Walk(
        SqliteConnection connection,
        Dictionary<string, FolderRow> folders,
        string start,
        HashSet<string> visited,
        List<string> failedDirs,
        IReadOnlyList<string> excludedDirs,
        ReconcilePlan plan,
        Func<bool> paused,
        CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            BackgroundWork.Wait(paused, cancellationToken);
            var relDir = stack.Pop();
            if (ServerSettings.IsRelativePathExcluded(relDir, excludedDirs))
                continue;
            visited.Add(relDir);
            var folderId = EnsureFolder(connection, folders, relDir, plan);

            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(ToFullPath(relDir)).GetFileSystemInfos();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Log.ZLogWarning($"Cannot list {relDir}: {ex.Message}");
                failedDirs.Add(relDir);
                continue;
            }

            var files = new List<(FileInfo File, MediaFormat Format)>();
            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo directory)
                {
                    if (!MediaTypes.IsIgnoredDirectory(directory.Name) && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        var childRel = Combine(relDir, directory.Name);
                        if (!ServerSettings.IsRelativePathExcluded(childRel, excludedDirs))
                            stack.Push(childRel);
                    }
                }
                else if (entry is FileInfo file && !MediaTypes.IsIgnoredFile(file.Name) && MediaTypes.TryGetFormat(file.Name, out var format))
                {
                    files.Add((file, format));
                }
            }

            plan.FilesSeen += files.Count;
            var existing = connection.Query<ExistingMedia>(
                    "SELECT id, rel_path AS RelPath, size, mtime, companion FROM media WHERE folder_id = @folderId",
                    new { folderId })
                .ToDictionary(m => m.RelPath, StringComparer.OrdinalIgnoreCase);

            foreach (var (file, format, companion) in PairRawWithJpeg(files))
            {
                var relPath = Combine(relDir, file.Name);
                var mtime = file.LastWriteTimeUtc.Ticks;
                if (existing.Remove(relPath, out var known) && known.Size == file.Length && known.Mtime == mtime)
                {
                    if (!string.Equals(known.Companion, companion, StringComparison.OrdinalIgnoreCase))
                        plan.CompanionUpdates.Add((known.Id, companion));
                    continue;
                }

                plan.Pending.Add(new PendingFile(relPath, file.FullName, folderId, relDir, format, file.Length, mtime, companion));
            }

            plan.RemovedMedia.AddRange(existing.Values.Select(m => m.Id));
        }
    }

    /// <summary>A RAW file with a same-named JPEG becomes the JPEG's companion instead of its own item.</summary>
    internal static IEnumerable<(FileInfo File, MediaFormat Format, string? Companion)> PairRawWithJpeg(
        List<(FileInfo File, MediaFormat Format)> files)
    {
        var jpegs = files.Where(f => f.Format == MediaFormat.Jpeg)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f.File.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().File.Name, StringComparer.OrdinalIgnoreCase);
        var companions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pairedRaws = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, format) in files)
        {
            if (format == MediaFormat.Raw
                && jpegs.TryGetValue(Path.GetFileNameWithoutExtension(file.Name), out var jpeg)
                && companions.TryAdd(jpeg, file.Name))
            {
                pairedRaws.Add(file.Name);
            }
        }

        foreach (var (file, format) in files)
        {
            if (format == MediaFormat.Raw && pairedRaws.Contains(file.Name))
                continue;
            yield return (file, format, companions.GetValueOrDefault(file.Name));
        }
    }

    private long EnsureFolder(SqliteConnection connection, Dictionary<string, FolderRow> folders, string relPath, ReconcilePlan plan)
    {
        if (folders.TryGetValue(relPath, out var row))
            return row.Id;

        long? parentId = null;
        int? parentYear = null;
        string name;
        if (relPath.Length == 0)
        {
            name = Path.GetFileName(Root);
        }
        else
        {
            var parentRel = ParentOf(relPath);
            parentId = EnsureFolder(connection, folders, parentRel, plan);
            parentYear = parentRel.Length == 0 ? null : FolderNameParser.YearOf(Path.GetFileName(parentRel));
            name = Path.GetFileName(relPath);
        }

        var (date, title) = relPath.Length == 0 ? (PartialDate.None, "全部照片") : FolderNameParser.Parse(name, parentYear);
        var id = connection.ExecuteScalar<long>(
            "INSERT INTO folders(parent_id, rel_path, name, title, date) VALUES (@parentId, @relPath, @name, @title, @date) RETURNING id",
            new { parentId, relPath, name, title, date = date.ToString() });
        folders[relPath] = new FolderRow(id, parentId, relPath);
        plan.FoldersAdded = true;
        return id;
    }

    private static IEnumerable<string> NormalizeStarts(IReadOnlyCollection<string>? relativeDirectories)
    {
        if (relativeDirectories is null)
            return [""];

        var starts = relativeDirectories
            .Select(d => d.Replace('/', '\\').Trim('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d.Length)
            .ToList();
        var result = new List<string>();
        foreach (var start in starts)
        {
            if (!result.Any(existing => IsSameOrBelow(start, existing)))
                result.Add(start);
        }

        return result;
    }

    internal static bool IsSameOrBelow(string path, string ancestor) =>
        ancestor.Length == 0
        || path.Equals(ancestor, StringComparison.OrdinalIgnoreCase)
        || (path.Length > ancestor.Length
            && path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase)
            && path[ancestor.Length] == '\\');

    private static string Combine(string relDir, string name) => relDir.Length == 0 ? name : relDir + "\\" + name;

    private static string ParentOf(string relPath)
    {
        var index = relPath.LastIndexOf('\\');
        return index < 0 ? "" : relPath[..index];
    }

    internal Task AcquireWriteLockAsync(CancellationToken cancellationToken = default) => _writeLock.WaitAsync(cancellationToken);

    internal void ReleaseWriteLock() => _writeLock.Release();

    internal void NotifyMediaRemoved(IReadOnlyCollection<long> ids)
    {
        if (ids.Count > 0)
            MediaRemoved?.Invoke(ids);
    }

    internal void NotifyChanged() => Changed?.Invoke();

    internal static void RefreshFolderStatistics(SqliteConnection connection) => UpdateFolderStatistics(connection);

    internal long EnsureFolderPath(SqliteConnection connection, string relPath)
    {
        var folders = connection.Query<FolderRow>("SELECT id, parent_id AS ParentId, rel_path AS RelPath FROM folders")
            .ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
        return EnsureFolder(connection, folders, relPath, new ReconcilePlan());
    }

    internal static string CombineRelPath(string relDir, string name) => Combine(relDir, name);

    internal static string ParentRelPath(string relPath) => ParentOf(relPath);

    public string ToFullPath(string relPath)
    {
        if (string.IsNullOrWhiteSpace(Root))
            throw new InvalidOperationException("尚未指定照片目录。");
        return relPath.Length == 0 ? Root : Path.Combine(Root, relPath);
    }

    #endregion

    #region Applying

    private static void ApplyRemovals(SqliteConnection connection, ReconcilePlan plan)
    {
        if (plan.RemovedMedia.Count == 0 && plan.RemovedFolders.Count == 0 && plan.CompanionUpdates.Count == 0)
            return;

        using var transaction = connection.BeginTransaction();
        foreach (var chunk in plan.RemovedMedia.Chunk(500))
            connection.Execute($"DELETE FROM media WHERE id IN ({string.Join(',', chunk)})", transaction: transaction);
        foreach (var chunk in plan.RemovedFolders.Chunk(500))
            connection.Execute($"DELETE FROM folders WHERE id IN ({string.Join(',', chunk)})", transaction: transaction);
        foreach (var (id, companion) in plan.CompanionUpdates)
            connection.Execute("UPDATE media SET companion = @companion WHERE id = @id", new { id, companion }, transaction);
        transaction.Commit();
    }

    private async Task InspectAndStoreAsync(SqliteConnection connection, List<PendingFile> pending, Func<bool> paused, CancellationToken cancellationToken)
    {
        if (pending.Count == 0)
            return;

        State.SetInspectTotal(pending.Count);
        var folderDates = new Dictionary<string, PartialDate>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in pending.Select(p => p.FolderRelPath).Distinct(StringComparer.OrdinalIgnoreCase))
            folderDates[folder] = FolderDate(folder);

        foreach (var batch in pending.Chunk(400))
        {
            var rows = new MediaRow[batch.Length];
            await Parallel.ForAsync(0, batch.Length, new ParallelOptions
            {
                MaxDegreeOfParallelism = InspectParallelism,
                CancellationToken = cancellationToken,
            }, async (i, token) =>
            {
                await BackgroundWork.WaitAsync(paused, token);
                var file = batch[i];
                var info = _inspector.Inspect(file.FullPath, file.Format);
                rows[i] = MediaRow.Create(file, info, folderDates[file.FolderRelPath]);
                State.Inspected();
            });

            using var transaction = connection.BeginTransaction();
            connection.Execute(MediaRow.UpsertSql, rows, transaction);
            transaction.Commit();
        }
    }

    /// <summary>The date of the nearest folder (itself or an ancestor) whose name carries one.</summary>
    internal PartialDate FolderDate(string relDir)
    {
        var current = relDir;
        while (current.Length > 0)
        {
            var parent = ParentOf(current);
            var parentYear = parent.Length == 0 ? null : FolderNameParser.YearOf(Path.GetFileName(parent));
            var (date, _) = FolderNameParser.Parse(Path.GetFileName(current), parentYear);
            if (date.HasValue)
                return date;
            current = parent;
        }

        return PartialDate.None;
    }

    private static void UpdateFolderStatistics(SqliteConnection connection)
    {
        var folders = connection.Query<FolderParentRow>("SELECT id AS Id, parent_id AS ParentId FROM folders")
            .ToDictionary(f => f.Id);
        var direct = connection.Query<FolderDirectStatsRow>(
                "SELECT folder_id AS FolderId, COUNT(*) AS Count, MIN(taken_at) AS First, MAX(taken_at) AS Last FROM media WHERE width > 0 GROUP BY folder_id")
            .ToDictionary(r => r.FolderId);
        // SQLite returns the bare column from the row holding the MAX() (newest photo, matching favorites mode).
        var covers = connection.Query<FolderCoverRow>(
                "SELECT folder_id AS FolderId, id AS MediaId, MAX(taken_at) AS Taken FROM media WHERE kind = 0 AND width > 0 GROUP BY folder_id")
            .ToDictionary(r => r.FolderId);
        var videoCovers = connection.Query<FolderCoverRow>(
                "SELECT folder_id AS FolderId, id AS MediaId, MAX(taken_at) AS Taken FROM media WHERE kind = 1 AND width > 0 GROUP BY folder_id")
            .ToDictionary(r => r.FolderId);

        var children = folders.Values.Where(f => f.ParentId is not null).ToLookup(f => f.ParentId!.Value, f => f.Id);
        var stats = new Dictionary<long, FolderStats>();

        FolderStats Compute(long id)
        {
            if (stats.TryGetValue(id, out var cached))
                return cached;
            direct.TryGetValue(id, out var own);
            var ownCount = (int)(own?.Count ?? 0);
            var result = new FolderStats(ownCount, ownCount, own?.First, own?.Last, null, null);
            if (covers.TryGetValue(id, out var cover) || videoCovers.TryGetValue(id, out cover))
                result = result with { CoverId = cover.MediaId, CoverTaken = own?.Last };

            foreach (var childId in children[id])
            {
                var child = Compute(childId);
                result = result with
                {
                    Total = result.Total + child.Total,
                    First = Min(result.First, child.First),
                    Last = Max(result.Last, child.Last),
                };
                // A folder without its own photos shows the cover of its most recent child.
                if (ownCount == 0 && child.CoverId is not null
                    && (result.CoverTaken is null || string.CompareOrdinal(child.Last, result.CoverTaken) > 0))
                {
                    result = result with { CoverId = child.CoverId, CoverTaken = child.Last };
                }
            }

            stats[id] = result;
            return result;
        }

        using var transaction = connection.BeginTransaction();
        foreach (var id in folders.Keys)
        {
            var s = Compute(id);
            connection.Execute(
                "UPDATE folders SET media_count = @Own, total_count = @Total, first_taken = @First, last_taken = @Last, cover_media_id = @CoverId WHERE id = @id",
                new { s.Own, s.Total, s.First, s.Last, s.CoverId, id }, transaction);
        }

        transaction.Commit();
    }

    private sealed record FolderStats(int Own, int Total, string? First, string? Last, long? CoverId, string? CoverTaken);

    private static string? Min(string? a, string? b) => a is null ? b : b is null ? a : string.CompareOrdinal(a, b) <= 0 ? a : b;

    private static string? Max(string? a, string? b) => a is null ? b : b is null ? a : string.CompareOrdinal(a, b) >= 0 ? a : b;

    #endregion

    public void Dispose()
    {
        _disposed = true;
        _stop.Cancel();
        _watcher?.Dispose();
        _watcher = null;
    }
}
