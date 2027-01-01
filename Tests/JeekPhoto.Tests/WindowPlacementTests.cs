using Avalonia;
using JeekPhoto.Client.Views;

namespace JeekPhoto.Tests;

public class WindowPlacementTests
{
    private static readonly Size WinFrame = new(16, 39);

    [Theory]
    [InlineData(1920, 1032, 1.0, 1200, 720)]
    [InlineData(1920, 1020, 1.25, 1200, 720)]
    [InlineData(1920, 1032, 1.0, 920, 620)]
    [InlineData(1920, 1020, 1.25, 920, 620)]
    [InlineData(1920, 1008, 1.5, 920, 620)]
    [InlineData(1920, 1008, 1.5, 660, 620)]
    [InlineData(1366, 720, 1.0, 920, 620)]
    [InlineData(1366, 720, 1.0, 660, 620)]
    public void Keeps_default_sizes_when_they_fit_working_area(
        int workWidthPx,
        int workHeightPx,
        double scaling,
        double desiredW,
        double desiredH)
    {
        var work = new PixelRect(0, 0, workWidthPx, workHeightPx);
        var centered = new PixelPoint(
            (workWidthPx - (int)Math.Ceiling((desiredW + WinFrame.Width) * scaling)) / 2,
            (workHeightPx - (int)Math.Ceiling((desiredH + WinFrame.Height) * scaling)) / 2);

        var result = WindowPlacement.ClampBounds(work, scaling, desiredW, desiredH, centered, WinFrame);

        Assert.Equal(desiredW, result.ClientWidth);
        Assert.Equal(desiredH, result.ClientHeight);
        Assert.Equal(centered, result.Position);
        Assert.True(result.Position.Y >= work.Y);
    }

    [Theory]
    [InlineData(1920, 1020, 1.25, 1320, 880, 125, -64)]
    [InlineData(1920, 1008, 1.5, 1200, 720, 48, -65)]
    [InlineData(1920, 1008, 1.5, 1320, 880, -40, -185)]
    [InlineData(1920, 1032, 1.75, 1200, 720, -120, -140)]
    [InlineData(1920, 1032, 2.0, 920, 620, 0, -120)]
    [InlineData(1366, 720, 1.0, 1320, 880, 15, -100)]
    public void Clamps_oversized_window_and_keeps_title_bar_inside_working_area(
        int workWidthPx,
        int workHeightPx,
        double scaling,
        double desiredW,
        double desiredH,
        int desiredX,
        int desiredY)
    {
        var work = new PixelRect(0, 0, workWidthPx, workHeightPx);
        var result = WindowPlacement.ClampBounds(
            work,
            scaling,
            desiredW,
            desiredH,
            new PixelPoint(desiredX, desiredY),
            WinFrame);

        var frameWPx = (int)Math.Ceiling(WinFrame.Width * scaling);
        var frameHPx = (int)Math.Ceiling(WinFrame.Height * scaling);
        var outerWPx = (int)Math.Ceiling(result.ClientWidth * scaling) + frameWPx;
        var outerHPx = (int)Math.Ceiling(result.ClientHeight * scaling) + frameHPx;

        Assert.True(outerWPx <= work.Width, $"Outer width {outerWPx} > work width {work.Width} at scale {scaling}");
        Assert.True(outerHPx <= work.Height, $"Outer height {outerHPx} > work height {work.Height} at scale {scaling}");
        Assert.True(result.Position.X >= work.X);
        Assert.True(result.Position.Y >= work.Y);
        Assert.True(result.Position.X + outerWPx <= work.Right);
        Assert.True(result.Position.Y + outerHPx <= work.Bottom);
    }

    [Fact]
    public void Respects_left_taskbar_and_top_taskbar_offsets()
    {
        var leftTaskbarWork = new PixelRect(160, 0, 1528, 1080);
        var leftResult = WindowPlacement.ClampBounds(
            leftTaskbarWork,
            1.0,
            1600,
            1100,
            new PixelPoint(0, -20),
            WinFrame);

        Assert.Equal(1512, leftResult.ClientWidth);
        Assert.Equal(1041, leftResult.ClientHeight);
        Assert.Equal(new PixelPoint(160, 0), leftResult.Position);

        var topTaskbarWork = new PixelRect(0, 48, 1920, 1032);
        var topResult = WindowPlacement.ClampBounds(
            topTaskbarWork,
            1.0,
            920,
            620,
            new PixelPoint(100, 10),
            WinFrame);

        Assert.Equal(new PixelPoint(100, 48), topResult.Position);
    }

    [Fact]
    public void Clamps_negative_secondary_monitor_and_far_edge_positions()
    {
        var secondaryWork = new PixelRect(-1920, -100, 1920, 1032);
        var topLeft = WindowPlacement.ClampBounds(
            secondaryWork,
            1.0,
            920,
            620,
            new PixelPoint(-2100, -150),
            WinFrame);

        Assert.Equal(new PixelPoint(-1920, -100), topLeft.Position);

        var primaryWork = new PixelRect(0, 0, 1920, 1032);
        var bottomRight = WindowPlacement.ClampBounds(
            primaryWork,
            1.0,
            920,
            620,
            new PixelPoint(1500, 800),
            WinFrame);

        Assert.Equal(new PixelPoint(1920 - 936, 1032 - 659), bottomRight.Position);
    }

