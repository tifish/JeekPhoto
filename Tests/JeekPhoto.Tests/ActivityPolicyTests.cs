using JeekPhoto.Core.Hosting;
using JeekPhoto.Core.Imaging;

namespace JeekPhoto.Tests;

public class ActivityPolicyTests
{
    private static ActivitySample Idle => new(300, false, false, 5, 5, 0);

    [Fact]
    public void Idle_keyboard_does_not_override_media_or_load()
    {
        foreach (var sample in new[] { Idle with { MediaPlaying = true }, Idle with { VideoDecodePercent = 2 },
                     Idle with { CpuPercent = 80 }, Idle with { GpuPercent = 80 } })
            Assert.Equal(0, new ActivityPolicy().Evaluate(sample, TimeSpan.Zero).Parallelism(16));
    }

    [Fact]
    public void Fullscreen_pauses_even_with_active_keyboard()
    {
        Assert.Equal(0, new ActivityPolicy().Evaluate(Idle with { IdleSeconds = 0, FullScreen = true }, TimeSpan.Zero).Parallelism(16));
    }

    [Fact]
    public void Only_known_low_load_and_idle_input_allow_full_speed()
    {
        var policy = new ActivityPolicy();
        Assert.Equal(16, policy.Evaluate(Idle, TimeSpan.Zero).Parallelism(16));
        Assert.Equal(4, policy.Evaluate(Idle with { IdleSeconds = 0 }, TimeSpan.Zero).Parallelism(16));
        Assert.Equal(4, policy.Evaluate(Idle with { CpuPercent = 50 }, TimeSpan.Zero).Parallelism(16));
        Assert.Equal(4, policy.Evaluate(Idle with { GpuPercent = null }, TimeSpan.Zero).Parallelism(16));
        Assert.Equal(4, policy.Evaluate(Idle with { CpuPercent = null }, TimeSpan.Zero).Parallelism(16));
    }

    [Fact]
    public void Recovery_requires_thirty_seconds_below_lower_load_thresholds()
    {
        var policy = new ActivityPolicy();
        Assert.True(policy.Evaluate(Idle with { CpuPercent = 80 }, TimeSpan.Zero).Paused);
        Assert.True(policy.Evaluate(Idle with { CpuPercent = 50 }, TimeSpan.FromSeconds(29)).Paused);
        Assert.True(policy.Evaluate(Idle, TimeSpan.FromSeconds(58)).Paused);
        Assert.False(policy.Evaluate(Idle, TimeSpan.FromSeconds(60)).Paused);
    }

    [Fact]
    public async Task Paused_work_cancels_without_running()
    {
        using var stop = new CancellationTokenSource();
        var wait = BackgroundWork.WaitAsync(() => true, stop.Token);
        Assert.False(wait.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }
}
