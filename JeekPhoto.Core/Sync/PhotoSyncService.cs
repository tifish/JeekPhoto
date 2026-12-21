using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Security;
using JeekTools;
using JeekTools.Sync;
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
/// Photo-specific adapter over the reusable <see cref="FileSyncEngine"/> in JeekTools.NET:
/// resolves per-device Photos/Screenshots directories, tracks per-device live progress,
/// and triggers PhotoLibrary reconciliation when synced folders live inside the photo library.
/// </summary>
public sealed class PhotoSyncService : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoSyncService));
    private static readonly TimeSpan ActiveStaleTimeout = TimeSpan.FromMinutes(2);

    private readonly Func<ServerSettings> _getSettings;
    private readonly string _stateFile;
    private readonly Func<PhotoLibrary?> _getLibrary;
    private readonly object _stateGate = new();
    private readonly ConcurrentDictionary<string, DeviceSyncStatus> _statuses = new(StringComparer.Ordinal);
    private readonly FileSyncEngine _engine;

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

    public PhotoSyncService(
        Func<ServerSettings> getSettings,
        string stateFile,
        Func<PhotoLibrary?> getLibrary,
        string? indexStateDirectory = null,
        SyncDirectoryOptions? engineOptions = null)
    {
        _getSettings = getSettings;
        _stateFile = stateFile;
        _getLibrary = getLibrary;

        var resolvedIndexDir = indexStateDirectory ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stateFile))!, "SyncIndex");
        _engine = new FileSyncEngine(engineOptions ?? new SyncDirectoryOptions
        {
            IncludeSubdirectories = false,
            FileFilter = path => MediaTypes.TryGetFormat(path, out _),
            RequireFolderMarker = true,
            AutoCreateFolderMarker = true,
            RespectStIgnore = true,
            IndexStateDirectory = resolvedIndexDir,
            TimestampToleranceMs = PhotoImporter.SyncTimestampToleranceMs,
            MaxUploadBytes = PhotoImporter.MaxUploadBytes,
            DeleteMode = SyncDeleteMode.RecycleBin,
        });
        _engine.DirectoryChanged += change => DirectoryChanged?.Invoke(change);
        LoadPersistedSummaries();
    }

    public FileSyncEngine Engine => _engine;

    public event Action? StatusChanged;

    /// <summary>Fired whenever FileSystemWatcher or a sync operation changes a watched PC sync directory.</summary>
    public event Action<SyncDirectoryChange>? DirectoryChanged;

    public int WatchedDirectoryCount => _engine.WatchedDirectoryCount;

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
                    _engine.GetOrWatch(dir);
                }
            }
            _engine.PruneUnusedWatchers(active);
            return;
        }