    [Fact]
    public void Lowers_effective_minimum_when_screen_is_shorter_than_min_size()
    {
        var shortWork = new PixelRect(0, 0, 1280, 500);
        var result = WindowPlacement.ClampBounds(
            shortWork,
            1.0,
            920,
            620,
            new PixelPoint(100, -60),
            WinFrame,
            minClientWidth: 720,
            minClientHeight: 500);

        Assert.Equal(920, result.ClientWidth);
        Assert.Equal(461, result.ClientHeight);
        Assert.Equal(new PixelPoint(100, 0), result.Position);
    }

    [Fact]
    public void Preserves_design_max_height_on_large_screen_and_caps_on_small_screen()
    {
        var largeWork = new PixelRect(0, 0, 3840, 2100);
        var large = WindowPlacement.ClampBounds(
            largeWork,
            1.5,
            500,
            800,
            new PixelPoint(200, 100),
            WinFrame,
            designMaxHeight: 640);

        Assert.Equal(640, large.MaxClientHeight);
        Assert.Equal(640, large.ClientHeight);

        var smallWork = new PixelRect(0, 0, 1920, 1032);
        var small = WindowPlacement.ClampBounds(
            smallWork,
            1.75,
            500,
            800,
            new PixelPoint(200, -40),
            WinFrame,
            designMaxHeight: 640);

        var expectedMax = Math.Floor((1032 - Math.Ceiling(WinFrame.Height * 1.75)) / 1.75);
        Assert.Equal(expectedMax, small.MaxClientHeight);
        Assert.Equal(expectedMax, small.ClientHeight);
        Assert.Equal(0, small.Position.Y);
    }

    [Fact]
    public void Handles_degenerate_screen_scaling_and_empty_working_area()
    {
        var tinyWork = new PixelRect(10, 20, 30, 30);
        var tiny = WindowPlacement.ClampBounds(
            tinyWork,
            1.0,
            500,
            400,
            new PixelPoint(-100, -200),
            WinFrame);

        Assert.Equal(14, tiny.ClientWidth);
        Assert.Equal(1, tiny.ClientHeight);
        Assert.Equal(new PixelPoint(10, 20), tiny.Position);

        var invalidScale = WindowPlacement.ClampBounds(
            new PixelRect(0, 0, 1920, 1032),
            0,
            1200,
            720,
            new PixelPoint(50, -30),
            WinFrame);

        Assert.Equal(1200, invalidScale.ClientWidth);
        Assert.Equal(720, invalidScale.ClientHeight);
        Assert.Equal(new PixelPoint(50, 0), invalidScale.Position);

        var emptyWork = WindowPlacement.ClampBounds(
            new PixelRect(0, 0, 0, 0),
            1.5,
            800,
            600,
            new PixelPoint(12, 34),
            WinFrame);

        Assert.Equal(800, emptyWork.ClientWidth);
        Assert.Equal(600, emptyWork.ClientHeight);
        Assert.Equal(new PixelPoint(12, 34), emptyWork.Position);
    }

    [Theory]
    [InlineData(1920, 1008, 1.5, 24, 58, 1200, 720, 48, -65)]
    [InlineData(1920, 1032, 1.75, 28, 68, 1200, 720, -100, -135)]
    [InlineData(2560, 1344, 2.0, 32, 78, 1200, 720, 64, -87)]
    [InlineData(3840, 2016, 3.0, 48, 117, 1200, 720, 96, -130)]
    [InlineData(1528, 1080, 1.5, 24, 58, 1200, 720, -150, -40)]
    public void ClampBoundsPixels_uses_exact_physical_frame_overhead_across_dpi_scales(
        int workWidthPx,
        int workHeightPx,
        double scaling,
        int frameExtraWPx,
        int frameExtraHPx,
        double desiredW,
        double desiredH,
        int desiredX,
        int desiredY)
    {
        var work = new PixelRect(0, 0, workWidthPx, workHeightPx);
        var result = WindowPlacement.ClampBoundsPixels(
            work,
            scaling,
            desiredW,
            desiredH,
            new PixelPoint(desiredX, desiredY),
            new PixelSize(frameExtraWPx, frameExtraHPx));

        var outerW = (int)Math.Ceiling(result.ClientWidth * scaling) + frameExtraWPx;
        var outerH = (int)Math.Ceiling(result.ClientHeight * scaling) + frameExtraHPx;

        Assert.True(outerW <= work.Width, $"Outer width {outerW} > work width {work.Width}");
        Assert.True(outerH <= work.Height, $"Outer height {outerH} > work height {work.Height}");
        Assert.True(result.Position.X >= work.X);
        Assert.True(result.Position.Y >= work.Y);
        Assert.True(result.Position.X + outerW <= work.Right);
        Assert.True(result.Position.Y + outerH <= work.Bottom);
    }

