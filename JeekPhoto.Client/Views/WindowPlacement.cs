using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace JeekPhoto.Client.Views;

/// <summary>Client size (DIPs) and outer top-left position (physical pixels) clamped to a screen working area.</summary>
public readonly record struct ClampedWindowBounds(
    double ClientWidth,
    double ClientHeight,
    double MaxClientWidth,
    double MaxClientHeight,
    PixelPoint Position);

/// <summary>
/// Keeps windows inside their target screen's working area across resolutions and DPI scales so the
/// title bar never ends up above the top edge (where it cannot be dragged or maximized).
/// </summary>
public static class WindowPlacement
{
    /// <summary>Conservative Windows 10/11 non-client frame overhead (DIPs) used before FrameSize is available.</summary>
    public static readonly Size DefaultFrameExtra = new(16, 40);

    private sealed class WindowMetrics(Window window)
    {
        public double DesignMinWidth { get; } = window.MinWidth;
        public double DesignMinHeight { get; } = window.MinHeight;
        public double DesignMaxWidth { get; } = window.MaxWidth;
        public double DesignMaxHeight { get; } = window.MaxHeight;
        public bool IsSizeToContent { get; } = window.SizeToContent != SizeToContent.Manual;
        public bool IsClamping { get; set; }
    }

    private static readonly ConditionalWeakTable<Window, WindowMetrics> Metrics = new();

    /// <summary>
    /// Attaches automatic working-area clamping on open (and on size growth for SizeToContent dialogs).
    /// Call after InitializeComponent() or after setting initial Size/Min/Max/SizeToContent properties.
    /// </summary>
    public static void Attach(Window window)
    {
        if (Metrics.TryGetValue(window, out _))
            return;

        var metrics = new WindowMetrics(window);
        Metrics.Add(window, metrics);

        window.Opened += (_, _) =>
        {
            var useOwnerScreen = window.WindowStartupLocation == WindowStartupLocation.CenterOwner;
            ClampCore(window, window.Owner as Window, useOwnerScreen, metrics);
        };

        if (metrics.IsSizeToContent)
        {
            window.SizeChanged += (_, _) =>
            {
                if (!window.IsVisible)
                    return;
                ClampCore(window, owner: null, useOwnerScreen: false, metrics);
            };
        }
    }

    /// <summary>Re-clamps an already-created window to its current (or owner's) screen working area.</summary>
    public static void Clamp(Window window, Window? owner = null)
    {
        var metrics = Metrics.GetValue(window, static w => new WindowMetrics(w));
        var useOwnerScreen = owner is not null || window.WindowStartupLocation == WindowStartupLocation.CenterOwner;
        ClampCore(window, owner ?? window.Owner as Window, useOwnerScreen, metrics);
    }

    /// <summary>
    /// Pure bounds clamping calculation: converts <paramref name="workingArea"/> (physical pixels)
    /// using <paramref name="scaling"/>, subtracts <paramref name="frameExtra"/> (DIPs), clamps
    /// client size, and clamps outer frame <paramref name="desiredPosition"/> (physical pixels).
    /// </summary>
    public static ClampedWindowBounds ClampBounds(
        PixelRect workingArea,
        double scaling,
        double desiredClientWidth,
        double desiredClientHeight,
        PixelPoint desiredPosition,
        Size frameExtra,
        double minClientWidth = 0,
        double minClientHeight = 0,
        double designMaxWidth = double.PositiveInfinity,
        double designMaxHeight = double.PositiveInfinity)
    {
        var safeScaling = scaling > 0 && double.IsFinite(scaling) ? scaling : 1.0;
        var safeMaxW = double.IsFinite(designMaxWidth) && designMaxWidth > 0 ? designMaxWidth : double.PositiveInfinity;
        var safeMaxH = double.IsFinite(designMaxHeight) && designMaxHeight > 0 ? designMaxHeight : double.PositiveInfinity;

        if (workingArea.Width <= 0 || workingArea.Height <= 0)
        {
            var fallbackW = double.IsFinite(desiredClientWidth) && desiredClientWidth > 0 ? desiredClientWidth : 1.0;
            var fallbackH = double.IsFinite(desiredClientHeight) && desiredClientHeight > 0 ? desiredClientHeight : 1.0;
            return new ClampedWindowBounds(fallbackW, fallbackH, safeMaxW, safeMaxH, desiredPosition);
        }

        var extraW = double.IsFinite(frameExtra.Width) && frameExtra.Width >= 0 ? frameExtra.Width : DefaultFrameExtra.Width;
        var extraH = double.IsFinite(frameExtra.Height) && frameExtra.Height >= 0 ? frameExtra.Height : DefaultFrameExtra.Height;
        var frameExtraWidthPx = (int)Math.Ceiling(extraW * safeScaling);
        var frameExtraHeightPx = (int)Math.Ceiling(extraH * safeScaling);

        var maxScreenClientW = Math.Max(1.0, Math.Floor((workingArea.Width - frameExtraWidthPx) / safeScaling));
        var maxScreenClientH = Math.Max(1.0, Math.Floor((workingArea.Height - frameExtraHeightPx) / safeScaling));
        var maxClientW = Math.Max(1.0, Math.Min(maxScreenClientW, safeMaxW));
        var maxClientH = Math.Max(1.0, Math.Min(maxScreenClientH, safeMaxH));

        var effectiveMinW = double.IsFinite(minClientWidth) && minClientWidth > 0
            ? Math.Min(minClientWidth, maxClientW)
            : 1.0;
        var effectiveMinH = double.IsFinite(minClientHeight) && minClientHeight > 0
            ? Math.Min(minClientHeight, maxClientH)
            : 1.0;

        var clampedW = double.IsFinite(desiredClientWidth) && desiredClientWidth > 0
            ? Math.Clamp(desiredClientWidth, effectiveMinW, maxClientW)
            : maxClientW;
        var clampedH = double.IsFinite(desiredClientHeight) && desiredClientHeight > 0
            ? Math.Clamp(desiredClientHeight, effectiveMinH, maxClientH)
            : maxClientH;

        var outerWidthPx = (int)Math.Ceiling(clampedW * safeScaling) + frameExtraWidthPx;
        var outerHeightPx = (int)Math.Ceiling(clampedH * safeScaling) + frameExtraHeightPx;

        var x = outerWidthPx <= workingArea.Width
            ? Math.Clamp(desiredPosition.X, workingArea.X, workingArea.Right - outerWidthPx)
            : workingArea.X;
        var y = outerHeightPx <= workingArea.Height
            ? Math.Clamp(desiredPosition.Y, workingArea.Y, workingArea.Bottom - outerHeightPx)
            : workingArea.Y;

        return new ClampedWindowBounds(clampedW, clampedH, maxClientW, maxClientH, new PixelPoint(x, y));
    }

