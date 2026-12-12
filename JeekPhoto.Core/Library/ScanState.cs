namespace JeekPhoto.Core.Library;

/// <summary>Progress of the current or last reconcile, read by the UI and the status API.</summary>
public sealed class ScanState
{
    private readonly Lock _gate = new();
    private int _inspected;
    private int _inspectTotal;
    private bool _isScanning;
    private bool _isFullScan;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;
    private int _lastInspected;
    private int _lastRemoved;
    private int _lastFilesSeen;
    private string? _lastError;

    public bool IsScanning { get { lock (_gate) return _isScanning; } }

    public bool IsFullScan { get { lock (_gate) return _isFullScan; } }

    public DateTimeOffset? StartedAt { get { lock (_gate) return _startedAt; } }

    public DateTimeOffset? FinishedAt { get { lock (_gate) return _finishedAt; } }

    public int InspectTotal => Volatile.Read(ref _inspectTotal);

    public int InspectDone => Volatile.Read(ref _inspected);

    public int LastInspected { get { lock (_gate) return _lastInspected; } }

    public int LastRemoved { get { lock (_gate) return _lastRemoved; } }

    public int LastFilesSeen { get { lock (_gate) return _lastFilesSeen; } }

    public string? LastError { get { lock (_gate) return _lastError; } }

    internal void Begin(bool full)
    {
        lock (_gate)
        {
            _isScanning = true;
            _isFullScan = full;
            _startedAt = DateTimeOffset.Now;
            Volatile.Write(ref _inspectTotal, 0);
            Volatile.Write(ref _inspected, 0);
        }
    }

    internal void SetInspectTotal(int total) => Volatile.Write(ref _inspectTotal, total);

    internal void Inspected() => Interlocked.Increment(ref _inspected);

    internal void Finish(int inspected, int removed, int filesSeen, string? error)
    {
        lock (_gate)
        {
            _isScanning = false;
            _finishedAt = DateTimeOffset.Now;
            _lastInspected = inspected;
            _lastRemoved = removed;
            if (_isFullScan || filesSeen > _lastFilesSeen)
                _lastFilesSeen = filesSeen;
            _lastError = error;
        }
    }
}
