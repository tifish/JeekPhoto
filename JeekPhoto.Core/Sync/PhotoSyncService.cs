using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Security;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Sync;

public sealed class DeviceSyncStatus
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public bool Active { get; set; }
    public SyncCategory? Category { get; set; }
    public string Phase { get; set; } = "";
    public int Done { get; set; }
    public int Total { get; set; }
    public string CurrentFile { get; set; } = "";
    public int Uploaded { get; set; }
    public int Downloaded { get; set; }
    public int DeletedRemote { get; set; }
    public int DeletedLocal { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastCompletedAt { get; set; }
    public string LastSummary { get; set; } = "";
}

/// <summary>
/// Manages PC-side bidirectional photo/screenshot sync directories, file operations,
/// conflict preservation, deletion safety checks and live per-device progress tracking.
/// </summary>
public sealed class PhotoSyncService : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoSyncService));
    private static readonly TimeSpan ActiveStaleTimeout = TimeSpan.FromMinutes(2);
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private readonly Func<ServerSettings> _getSettings;
    private readonly string _stateFile;
    private readonly Func<PhotoLibrary?> _getLibrary;
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly ConcurrentDictionary<string, DeviceSyncStatus> _statuses = new(StringComparer.Ordinal);
    private readonly SyncDirectoryCache _cache = new();

#if DEBUG
    private string? _syncRootOverride;

    public void SetSyncRootForTesting(string? directory)
    {
        _syncRootOverride = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);
        ReloadWatchers();
    }

    public bool IsSyncRootOverridden => _syncRootOverride is not null;

    public string? SyncRootOverride => _syncRootOverride;
#else
    public bool IsSyncRootOverridden => false;
