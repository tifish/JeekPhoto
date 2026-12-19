using System.Collections.Concurrent;
using System.Diagnostics;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Core.Hosting;
using JeekPhoto.Core.Imaging;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Services;

/// <summary>
/// Samples activity off the UI thread. Workers read a cached decision, never native counters.
/// </summary>
public sealed class ActivityGovernor : IWorkloadGovernor, IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ActivityGovernor));
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, byte> _ownedProcesses = new();
    private readonly Lock _gate = new();
    private ActivityPolicy _policy = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _monitor;
    private Snapshot _snapshot = new(new(0, false, false, null, null, null), new("正在检测电脑活动", true, false), 0, "", false);
    private ActivitySample? _lastRealSample;
    private ActivitySample? _override;
    private TimeSpan _overrideUntil;
    private bool _localPlaybackActive;

    public sealed record Snapshot(ActivitySample Sample, ActivityDecision Decision, double SampledAtSeconds, string ProbeError, bool Simulated);

    public ActivityGovernor()
    {
        _ownedProcesses[Environment.ProcessId] = 0;
        _monitor = Task.Run(MonitorAsync);
    }

    public Snapshot Current => Volatile.Read(ref _snapshot);
    public bool IsStale => _clock.Elapsed.TotalSeconds - Current.SampledAtSeconds > 10;
    public int AllowedParallelism(int configuredMaximum) => IsStale ? 0 : Current.Decision.Parallelism(configuredMaximum);
    public string Describe()
    {
        if (IsStale)
            return Localizer.Get(LocKeys.Activity_Stale);
        var reason = LocalizeReason(Current.Decision.Reason);
        return Current.Decision.Paused ? Localizer.Get(LocKeys.Activity_SuffixPaused, reason)
            : Current.Decision.FullSpeed ? Localizer.Get(LocKeys.Activity_SuffixFull, reason)
            : Localizer.Get(LocKeys.Activity_SuffixSlow, reason);
    }

    private static string LocalizeReason(string reason) => reason switch
    {
        "正在检测电脑活动" => Localizer.Get(LocKeys.Activity_Probing),
        "全屏程序运行中" => Localizer.Get(LocKeys.Activity_FullScreen),
        "媒体正在播放" => Localizer.Get(LocKeys.Activity_MediaPlaying),
        "CPU 负载较高" => Localizer.Get(LocKeys.Activity_HighCpu),
        "GPU 负载较高" => Localizer.Get(LocKeys.Activity_HighGpu),
        "等待电脑负载稳定" => Localizer.Get(LocKeys.Activity_WaitingStable),
        "电脑空闲，负载较低" => Localizer.Get(LocKeys.Activity_IdleLowLoad),
        "负载信息暂不可用" => Localizer.Get(LocKeys.Activity_LoadUnavailable),
        "电脑使用中" => Localizer.Get(LocKeys.Activity_InUse),
        "电脑仍有其他任务运行" => Localizer.Get(LocKeys.Activity_OtherTasks),
        _ => reason,
    };

    public void TrackBackgroundProcess(int processId, bool active)
    {
        if (active) _ownedProcesses[processId] = 0;
        else _ownedProcesses.TryRemove(processId, out _);
    }

    /// <summary>Pauses background work immediately while the app's own video player is playing.</summary>
    public void SetLocalPlaybackActive(bool active)
    {
        lock (_gate)
        {
            if (_localPlaybackActive == active)
                return;
            _localPlaybackActive = active;
            if (_override is null && _lastRealSample is { } real)
                Publish(ApplyLocalPlayback(real), Current.ProbeError, false);
        }
    }

    private ActivitySample ApplyLocalPlayback(ActivitySample sample) =>
        _localPlaybackActive ? sample with { MediaPlaying = true } : sample;

    // Debug-only surface, with expiry so a failed test cannot leave simulated full speed on.
    internal void Simulate(string scenario, int seconds)
    {
        lock (_gate)
        {
            _override = scenario switch
            {
                "real" => null,
                "idle" => new(300, false, false, 5, 5, 0),
                "active" => new(0, false, false, 5, 5, 0),
                "fullscreen" => new(0, true, false, 5, 5, 0),
                "media" => new(300, false, true, 5, 5, 0),
                "cpu" => new(300, false, false, 90, 5, 0),
                "gpu" => new(300, false, false, 5, 90, 0),
                _ => throw new ArgumentException("Unknown activity scenario."),
            };
            _overrideUntil = _clock.Elapsed + TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 120));
            _policy = new();
            if (_override is { } sample) Publish(sample, "", true);
            else if (_lastRealSample is { } real) Publish(ApplyLocalPlayback(real), Current.ProbeError, false);
        }
    }

    private async Task MonitorAsync()
    {
        using var probes = new WindowsActivityProbe();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var sample = probes.Read(_ownedProcesses.Keys.ToHashSet());
                    lock (_gate)
                    {
                        _lastRealSample = sample;
                        if (_override is not null && _clock.Elapsed >= _overrideUntil)
                        {
                            _override = null;
                            _policy = new();
                        }
                        Publish(_override ?? ApplyLocalPlayback(sample), probes.Error, _override is not null);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.ZLogWarning(ex, $"Activity probe tick failed");
                }
                await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private void Publish(ActivitySample sample, string error, bool simulated)
    {
        var decision = _policy.Evaluate(sample, _clock.Elapsed);
        var previous = Current.Decision;
        Volatile.Write(ref _snapshot, new(sample, decision, _clock.Elapsed.TotalSeconds, error, simulated));
        if (decision != previous)
            Log.ZLogInformation($"Background activity: {decision.Reason}; paused={decision.Paused}, fullSpeed={decision.FullSpeed}, CPU={sample.CpuPercent}, GPU={sample.GpuPercent}, simulated={simulated}");
    }

    public void Dispose()
    {
        _stop.Cancel(); // Monitor owns the native handles; don't block the UI.
        _ = _monitor.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
