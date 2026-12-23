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
    /// <summary>Transfer direction from the local PC's perspective (Upload = PC sending to phone; Download = PC receiving from phone).</summary>
    public SyncTransferDirection Direction { get; set; }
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

public sealed class PhoneSyncDisabledException(string message) : InvalidOperationException(message);

/// <summary>
/// Photo-specific adapter over the reusable <see cref="FileSyncEngine"/> in JeekTools.NET:
/// resolves per-device Photos/Screenshots directories, enforces the desktop phone-sync toggle,
/// and tracks per-device live progress.
/// </summary>
public sealed class PhotoSyncService : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoSyncService));
    private static readonly TimeSpan ActiveStaleTimeout = TimeSpan.FromMinutes(2);

    private readonly Func<ServerSettings> _getSettings;
    private readonly string _stateFile;
    private readonly Func<PhotoLibrary?> _getLibrary;
    private readonly Func<string, bool>? _isEphemeralDevice;
    private readonly object _stateGate = new();
    private readonly ConcurrentDictionary<string, DeviceSyncStatus> _statuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveTransferTracker> _activeTransfers = new(StringComparer.Ordinal);
    private readonly FileSyncEngine _engine;

    private sealed class LiveTransferTracker
    {
        public readonly object Gate = new();
        public string DeviceName = "";
        public int ActiveUploads;
        public int ActiveDownloads;
        public SyncTransferDirection LastDirection;
        public SyncCategory? LastCategory;
        public string LastFileName = "";
        public DateTimeOffset LastUpdatedAt;
    }

    private sealed class TransferScope(PhotoSyncService owner, string deviceId, SyncTransferDirection localDirection) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.EndTransfer(deviceId, localDirection);
        }
    }

#if DEBUG
    private readonly object _simGate = new();
    private IReadOnlyList<DeviceSyncStatus>? _simulatedActiveStatuses;
    private DateTimeOffset _simulatedUntil;

    public void SetSimulatedActiveStatuses(IReadOnlyList<DeviceSyncStatus> statuses, TimeSpan duration)
    {
        var clamped = duration <= TimeSpan.Zero ? TimeSpan.FromSeconds(15)
            : duration > TimeSpan.FromSeconds(120) ? TimeSpan.FromSeconds(120)
            : duration;
        lock (_simGate)
        {
            _simulatedActiveStatuses = statuses.ToList();
            _simulatedUntil = DateTimeOffset.Now + clamped;
        }
        StatusChanged?.Invoke();
    }

    public void ClearSimulatedActiveStatuses()
    {
        bool had;
        lock (_simGate)
        {
            had = _simulatedActiveStatuses is not null;
            _simulatedActiveStatuses = null;
            _simulatedUntil = default;
        }
        if (had)
            StatusChanged?.Invoke();
    }

    private IReadOnlyList<DeviceSyncStatus>? GetActiveSimulation(DateTimeOffset now)
    {
        lock (_simGate)
        {
            if (_simulatedActiveStatuses is null)
                return null;
            if (now > _simulatedUntil)
            {
                _simulatedActiveStatuses = null;
                _simulatedUntil = default;
                return null;
            }
            return _simulatedActiveStatuses;
        }
    }
