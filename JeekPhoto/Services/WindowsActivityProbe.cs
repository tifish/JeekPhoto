using System.Diagnostics;
using System.Runtime.InteropServices;
using JeekPhoto.Core.Hosting;
using JeekTools;
using Windows.Media.Control;

namespace JeekPhoto.Services;

/// <summary>Read-only Windows signals; never enumerates files or sends input to other apps.</summary>
internal sealed class WindowsActivityProbe : IDisposable
{
    private ulong _idle, _total;
    private readonly Dictionary<int, long> _processTimes = [];
    private nint _query, _gpu;
    private bool _gpuPrimed;
    private DateTime _retryGpu;
    private Task<GlobalSystemMediaTransportControlsSessionManager>? _media;
    private DateTime _retryMedia;
    public string Error { get; private set; } = "";

    public ActivitySample Read(IReadOnlySet<int> owned)
    {
        var errors = new List<string>();
        double? cpu = ReadCpu(owned);
        if (cpu is null) errors.Add("CPU sample unavailable");
        var (gpu, decode) = ReadGpu(owned);
        if (gpu is null) errors.Add("GPU counters unavailable or warming up");
        var media = ReadMedia(errors);
        var fullScreen = SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;
        fullScreen |= ForegroundCoversMonitor();
        Error = string.Join("; ", errors);
        return new(UserActivityDetector.GetIdleTimeMs() / 1000.0, fullScreen, media, cpu, gpu, decode);
    }

    private double? ReadCpu(IReadOnlySet<int> owned)
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        var total = kernel + user;
        var elapsed = total - _total;
        var idleElapsed = idle - _idle;
        var first = _total == 0;
        _total = total;
        _idle = idle;
        long ownedTicks = 0;
        foreach (var id in owned)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                var ticks = process.TotalProcessorTime.Ticks;
                // Tracked child processes are registered immediately after creation. Their
                // first sample belongs to this interval too, otherwise ffmpeg pauses itself.
                ownedTicks += Math.Max(0, ticks - _processTimes.GetValueOrDefault(id));
                _processTimes[id] = ticks;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        foreach (var id in _processTimes.Keys.Where(id => !owned.Contains(id)).ToArray()) _processTimes.Remove(id);
        return first || elapsed == 0 ? null : Math.Clamp(100.0 * ((double)elapsed - idleElapsed - ownedTicks) / elapsed, 0, 100);
    }

    private static readonly int CounterItemSize = Marshal.SizeOf<CounterItem>();

    private (double? Gpu, double? Decode) ReadGpu(IReadOnlySet<int> owned)
    {
        if (_query == 0)
        {
            if (DateTime.UtcNow < _retryGpu) return (null, null);
            _retryGpu = DateTime.UtcNow.AddMinutes(1);
            if (PdhOpenQueryW(null, 0, out _query) != 0) return (null, null);
            if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _gpu) != 0)
            {
                PdhCloseQuery(_query);
                _query = 0;
                return (null, null);
            }
        }
        if (PdhCollectQueryData(_query) != 0)
        {
            PdhCloseQuery(_query);
            _query = 0;
            _gpu = 0;
            _gpuPrimed = false;
            return (null, null);
        }
        if (!_gpuPrimed) { _gpuPrimed = true; return (null, null); }
        uint bytes = 0;
        const uint moreData = 0x800007D2, format = 0x200;
        if (PdhGetFormattedCounterArrayW(_gpu, format, ref bytes, out _, 0) != moreData || bytes == 0)
            return (null, null);
        var buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (PdhGetFormattedCounterArrayW(_gpu, format, ref bytes, out var count, buffer) != 0) return (null, null);
            var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(buffer + i * CounterItemSize);
                if (item.Status > 1 || !double.IsFinite(item.Value)) continue;
                var name = Marshal.PtrToStringUni(item.Name) ?? "";
                if (!name.StartsWith("pid_", StringComparison.Ordinal)) continue;
                var end = name.IndexOf('_', 4);
                if (end < 0 || !int.TryParse(name.AsSpan(4, end - 4), out var pid)) continue;
                if (owned.Contains(pid)) continue;
                // Sum processes sharing one physical engine, then take the busiest engine.
                var engine = name[(end + 1)..];
                engines[engine] = engines.GetValueOrDefault(engine) + Math.Max(0, item.Value);
            }
            return (Math.Min(100, engines.Values.DefaultIfEmpty().Max()),
                Math.Min(100, engines.Where(e => e.Key.Contains("VideoDecode", StringComparison.OrdinalIgnoreCase)).Select(e => e.Value).DefaultIfEmpty().Max()));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private bool ReadMedia(List<string> errors)
    {
        try
        {
            if (_media is null && DateTime.UtcNow >= _retryMedia)
                _media = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask();
            if (_media is { IsCompletedSuccessfully: true })
                return _media.Result.GetSessions().Any(session => session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
            if (_media is { IsFaulted: true }) throw _media.Exception!;
            if (_media is { IsCanceled: true })
            {
                _media = null;
                _retryMedia = DateTime.UtcNow.AddMinutes(1);
            }
            errors.Add("Media sessions unavailable or warming up");
        }
        catch (Exception ex)
        {
            errors.Add($"Media sessions unavailable ({ex.GetType().Name})");
            _media = null;
            _retryMedia = DateTime.UtcNow.AddMinutes(1);
        }
        return false;
    }

    private static bool ForegroundCoversMonitor()
    {
        var window = GetForegroundWindow();
        if (window == 0 || window == GetShellWindow() || window == GetDesktopWindow() || IsIconic(window)) return false;
        var name = new System.Text.StringBuilder(128);
        GetClassNameW(window, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW") return false;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(MonitorFromWindow(window, 2), ref monitor)) return false;
        if (DwmGetWindowAttribute(window, 9, out var bounds, Marshal.SizeOf<Rect>()) != 0 && !GetWindowRect(window, out bounds)) return false;
        // Use the entire monitor, not its work area (ordinary maximized windows).
        return bounds.Left <= monitor.Monitor.Left && bounds.Top <= monitor.Monitor.Top
            && bounds.Right >= monitor.Monitor.Right && bounds.Bottom >= monitor.Monitor.Bottom;
    }

    public void Dispose()
    {
        if (_query != 0)
        {
            PdhCloseQuery(_query);
            _query = 0;
            _gpu = 0;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct CounterItem
    {
        [FieldOffset(0)] public nint Name;
        [FieldOffset(8)] public uint Status;
        [FieldOffset(16)] public double Value;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, nuint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint user, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bytes, out uint count, nint buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect rect, int size);
}