#endif
        var settings = _getSettings();
        foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
        {
            var globalDir = settings.ResolveGlobalPhoneSyncDirectory(category);
            if (!string.IsNullOrWhiteSpace(globalDir) && Directory.Exists(globalDir))
            {
                active.Add(globalDir);
                _engine.GetOrWatch(globalDir);
            }
        }

        foreach (var cfg in settings.DeviceSyncFolders ?? [])
        {
            if (!string.IsNullOrWhiteSpace(cfg.PhotosDirectory) && Directory.Exists(cfg.PhotosDirectory))
            {
                active.Add(cfg.PhotosDirectory);
                _engine.GetOrWatch(cfg.PhotosDirectory);
            }
            if (!string.IsNullOrWhiteSpace(cfg.ScreenshotsDirectory) && Directory.Exists(cfg.ScreenshotsDirectory))
            {
                active.Add(cfg.ScreenshotsDirectory);
                _engine.GetOrWatch(cfg.ScreenshotsDirectory);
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
                        _engine.GetOrWatch(dir);
                    }
                }
            }
        }

        _engine.PruneUnusedWatchers(active);
    }

    public void Dispose() => _engine.Dispose();

    public static string CategorySubfolder(SyncCategory category) => category switch
    {
        SyncCategory.Photos => "Camera",
        SyncCategory.Screenshots => "Screenshots",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, null),
    };

    public static string ComputeDirectoryKey(string fullPath) => SyncPathGuard.ComputeDirectoryKey(fullPath);

    /// <summary>
    /// Resolves the PC local directory for a device and sync category, or null when unconfigured.
    /// Priority:
    /// 1. Explicit per-device override in DeviceSyncFolders (if the device has one configured).
    /// 2. Global custom PhonePhotosDirectory / PhoneScreenshotsDirectory.
    /// 3. Default subfolder under PhotoRoot (&lt;PhotoRoot&gt;\手机照片 or &lt;PhotoRoot&gt;\手机截图).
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
        var perDevice = settings.DeviceSyncFolders?.FirstOrDefault(d =>
            string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)
            && (!string.IsNullOrWhiteSpace(d.PhotosDirectory) || !string.IsNullOrWhiteSpace(d.ScreenshotsDirectory)));
        if (perDevice is not null)
        {
            var explicitPath = category switch
            {
                SyncCategory.Photos => perDevice.PhotosDirectory,
                SyncCategory.Screenshots => perDevice.ScreenshotsDirectory,
                _ => null,
            };
            return !string.IsNullOrWhiteSpace(explicitPath) ? Path.GetFullPath(explicitPath.Trim()) : null;
        }

        var globalCustom = category switch
        {
            SyncCategory.Photos => settings.PhonePhotosDirectory,
            SyncCategory.Screenshots => settings.PhoneScreenshotsDirectory,
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(globalCustom))
        {
            var resolved = Path.GetFullPath(globalCustom.Trim());
            if (createFallbackIfRootExists)
            {
                var pathRoot = Path.GetPathRoot(resolved);
                if (!string.IsNullOrEmpty(pathRoot) && Directory.Exists(pathRoot))
                    Directory.CreateDirectory(resolved);
            }
            return resolved;
        }

        if (!string.IsNullOrWhiteSpace(settings.PhotoRoot))
        {
            var root = Path.GetFullPath(settings.PhotoRoot.Trim());
            var resolved = settings.ResolveDefaultPhoneSyncDirectory(category);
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
            var dir = ResolveDirectory(device.Id, device.Name, category, createFallbackIfRootExists: device.SyncEnabled);
            if (dir is null)
            {
                categories.Add(new SyncCategoryConfig(category, Configured: false, DirectoryKey: "", DirectoryExists: false, Revision: 0, MarkerValid: false));
            }
            else
            {
                var status = _engine.GetDirectoryStatus(dir);
                categories.Add(new SyncCategoryConfig(
                    category,
                    Configured: true,
                    DirectoryKey: status.DirectoryKey,
                    DirectoryExists: status.DirectoryExists,
                    Revision: status.Revision,
                    MarkerValid: status.MarkerValid));
            }
        }

        return new SyncConfigResponse(device.Id, device.Name, categories, SyncEnabled: device.SyncEnabled);
    }

    public SyncManifestResponse GetManifest(PairedDevice device, SyncCategory category, long? sinceRevision = null, bool forceRefresh = false)
    {
        var dir = RequireExistingDirectory(device, category);
        var manifest = _engine.GetManifest(dir, sinceRevision, forceRefresh);
        var entries = manifest.Files.Select(f => new SyncFileEntry(f.RelativePath, f.Size, f.LastModifiedMs)).ToList();
        return new SyncManifestResponse(
            category,
            ComputeDirectoryKey(dir),
            entries,
            manifest.Revision,
            Unchanged: manifest.Unchanged,
            IsDelta: manifest.IsDelta,
            DeletedFiles: manifest.DeletedPaths.Count > 0 ? manifest.DeletedPaths : null);
    }

    public SyncFingerprintResponse? GetFingerprint(PairedDevice device, SyncCategory category, string fileName)
    {
        var dir = RequireExistingDirectory(device, category);
        if (!_engine.TryResolveDownload(dir, fileName, out var fullPath, out var size, out var lastModifiedMs))
            return null;
        var fp = _engine.GetFingerprint(dir, fileName);
        if (fp is null)
            return null;
        return new SyncFingerprintResponse(Path.GetFileName(fullPath), fp, size, lastModifiedMs);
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
        var result = await _engine.SaveUploadAsync(dir, fileName, content, lastModifiedMs, overwrite, device.Id, cancellationToken);
        Log.ZLogInformation($"Synced upload {category}/{result.RelativePath} from {device.Name} ({result.Size} bytes)");
        return new SyncUploadResponse(result.RelativePath, result.Size, result.LastModifiedMs, result.Revision);
    }

    public SyncUploadOffsetResponse GetUploadOffset(
        PairedDevice device,
        SyncCategory category,
        string fileName,
        long totalSize,
        long? lastModifiedMs)
    {
        var dir = RequireExistingDirectory(device, category);
        var offset = _engine.GetUploadOffset(dir, device.Id, fileName, totalSize, lastModifiedMs);
        return new SyncUploadOffsetResponse(offset.UploadId, offset.ReceivedBytes, offset.TotalSize, offset.Exists);
    }

    public async Task<SyncUploadChunkResponse> AppendUploadChunkAsync(
        PairedDevice device,
        SyncCategory category,
        string fileName,
        long offset,
        long totalSize,
        long? lastModifiedMs,
        bool overwrite,
        Stream chunkStream,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(device, category);
        var res = await _engine.AppendUploadChunkAsync(
            dir, device.Id, fileName, offset, totalSize, lastModifiedMs, overwrite, chunkStream, cancellationToken);
        var committed = res.Committed is { } c
            ? new SyncUploadResponse(c.RelativePath, c.Size, c.LastModifiedMs, c.Revision)
            : null;
        if (committed is not null)
            Log.ZLogInformation($"Synced resumable upload {category}/{committed.FileName} from {device.Name} ({committed.Size} bytes)");
        return new SyncUploadChunkResponse(res.UploadId, res.ReceivedBytes, res.TotalSize, res.Completed, committed);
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
        return _engine.TryResolveDownload(dir, fileName, out fullPath, out size, out lastModifiedMs);
    }

    public async Task<SyncRenameResponse> RenameFileAsync(
        PairedDevice device,
        SyncCategory category,
        string fromFileName,
        string toFileName,
        long expectedSize,
        long expectedLastModifiedMs,
        string? expectedFingerprint,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(device, category);
        var res = await _engine.RenameFileAsync(
            dir, fromFileName, toFileName, expectedSize, expectedLastModifiedMs, expectedFingerprint, device.Id, cancellationToken);
        if (res.Renamed)
            Log.ZLogInformation($"Sync renamed {category}/{fromFileName} -> {res.RelativePath} (requested by {device.Name})");
        return new SyncRenameResponse(res.Renamed, res.SkippedMismatch, res.RelativePath, res.Size, res.LastModifiedMs, res.Revision);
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
        var res = await _engine.DeleteFileAsync(dir, fileName, expectedSize, expectedLastModifiedMs, device.Id, cancellationToken);
        return new SyncDeleteResponse(res.Deleted, res.SkippedModified, res.Revision);
    }

    public async Task<SyncConflictRenameResponse> RenameConflictAsync(
        PairedDevice device,
        SyncCategory category,
        string fileName,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(device, category);
        var res = await _engine.RenameConflictAsync(dir, fileName, device.Id, cancellationToken);
        return new SyncConflictRenameResponse(res.NewRelativePath, res.Size, res.LastModifiedMs, res.Revision);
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
        if (library is null || string.IsNullOrWhiteSpace(library.Root))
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
            throw new DirectoryNotFoundException("电脑端尚未配置此目录的同步路径，请在电脑管理窗口的“设置”页指定根目录或手机同步目录。");
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"电脑端的同步目录不存在：{dir}。请检查磁盘或重新配置。");
        return dir;
    }

    private void LoadPersistedSummaries()
    {
        try
        {
            if (!File.Exists(_stateFile))
                return;
            var list = JsonSerializer.Deserialize(File.ReadAllText(_stateFile), CoreJsonContext.Default.ListDeviceSyncStatus);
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
                SharedDataFile.WriteAllTextAtomic(_stateFile, JsonSerializer.Serialize(snapshot, CoreJsonContext.Default.ListDeviceSyncStatus));
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Could not persist sync state to {_stateFile}");
            }
        }
    }
}
