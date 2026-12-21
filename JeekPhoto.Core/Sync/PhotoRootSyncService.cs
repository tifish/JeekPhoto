using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekTools;
using JeekTools.Sync;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Sync;

public sealed class ExcludedPhoneDirectoryException(string message) : InvalidOperationException(message);

/// <summary>
/// Desktop-to-desktop sync adapter for <see cref="ServerSettings.PhotoRoot"/>.
/// Automatically identifies and strictly excludes every configured phone photo/screenshot
/// directory that lives inside PhotoRoot (normalized, case-insensitive, boundary-safe)
/// across manifest enumeration, incremental deltas, FileSystemWatcher notifications,
/// uploads, downloads, renames, and delete propagation.
/// </summary>
public sealed class PhotoRootSyncService : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoRootSyncService));

    private readonly Func<ServerSettings> _getSettings;
    private readonly string _indexStateDirectory;
    private readonly Lock _gate = new();
    private FileSyncEngine _engine;
    private string _activeRoot = "";
    private IReadOnlyList<string> _excludedRelativeDirs = [];
    private volatile bool _disposed;

    public PhotoRootSyncService(Func<ServerSettings> getSettings, string indexStateDirectory)
    {
        _getSettings = getSettings;
        _indexStateDirectory = indexStateDirectory;
        _excludedRelativeDirs = _getSettings().GetExcludedPhoneRelativeDirectories();
        _engine = CreateEngine();
    }

    public event Action<SyncDirectoryChange>? DirectoryChanged;

    public IReadOnlyList<string> ExcludedRelativeDirectories => _excludedRelativeDirs;

    public bool IsPathExcluded(string relativePath) =>
        ServerSettings.IsRelativePathExcluded(relativePath, _excludedRelativeDirs);

    public void Reload()
    {
        if (_disposed)
            return;

        var settings = _getSettings();
        var root = ServerSettings.NormalizePhotoRoot(settings.PhotoRoot);
        var nextExcluded = settings.GetExcludedPhoneRelativeDirectories();
        var excludedChanged = !_excludedRelativeDirs.SequenceEqual(nextExcluded, StringComparer.OrdinalIgnoreCase);

        lock (_gate)
        {
            _excludedRelativeDirs = nextExcluded;
            if (excludedChanged)
            {
                // Recreate the engine so previously indexed files under newly excluded phone directories
                // (and their delta history) are immediately purged from root sync state.
                var old = _engine;
                _engine = CreateEngine();
                old.Dispose();
                if (root.Length > 0 && Directory.Exists(root))
                {
                    try { _engine.GetManifest(root, sinceRevision: null, forceRefresh: true); }
                    catch (Exception ex) { Log.ZLogWarning(ex, $"Could not refresh PhotoRoot sync manifest after exclusion change"); }
                }
            }

            _activeRoot = root;
            if (root.Length > 0 && Directory.Exists(root))
            {
                _engine.GetOrWatch(root);
                _engine.PruneUnusedWatchers([root]);
            }
            else
            {
                _engine.PruneUnusedWatchers([]);
            }
        }
    }

    public MeshRootSyncConfigResponse GetConfig()
    {
        var root = GetConfiguredRoot();
        if (root.Length == 0)
            return new MeshRootSyncConfigResponse(Configured: false, DirectoryKey: "", DirectoryExists: false, Revision: 0, MarkerValid: false);
        var status = _engine.GetDirectoryStatus(root);
        return new MeshRootSyncConfigResponse(
            Configured: true,
            DirectoryKey: status.DirectoryKey,
            DirectoryExists: status.DirectoryExists,
            Revision: status.Revision,
            MarkerValid: status.MarkerValid);
    }

    public MeshRootSyncManifestResponse GetManifest(long? sinceRevision = null, bool forceRefresh = false)
    {
        var root = RequireConfiguredRoot();
        var manifest = _engine.GetManifest(root, sinceRevision, forceRefresh);
        var excluded = _excludedRelativeDirs;
        var entries = manifest.Files
            .Where(f => !ServerSettings.IsRelativePathExcluded(f.RelativePath, excluded))
            .Select(f => new SyncFileEntry(f.RelativePath, f.Size, f.LastModifiedMs))
            .ToList();
        var deleted = manifest.DeletedPaths
            .Where(p => !ServerSettings.IsRelativePathExcluded(p, excluded))
            .ToList();
        return new MeshRootSyncManifestResponse(
            SyncPathGuard.ComputeDirectoryKey(root),
            entries,
            manifest.Revision,
            Unchanged: manifest.Unchanged,
            IsDelta: manifest.IsDelta,
            DeletedFiles: deleted.Count > 0 ? deleted : null);
    }

    public async Task<SyncUploadResponse> SaveUploadAsync(
        string relativePath,
        Stream content,
        long? lastModifiedMs,
        bool overwrite,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var root = RequireConfiguredRoot();
        EnsureNotExcluded(relativePath);
        var res = await _engine.SaveUploadAsync(root, relativePath, content, lastModifiedMs, overwrite, originDeviceId, cancellationToken);
        return new SyncUploadResponse(res.RelativePath, res.Size, res.LastModifiedMs, res.Revision);
    }

    public bool TryResolveDownload(
        string relativePath,
        out string fullPath,
        out long size,
        out long lastModifiedMs)
    {
        var root = RequireConfiguredRoot();
        EnsureNotExcluded(relativePath);
        return _engine.TryResolveDownload(root, relativePath, out fullPath, out size, out lastModifiedMs);
    }

    public async Task<SyncDeleteResponse> DeleteFileAsync(
        string relativePath,
        long expectedSize,
        long expectedLastModifiedMs,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var root = RequireConfiguredRoot();
        EnsureNotExcluded(relativePath);
        var res = await _engine.DeleteFileAsync(root, relativePath, expectedSize, expectedLastModifiedMs, originDeviceId, cancellationToken);
        return new SyncDeleteResponse(res.Deleted, res.SkippedModified, res.Revision);
    }

    public async Task<SyncConflictRenameResponse> RenameConflictAsync(
        string relativePath,
        string? originDeviceId,
        CancellationToken cancellationToken)
    {
        var root = RequireConfiguredRoot();
        EnsureNotExcluded(relativePath);
        var res = await _engine.RenameConflictAsync(root, relativePath, originDeviceId, cancellationToken);
        return new SyncConflictRenameResponse(res.NewRelativePath, res.Size, res.LastModifiedMs, res.Revision);
    }

    private FileSyncEngine CreateEngine()
    {
        var engine = new FileSyncEngine(new SyncDirectoryOptions
        {
            IncludeSubdirectories = true,
            FileFilter = IsAllowedRootFile,
            RequireFolderMarker = true,
            AutoCreateFolderMarker = true,
            RespectStIgnore = true,
            IndexStateDirectory = _indexStateDirectory,
            TimestampToleranceMs = PhotoImporter.SyncTimestampToleranceMs,
            MaxUploadBytes = PhotoImporter.MaxUploadBytes,
            DeleteMode = SyncDeleteMode.RecycleBin,
        });
        engine.DirectoryChanged += change =>
        {
            var excluded = _excludedRelativeDirs;
            if (!change.HasInlineDelta)
            {
                DirectoryChanged?.Invoke(change);
                return;
            }
            var upserted = change.UpsertedFiles.Where(f => !ServerSettings.IsRelativePathExcluded(f.RelativePath, excluded)).ToList();
            var deleted = change.DeletedPaths.Where(p => !ServerSettings.IsRelativePathExcluded(p, excluded)).ToList();
            if (upserted.Count == 0 && deleted.Count == 0)
                return;
            DirectoryChanged?.Invoke(change with { UpsertedFiles = upserted, DeletedPaths = deleted });
        };
        return engine;
    }

    private bool IsAllowedRootFile(string relativePath)
    {
        if (ServerSettings.IsRelativePathExcluded(relativePath, _excludedRelativeDirs))
            return false;
        return MediaTypes.TryGetFormat(relativePath, out _);
    }

    private void EnsureNotExcluded(string relativePath)
    {
        if (ServerSettings.IsRelativePathExcluded(relativePath, _excludedRelativeDirs))
            throw new ExcludedPhoneDirectoryException($"路径属于手机同步目录，已从照片根目录同步中排除：{relativePath}");
    }

    private string GetConfiguredRoot() => ServerSettings.NormalizePhotoRoot(_getSettings().PhotoRoot);

    private string RequireConfiguredRoot()
    {
        var root = GetConfiguredRoot();
        if (root.Length == 0)
            throw new DirectoryNotFoundException("当前桌面节点未设置照片根目录。");
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"照片根目录不存在：{root}");
        return root;
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate)
            _engine.Dispose();
    }
}
