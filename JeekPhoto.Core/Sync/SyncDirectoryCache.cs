using System.Collections.Concurrent;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Sync;

public sealed record SyncDirectoryChange(string NormalizedDirectory, long Revision, string? OriginDeviceId);

/// <summary>
/// Maintains an in-memory manifest of a PC sync directory using FileSystemWatcher so repeated
/// manifest queries do zero disk enumeration and external PC file changes trigger instant SSE
/// notifications without polling.
/// </summary>
internal sealed class WatchedSyncDirectory : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(WatchedSyncDirectory));
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(400);
    private const int MaxDeltaHistory = 2000;

    private sealed record RevisionDelta(long Revision, List<string> UpsertedNames, List<string> DeletedNames);

    private readonly string _directory;
    private readonly Action<SyncDirectoryChange> _onChanged;
    private readonly object _gate = new();
    private readonly Dictionary<string, SyncFileEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RevisionDelta> _deltas = [];
    private readonly HashSet<string> _dirtyNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _debounceTimer;
    private FileSystemWatcher? _watcher;
    private long _revision;
    private long _earliestDeltaBaseRevision;
    private bool _initialized;
    private bool _needsFullRescan;
    private bool _disposed;

    public WatchedSyncDirectory(string normalizedDirectory, Action<SyncDirectoryChange> onChanged)
    {
        _directory = normalizedDirectory;
        _onChanged = onChanged;
        _debounceTimer = new Timer(_ => FlushWatcherChanges(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        InitializeLocked();
    }

    public string DirectoryPath => _directory;

    public bool IsWatching
    {
        get
        {
            lock (_gate)
                return _watcher is { EnableRaisingEvents: true };
        }
    }

    public (long Revision, bool Unchanged, bool IsDelta, List<SyncFileEntry> Files, List<string> DeletedFiles) GetManifestSince(
        long? sinceRevision = null,
        bool forceRefresh = false)
    {
        if (!Directory.Exists(_directory))
        {
            DisposeWatcher();
            throw new DirectoryNotFoundException($"电脑端的同步目录不存在：{_directory}。请检查磁盘或重新配置。");
        }

        lock (_gate)
        {
            if (!_initialized || _needsFullRescan || forceRefresh || _watcher is null)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }
            else if (_dirtyNames.Count > 0)
            {
                ApplyDirtyNamesLocked(emitIfChanged: false);
            }

            if (!forceRefresh && sinceRevision is { } rev && rev > 0)
            {
                if (rev == _revision)
                    return (_revision, Unchanged: true, IsDelta: false, [], []);

                if (rev >= _earliestDeltaBaseRevision && rev < _revision)
                {
                    var touchedUpserts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var touchedDeletes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var delta in _deltas)
                    {
                        if (delta.Revision <= rev)
                            continue;
                        foreach (var up in delta.UpsertedNames)
                            touchedUpserts.Add(up);
                        foreach (var del in delta.DeletedNames)
                            touchedDeletes.Add(del);
                    }

                    var upserted = new List<SyncFileEntry>();
                    foreach (var name in touchedUpserts)
                    {
                        if (_entries.TryGetValue(name, out var entry))
                            upserted.Add(entry);
                    }
                    upserted.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName));

                    var deleted = touchedDeletes
                        .Where(name => !_entries.ContainsKey(name))
                        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    return (_revision, Unchanged: false, IsDelta: true, upserted, deleted);
                }
            }

            var all = _entries.Values.OrderBy(e => e.FileName, StringComparer.OrdinalIgnoreCase).ToList();
            return (_revision, Unchanged: false, IsDelta: false, all, []);
        }
    }

    public long GetRevision()
    {
        if (!Directory.Exists(_directory))
        {
            DisposeWatcher();
            return 0;
        }

        lock (_gate)
        {
            if (!_initialized || _needsFullRescan || _watcher is null)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }
            else if (_dirtyNames.Count > 0)
            {
                ApplyDirtyNamesLocked(emitIfChanged: false);
            }

            return _revision;
        }
    }

    /// <summary>Updates the in-memory cache directly after a server-side upload/rename so clients see it immediately.</summary>
    public long RecordUpsert(SyncFileEntry entry, string? originDeviceId)
    {
        SyncDirectoryChange? change = null;
        lock (_gate)
        {
            if (!_initialized)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }

            _dirtyNames.Remove(entry.FileName);
            var changed = !_entries.TryGetValue(entry.FileName, out var existing)
                          || existing.Size != entry.Size
                          || existing.LastModifiedMs != entry.LastModifiedMs
                          || !string.Equals(existing.FileName, entry.FileName, StringComparison.Ordinal);
            _entries[entry.FileName] = entry;
            if (changed)
            {
                _revision++;
                AppendDeltaLocked([entry.FileName], []);
                change = new SyncDirectoryChange(_directory, _revision, originDeviceId);
            }
        }

        if (change is not null)
            _onChanged(change);
        return change?.Revision ?? GetRevision();
    }

    /// <summary>Updates the in-memory cache directly after a server-side delete/rename.</summary>
    public long RecordRemove(string fileName, string? originDeviceId)
    {
        SyncDirectoryChange? change = null;
        lock (_gate)
        {
            if (!_initialized)
            {
                RescanAllLocked(emitIfChanged: false, originDeviceId: null);
                EnsureWatcherLocked();
            }

            _dirtyNames.Remove(fileName);
            if (_entries.Remove(fileName))
            {
                _revision++;
                AppendDeltaLocked([], [fileName]);
                change = new SyncDirectoryChange(_directory, _revision, originDeviceId);
            }
        }

        if (change is not null)
            _onChanged(change);
        return change?.Revision ?? GetRevision();
    }

    private void InitializeLocked()
    {
        lock (_gate)
        {
            if (!Directory.Exists(_directory))
                return;
            RescanAllLocked(emitIfChanged: false, originDeviceId: null);
            EnsureWatcherLocked();
        }
    }

    private void EnsureWatcherLocked()
    {
        if (_disposed || _watcher is not null || !Directory.Exists(_directory))
            return;
        try
        {
            var watcher = new FileSystemWatcher(_directory)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += OnFileEvent;
            watcher.Changed += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnRenamedEvent;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not start FileSystemWatcher for sync directory {_directory}");
        }
    }

    private void DisposeWatcher()
    {
        lock (_gate)
        {
            if (_watcher is null)
                return;
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
            catch { /* best effort */ }
            _watcher = null;
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Name) || IsIgnoredWatcherName(e.Name))
            return;
        ScheduleDirtyName(e.Name);
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        var any = false;
        if (!string.IsNullOrWhiteSpace(e.OldName) && !IsIgnoredWatcherName(e.OldName))
        {
            ScheduleDirtyName(e.OldName);
            any = true;
        }

        if (!string.IsNullOrWhiteSpace(e.Name) && !IsIgnoredWatcherName(e.Name))
        {
            ScheduleDirtyName(e.Name);
            any = true;
        }

        if (!any)
            return;
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _needsFullRescan = true;
            _debounceTimer.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void ScheduleDirtyName(string name)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _dirtyNames.Add(name);
            _debounceTimer.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushWatcherChanges()
    {
        SyncDirectoryChange? change = null;
        var retryLater = false;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (!Directory.Exists(_directory))
            {
                DisposeWatcher();
                return;
            }

            if (_needsFullRescan)
            {
                change = RescanAllLocked(emitIfChanged: true, originDeviceId: null);
            }
            else if (_dirtyNames.Count > 0)
            {
                (change, retryLater) = ApplyDirtyNamesLocked(emitIfChanged: true);
            }

            if (retryLater)
                _debounceTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        }

        if (change is not null)
            _onChanged(change);
    }

    private SyncDirectoryChange? RescanAllLocked(bool emitIfChanged, string? originDeviceId)
    {
        var scanned = new Dictionary<string, SyncFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
        {
            if (TryBuildEntry(file, out var entry))
                scanned[entry.FileName] = entry;
        }

        var changed = !_initialized || scanned.Count != _entries.Count;
        if (!changed)
        {
            foreach (var (name, entry) in scanned)
            {
                if (!_entries.TryGetValue(name, out var prev)
                    || prev.Size != entry.Size
                    || prev.LastModifiedMs != entry.LastModifiedMs
                    || !string.Equals(prev.FileName, entry.FileName, StringComparison.Ordinal))
                {
                    changed = true;
                    break;
                }
            }
        }

        _entries.Clear();
        foreach (var (name, entry) in scanned)
            _entries[name] = entry;
        _dirtyNames.Clear();
        _needsFullRescan = false;

        if (!_initialized)
        {
            _initialized = true;
            _revision = Math.Max(1, _revision);
            _deltas.Clear();
            _earliestDeltaBaseRevision = _revision;
            return null;
        }

        if (changed)
        {
            _revision++;
            _deltas.Clear();
            _earliestDeltaBaseRevision = _revision;
            if (emitIfChanged)
                return new SyncDirectoryChange(_directory, _revision, originDeviceId);
        }

        return null;
    }

    private (SyncDirectoryChange? Change, bool RetryLater) ApplyDirtyNamesLocked(bool emitIfChanged)
    {
        var names = _dirtyNames.ToList();
        _dirtyNames.Clear();
        var upsertedNames = new List<string>();
        var deletedNames = new List<string>();
        var retryLater = false;

        foreach (var name in names)
        {
            var fullPath = Path.Combine(_directory, name);
            if (!File.Exists(fullPath))
            {
                if (_entries.Remove(name))
                    deletedNames.Add(name);
                continue;
            }

            try
            {
                // Verify the writer has finished writing before advertising the file.
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (stream.Length <= 0)
                    {
                        if (_entries.Remove(name))
                            deletedNames.Add(name);
                        continue;
                    }
                }

                var info = new FileInfo(fullPath);
                if (TryBuildEntry(info, out var entry))
                {
                    if (!_entries.TryGetValue(entry.FileName, out var prev)
                        || prev.Size != entry.Size
                        || prev.LastModifiedMs != entry.LastModifiedMs
                        || !string.Equals(prev.FileName, entry.FileName, StringComparison.Ordinal))
                    {
                        _entries[entry.FileName] = entry;
                        upsertedNames.Add(entry.FileName);
                    }
                }
                else if (_entries.Remove(name))
                {
                    deletedNames.Add(name);
                }
            }
            catch (IOException)
            {
                // File is still locked by copy/download; re-check shortly.
                _dirtyNames.Add(name);
                retryLater = true;
            }
            catch (UnauthorizedAccessException)
            {
                _dirtyNames.Add(name);
                retryLater = true;
            }
        }

        if (upsertedNames.Count > 0 || deletedNames.Count > 0)
        {
            _revision++;
            AppendDeltaLocked(upsertedNames, deletedNames);
            if (emitIfChanged)
                return (new SyncDirectoryChange(_directory, _revision, OriginDeviceId: null), retryLater);
        }

        return (null, retryLater);
    }

    private void AppendDeltaLocked(List<string> upsertedNames, List<string> deletedNames)
    {
        _deltas.Add(new RevisionDelta(_revision, upsertedNames, deletedNames));
        if (_deltas.Count > MaxDeltaHistory)
        {
            var drop = _deltas.Count - MaxDeltaHistory;
            _earliestDeltaBaseRevision = _deltas[drop - 1].Revision;
            _deltas.RemoveRange(0, drop);
        }
    }

    private static bool IsIgnoredWatcherName(string name) =>
        MediaTypes.IsIgnoredFile(name) || !MediaTypes.TryGetFormat(name, out _);

    private static bool TryBuildEntry(FileInfo file, out SyncFileEntry entry)
    {
        entry = null!;
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Attributes.HasFlag(FileAttributes.Hidden))
            return false;
        if (MediaTypes.IsIgnoredFile(file.Name))
            return false;
        if (!MediaTypes.TryGetFormat(file.Name, out _))
            return false;
        if (file.Length <= 0)
            return false;
        var mtimeMs = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        entry = new SyncFileEntry(file.Name, file.Length, mtimeMs);
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _debounceTimer.Dispose();
        }

        DisposeWatcher();
    }
}

/// <summary>Pool of watched PC sync directories, reused across requests and devices.</summary>
internal sealed class SyncDirectoryCache : IDisposable
{
    private readonly ConcurrentDictionary<string, WatchedSyncDirectory> _watchers = new(StringComparer.OrdinalIgnoreCase);

    public event Action<SyncDirectoryChange>? DirectoryChanged;

    public WatchedSyncDirectory GetOrWatch(string directory)
    {
        var normalized = NormalizePath(directory);
        return _watchers.GetOrAdd(normalized, dir => new WatchedSyncDirectory(dir, change => DirectoryChanged?.Invoke(change)));
    }

    public void PruneUnused(IEnumerable<string> activeDirectories)
    {
        var keep = new HashSet<string>(activeDirectories.Select(NormalizePath), StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, watcher) in _watchers.ToArray())
        {
            if (!keep.Contains(dir) && _watchers.TryRemove(dir, out var removed))
                removed.Dispose();
        }
    }

    public int WatchedCount => _watchers.Count;

    public static string NormalizePath(string directory) =>
        Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public void Dispose()
    {
        foreach (var (_, watcher) in _watchers.ToArray())
            watcher.Dispose();
        _watchers.Clear();
    }
}
