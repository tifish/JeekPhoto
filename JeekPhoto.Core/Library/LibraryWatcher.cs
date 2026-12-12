using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Turns file system events into reconciles of the affected directories. Events are collected
/// until the tree has been quiet for a few seconds (Syncthing writes a file in several steps);
/// a lost event buffer falls back to a full reconcile.
/// </summary>
internal sealed class LibraryWatcher : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(LibraryWatcher));
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    private readonly string _root;
    private readonly Func<IReadOnlyCollection<string>?, Task> _reconcile;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Lock _gate = new();
    private HashSet<string>? _pending;
    private bool _fullRequested;
    private DateTime _firstEvent;
    private bool _running;
    private bool _disposed;

    public LibraryWatcher(string root, Func<IReadOnlyCollection<string>?, Task> reconcile)
    {
        _root = root;
        _reconcile = reconcile;
        _timer = new Timer(_ => Flush());
        _watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Created += (_, e) => OnPath(e.FullPath);
        _watcher.Changed += (_, e) => OnPath(e.FullPath);
        _watcher.Deleted += (_, e) => OnPath(e.FullPath);
        _watcher.Renamed += (_, e) =>
        {
            OnPath(e.OldFullPath);
            OnPath(e.FullPath);
        };
        _watcher.Error += (_, e) =>
        {
            Log.ZLogWarning($"File watcher error, scheduling a full reconcile: {e.GetException().Message}");
            lock (_gate)
            {
                if (_disposed)
                    return;
                _fullRequested = true;
                Schedule();
            }
        };
        _watcher.EnableRaisingEvents = true;
    }

    private void OnPath(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        if (Directory.Exists(fullPath))
        {
            if (MediaTypes.IsIgnoredDirectory(name))
                return;
        }
        else if (MediaTypes.IsIgnoredFile(name))
        {
            return;
        }

        var fullRelative = Path.GetRelativePath(_root, fullPath);
        if (fullRelative.StartsWith("..", StringComparison.Ordinal))
            return;
        if (fullRelative != "." && fullRelative.Split('\\').Any(segment => segment.Length > 0 && MediaTypes.IsIgnoredDirectory(segment)))
            return;

        // Reconciling the parent covers both a changed file and an added or removed subfolder.
        var parent = Path.GetDirectoryName(fullPath) ?? _root;
        var relative = Path.GetRelativePath(_root, parent);
        if (relative == ".")
            relative = "";
        if (relative.StartsWith("..", StringComparison.Ordinal))
            return;

        lock (_gate)
        {
            if (_disposed)
                return;
            (_pending ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(relative);
            Schedule();
        }
    }

    private void Schedule()
    {
        if (_disposed)
            return;
        var now = DateTime.UtcNow;
        if (_firstEvent == default)
            _firstEvent = now;
        var due = now - _firstEvent >= MaxDelay ? TimeSpan.Zero : QuietPeriod;
        _timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Flush()
    {
        IReadOnlyCollection<string>? directories;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_running)
            {
                _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                return;
            }

            if (!_fullRequested && _pending is not { Count: > 0 })
                return;
            directories = _fullRequested ? null : _pending!.ToList();
            _pending = null;
            _fullRequested = false;
            _firstEvent = default;
            _running = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _reconcile(directories);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning($"Watcher reconcile failed: {ex.Message}");
            }
            finally
            {
                lock (_gate)
                    _running = false;
            }
        });
    }

    public void Dispose()
    {
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _timer.Dispose();
        }
    }
}
