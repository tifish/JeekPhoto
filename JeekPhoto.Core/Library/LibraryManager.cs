using Dapper;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.People;
using JeekTools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Safe library mutations (rename, move, delete to Recycle Bin) for both media files and folders.
/// Updates disk, SQLite index, favorites and people references atomically so ids, thumbnails,
/// transcoded videos, CLIP vectors and face groupings survive renames and moves without rescanning.
/// </summary>
public sealed class LibraryManager(
    PhotoLibrary library,
    FavoriteStore? favorites = null,
    PeopleStore? peopleStore = null,
    Func<PeopleService?>? peopleService = null,
    Action<string>? sendToRecycleBin = null)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(LibraryManager));
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly Action<string> _recycleBin = sendToRecycleBin ?? RecycleBin.Send;

    internal sealed record FolderMeta(long Id, long? ParentId, string RelPath, string Name);
    internal sealed record MediaPathRow(long Id, string RelPath);

    public async Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName, CancellationToken cancellationToken = default)
    {
        var trimmed = ValidateSegment(newName, 200, "文件名", isFolder: false);
        await library.AcquireWriteLockAsync(cancellationToken);
        try
        {
            var media = library.GetMediaRecord(id);
            if (media is null || media.Width <= 0)
                return null;

            var oldExt = Path.GetExtension(media.FileName);
            var finalName = string.IsNullOrEmpty(Path.GetExtension(trimmed)) ? trimmed + oldExt : trimmed;
            finalName = ValidateSegment(finalName, 200, "文件名", isFolder: false);

            if (!MediaTypes.TryGetFormat(finalName, out var newFormat) || newFormat != media.MediaFormat)
                throw new ArgumentException($"不能将文件扩展名改为“{Path.GetExtension(finalName)}”，请保持原有格式（{oldExt}）。");

            if (string.Equals(media.FileName, finalName, StringComparison.Ordinal))
            {
                var currentItem = library.GetMediaItems([id]).First();
                var currentDetail = library.GetMediaDetail(id)!;
                return new RenameMediaResponse(currentItem, currentDetail);
            }

            var dirRel = PhotoLibrary.ParentRelPath(media.RelPath);
            var newRelPath = PhotoLibrary.CombineRelPath(dirRel, finalName);
            var oldFull = EnsureInsideRoot(library.ToFullPath(media.RelPath));
            var newFull = EnsureInsideRoot(library.ToFullPath(newRelPath));
            if (!File.Exists(oldFull))
                throw new IOException("源文件已不存在。");

            var caseOnly = string.Equals(media.RelPath, newRelPath, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && (File.Exists(newFull) || Directory.Exists(newFull)))
                throw new IOException($"目标文件夹中已存在同名文件“{finalName}”。");

            string? newCompanion = null;
            string? oldCompanionFull = null;
            string? newCompanionFull = null;
            if (!string.IsNullOrEmpty(media.Companion))
            {
                var candidateOld = EnsureInsideRoot(Path.Combine(Path.GetDirectoryName(oldFull)!, media.Companion));
                if (File.Exists(candidateOld))
                {
                    var compExt = Path.GetExtension(media.Companion);
                    newCompanion = Path.GetFileNameWithoutExtension(finalName) + compExt;
                    var candidateNew = EnsureInsideRoot(Path.Combine(Path.GetDirectoryName(oldFull)!, newCompanion));
                    if (!string.Equals(candidateOld, candidateNew, StringComparison.OrdinalIgnoreCase) && File.Exists(candidateNew))
                        throw new IOException($"目标文件夹中已存在同名 RAW 文件“{newCompanion}”。");
                    oldCompanionFull = candidateOld;
                    newCompanionFull = candidateNew;
                }
            }

            var (oldThm, newThm) = ResolveAviThumbnailPair(media, oldFull, Path.GetDirectoryName(oldFull)!, finalName);

            var movedOnDisk = new List<(string From, string To, bool CaseOnly)>();
            try
            {
                MoveFileOnDisk(oldFull, newFull, caseOnly);
                movedOnDisk.Add((oldFull, newFull, caseOnly));
                if (oldCompanionFull is not null && newCompanionFull is not null)
                {
                    var compCaseOnly = string.Equals(oldCompanionFull, newCompanionFull, StringComparison.OrdinalIgnoreCase);
                    MoveFileOnDisk(oldCompanionFull, newCompanionFull, compCaseOnly);
                    movedOnDisk.Add((oldCompanionFull, newCompanionFull, compCaseOnly));
                }

                if (oldThm is not null && newThm is not null)
                {
                    var thmCaseOnly = string.Equals(oldThm, newThm, StringComparison.OrdinalIgnoreCase);
                    if (thmCaseOnly || !File.Exists(newThm))
                    {
                        MoveFileOnDisk(oldThm, newThm, thmCaseOnly);
                        movedOnDisk.Add((oldThm, newThm, thmCaseOnly));
                    }
                }

                var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [media.RelPath] = newRelPath };
                using (var connection = library.Database.Open())
                {
                    using var tx = connection.BeginTransaction();
                    connection.Execute(
                        "UPDATE media SET rel_path = @newRelPath, file_name = @finalName, companion = @newCompanion WHERE id = @id",
                        new { id, newRelPath, finalName, newCompanion }, tx);
                    RewriteFavoritesInDb(connection, tx, renames);
                    tx.Commit();
                }

                favorites?.RenamePaths(renames);
                peopleStore?.RenamePaths(renames);
                peopleService?.Invoke()?.OnPathsRenamed(new Dictionary<long, string> { [id] = newRelPath });
                library.Database.Reads.Invalidate();
                library.NotifyChanged();
                Log.ZLogInformation($"Renamed media {id}: {media.RelPath} -> {newRelPath}");
            }
            catch
            {
                RollbackMovedFiles(movedOnDisk);
                throw;
            }

            var item = library.GetMediaItems([id]).First();
            var detail = library.GetMediaDetail(id)!;
            return new RenameMediaResponse(item, detail);
        }
        finally
        {
            library.ReleaseWriteLock();
        }
    }

    public async Task<MoveMediaResponse?> MoveMediaAsync(
        IReadOnlyList<long> ids,
        long? targetFolderId,
        string? targetRelativePath,
        CancellationToken cancellationToken = default)
    {
        var distinctIds = ids.Distinct().ToList();
        if (distinctIds.Count == 0)
            throw new ArgumentException("请选择要移动的照片或视频。");

        await library.AcquireWriteLockAsync(cancellationToken);
        try
        {
            using var connection = library.Database.Open();
            var target = ResolveOrCreateTargetFolder(connection, targetFolderId, targetRelativePath);

            var records = new List<MediaRecord>(distinctIds.Count);
            foreach (var chunk in distinctIds.Chunk(500))
                records.AddRange(connection.Query<MediaRecord>($"SELECT {MediaRecord.Columns} FROM media WHERE id IN ({string.Join(',', chunk)}) AND width > 0"));
            if (records.Count == 0)
                return null;

            var targetDirFull = EnsureInsideRoot(library.ToFullPath(target.RelPath));
            Directory.CreateDirectory(targetDirFull);

            var planned = new List<(MediaRecord Media, string OldFull, string NewRel, string NewFull, string? OldComp, string? NewComp, string? OldThm, string? NewThm)>();
            var plannedDestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var media in records)
            {
                if (media.FolderId == target.Id)
                    continue;
                var oldFull = EnsureInsideRoot(library.ToFullPath(media.RelPath));
                if (!File.Exists(oldFull))
                    throw new IOException($"源文件已不存在：{media.FileName}");
                var newRel = PhotoLibrary.CombineRelPath(target.RelPath, media.FileName);
                var newFull = EnsureInsideRoot(library.ToFullPath(newRel));
                if (!plannedDestNames.Add(media.FileName) || File.Exists(newFull) || Directory.Exists(newFull))
                    throw new IOException($"目标文件夹中已存在同名文件“{media.FileName}”。");

                string? oldComp = null, newComp = null;
                if (!string.IsNullOrEmpty(media.Companion))
                {
                    var candidateOld = EnsureInsideRoot(Path.Combine(Path.GetDirectoryName(oldFull)!, media.Companion));
                    if (File.Exists(candidateOld))
                    {
                        var candidateNew = EnsureInsideRoot(Path.Combine(targetDirFull, media.Companion));
                        if (!plannedDestNames.Add(media.Companion) || File.Exists(candidateNew))
                            throw new IOException($"目标文件夹中已存在同名 RAW 文件“{media.Companion}”。");
                        oldComp = candidateOld;
                        newComp = candidateNew;
                    }
                }

                var (oldThm, newThm) = ResolveAviThumbnailPair(media, oldFull, targetDirFull, media.FileName);
                planned.Add((media, oldFull, newRel, newFull, oldComp, newComp, oldThm, newThm));
            }

            if (planned.Count > 0)
            {
                var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var idToNewPath = new Dictionary<long, string>();
                var movedOnDisk = new List<(string From, string To, bool CaseOnly)>();
                try
                {
                    foreach (var p in planned)
                    {
                        File.Move(p.OldFull, p.NewFull);
                        movedOnDisk.Add((p.OldFull, p.NewFull, false));
                        if (p.OldComp is not null && p.NewComp is not null)
                        {
                            File.Move(p.OldComp, p.NewComp);
                            movedOnDisk.Add((p.OldComp, p.NewComp, false));
                        }

                        if (p.OldThm is not null && p.NewThm is not null && !File.Exists(p.NewThm))
                        {
                            File.Move(p.OldThm, p.NewThm);
                            movedOnDisk.Add((p.OldThm, p.NewThm, false));
                        }

                        renames[p.Media.RelPath] = p.NewRel;
                        idToNewPath[p.Media.Id] = p.NewRel;
                    }

                    using (var tx = connection.BeginTransaction())
                    {
                        foreach (var p in planned)
                        {
                            connection.Execute(
                                "UPDATE media SET folder_id = @folderId, rel_path = @newRel WHERE id = @id",
                                new { folderId = target.Id, newRel = p.NewRel, id = p.Media.Id }, tx);
                        }

                        RewriteFavoritesInDb(connection, tx, renames);
                        tx.Commit();
                    }
                }
                catch
                {
                    RollbackMovedFiles(movedOnDisk);
                    throw;
                }

                PhotoLibrary.RefreshFolderStatistics(connection);
                favorites?.RenamePaths(renames);
                peopleStore?.RenamePaths(renames);
                peopleService?.Invoke()?.OnPathsRenamed(idToNewPath);
                library.Database.Reads.Invalidate();
                library.NotifyChanged();
                Log.ZLogInformation($"Moved {planned.Count} media item(s) into {target.RelPath}");
            }

            var moved = library.GetMediaItems(records.Select(r => r.Id).ToList());
            return new MoveMediaResponse(target.Id, target.RelPath.Replace('\\', '/'), moved);
        }
        finally
        {
            library.ReleaseWriteLock();
        }
    }

    public async Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default)
    {
        var distinctIds = ids.Distinct().ToList();
        if (distinctIds.Count == 0)
            throw new ArgumentException("请选择要删除的照片或视频。");

        await library.AcquireWriteLockAsync(cancellationToken);
        try
        {
            using var connection = library.Database.Open();
            var records = new List<MediaRecord>(distinctIds.Count);
            foreach (var chunk in distinctIds.Chunk(500))
                records.AddRange(connection.Query<MediaRecord>($"SELECT {MediaRecord.Columns} FROM media WHERE id IN ({string.Join(',', chunk)})"));
            if (records.Count == 0)
                return new DeleteMediaResponse([]);

            var deletedIds = new List<long>(records.Count);
            var deletedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var media in records)
            {
                var full = EnsureInsideRoot(library.ToFullPath(media.RelPath));
                if (File.Exists(full))
                    _recycleBin(full);

                if (!string.IsNullOrEmpty(media.Companion))
                {
                    var compFull = EnsureInsideRoot(Path.Combine(Path.GetDirectoryName(full)!, media.Companion));
                    if (File.Exists(compFull))
                        _recycleBin(compFull);
                }

                if (media.MediaFormat == MediaFormat.Avi)
                {
                    var thmFull = Path.ChangeExtension(full, ".thm");
                    if (File.Exists(thmFull))
                        _recycleBin(EnsureInsideRoot(thmFull));
                }

                deletedIds.Add(media.Id);
                deletedPaths.Add(media.RelPath);
            }

            using (var tx = connection.BeginTransaction())
            {
                foreach (var chunk in deletedIds.Chunk(500))
                    connection.Execute($"DELETE FROM media WHERE id IN ({string.Join(',', chunk)})", transaction: tx);
                foreach (var path in deletedPaths)
                    connection.Execute("DELETE FROM favorites WHERE rel_path = @path", new { path }, tx);
                tx.Commit();
            }

            PhotoLibrary.RefreshFolderStatistics(connection);
            favorites?.RemovePaths(deletedPaths);
            peopleStore?.RemovePaths(deletedPaths);
            library.Database.Reads.Invalidate();
            library.NotifyMediaRemoved(deletedIds);
            library.NotifyChanged();
            Log.ZLogInformation($"Sent {deletedIds.Count} media item(s) to Recycle Bin");

            return new DeleteMediaResponse(deletedIds);
        }
        finally
        {
            library.ReleaseWriteLock();
        }
    }

    public async Task<FolderSummary?> RenameFolderAsync(long id, string newName, CancellationToken cancellationToken = default)
    {
        if (id <= 0)
            throw new ArgumentException("不能重命名根目录。");
        var validName = ValidateSegment(newName, 120, "文件夹名", isFolder: true);

        await library.AcquireWriteLockAsync(cancellationToken);
        try
        {
            using var connection = library.Database.Open();
            var folder = GetFolderMeta(connection, id);
            if (folder is null)
                return null;
            if (folder.RelPath.Length == 0)
                throw new ArgumentException("不能重命名根目录。");

            if (string.Equals(folder.Name, validName, StringComparison.Ordinal))
                return library.GetFolder(id)?.Folder;

            var parentRel = PhotoLibrary.ParentRelPath(folder.RelPath);
            var newRelPath = PhotoLibrary.CombineRelPath(parentRel, validName);
            var oldFull = EnsureInsideRoot(library.ToFullPath(folder.RelPath));
            var newFull = EnsureInsideRoot(library.ToFullPath(newRelPath));
            if (!Directory.Exists(oldFull))
                throw new IOException("源文件夹已不存在。");

            var caseOnly = string.Equals(folder.RelPath, newRelPath, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && (Directory.Exists(newFull) || File.Exists(newFull)))
                throw new IOException($"已存在同名文件夹“{validName}”。");

            MoveDirectoryOnDisk(oldFull, newFull, caseOnly);
            ApplyFolderRelocationInDb(connection, folder, folder.ParentId, validName, parentRel, newRelPath);
            Log.ZLogInformation($"Renamed folder {id}: {folder.RelPath} -> {newRelPath}");

            return library.GetFolder(id)?.Folder;
        }
        finally
        {
            library.ReleaseWriteLock();
        }
    }

    public async Task<FolderSummary?> MoveFolderAsync(
        long id,
        long? targetParentFolderId,
        string? targetParentPath,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
            throw new ArgumentException("不能移动根目录。");

        await library.AcquireWriteLockAsync(cancellationToken);
        try
        {
            using var connection = library.Database.Open();
            var folder = GetFolderMeta(connection, id);
            if (folder is null)
                return null;
            if (folder.RelPath.Length == 0)
                throw new ArgumentException("不能移动根目录。");

            var targetParent = ResolveOrCreateTargetFolder(connection, targetParentFolderId, targetParentPath);
            if (PhotoLibrary.IsSameOrBelow(targetParent.RelPath, folder.RelPath))
                throw new ArgumentException("不能将文件夹移动到自身或其子文件夹中。");

            if (folder.ParentId == targetParent.Id)
                return library.GetFolder(id)?.Folder;

            var newRelPath = PhotoLibrary.CombineRelPath(targetParent.RelPath, folder.Name);
            var oldFull = EnsureInsideRoot(library.ToFullPath(folder.RelPath));
            var newFull = EnsureInsideRoot(library.ToFullPath(newRelPath));
            if (!Directory.Exists(oldFull))
                throw new IOException("源文件夹已不存在。");
            if (Directory.Exists(newFull) || File.Exists(newFull))
                throw new IOException($"目标文件夹中已存在同名项“{folder.Name}”。");

            Directory.CreateDirectory(EnsureInsideRoot(library.ToFullPath(targetParent.RelPath)));
            Directory.Move(oldFull, newFull);
            ApplyFolderRelocationInDb(connection, folder, targetParent.Id, folder.Name, targetParent.RelPath, newRelPath);
            Log.ZLogInformation($"Moved folder {id}: {folder.RelPath} -> {newRelPath}");

            return library.GetFolder(id)?.Folder;
        }
        finally
        {
            library.ReleaseWriteLock();
        }
    }

    public async Task<DeleteFolderResponse?> DeleteFolderAsync(long id, CancellationToken cancellationToken = default)
    {
        if (id <= 0)
            throw new ArgumentException("不能删除根目录。");

        await library.AcquireWriteLockAsync(cancellationToken);
        try
        {
            using var connection = library.Database.Open();
            var folder = GetFolderMeta(connection, id);
            if (folder is null)
                return null;
            if (folder.RelPath.Length == 0)
                throw new ArgumentException("不能删除根目录。");

            var prefix = EscapeLike(folder.RelPath) + @"\\%";
            var folderIds = connection.Query<long>(
                "SELECT id FROM folders WHERE id = @id OR rel_path LIKE @prefix ESCAPE '\\'",
                new { id, prefix }).AsList();
            var mediaRows = folderIds.Count == 0
                ? new List<MediaPathRow>()
                : connection.Query<MediaPathRow>(
                    $"SELECT id AS Id, rel_path AS RelPath FROM media WHERE folder_id IN ({string.Join(',', folderIds)})").AsList();

            var full = EnsureInsideRoot(library.ToFullPath(folder.RelPath));
            if (Directory.Exists(full))
                _recycleBin(full);

            var deletedMediaIds = mediaRows.Select(m => m.Id).ToList();
            var deletedPaths = mediaRows.Select(m => m.RelPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

            using (var tx = connection.BeginTransaction())
            {
                foreach (var chunk in deletedMediaIds.Chunk(500))
                    connection.Execute($"DELETE FROM media WHERE id IN ({string.Join(',', chunk)})", transaction: tx);
                foreach (var path in deletedPaths)
                    connection.Execute("DELETE FROM favorites WHERE rel_path = @path", new { path }, tx);
                foreach (var chunk in folderIds.Chunk(500))
                    connection.Execute($"DELETE FROM folders WHERE id IN ({string.Join(',', chunk)})", transaction: tx);
                tx.Commit();
            }

            PhotoLibrary.RefreshFolderStatistics(connection);
            favorites?.RemovePaths(deletedPaths);
            peopleStore?.RemovePaths(deletedPaths);
            library.Database.Reads.Invalidate();
            library.NotifyMediaRemoved(deletedMediaIds);
            library.NotifyChanged();
            Log.ZLogInformation($"Sent folder {folder.RelPath} ({deletedMediaIds.Count} media) to Recycle Bin");

            return new DeleteFolderResponse(id, deletedMediaIds.Count);
        }
        finally
        {
            library.ReleaseWriteLock();
        }
    }

    private void ApplyFolderRelocationInDb(
        SqliteConnection connection,
        FolderMeta folder,
        long? newParentId,
        string newName,
        string newParentRel,
        string newRelPath)
    {
        var oldPrefix = folder.RelPath + "\\";
        var newPrefix = newRelPath + "\\";
        var likePrefix = EscapeLike(folder.RelPath) + @"\\%";

        var descendants = connection.Query<FolderMeta>(
            "SELECT id AS Id, parent_id AS ParentId, rel_path AS RelPath, name AS Name FROM folders WHERE rel_path LIKE @likePrefix ESCAPE '\\'",
            new { likePrefix }).AsList();
        var affectedMedia = connection.Query<MediaPathRow>(
            "SELECT id AS Id, rel_path AS RelPath FROM media WHERE folder_id = @id OR rel_path LIKE @likePrefix ESCAPE '\\'",
            new { id = folder.Id, likePrefix }).AsList();

        var parentYear = newParentRel.Length == 0 ? null : FolderNameParser.YearOf(Path.GetFileName(newParentRel));
        var (parsedDate, parsedTitle) = FolderNameParser.Parse(newName, parentYear);
        var thisYear = FolderNameParser.YearOf(newName);

        var pathRenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var idToNewPath = new Dictionary<long, string>();
        foreach (var (mediaId, oldMediaPath) in affectedMedia)
        {
            if (oldMediaPath.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var updated = newPrefix + oldMediaPath[oldPrefix.Length..];
                pathRenames[oldMediaPath] = updated;
                idToNewPath[mediaId] = updated;
            }
        }

        using (var tx = connection.BeginTransaction())
        {
            connection.Execute(
                "UPDATE folders SET parent_id = @newParentId, rel_path = @newRelPath, name = @newName, title = @title, date = @date WHERE id = @id",
                new { newParentId, newRelPath, newName, title = parsedTitle, date = parsedDate.ToString(), id = folder.Id }, tx);

            foreach (var child in descendants)
            {
                var childNewRel = newPrefix + child.RelPath[oldPrefix.Length..];
                if (child.ParentId == folder.Id)
                {
                    var (childDate, childTitle) = FolderNameParser.Parse(child.Name, thisYear);
                    connection.Execute(
                        "UPDATE folders SET rel_path = @childNewRel, title = @title, date = @date WHERE id = @id",
                        new { childNewRel, title = childTitle, date = childDate.ToString(), id = child.Id }, tx);
                }
                else
                {
                    connection.Execute(
                        "UPDATE folders SET rel_path = @childNewRel WHERE id = @id",
                        new { childNewRel, id = child.Id }, tx);
                }
            }

            foreach (var (mediaId, updated) in idToNewPath)
                connection.Execute("UPDATE media SET rel_path = @updated WHERE id = @mediaId", new { updated, mediaId }, tx);

            RewriteFavoritesInDb(connection, tx, pathRenames);
            tx.Commit();
        }

        PhotoLibrary.RefreshFolderStatistics(connection);
        favorites?.RenamePaths(pathRenames);
        peopleStore?.RenamePaths(pathRenames);
        peopleService?.Invoke()?.OnPathsRenamed(idToNewPath);
        library.Database.Reads.Invalidate();
        library.NotifyChanged();
    }

    private FolderMeta ResolveOrCreateTargetFolder(SqliteConnection connection, long? targetFolderId, string? targetRelativePath)
    {
        if (targetRelativePath is not null)
        {
            var normalized = NormalizeRelativeFolderPath(targetRelativePath);
            var full = EnsureInsideRoot(library.ToFullPath(normalized));
            Directory.CreateDirectory(full);
            var id = library.EnsureFolderPath(connection, normalized);
            return GetFolderMeta(connection, id) ?? throw new IOException("无法创建目标文件夹。");
        }

        if (targetFolderId is { } folderId)
        {
            var resolvedId = folderId == 0
                ? connection.ExecuteScalar<long?>("SELECT id FROM folders WHERE rel_path = ''") ?? library.EnsureFolderPath(connection, "")
                : folderId;
            return GetFolderMeta(connection, resolvedId)
                ?? throw new KeyNotFoundException("目标文件夹不存在。");
        }

        throw new ArgumentException("请指定目标文件夹。");
    }

    private static FolderMeta? GetFolderMeta(SqliteConnection connection, long id) =>
        connection.QuerySingleOrDefault<FolderMeta>(
            "SELECT id AS Id, parent_id AS ParentId, rel_path AS RelPath, name AS Name FROM folders WHERE id = @id",
            new { id });

    private static void RewriteFavoritesInDb(SqliteConnection connection, SqliteTransaction tx, IReadOnlyDictionary<string, string> renames)
    {
        if (renames.Count == 0)
            return;
        foreach (var (oldPath, newPath) in renames)
        {
            var removed = connection.Execute("DELETE FROM favorites WHERE rel_path = @oldPath", new { oldPath }, tx);
            if (removed > 0)
                connection.Execute("INSERT OR IGNORE INTO favorites(rel_path) VALUES (@newPath)", new { newPath }, tx);
        }
    }

    private static (string? OldThm, string? NewThm) ResolveAviThumbnailPair(MediaRecord media, string oldFull, string destDir, string newFileName)
    {
        if (media.MediaFormat != MediaFormat.Avi)
            return (null, null);
        var oldThm = Path.ChangeExtension(oldFull, ".thm");
        if (!File.Exists(oldThm))
            return (null, null);
        var newThm = Path.Combine(destDir, Path.GetFileNameWithoutExtension(newFileName) + ".thm");
        return (oldThm, newThm);
    }

    private static void RollbackMovedFiles(List<(string From, string To, bool CaseOnly)> moved)
    {
        for (var i = moved.Count - 1; i >= 0; i--)
        {
            var (from, to, caseOnly) = moved[i];
            try
            {
                if (File.Exists(to) && (caseOnly || !File.Exists(from)))
                    MoveFileOnDisk(to, from, caseOnly);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning($"Failed to roll back moved file {to} -> {from}: {ex.Message}");
            }
        }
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

    private static void MoveDirectoryOnDisk(string oldFull, string newFull, bool caseOnly)
    {
        if (!caseOnly)
        {
            Directory.Move(oldFull, newFull);
            return;
        }

        var temp = Path.Combine(Path.GetDirectoryName(oldFull)!, $".jeek_rename_{Guid.NewGuid():N}");
        Directory.Move(oldFull, temp);
        try
        {
            Directory.Move(temp, newFull);
        }
        catch
        {
            if (Directory.Exists(temp) && !Directory.Exists(oldFull))
                Directory.Move(temp, oldFull);
            throw;
        }
    }

    private string EnsureInsideRoot(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(library.Root))
            throw new InvalidOperationException(PhotoOrganizeRules.PhotoRootNotConfiguredMessage);
        var full = Path.GetFullPath(fullPath);
        var rootWithSep = library.Root.EndsWith(Path.DirectorySeparatorChar) ? library.Root : library.Root + Path.DirectorySeparatorChar;
        if (!full.Equals(library.Root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("路径不能超出照片库根目录。");
        return full;
    }

    internal static string NormalizeRelativeFolderPath(string raw)
    {
        var cleaned = raw.Trim().Replace('/', '\\').Trim('\\');
        if (cleaned.Length == 0)
            return "";
        var parts = cleaned.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
            parts[i] = ValidateSegment(parts[i], 120, "文件夹名", isFolder: true);
        return string.Join('\\', parts);
    }

    internal static string ValidateSegment(string? value, int maxLength, string label, bool isFolder)
    {
        var trimmed = value?.Trim() ?? "";
        if (trimmed.Length == 0)
            throw new ArgumentException($"{label}不能为空。");
        if (trimmed.Length > maxLength)
            throw new ArgumentException($"{label}长度不能超过 {maxLength} 个字符。");
        if (trimmed is "." or "..")
            throw new ArgumentException($"{label}不能是“.”或“..”。");
        if (trimmed.EndsWith('.') || trimmed.EndsWith(' '))
            throw new ArgumentException($"{label}不能以点或空格结尾。");
        if (trimmed.IndexOfAny(InvalidNameChars) >= 0 || trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Any(c => c < 0x20))
            throw new ArgumentException($"{label}包含非法字符。");
        var baseName = trimmed.Contains('.') ? trimmed[..trimmed.IndexOf('.')] : trimmed;
        if (ReservedWindowsNames.Contains(baseName))
            throw new ArgumentException($"{label}不能使用系统保留名称。");
        if (isFolder && MediaTypes.IsIgnoredDirectory(trimmed))
            throw new ArgumentException($"{label}不能以 .、$、@ 开头，也不能是系统保留目录。");
        if (!isFolder && MediaTypes.IsIgnoredFile(trimmed))
            throw new ArgumentException($"{label}不能以 . 或 ~syncthing~ 开头。");
        return trimmed;
    }

    private static string EscapeLike(string term) =>
        term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