    [Theory]
    [InlineData(0, 0, 1920, 1008, 48, -65, 1824, 1139, 48, 0, 1824, 1008)]
    [InlineData(160, 0, 1528, 1080, 40, -120, 1216, 759, 160, 0, 1216, 759)]
    [InlineData(0, 48, 1920, 1032, 300, 0, 1216, 759, 300, 48, 1216, 759)]
    [InlineData(0, -1080, 1920, 1008, 200, -1200, 1216, 759, 200, -1080, 1216, 759)]
    [InlineData(3840, 540, 1920, 1032, 3700, 400, 1216, 759, 3840, 540, 1216, 759)]
    [InlineData(0, 0, 1920, 1008, 900, 500, 1216, 759, 704, 249, 1216, 759)]
    public void ClampOuterRectToWorkingArea_keeps_win32_outer_frame_inside_rcWork(
        int workX, int workY, int workW, int workH,
        int rectX, int rectY, int rectW, int rectH,
        int expectedX, int expectedY, int expectedW, int expectedH)
    {
        var work = new PixelRect(workX, workY, workW, workH);
        var actual = new PixelRect(rectX, rectY, rectW, rectH);
        var clamped = WindowPlacement.ClampOuterRectToWorkingArea(actual, work);

        Assert.Equal(new PixelRect(expectedX, expectedY, expectedW, expectedH), clamped);
        Assert.True(clamped.X >= work.X);
        Assert.True(clamped.Y >= work.Y);
        Assert.True(clamped.Right <= work.Right);
        Assert.True(clamped.Bottom <= work.Bottom);
    }

    [Fact]
    public void CenterInWorkingArea_never_places_title_bar_above_top_edge()
    {
        var work = new PixelRect(160, 48, 1528, 1032);

        var fits = WindowPlacement.CenterInWorkingArea(work, new PixelSize(1216, 759));
        Assert.Equal(new PixelPoint(160 + (1528 - 1216) / 2, 48 + (1032 - 759) / 2), fits);

        var oversized = WindowPlacement.CenterInWorkingArea(work, new PixelSize(1800, 1400));
        Assert.Equal(new PixelPoint(160, 48), oversized);
    }

    [Theory]
    [InlineData(Avalonia.Controls.WindowState.Normal, true)]
    [InlineData(Avalonia.Controls.WindowState.Maximized, false)]
    [InlineData(Avalonia.Controls.WindowState.Minimized, false)]
    [InlineData(Avalonia.Controls.WindowState.FullScreen, false)]
    public void ShouldClamp_only_applies_to_normal_state(Avalonia.Controls.WindowState state, bool expected)
    {
        Assert.Equal(expected, WindowPlacement.ShouldClamp(state));
    }

    [Fact]
    public void WindowMaximizedState_preserves_maximized_across_minimize_fullscreen_and_freeze()
    {
        var writes = new List<bool>();
        var tracker = new WindowMaximizedState(initiallyMaximized: false, writes.Add);

        tracker.OnWindowStateChanged(Avalonia.Controls.WindowState.Maximized);
        Assert.True(tracker.IsMaximized);
        Assert.Equal(Avalonia.Controls.WindowState.Maximized, tracker.RestoreState);
        Assert.Equal([true], writes);

        // Minimizing or entering fullscreen must not erase or overwrite the maximized state.
        tracker.OnWindowStateChanged(Avalonia.Controls.WindowState.Minimized);
        tracker.OnWindowStateChanged(Avalonia.Controls.WindowState.FullScreen);
        Assert.True(tracker.IsMaximized);
        Assert.Equal(Avalonia.Controls.WindowState.Maximized, tracker.RestoreState);
        Assert.Equal([true], writes);

        // Teardown freeze blocks subsequent Normal transitions (e.g. leaving fullscreen during close).
        tracker.FreezeAndFlush();
        tracker.OnWindowStateChanged(Avalonia.Controls.WindowState.Normal);
        Assert.True(tracker.IsMaximized);
        Assert.Equal([true], writes);
    }

    [Fact]
    public void WindowMaximizedState_tracks_normal_restore_and_fullscreen_without_false_positives()
    {
        var writes = new List<bool>();
        var normalTracker = new WindowMaximizedState(initiallyMaximized: false, writes.Add);
        normalTracker.OnWindowStateChanged(Avalonia.Controls.WindowState.FullScreen);
        normalTracker.OnWindowStateChanged(Avalonia.Controls.WindowState.Minimized);
        normalTracker.FreezeAndFlush();
        Assert.False(normalTracker.IsMaximized);
        Assert.Empty(writes);

        var maxWrites = new List<bool>();
        var maxTracker = new WindowMaximizedState(initiallyMaximized: true, maxWrites.Add);
        Assert.True(maxTracker.IsMaximized);
        maxTracker.OnWindowStateChanged(Avalonia.Controls.WindowState.Maximized);
        Assert.Empty(maxWrites);
        maxTracker.OnWindowStateChanged(Avalonia.Controls.WindowState.Normal);
        Assert.False(maxTracker.IsMaximized);
        Assert.Equal(Avalonia.Controls.WindowState.Normal, maxTracker.RestoreState);
        Assert.Equal([false], maxWrites);
    }
}