#endif

    public PhotoSyncService(Func<ServerSettings> getSettings, string stateFile, Func<PhotoLibrary?> getLibrary)
    {
        _getSettings = getSettings;
        _stateFile = stateFile;
        _getLibrary = getLibrary;
        _cache.DirectoryChanged += change => DirectoryChanged?.Invoke(change);
        LoadPersistedSummaries();
    }

    public event Action? StatusChanged;

    /// <summary>Fired whenever FileSystemWatcher or a sync operation changes a watched PC sync directory.</summary>
    public event Action<SyncDirectoryChange>? DirectoryChanged;

    public int WatchedDirectoryCount => _cache.WatchedCount;

    /// <summary>Reconciles active FileSystemWatchers with current settings / test root.</summary>
    public void ReloadWatchers(IEnumerable<PairedDevice>? pairedDevices = null)
    {
        var active = new List<string>();
#if DEBUG
        if (_syncRootOverride is { } testRoot)
        {
            foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
            {
                var dir = Path.Combine(testRoot, CategorySubfolder(category));
                if (Directory.Exists(dir))
                {
                    active.Add(dir);
                    _cache.GetOrWatch(dir);
                }
            }
            _cache.PruneUnused(active);
            return;
        }
#endif
        var settings = _getSettings();
        foreach (var cfg in settings.DeviceSyncFolders ?? [])
        {
            if (!string.IsNullOrWhiteSpace(cfg.PhotosDirectory) && Directory.Exists(cfg.PhotosDirectory))
            {
                active.Add(cfg.PhotosDirectory);
                _cache.GetOrWatch(cfg.PhotosDirectory);
            }
            if (!string.IsNullOrWhiteSpace(cfg.ScreenshotsDirectory) && Directory.Exists(cfg.ScreenshotsDirectory))
            {
                active.Add(cfg.ScreenshotsDirectory);
                _cache.GetOrWatch(cfg.ScreenshotsDirectory);
            }
        }

        if (pairedDevices is not null)
        {
            foreach (var device in pairedDevices)
            {
                foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
                {
                    var dir = ResolveDirectory(device.Id, device.Name, category, createFallbackIfRootExists: false);
                    if (dir is not null && Directory.Exists(dir))
                    {
                        active.Add(dir);
                        _cache.GetOrWatch(dir);
                    }
                }
            }
        }

        _cache.PruneUnused(active);
    }

    public void Dispose() => _cache.Dispose();

    public static string CategorySubfolder(SyncCategory category) => category switch
    {
        SyncCategory.Photos => "Camera",
        SyncCategory.Screenshots => "Screenshots",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, null),
    };

    public static string ComputeDirectoryKey(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
    }

    /// <summary>
    /// Resolves the PC local directory for a device and sync category, or null when unconfigured.
    /// When falling back to the global SyncDirectory and that root exists, creates the device/category subfolder.
    /// </summary>
    public string? ResolveDirectory(string deviceId, string deviceName, SyncCategory category, bool createFallbackIfRootExists = false)
    {
#if DEBUG
        if (_syncRootOverride is { } testRoot)
        {
            var testDir = Path.Combine(testRoot, CategorySubfolder(category));
            if (createFallbackIfRootExists && Directory.Exists(testRoot))
                Directory.CreateDirectory(testDir);
            return testDir;
        }
#endif
        var settings = _getSettings();
        var perDevice = settings.DeviceSyncFolders?.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        var explicitPath = category switch
        {
            SyncCategory.Photos => perDevice?.PhotosDirectory,
            SyncCategory.Screenshots => perDevice?.ScreenshotsDirectory,
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath.Trim());

        if (!string.IsNullOrWhiteSpace(settings.SyncDirectory))
        {
            var root = Path.GetFullPath(settings.SyncDirectory.Trim());
            var deviceFolder = SanitizeDeviceFolderName(deviceName, deviceId);
            var resolved = Path.Combine(root, deviceFolder, CategorySubfolder(category));
            if (createFallbackIfRootExists && Directory.Exists(root))
                Directory.CreateDirectory(resolved);
            return resolved;
        }

        return null;
    }

    public SyncConfigResponse GetConfig(PairedDevice device)
    {
        var categories = new List<SyncCategoryConfig>(2);
        foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
        {
            var dir = ResolveDirectory(device.Id, device.Name, category, createFallbackIfRootExists: true);
            if (dir is null)
            {
                categories.Add(new SyncCategoryConfig(category, Configured: false, DirectoryKey: "", DirectoryExists: false, Revision: 0));
            }
            else
            {
                var exists = Directory.Exists(dir);
                var revision = exists ? _cache.GetOrWatch(dir).GetRevision() : 0;
                categories.Add(new SyncCategoryConfig(
                    category,
                    Configured: true,
                    DirectoryKey: ComputeDirectoryKey(dir),
                    DirectoryExists: exists,
                    Revision: revision));
            }
        }

        return new SyncConfigResponse(device.Id, device.Name, categories);
    }

    public SyncManifestResponse GetManifest(PairedDevice device, SyncCategory category, long? sinceRevision = null, bool forceRefresh = false)
    {
        var dir = RequireExistingDirectory(device, category);
        var watched = _cache.GetOrWatch(dir);
        if (!forceRefresh && sinceRevision is > 0 && watched.GetRevision() == sinceRevision.Value)
        {
            return new SyncManifestResponse(category, ComputeDirectoryKey(dir), [], sinceRevision.Value, Unchanged: true);
        }

        var (revision, files) = watched.GetSnapshot(forceRefresh: forceRefresh);
        if (!forceRefresh && sinceRevision is > 0 && revision == sinceRevision.Value)
        {
            return new SyncManifestResponse(category, ComputeDirectoryKey(dir), [], revision, Unchanged: true);
        }

        return new SyncManifestResponse(category, ComputeDirectoryKey(dir), files, revision, Unchanged: false);
    }

    public async Task<SyncUploadResponse> SaveUploadAsync(
        PairedDevice device,
        SyncCategory category,
        string fileName,
        Stream content,
        long? lastModifiedMs,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(device, category);
        var validFile = PhotoImporter.ValidateFileName(fileName);
        var targetPath = PhotoImporter.ResolvePathInsideRoot(dir, validFile);
        var tempPath = Path.Combine(dir, $".jeekphoto-sync-{Guid.NewGuid():N}.tmp");

        try
        {
            long size = 0;
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                File.SetAttributes(tempPath, FileAttributes.Hidden);
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var read = await content.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;
                    size += read;
                    if (size > PhotoImporter.MaxUploadBytes)
                        throw new PhotoImporter.PayloadTooLargeException($"文件大小超过上限（{PhotoImporter.MaxUploadBytes / (1024 * 1024)} MB）。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
            }

            if (size == 0)
                throw new ArgumentException("上传的文件为空。");

            ApplyLastModifiedUtc(tempPath, lastModifiedMs);

            await _fileGate.WaitAsync(cancellationToken);
            try
            {
                if (File.Exists(targetPath) && !overwrite)
                {
                    var existing = new FileInfo(targetPath);
                    var existingMtimeMs = new DateTimeOffset(existing.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                    var uploadedMtimeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(tempPath), TimeSpan.Zero).ToUnixTimeMilliseconds();
                    if (PhotoImporter.MatchesFileMeta(existing.Length, existingMtimeMs, size, uploadedMtimeMs))
                    {
                        File.Delete(tempPath);
                        var existingRev = _cache.GetOrWatch(dir).RecordUpsert(
                            new SyncFileEntry(existing.Name, existing.Length, existingMtimeMs),
                            device.Id);
                        return new SyncUploadResponse(existing.Name, existing.Length, existingMtimeMs, existingRev);
                    }

                    throw new ConflictException($"电脑端已存在不同内容的同名文件：{validFile}");
                }

                File.SetAttributes(tempPath, FileAttributes.Normal);
                File.Move(tempPath, targetPath, overwrite: overwrite);
                ApplyLastModifiedUtc(targetPath, lastModifiedMs);
                var committed = new FileInfo(targetPath);
                var actualMtimeMs = new DateTimeOffset(committed.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var rev = _cache.GetOrWatch(dir).RecordUpsert(
                    new SyncFileEntry(committed.Name, committed.Length, actualMtimeMs),
                    device.Id);
                Log.ZLogInformation($"Synced upload {category}/{committed.Name} from {device.Name} ({committed.Length} bytes)");
                return new SyncUploadResponse(committed.Name, committed.Length, actualMtimeMs, rev);
            }
            finally
            {
                _fileGate.Release();
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch { /* best effort */ }
            }
        }
    }

    public bool TryResolveDownload(
        PairedDevice device,
        SyncCategory category,
        string fileName,
        out string fullPath,
        out long size,
        out long lastModifiedMs)
    {
        var dir = RequireExistingDirectory(device, category);
        var validFile = PhotoImporter.ValidateFileName(fileName);
        var candidate = PhotoImporter.ResolvePathInsideRoot(dir, validFile);
        if (!File.Exists(candidate))
        {
            fullPath = "";
            size = 0;
            lastModifiedMs = 0;
            return false;
        }

        var info = new FileInfo(candidate);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            fullPath = "";
            size = 0;
            lastModifiedMs = 0;
            return false;
        }

        fullPath = candidate;
        size = info.Length;
        lastModifiedMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        return true;
    }

    public async Task<SyncDeleteResponse> DeleteFileAsync(
        PairedDevice device,
        SyncCategory category,
        string fileName,
        long expectedSize,
        long expectedLastModifiedMs,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(device, category);
        var validFile = PhotoImporter.ValidateFileName(fileName);
        var targetPath = PhotoImporter.ResolvePathInsideRoot(dir, validFile);

        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(targetPath))
            {
                var missingRev = _cache.GetOrWatch(dir).RecordRemove(validFile, device.Id);
                return new SyncDeleteResponse(Deleted: true, SkippedModified: false, Revision: missingRev);
            }

            var info = new FileInfo(targetPath);
            var actualMtimeMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
            if (!PhotoImporter.MatchesFileMeta(info.Length, actualMtimeMs, expectedSize, expectedLastModifiedMs))
            {
                var curRev = _cache.GetOrWatch(dir).RecordUpsert(new SyncFileEntry(info.Name, info.Length, actualMtimeMs), originDeviceId: null);
                Log.ZLogInformation($"Skipped sync delete of {category}/{validFile}: file changed on PC");
                return new SyncDeleteResponse(Deleted: false, SkippedModified: true, Revision: curRev);
            }

            try
            {
                RecycleBin.Send(targetPath);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"RecycleBin.Send failed for synced file {targetPath}; falling back to File.Delete");
                File.Delete(targetPath);
            }

            var rev = _cache.GetOrWatch(dir).RecordRemove(validFile, device.Id);
            Log.ZLogInformation($"Sync deleted {category}/{validFile} on PC (requested by {device.Name})");
            return new SyncDeleteResponse(Deleted: true, SkippedModified: false, Revision: rev);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    public async Task<SyncConflictRenameResponse> RenameConflictAsync(
        PairedDevice device,
        SyncCategory category,
        string fileName,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(device, category);
        var validFile = PhotoImporter.ValidateFileName(fileName);
        var sourcePath = PhotoImporter.ResolvePathInsideRoot(dir, validFile);

        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"文件不存在：{validFile}");

            var info = new FileInfo(sourcePath);
            var createdUtc = info.CreationTimeUtc;
            var modifiedUtc = info.LastWriteTimeUtc;
            var stem = Path.GetFileNameWithoutExtension(validFile);
            var ext = Path.GetExtension(validFile);

            for (var attempt = 1; attempt <= 9999; attempt++)
            {
                var candidateName = $"{stem}_conflict_{attempt}{ext}";
                var candidatePath = PhotoImporter.ResolvePathInsideRoot(dir, candidateName);
                if (File.Exists(candidatePath))
                    continue;

                File.Move(sourcePath, candidatePath, overwrite: false);
                try
                {
                    File.SetCreationTimeUtc(candidatePath, createdUtc);
                    File.SetLastWriteTimeUtc(candidatePath, modifiedUtc);
                }
                catch { /* best effort timestamp preservation */ }

                var moved = new FileInfo(candidatePath);
                var mtimeMs = new DateTimeOffset(moved.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var watched = _cache.GetOrWatch(dir);
                watched.RecordRemove(validFile, device.Id);
                var rev = watched.RecordUpsert(new SyncFileEntry(candidateName, moved.Length, mtimeMs), device.Id);
                Log.ZLogInformation($"Renamed sync conflict {category}/{validFile} -> {candidateName}");
                return new SyncConflictRenameResponse(candidateName, moved.Length, mtimeMs, rev);
            }

            throw new IOException("冲突副本过多，无法重命名。");
        }
        finally
        {
            _fileGate.Release();
        }
    }

    public void ReportProgress(PairedDevice device, SyncProgressReport report)
    {
        var now = DateTimeOffset.Now;
        var shouldPersist = false;
        var shouldReconcile = !report.Active && (report.Uploaded > 0 || report.DeletedRemote > 0);

        _statuses.AddOrUpdate(
            device.Id,
            _ => BuildStatus(device, report, now, existing: null, out shouldPersist),
            (_, existing) => BuildStatus(device, report, now, existing, out shouldPersist));

        if (shouldPersist)
            SavePersistedSummaries();

        StatusChanged?.Invoke();

        if (shouldReconcile)
            _ = ReconcileSyncFoldersInLibraryAsync(device);
    }

    public IReadOnlyList<DeviceSyncStatus> GetStatuses()
    {
        var now = DateTimeOffset.Now;
        var result = new List<DeviceSyncStatus>(_statuses.Count);
        foreach (var status in _statuses.Values)
        {
            var active = status.Active && (now - status.UpdatedAt) <= ActiveStaleTimeout;
            result.Add(new DeviceSyncStatus
            {
                DeviceId = status.DeviceId,
                DeviceName = status.DeviceName,
                Active = active,
                Category = status.Category,
                Phase = active ? status.Phase : "",
                Done = status.Done,
                Total = status.Total,
                CurrentFile = active ? status.CurrentFile : "",
                Uploaded = status.Uploaded,
                Downloaded = status.Downloaded,
                DeletedRemote = status.DeletedRemote,
                DeletedLocal = status.DeletedLocal,
                Error = status.Error,
                UpdatedAt = status.UpdatedAt,
                LastCompletedAt = status.LastCompletedAt,
                LastSummary = status.LastSummary,
            });
        }

        return result.OrderByDescending(s => s.Active).ThenByDescending(s => s.UpdatedAt).ToList();
    }

    public static string FormatSummary(SyncProgressReport report)
    {
        if (!string.IsNullOrWhiteSpace(report.Error))
            return $"同步出错：{report.Error}";
        var parts = new List<string>();
        if (report.Uploaded > 0) parts.Add($"上传 {report.Uploaded}");
        if (report.Downloaded > 0) parts.Add($"下载 {report.Downloaded}");
        if (report.DeletedRemote > 0) parts.Add($"电脑删除 {report.DeletedRemote}");
        if (report.DeletedLocal > 0) parts.Add($"手机删除 {report.DeletedLocal}");
        return parts.Count > 0 ? string.Join("，", parts) : "已是最新";
    }

    private static DeviceSyncStatus BuildStatus(
        PairedDevice device,
        SyncProgressReport report,
        DateTimeOffset now,
        DeviceSyncStatus? existing,
        out bool shouldPersist)
    {
        shouldPersist = !report.Active;
        var summary = !report.Active
            ? FormatSummary(report)
            : existing?.LastSummary ?? "";
        var completedAt = !report.Active && string.IsNullOrWhiteSpace(report.Error)
            ? now
            : existing?.LastCompletedAt;

        return new DeviceSyncStatus
        {
            DeviceId = device.Id,
            DeviceName = device.Name,
            Active = report.Active,
            Category = report.Category,
            Phase = report.Phase,
            Done = report.Done,
            Total = report.Total,
            CurrentFile = report.CurrentFile,
            Uploaded = report.Uploaded,
            Downloaded = report.Downloaded,
            DeletedRemote = report.DeletedRemote,
            DeletedLocal = report.DeletedLocal,
            Error = report.Error,
            UpdatedAt = now,
            LastCompletedAt = completedAt,
            LastSummary = summary,
        };
    }

    private async Task ReconcileSyncFoldersInLibraryAsync(PairedDevice device)
    {
        if (IsSyncRootOverridden)
            return;
        var library = _getLibrary();
        if (library is null)
            return;

        var libraryRoot = Path.GetFullPath(library.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = libraryRoot + Path.DirectorySeparatorChar;
        var relDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
        {
            var dir = ResolveDirectory(device.Id, device.Name, category);
            if (dir is null || !Directory.Exists(dir))
                continue;
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, libraryRoot, StringComparison.OrdinalIgnoreCase))
            {
                relDirs.Add("");
            }
            else if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                relDirs.Add(full[rootPrefix.Length..]);
            }
        }

        if (relDirs.Count == 0)
            return;

        try
        {
            await library.ReconcileAsync(relDirs, CancellationToken.None, honorPause: false);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not reconcile synced directory inside library");
        }
    }

    private string RequireExistingDirectory(PairedDevice device, SyncCategory category)
    {
        var dir = ResolveDirectory(device.Id, device.Name, category, createFallbackIfRootExists: true);
        if (dir is null)
            throw new DirectoryNotFoundException("电脑端尚未配置此目录的同步路径，请在电脑管理窗口的“同步”页指定。");
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"电脑端的同步目录不存在：{dir}。请检查磁盘或重新配置。");
        return dir;
    }

    private static void ApplyLastModifiedUtc(string path, long? lastModifiedMs)
    {
        if (lastModifiedMs is not { } ms)
            return;
        var minMs = DateTimeOffset.UnixEpoch.ToUnixTimeMilliseconds();
        var maxMs = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds();
        if (ms > minMs && ms <= maxMs)
            File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime);
    }

    public static string SanitizeDeviceFolderName(string deviceName, string deviceId)
    {
        var raw = string.IsNullOrWhiteSpace(deviceName) ? deviceId : deviceName.Trim();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (Array.IndexOf(InvalidFileNameChars, ch) >= 0 || ch is '/' or '\\' || char.IsControl(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }

        var cleaned = sb.ToString().Trim(' ', '.');
        return string.IsNullOrEmpty(cleaned) ? $"Device_{deviceId}" : cleaned;
    }

    private void LoadPersistedSummaries()
    {
        try
        {
            if (!File.Exists(_stateFile))
                return;
            var list = JsonSerializer.Deserialize<List<DeviceSyncStatus>>(File.ReadAllText(_stateFile), JsonSettingsFile.JsonOptions);
            if (list is null)
                return;
            foreach (var item in list)
            {
                if (string.IsNullOrWhiteSpace(item.DeviceId))
                    continue;
                item.Active = false;
                item.Phase = "";
                item.CurrentFile = "";
                _statuses[item.DeviceId] = item;
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not load persisted sync state from {_stateFile}");
        }
    }

    private void SavePersistedSummaries()
    {
        lock (_stateGate)
        {
            try
            {
                var snapshot = _statuses.Values
                    .Where(s => s.DeviceId != "ephemeral")
                    .Select(s => new DeviceSyncStatus
                    {
                        DeviceId = s.DeviceId,
                        DeviceName = s.DeviceName,
                        Active = false,
                        LastCompletedAt = s.LastCompletedAt,
                        LastSummary = s.LastSummary,
                        Error = s.Error,
                        UpdatedAt = s.UpdatedAt,
                    })
                    .ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
                SharedDataFile.WriteAllTextAtomic(_stateFile, JsonSerializer.Serialize(snapshot, JsonSettingsFile.JsonOptions));
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Could not persist sync state to {_stateFile}");
            }
        }
    }

    public sealed class ConflictException(string message) : IOException(message);
}