#endif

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
        SyncDirectoryOptions? engineOptions = null,
        Func<string, bool>? isEphemeralDevice = null)
    {
        _getSettings = getSettings;
        _stateFile = stateFile;
        _getLibrary = getLibrary;
        _isEphemeralDevice = isEphemeralDevice;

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

    public bool IsPhoneSyncEnabled => _getSettings().PhoneSyncEnabled;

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
        if (!settings.PhoneSyncEnabled)
        {
            _engine.PruneUnusedWatchers([]);
            return;
        }

        foreach (var dir in settings.GetAllConfiguredPhoneSyncDirectories())
        {
            if (Directory.Exists(dir))
            {
                active.Add(dir);
                _engine.GetOrWatch(dir);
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
    /// Resolves the explicitly configured PC local directory for a device and sync category,
    /// or null when that phone/category has no configured directory (never falls back to global or PhotoRoot paths).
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
        var explicitPath = _getSettings().ResolvePhoneSyncDirectory(deviceId, category);
        return explicitPath.Length > 0 ? explicitPath : null;
    }

    public SyncConfigResponse GetConfig(PairedDevice device)
    {
        var phoneSyncEnabled = IsPhoneSyncEnabled;
        var categories = new List<SyncCategoryConfig>(2);
        foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
        {
            if (!phoneSyncEnabled)
            {
                categories.Add(new SyncCategoryConfig(category, Configured: false, DirectoryKey: "", DirectoryExists: false, Revision: 0, MarkerValid: false));
                continue;
            }

            var dir = ResolveDirectory(device.Id, device.Name, category, createFallbackIfRootExists: true);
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

        return new SyncConfigResponse(device.Id, device.Name, categories, PhoneSyncEnabled: phoneSyncEnabled);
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

    public (bool Configured, SyncDirectoryStatus? Status, string? Directory) GetDirectoryStatusForDevice(string phoneDeviceId, SyncCategory category)
    {
        if (!IsPhoneSyncEnabled || string.IsNullOrWhiteSpace(phoneDeviceId))
            return (false, null, null);
        var dir = ResolveDirectory(phoneDeviceId, phoneDeviceId, category, createFallbackIfRootExists: false);
        if (dir is null)
            return (false, null, null);
        var status = _engine.GetDirectoryStatus(dir);
        return (true, status, dir);
    }

    public MeshPhoneSyncManifestResponse GetManifestForDevice(
        string phoneDeviceId,
        SyncCategory category,
        long? sinceRevision = null,
        bool forceRefresh = false)
    {
        var dir = RequireExistingDirectory(phoneDeviceId, category);
        var manifest = _engine.GetManifest(dir, sinceRevision, forceRefresh);
        var entries = manifest.Files.Select(f => new SyncFileEntry(f.RelativePath, f.Size, f.LastModifiedMs)).ToList();
        return new MeshPhoneSyncManifestResponse(
            phoneDeviceId,
            category,
            ComputeDirectoryKey(dir),
            entries,
            manifest.Revision,
            Unchanged: manifest.Unchanged,
            IsDelta: manifest.IsDelta,
            DeletedFiles: manifest.DeletedPaths.Count > 0 ? manifest.DeletedPaths : null);
    }

    public async Task<SyncUploadResponse> SaveUploadForDeviceAsync(
        string phoneDeviceId,
        SyncCategory category,
        string fileName,
        Stream content,
        long? lastModifiedMs,
        bool overwrite,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(phoneDeviceId, category);
        var result = await _engine.SaveUploadAsync(dir, fileName, content, lastModifiedMs, overwrite, originDeviceId, cancellationToken);
        Log.ZLogInformation($"Mesh synced phone upload {phoneDeviceId}/{category}/{result.RelativePath} ({result.Size} bytes)");
        return new SyncUploadResponse(result.RelativePath, result.Size, result.LastModifiedMs, result.Revision);
    }

    public bool TryResolveDownloadForDevice(
        string phoneDeviceId,
        SyncCategory category,
        string fileName,
        out string fullPath,
        out long size,
        out long lastModifiedMs)
    {
        var dir = RequireExistingDirectory(phoneDeviceId, category);
        return _engine.TryResolveDownload(dir, fileName, out fullPath, out size, out lastModifiedMs);
    }

    public async Task<SyncDeleteResponse> DeleteFileForDeviceAsync(
        string phoneDeviceId,
        SyncCategory category,
        string fileName,
        long expectedSize,
        long expectedLastModifiedMs,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(phoneDeviceId, category);
        var res = await _engine.DeleteFileAsync(dir, fileName, expectedSize, expectedLastModifiedMs, originDeviceId, cancellationToken);
        return new SyncDeleteResponse(res.Deleted, res.SkippedModified, res.Revision);
    }

    public async Task<SyncConflictRenameResponse> RenameConflictForDeviceAsync(
        string phoneDeviceId,
        SyncCategory category,
        string fileName,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var dir = RequireExistingDirectory(phoneDeviceId, category);
        var res = await _engine.RenameConflictAsync(dir, fileName, originDeviceId, cancellationToken);
        return new SyncConflictRenameResponse(res.NewRelativePath, res.Size, res.LastModifiedMs, res.Revision);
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

    /// <summary>
    /// Tracks an in-flight SyncApi HTTP transfer from the local PC's perspective:
    /// <see cref="SyncTransferDirection.Download"/> when the phone is uploading to this PC;
    /// <see cref="SyncTransferDirection.Upload"/> when the phone is downloading from this PC.
    /// </summary>
    public IDisposable BeginTransfer(PairedDevice device, SyncTransferDirection localDirection, SyncCategory category, string fileName)
    {
        var tracker = _activeTransfers.GetOrAdd(device.Id, _ => new LiveTransferTracker());
        lock (tracker.Gate)
        {
            tracker.DeviceName = device.Name;
            if (localDirection == SyncTransferDirection.Upload)
                tracker.ActiveUploads++;
            else if (localDirection == SyncTransferDirection.Download)
                tracker.ActiveDownloads++;
            tracker.LastDirection = localDirection;
            tracker.LastCategory = category;
            tracker.LastFileName = fileName;
            tracker.LastUpdatedAt = DateTimeOffset.Now;
        }
        StatusChanged?.Invoke();
        return new TransferScope(this, device.Id, localDirection);
    }

    private void EndTransfer(string deviceId, SyncTransferDirection localDirection)
    {
        if (!_activeTransfers.TryGetValue(deviceId, out var tracker))
            return;
        lock (tracker.Gate)
        {
            if (localDirection == SyncTransferDirection.Upload && tracker.ActiveUploads > 0)
                tracker.ActiveUploads--;
            else if (localDirection == SyncTransferDirection.Download && tracker.ActiveDownloads > 0)
                tracker.ActiveDownloads--;
            tracker.LastUpdatedAt = DateTimeOffset.Now;
        }
        StatusChanged?.Invoke();
    }

    private (bool InFlight, SyncTransferDirection Direction, SyncCategory? Category, string FileName, string DeviceName, DateTimeOffset UpdatedAt) TryGetLiveTransfer(
        string deviceId,
        DateTimeOffset now)
    {
        if (!_activeTransfers.TryGetValue(deviceId, out var tracker))
            return default;
        lock (tracker.Gate)
        {
            var stale = (now - tracker.LastUpdatedAt) > ActiveStaleTimeout;
            if (stale)
                return default;
            var inFlight = tracker.ActiveUploads > 0 || tracker.ActiveDownloads > 0;
            var dir = inFlight
                ? (tracker.ActiveUploads > 0 && tracker.ActiveDownloads > 0
                    ? tracker.LastDirection
                    : tracker.ActiveUploads > 0 ? SyncTransferDirection.Upload : SyncTransferDirection.Download)
                : ((now - tracker.LastUpdatedAt) <= TimeSpan.FromSeconds(5) ? tracker.LastDirection : SyncTransferDirection.None);
            return (inFlight, dir, tracker.LastCategory, tracker.LastFileName, tracker.DeviceName, tracker.LastUpdatedAt);
        }
    }

    public void ReportProgress(PairedDevice device, SyncProgressReport report)
    {
        var now = DateTimeOffset.Now;
        var live = TryGetLiveTransfer(device.Id, now);
        var liveDirection = live.Direction != SyncTransferDirection.None ? live.Direction : (SyncTransferDirection?)null;
        var shouldPersist = false;

        _statuses.AddOrUpdate(
            device.Id,
            _ => BuildStatus(device, report, now, existing: null, liveDirection, out shouldPersist),
            (_, existing) => BuildStatus(device, report, now, existing, liveDirection, out shouldPersist));

        if (shouldPersist)
            SavePersistedSummaries();

        StatusChanged?.Invoke();
    }

    public IReadOnlyList<DeviceSyncStatus> GetStatuses()
    {
        var now = DateTimeOffset.Now;
        var result = new List<DeviceSyncStatus>(_statuses.Count + _activeTransfers.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

#if DEBUG
        if (GetActiveSimulation(now) is { Count: > 0 } simulated)
        {
            foreach (var sim in simulated)
            {
                seen.Add(sim.DeviceId);
                result.Add(new DeviceSyncStatus
                {
                    DeviceId = sim.DeviceId,
                    DeviceName = sim.DeviceName,
                    Active = sim.Active,
                    Direction = sim.Direction,
                    Category = sim.Category,
                    Phase = sim.Phase,
                    Done = sim.Done,
                    Total = sim.Total,
                    CurrentFile = sim.CurrentFile,
                    Uploaded = sim.Uploaded,
                    Downloaded = sim.Downloaded,
                    DeletedRemote = sim.DeletedRemote,
                    DeletedLocal = sim.DeletedLocal,
                    Error = sim.Error,
                    UpdatedAt = now,
                    LastCompletedAt = sim.LastCompletedAt,
                    LastSummary = sim.LastSummary,
                });
            }
        }
#endif

        foreach (var status in _statuses.Values)
        {
            if (!seen.Add(status.DeviceId))
                continue;
            var live = TryGetLiveTransfer(status.DeviceId, now);
            var reportActive = status.Active && (now - status.UpdatedAt) <= ActiveStaleTimeout;
            var active = reportActive || live.InFlight;
            var direction = !active
                ? SyncTransferDirection.None
                : (live.InFlight && live.Direction != SyncTransferDirection.None
                    ? live.Direction
                    : status.Direction);
            var currentFile = !active ? ""
                : !string.IsNullOrEmpty(status.CurrentFile) && reportActive ? status.CurrentFile
                : live.FileName;
            var category = reportActive ? (status.Category ?? live.Category) : (live.InFlight ? live.Category : status.Category);
            var phase = reportActive ? status.Phase : "";

            result.Add(new DeviceSyncStatus
            {
                DeviceId = status.DeviceId,
                DeviceName = !string.IsNullOrEmpty(status.DeviceName) ? status.DeviceName : live.DeviceName,
                Active = active,
                Direction = direction,
                Category = category,
                Phase = phase,
                Done = reportActive ? status.Done : 0,
                Total = reportActive ? status.Total : 0,
                CurrentFile = currentFile,
                Uploaded = status.Uploaded,
                Downloaded = status.Downloaded,
                DeletedRemote = status.DeletedRemote,
                DeletedLocal = status.DeletedLocal,
                Error = status.Error,
                UpdatedAt = live.InFlight && live.UpdatedAt > status.UpdatedAt ? live.UpdatedAt : status.UpdatedAt,
                LastCompletedAt = status.LastCompletedAt,
                LastSummary = status.LastSummary,
            });
        }

        // Include devices that have an active SyncApi transfer even before their first /progress POST.
        foreach (var kv in _activeTransfers)
        {
            if (!seen.Add(kv.Key))
                continue;
            var live = TryGetLiveTransfer(kv.Key, now);
            if (!live.InFlight)
                continue;
            result.Add(new DeviceSyncStatus
            {
                DeviceId = kv.Key,
                DeviceName = !string.IsNullOrEmpty(live.DeviceName) ? live.DeviceName : kv.Key,
                Active = true,
                Direction = live.Direction,
                Category = live.Category,
                Phase = "",
                Done = 0,
                Total = 0,
                CurrentFile = live.FileName,
                UpdatedAt = live.UpdatedAt,
            });
        }

        return result.OrderByDescending(s => s.Active).ThenByDescending(s => s.UpdatedAt).ToList();
    }

    public bool RemoveDeviceStatus(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;
        _activeTransfers.TryRemove(deviceId, out _);
        if (!_statuses.TryRemove(deviceId, out _))
            return false;
        SavePersistedSummaries();
        StatusChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Resolves the transfer direction from the local PC's perspective:
    /// Upload = PC sending data to phone; Download = PC receiving data from phone.
    /// Supports both explicit <see cref="SyncProgressReport.Direction"/> (phone perspective)
    /// and backward-compatible inference from live SyncApi requests, phase text, and counter deltas.
    /// </summary>
    public static SyncTransferDirection ResolveLocalDirection(
        SyncProgressReport report,
        DeviceSyncStatus? existing,
        SyncTransferDirection? liveApiLocalDirection = null)
    {
        if (!report.Active)
            return SyncTransferDirection.None;

        // 1. Explicit direction reported by newer Android clients (reported from phone perspective -> invert for PC).
        if (report.Direction is { } reportedClientDir)
        {
            return reportedClientDir switch
            {
                SyncTransferDirection.Upload => SyncTransferDirection.Download,
                SyncTransferDirection.Download => SyncTransferDirection.Upload,
                _ => liveApiLocalDirection is SyncTransferDirection.Upload or SyncTransferDirection.Download
                    ? liveApiLocalDirection.Value
                    : SyncTransferDirection.None,
            };
        }

        // 2. Legacy client fallback: prefer explicit phase text when unambiguous.
        var phaseDir = InferLocalDirectionFromClientPhase(report.Phase, out var isExplicitNonTransferPhase);
        if (phaseDir != SyncTransferDirection.None)
            return phaseDir;

        // 3. Live SyncApi HTTP transfer direction (exact PC-side observation).
        if (liveApiLocalDirection is SyncTransferDirection.Upload or SyncTransferDirection.Download)
            return liveApiLocalDirection.Value;

        if (isExplicitNonTransferPhase)
            return SyncTransferDirection.None;

        // 4. Counter delta inference (phone Uploaded++ => PC Download; phone Downloaded++ => PC Upload).
        if (existing is { Active: true })
        {
            var uploadedDelta = report.Uploaded - existing.Uploaded;
            var downloadedDelta = report.Downloaded - existing.Downloaded;
            if (uploadedDelta > 0 && downloadedDelta <= 0)
                return SyncTransferDirection.Download;
            if (downloadedDelta > 0 && uploadedDelta <= 0)
                return SyncTransferDirection.Upload;
        }
        else
        {
            if (report.Uploaded > 0 && report.Downloaded == 0)
                return SyncTransferDirection.Download;
            if (report.Downloaded > 0 && report.Uploaded == 0)
                return SyncTransferDirection.Upload;
        }

        return SyncTransferDirection.None;
    }

    private static SyncTransferDirection InferLocalDirectionFromClientPhase(string? phase, out bool isExplicitNonTransfer)
    {
        isExplicitNonTransfer = false;
        if (string.IsNullOrWhiteSpace(phase))
            return SyncTransferDirection.None;

        var trimmed = phase.Trim();
        // Phone uploading to PC => PC Downloading.
        if (trimmed.Contains("上传", StringComparison.Ordinal)
            || trimmed.Contains("upload", StringComparison.OrdinalIgnoreCase))
            return SyncTransferDirection.Download;

        // Phone downloading from PC => PC Uploading.
        if (trimmed.Contains("下载", StringComparison.Ordinal)
            || trimmed.Contains("download", StringComparison.OrdinalIgnoreCase))
            return SyncTransferDirection.Upload;

        if (trimmed.Contains("扫描", StringComparison.Ordinal)
            || trimmed.Contains("对比", StringComparison.Ordinal)
            || trimmed.Contains("准备", StringComparison.Ordinal)
            || trimmed.Contains("重命名", StringComparison.Ordinal)
            || trimmed.Contains("删除", StringComparison.Ordinal)
            || trimmed.Contains("冲突", StringComparison.Ordinal)
            || trimmed.Contains("更新记录", StringComparison.Ordinal)
            || trimmed.Contains("完成", StringComparison.Ordinal)
            || trimmed.Contains("出错", StringComparison.Ordinal)
            || trimmed.Contains("scan", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("compar", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("prepar", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("renam", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("delet", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("conflict", StringComparison.OrdinalIgnoreCase))
        {
            isExplicitNonTransfer = true;
        }

        return SyncTransferDirection.None;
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
        SyncTransferDirection? liveApiLocalDirection,
        out bool shouldPersist)
    {
        shouldPersist = !report.Active;
        var summary = !report.Active
            ? FormatSummary(report)
            : existing?.LastSummary ?? "";
        var completedAt = !report.Active && string.IsNullOrWhiteSpace(report.Error)
            ? now
            : existing?.LastCompletedAt;
        var direction = ResolveLocalDirection(report, existing, liveApiLocalDirection);

        return new DeviceSyncStatus
        {
            DeviceId = device.Id,
            DeviceName = device.Name,
            Active = report.Active,
            Direction = direction,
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

    private string RequireExistingDirectory(PairedDevice device, SyncCategory category) =>
        RequireExistingDirectory(device.Id, category, device.Name);

    private string RequireExistingDirectory(string deviceId, SyncCategory category, string? deviceName = null)
    {
        if (!IsPhoneSyncEnabled)
            throw new PhoneSyncDisabledException("电脑端已关闭手机目录同步，请在电脑管理窗口的“同步”页开启。");
        var dir = ResolveDirectory(deviceId, deviceName ?? deviceId, category, createFallbackIfRootExists: true);
        if (dir is null)
            throw new DirectoryNotFoundException("电脑未设置此手机的同步目录，请在电脑管理窗口的“同步”页为此手机配置同步目录。");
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
                    .Where(s => s.DeviceId != "ephemeral"
                                && !s.DeviceId.StartsWith("ephemeral-", StringComparison.Ordinal)
                                && _isEphemeralDevice?.Invoke(s.DeviceId) != true)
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
