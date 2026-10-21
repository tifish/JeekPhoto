namespace JeekPhoto.Core.Hosting;

/// <summary>Pure scheduling policy; hardware probes and the UI live in the tray app.</summary>
public sealed record ActivitySample(double IdleSeconds, bool FullScreen, bool MediaPlaying,
    double? CpuPercent, double? GpuPercent, double? VideoDecodePercent);

public sealed record ActivityDecision(string Reason, bool Paused, bool FullSpeed)
{
    public int Parallelism(int maximum) => Paused ? 0 : FullSpeed ? Math.Max(1, maximum) : Math.Max(1, maximum / 4);
}

public sealed class ActivityPolicy
{
    private TimeSpan _resumeAfter;
    private bool _loadPaused;

    public ActivityDecision Evaluate(ActivitySample sample, TimeSpan now)
    {
        var reason = sample.FullScreen ? "全屏程序运行中"
            : sample.MediaPlaying || sample.VideoDecodePercent >= 1 ? "媒体正在播放"
            : sample.CpuPercent >= 70 ? "CPU 负载较高"
            : sample.GpuPercent >= 60 ? "GPU 负载较高" : null;
        if (reason is not null)
        {
            _loadPaused = true;
            _resumeAfter = now + TimeSpan.FromSeconds(30);
            return new(reason, true, false);
        }

        // Hysteresis: high load must fall below these lower limits before the quiet period starts.
        if (_loadPaused && (sample.CpuPercent >= 40 || sample.GpuPercent >= 30))
            _resumeAfter = now + TimeSpan.FromSeconds(30);
        if (now < _resumeAfter)
            return new("等待电脑负载稳定", true, false);
        _loadPaused = false;
        var full = sample.IdleSeconds >= 120 && sample.CpuPercent is < 40 && sample.GpuPercent is < 30;
        var description = full ? "电脑空闲，负载较低"
            : sample.CpuPercent is null || sample.GpuPercent is null ? "负载信息暂不可用"
            : sample.IdleSeconds < 120 ? "电脑使用中" : "电脑仍有其他任务运行";
        return new(description, false, full);
    }
}