    private static void ClampCore(Window window, Window? owner, bool useOwnerScreen, WindowMetrics metrics)
    {
        if (metrics.IsClamping || window.WindowState != WindowState.Normal)
            return;

        var screen = ResolveTargetScreen(window, owner, useOwnerScreen);
        if (screen is null || screen.WorkingArea.Width <= 0 || screen.WorkingArea.Height <= 0)
            return;

        metrics.IsClamping = true;
        try
        {
            var frameExtra = ResolveFrameExtra(window);
            var isSizeToContent = window.SizeToContent != SizeToContent.Manual;
            var autoWidth = window.SizeToContent.HasFlag(SizeToContent.Width);
            var autoHeight = window.SizeToContent.HasFlag(SizeToContent.Height);

            var desiredW = autoWidth && window.ClientSize.Width > 0
                ? window.ClientSize.Width
                : (double.IsFinite(window.Width) && window.Width > 0 ? window.Width : window.ClientSize.Width);
            var desiredH = autoHeight && window.ClientSize.Height > 0
                ? window.ClientSize.Height
                : (double.IsFinite(window.Height) && window.Height > 0 ? window.Height : window.ClientSize.Height);

            var clamped = ClampBounds(
                screen.WorkingArea,
                screen.Scaling,
                desiredW,
                desiredH,
                window.Position,
                frameExtra,
                metrics.DesignMinWidth,
                metrics.DesignMinHeight,
                metrics.DesignMaxWidth,
                metrics.DesignMaxHeight);

            var targetMinW = Math.Min(metrics.DesignMinWidth, clamped.MaxClientWidth);
            var targetMinH = Math.Min(metrics.DesignMinHeight, clamped.MaxClientHeight);
            if (Math.Abs(window.MinWidth - targetMinW) > 0.5)
                window.MinWidth = targetMinW;
            if (Math.Abs(window.MinHeight - targetMinH) > 0.5)
                window.MinHeight = targetMinH;

            if (isSizeToContent)
            {
                if (autoWidth && Math.Abs(window.MaxWidth - clamped.MaxClientWidth) > 0.5)
                    window.MaxWidth = clamped.MaxClientWidth;
                if (autoHeight && Math.Abs(window.MaxHeight - clamped.MaxClientHeight) > 0.5)
                    window.MaxHeight = clamped.MaxClientHeight;
            }
            else
            {
                if (double.IsFinite(desiredW) && desiredW > 0 && Math.Abs(clamped.ClientWidth - desiredW) > 0.5)
                    window.Width = clamped.ClientWidth;
                if (double.IsFinite(desiredH) && desiredH > 0 && Math.Abs(clamped.ClientHeight - desiredH) > 0.5)
                    window.Height = clamped.ClientHeight;
            }

            if (window.Position != clamped.Position)
                window.Position = clamped.Position;
        }
        finally
        {
            metrics.IsClamping = false;
        }
    }

    private static Screen? ResolveTargetScreen(Window window, Window? owner, bool useOwnerScreen)
    {
        var screens = window.Screens;
        if (screens is null)
            return null;

        if (useOwnerScreen && owner is { IsVisible: true, WindowState: not WindowState.Minimized })
        {
            if (screens.ScreenFromWindow(owner) is { } ownerScreen)
                return ownerScreen;
        }

        return screens.ScreenFromWindow(window)
            ?? screens.ScreenFromPoint(window.Position)
            ?? screens.Primary
            ?? (screens.All.Count > 0 ? screens.All[0] : null);
    }

    private static Size ResolveFrameExtra(Window window)
    {
        var client = window.ClientSize;
        if (window.FrameSize is { } frame
            && double.IsFinite(frame.Width) && double.IsFinite(frame.Height)
            && client.Width > 0 && client.Height > 0
            && frame.Width >= client.Width && frame.Height > client.Height)
        {
            var extraW = frame.Width - client.Width;
            var extraH = frame.Height - client.Height;
            if (extraW <= 64 && extraH <= 128)
                return new Size(extraW, extraH);
        }

        return DefaultFrameExtra;
    }
}
