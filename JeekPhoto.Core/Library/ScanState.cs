namespace JeekPhoto.Core.Library;

/// <summary>Progress of the current or last reconcile, read by the UI and the status API.</summary>
public sealed class ScanState
{
    private readonly object _gate = new();
    private int _inspected;

    public bool IsScanning { get; private set; }

    public bool IsFullScan { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public int InspectTotal { get; private set; }

    public int InspectDone => Volatile.Read(ref _inspected);

    public int LastInspected { get; private set; }

    public int LastRemoved { get; private set; }

    public int LastFilesSeen { get; private set; }

    public string? LastError { get; private set; }

    internal void Begin(bool full)
    {
        lock (_gate)
        {
            IsScanning = true;
            IsFullScan = full;
            StartedAt = DateTimeOffset.Now;
            InspectTotal = 0;
            Volatile.Write(ref _inspected, 0);
        }
    }

    internal void SetInspectTotal(int total) => InspectTotal = total;

    internal void Inspected() => Interlocked.Increment(ref _inspected);

    internal void Finish(int inspected, int removed, int filesSeen, string? error)
    {
        lock (_gate)
        {
            IsScanning = false;
            FinishedAt = DateTimeOffset.Now;
            LastInspected = inspected;
            LastRemoved = removed;
            if (IsFullScan || filesSeen > LastFilesSeen)
                LastFilesSeen = filesSeen;
            LastError = error;
        }
    }
}
