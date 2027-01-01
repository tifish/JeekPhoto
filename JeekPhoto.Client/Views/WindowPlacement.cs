using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace JeekPhoto.Client.Views;

/// <summary>Client size (DIPs) and outer top-left position (physical pixels) clamped to a screen working area.</summary>
public readonly record struct ClampedWindowBounds(
    double ClientWidth,
    double ClientHeight,
    double MaxClientWidth,
    double MaxClientHeight,
    PixelPoint Position);

/// <summary>
/// Keeps windows inside their target screen's working area across resolutions, taskbars, multi-monitor
/// layouts, and DPI scales so the title bar never ends up above the top edge (where it cannot be dragged
/// or maximized).
/// </summary>
public static class WindowPlacement
{
    /// <summary>Conservative Windows 10/11 non-client frame overhead (DIPs) used before Win32 metrics are available.</summary>
    public static readonly Size DefaultFrameExtra = new(16, 40);

    private sealed class WindowMetrics(Window window)
    {
        public double DesignMinWidth { get; } = window.MinWidth;
        public double DesignMinHeight { get; } = window.MinHeight;
        public double DesignMaxWidth { get; } = window.MaxWidth;
        public double DesignMaxHeight { get; } = window.MaxHeight;
        public bool IsSizeToContent { get; } = window.SizeToContent != SizeToContent.Manual;
        public bool IsClamping { get; set; }
        public bool PostLayoutScheduled { get; set; }
        public EventHandler? ScreensChangedHandler { get; set; }
    }

    private static readonly ConditionalWeakTable<Window, WindowMetrics> Metrics = new();

    /// <summary>
    /// Attaches automatic working-area clamping before show, on open, after layout/DPI/screen changes,
    /// on restore to normal state, and on size growth for SizeToContent dialogs.
    /// Call after InitializeComponent() or after setting initial Size/Min/Max/SizeToContent properties.
    /// </summary>
    public static void Attach(Window window)
    {
        if (Metrics.TryGetValue(window, out _))
            return;

        var metrics = new WindowMetrics(window);
        Metrics.Add(window, metrics);

        // WindowOpenedEvent is raised at the start of Window.ShowCore BEFORE ExecuteInitialLayoutPass,
        // SetWindowStartupLocation, and PlatformImpl.Show. Pre-clamping size here ensures Avalonia
        // centers the already-clamped size inside WorkingArea on the very first frame (no Y < rcWork.Top flash).
        window.AddHandler(Window.WindowOpenedEvent, (_, _) =>
        {
            var canPreClamp = window.WindowStartupLocation != WindowStartupLocation.CenterOwner
                || window.Owner is not null
                || (window.Screens?.All.Count ?? 1) <= 1;
            if (canPreClamp)
                ClampSizeBeforeShow(window, window.Owner as Window, metrics);
        });

        window.Opened += (_, _) =>
        {
            SubscribeScreensChanged(window, metrics);
            var useOwnerScreen = window.WindowStartupLocation == WindowStartupLocation.CenterOwner;
            ClampCore(window, window.Owner as Window, useOwnerScreen, metrics, enforceWin32Bounds: true);
            SchedulePostLayoutClamp(window, metrics);
        };

        window.Closed += (_, _) =>
        {
            UnsubscribeScreensChanged(window, metrics);
        };

        window.ScalingChanged += (_, _) =>
        {
            if (!window.IsVisible || !ShouldClamp(window.WindowState))
                return;
            if (OperatingSystem.IsWindows() && Win32.IsLeftMouseButtonDown())
                return;
            SchedulePostLayoutClamp(window, metrics);
        };

        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty
                && window.IsVisible
                && ShouldClamp(window.WindowState))
            {
                SchedulePostLayoutClamp(window, metrics);
            }
        };

        if (metrics.IsSizeToContent)
        {
            window.SizeChanged += (_, _) =>
            {
                if (!window.IsVisible)
                    return;
                ClampCore(window, owner: null, useOwnerScreen: false, metrics, enforceWin32Bounds: true);
            };
        }
    }

    /// <summary>Returns whether working-area clamping should apply for <paramref name="state"/>.</summary>
    public static bool ShouldClamp(WindowState state) => state == WindowState.Normal;

    /// <summary>Re-clamps an already-created window to its current (or owner's) screen working area.</summary>
    public static void Clamp(Window window, Window? owner = null)
    {
        var metrics = Metrics.GetValue(window, static w => new WindowMetrics(w));
        var useOwnerScreen = owner is not null || window.WindowStartupLocation == WindowStartupLocation.CenterOwner;
        ClampCore(window, owner ?? window.Owner as Window, useOwnerScreen, metrics, enforceWin32Bounds: true);
        if (window.IsVisible && ShouldClamp(window.WindowState))
            SchedulePostLayoutClamp(window, metrics);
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
        var extraW = double.IsFinite(frameExtra.Width) && frameExtra.Width >= 0 ? frameExtra.Width : DefaultFrameExtra.Width;
        var extraH = double.IsFinite(frameExtra.Height) && frameExtra.Height >= 0 ? frameExtra.Height : DefaultFrameExtra.Height;
        var frameExtraPx = new PixelSize(
            (int)Math.Ceiling(extraW * safeScaling),
            (int)Math.Ceiling(extraH * safeScaling));

        return ClampBoundsPixels(
            workingArea,
            safeScaling,
            desiredClientWidth,
            desiredClientHeight,
            desiredPosition,
            frameExtraPx,
            minClientWidth,
            minClientHeight,
            designMaxWidth,
            designMaxHeight);
    }

    /// <summary>
    /// Pure bounds clamping calculation using exact physical pixel non-client frame overhead
    /// (<paramref name="frameExtraPx"/>) to avoid fractional-DPI rounding drift.
    /// </summary>
    public static ClampedWindowBounds ClampBoundsPixels(
        PixelRect workingArea,
        double scaling,
        double desiredClientWidth,
        double desiredClientHeight,
        PixelPoint desiredPosition,
        PixelSize frameExtraPx,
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

        var frameExtraWidthPx = Math.Max(0, frameExtraPx.Width);
        var frameExtraHeightPx = Math.Max(0, frameExtraPx.Height);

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

        var clampedOuter = ClampOuterRectToWorkingArea(
            new PixelRect(desiredPosition.X, desiredPosition.Y, outerWidthPx, outerHeightPx),
            workingArea);

        return new ClampedWindowBounds(clampedW, clampedH, maxClientW, maxClientH, clampedOuter.Position);
    }

    /// <summary>
    /// Clamps a physical-pixel outer window rectangle (such as Win32 GetWindowRect) so it fits entirely
    /// inside <paramref name="workingArea"/>, guaranteeing <c>Top >= workingArea.Y</c>.
    /// </summary>
    public static PixelRect ClampOuterRectToWorkingArea(PixelRect outerRect, PixelRect workingArea)
    {
        if (workingArea.Width <= 0 || workingArea.Height <= 0)
            return outerRect;

        var width = outerRect.Width > 0 ? Math.Min(outerRect.Width, workingArea.Width) : Math.Min(1, workingArea.Width);
        var height = outerRect.Height > 0 ? Math.Min(outerRect.Height, workingArea.Height) : Math.Min(1, workingArea.Height);

        var x = width <= workingArea.Width
            ? Math.Clamp(outerRect.X, workingArea.X, workingArea.Right - width)
            : workingArea.X;
        var y = height <= workingArea.Height
            ? Math.Clamp(outerRect.Y, workingArea.Y, workingArea.Bottom - height)
            : workingArea.Y;

        return new PixelRect(x, y, width, height);
    }

    /// <summary>
    /// Centers an outer window size inside <paramref name="workingArea"/> without ever placing the top-left
    /// corner above <c>workingArea.Y</c> or left of <c>workingArea.X</c>.
    /// </summary>
    public static PixelPoint CenterInWorkingArea(PixelRect workingArea, PixelSize outerSize)
    {
        var x = workingArea.X + Math.Max(0, (workingArea.Width - Math.Max(0, outerSize.Width)) / 2);
        var y = workingArea.Y + Math.Max(0, (workingArea.Height - Math.Max(0, outerSize.Height)) / 2);
        return new PixelPoint(x, y);
    }

    private static void SubscribeScreensChanged(Window window, WindowMetrics metrics)
    {
        if (metrics.ScreensChangedHandler is not null || window.Screens is not { } screens)
            return;

        EventHandler handler = (_, _) =>
        {
            if (!window.IsVisible || !ShouldClamp(window.WindowState))
                return;
            if (OperatingSystem.IsWindows() && Win32.IsLeftMouseButtonDown())
                return;
            SchedulePostLayoutClamp(window, metrics);
        };
        metrics.ScreensChangedHandler = handler;
        screens.Changed += handler;
    }

    private static void UnsubscribeScreensChanged(Window window, WindowMetrics metrics)
    {
        if (metrics.ScreensChangedHandler is not { } handler)
            return;
        metrics.ScreensChangedHandler = null;
        if (window.Screens is { } screens)
            screens.Changed -= handler;
    }

    private static void SchedulePostLayoutClamp(Window window, WindowMetrics metrics)
    {
        if (metrics.PostLayoutScheduled)
            return;
        metrics.PostLayoutScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            metrics.PostLayoutScheduled = false;
            if (!window.IsVisible || !ShouldClamp(window.WindowState))
                return;
            if (OperatingSystem.IsWindows() && Win32.IsLeftMouseButtonDown())
                return;
            ClampCore(window, owner: null, useOwnerScreen: false, metrics, enforceWin32Bounds: true);
        }, DispatcherPriority.Loaded);
    }

    private static void ClampSizeBeforeShow(Window window, Window? owner, WindowMetrics metrics)
    {
        if (metrics.IsClamping || !ShouldClamp(window.WindowState))
            return;

        var useOwnerScreen = owner is not null && window.WindowStartupLocation == WindowStartupLocation.CenterOwner;
        if (!TryResolveTargetWorkingArea(window, owner, useOwnerScreen, out var workingArea, out var scaling))
            return;

        metrics.IsClamping = true;
        try
        {
            var frameExtraPx = ResolveFrameExtraPx(window, scaling);
            var autoWidth = window.SizeToContent.HasFlag(SizeToContent.Width);
            var autoHeight = window.SizeToContent.HasFlag(SizeToContent.Height);

            var desiredW = !autoWidth && double.IsFinite(window.Width) && window.Width > 0
                ? window.Width
                : (window.ClientSize.Width > 0 ? window.ClientSize.Width : double.NaN);
            var desiredH = !autoHeight && double.IsFinite(window.Height) && window.Height > 0
                ? window.Height
                : (window.ClientSize.Height > 0 ? window.ClientSize.Height : double.NaN);

            var clamped = ClampBoundsPixels(
                workingArea,
                scaling,
                desiredW,
                desiredH,
                workingArea.Position,
                frameExtraPx,
                metrics.DesignMinWidth,
                metrics.DesignMinHeight,
                metrics.DesignMaxWidth,
                metrics.DesignMaxHeight);

            ApplySizeConstraints(window, metrics, clamped, autoWidth, autoHeight, desiredW, desiredH);
        }
        finally
        {
            metrics.IsClamping = false;
        }
    }

    private static void ClampCore(
        Window window,
        Window? owner,
        bool useOwnerScreen,
        WindowMetrics metrics,
        bool enforceWin32Bounds)
    {
        if (metrics.IsClamping || !ShouldClamp(window.WindowState))
            return;
        if (OperatingSystem.IsWindows() && Win32.IsMinimizedOrMaximized(window))
            return;

        metrics.IsClamping = true;
        try
        {
            // Run up to 2 passes: moving a window across mixed-DPI monitors triggers a synchronous
            // WM_DPICHANGED inside SetWindowPos, which can resize/reposition the HWND onto the new monitor.
            for (var pass = 0; pass < 2; pass++)
            {
                if (!TryResolveTargetWorkingArea(window, owner, useOwnerScreen && pass == 0, out var workingArea, out var scaling))
                    return;

                var frameExtraPx = ResolveFrameExtraPx(window, scaling);
                var autoWidth = window.SizeToContent.HasFlag(SizeToContent.Width);
                var autoHeight = window.SizeToContent.HasFlag(SizeToContent.Height);

                var desiredW = autoWidth && window.ClientSize.Width > 0
                    ? window.ClientSize.Width
                    : (double.IsFinite(window.Width) && window.Width > 0 ? window.Width : window.ClientSize.Width);
                var desiredH = autoHeight && window.ClientSize.Height > 0
                    ? window.ClientSize.Height
                    : (double.IsFinite(window.Height) && window.Height > 0 ? window.Height : window.ClientSize.Height);

                var currentPosition = OperatingSystem.IsWindows() && Win32.TryGetOuterRect(window, out var outerBefore)
                    ? outerBefore.Position
                    : window.Position;

                var clamped = ClampBoundsPixels(
                    workingArea,
                    scaling,
                    desiredW,
                    desiredH,
                    currentPosition,
                    frameExtraPx,
                    metrics.DesignMinWidth,
                    metrics.DesignMinHeight,
                    metrics.DesignMaxWidth,
                    metrics.DesignMaxHeight);

                ApplySizeConstraints(window, metrics, clamped, autoWidth, autoHeight, desiredW, desiredH);

                if (window.Position != clamped.Position)
                    window.Position = clamped.Position;

                if (!enforceWin32Bounds || !OperatingSystem.IsWindows())
                    break;

                if (!Win32.EnforceOuterRectInsideWorkingArea(window, clamped, scaling, frameExtraPx, out var monitorOrDpiChanged))
                    break;

                if (!monitorOrDpiChanged)
                    break;
            }
        }
        finally
        {
            metrics.IsClamping = false;
        }
    }

    private static void ApplySizeConstraints(
        Window window,
        WindowMetrics metrics,
        ClampedWindowBounds clamped,
        bool autoWidth,
        bool autoHeight,
        double desiredW,
        double desiredH)
    {
        var targetMinW = Math.Min(metrics.DesignMinWidth, clamped.MaxClientWidth);
        var targetMinH = Math.Min(metrics.DesignMinHeight, clamped.MaxClientHeight);
        if (Math.Abs(window.MinWidth - targetMinW) > 0.5)
            window.MinWidth = targetMinW;
        if (Math.Abs(window.MinHeight - targetMinH) > 0.5)
            window.MinHeight = targetMinH;

        if (autoWidth)
        {
            if (Math.Abs(window.MaxWidth - clamped.MaxClientWidth) > 0.5)
                window.MaxWidth = clamped.MaxClientWidth;
        }
        else if (double.IsFinite(desiredW) && desiredW > 0 && Math.Abs(clamped.ClientWidth - desiredW) > 0.5)
        {
            window.Width = clamped.ClientWidth;
        }

        if (autoHeight)
        {
            if (Math.Abs(window.MaxHeight - clamped.MaxClientHeight) > 0.5)
                window.MaxHeight = clamped.MaxClientHeight;
        }
        else if (double.IsFinite(desiredH) && desiredH > 0 && Math.Abs(clamped.ClientHeight - desiredH) > 0.5)
        {
            window.Height = clamped.ClientHeight;
        }
    }

    private static bool TryResolveTargetWorkingArea(
        Window window,
        Window? owner,
        bool useOwnerScreen,
        out PixelRect workingArea,
        out double scaling)
    {
        if (OperatingSystem.IsWindows()
            && Win32.TryGetLiveMonitorWorkingArea(window, owner, useOwnerScreen, out workingArea, out scaling))
        {
            return true;
        }

        var screen = ResolveTargetScreen(window, owner, useOwnerScreen);
        if (screen is not null && screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0)
        {
            workingArea = screen.WorkingArea;
            scaling = screen.Scaling > 0 && double.IsFinite(screen.Scaling) ? screen.Scaling : 1.0;
            return true;
        }

        workingArea = default;
        scaling = 1.0;
        return false;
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

    private static PixelSize ResolveFrameExtraPx(Window window, double scaling)
    {
        var safeScaling = scaling > 0 && double.IsFinite(scaling) ? scaling : 1.0;

        if (OperatingSystem.IsWindows() && Win32.TryGetFrameExtraPx(window, safeScaling, out var win32Extra))
            return win32Extra;

        var frameExtraDip = ResolveFrameExtraDip(window);
        return new PixelSize(
            (int)Math.Ceiling(frameExtraDip.Width * safeScaling),
            (int)Math.Ceiling(frameExtraDip.Height * safeScaling));
    }

    private static Size ResolveFrameExtraDip(Window window)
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

    private static class Win32
    {
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int VK_LBUTTON = 0x01;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustWindowRectExForDpi(ref RECT lpRect, uint dwStyle, [MarshalAs(UnmanagedType.Bool)] bool bMenu, uint dwExStyle, uint dpi);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private static IntPtr GetHwnd(Window? window) =>
            window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

        public static bool IsLeftMouseButtonDown() =>
            (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

        public static bool IsMinimizedOrMaximized(Window window)
        {
            var hwnd = GetHwnd(window);
            return hwnd != IntPtr.Zero && (IsIconic(hwnd) || IsZoomed(hwnd));
        }

        public static bool TryGetOuterRect(Window window, out PixelRect rect)
        {
            var hwnd = GetHwnd(window);
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var wr))
            {
                rect = new PixelRect(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
                return rect.Width > 0 && rect.Height > 0;
            }

            rect = default;
            return false;
        }

        public static bool TryGetLiveMonitorWorkingArea(
            Window window,
            Window? owner,
            bool useOwnerScreen,
            out PixelRect workingArea,
            out double scaling)
        {
            IntPtr hMonitor = IntPtr.Zero;
            IntPtr refHwnd = IntPtr.Zero;

            if (useOwnerScreen && owner is { IsVisible: true, WindowState: not WindowState.Minimized })
            {
                refHwnd = GetHwnd(owner);
                if (refHwnd != IntPtr.Zero)
                    hMonitor = MonitorFromWindow(refHwnd, MONITOR_DEFAULTTONEAREST);
            }

            if (hMonitor == IntPtr.Zero)
            {
                refHwnd = GetHwnd(window);
                if (refHwnd != IntPtr.Zero)
                    hMonitor = MonitorFromWindow(refHwnd, MONITOR_DEFAULTTONEAREST);
            }

            if (hMonitor == IntPtr.Zero && GetCursorPos(out var pt))
                hMonitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);

            return TryReadMonitorMetrics(hMonitor, refHwnd, out workingArea, out scaling);
        }

        public static bool TryGetFrameExtraPx(Window window, double scaling, out PixelSize frameExtraPx)
        {
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero)
            {
                frameExtraPx = default;
                return false;
            }

            var maxW = (int)Math.Ceiling(64 * scaling);
            var maxH = (int)Math.Ceiling(128 * scaling);

            if (GetWindowRect(hwnd, out var wr) && GetClientRect(hwnd, out var cr)
                && (wr.Right - wr.Left) > 0 && cr.Right > 0 && cr.Bottom > 0)
            {
                var liveW = (wr.Right - wr.Left) - cr.Right;
                var liveH = (wr.Bottom - wr.Top) - cr.Bottom;
                if (liveW >= 0 && liveW <= maxW && liveH > 0 && liveH <= maxH)
                {
                    frameExtraPx = new PixelSize(liveW, liveH);
                    return true;
                }
            }

            var style = unchecked((uint)GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64());
            var exStyle = unchecked((uint)GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64());
            if (style != 0)
            {
                var dpi = (uint)Math.Max(96, Math.Round(scaling * 96.0));
                var r = default(RECT);
                if (AdjustWindowRectExForDpi(ref r, style, false, exStyle, dpi))
                {
                    var adjW = r.Right - r.Left;
                    var adjH = r.Bottom - r.Top;
                    if (adjW >= 0 && adjW <= maxW && adjH > 0 && adjH <= maxH)
                    {
                        frameExtraPx = new PixelSize(adjW, adjH);
                        return true;
                    }
                }
            }

            frameExtraPx = default;
            return false;
        }

        /// <summary>
        /// Verifies the live Win32 GetWindowRect against live rcWork and immediately applies SetWindowPos
        /// if the outer window frame still extends past the working area (for example while an async
        /// Avalonia layout pass has not shrunk the HWND yet or after a synchronous WM_DPICHANGED).
        /// </summary>
        public static bool EnforceOuterRectInsideWorkingArea(
            Window window,
            ClampedWindowBounds clamped,
            double scaling,
            PixelSize frameExtraPx,
            out bool monitorOrDpiChanged)
        {
            monitorOrDpiChanged = false;
            var hwnd = GetHwnd(window);
            if (hwnd == IntPtr.Zero || IsIconic(hwnd) || IsZoomed(hwnd))
                return false;

            if (!GetWindowRect(hwnd, out var wr))
                return false;

            var hMonBefore = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (!TryReadMonitorMetrics(hMonBefore, hwnd, out var liveWork, out var liveScaling))
                return false;

            if (Math.Abs(liveScaling - scaling) > 0.001)
            {
                monitorOrDpiChanged = true;
                return true;
            }

            var actual = new PixelRect(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
            if (actual.Width <= 0 || actual.Height <= 0)
                return false;

            var outOfBounds = actual.X < liveWork.X
                || actual.Y < liveWork.Y
                || actual.Right > liveWork.Right
                || actual.Bottom > liveWork.Bottom;

            if (!outOfBounds)
                return false;

            var desiredOuterW = (int)Math.Ceiling(clamped.ClientWidth * liveScaling) + Math.Max(0, frameExtraPx.Width);
            var desiredOuterH = (int)Math.Ceiling(clamped.ClientHeight * liveScaling) + Math.Max(0, frameExtraPx.Height);
            var targetW = actual.Width > liveWork.Width
                ? Math.Min(desiredOuterW, liveWork.Width)
                : actual.Width;
            var targetH = actual.Height > liveWork.Height
                ? Math.Min(desiredOuterH, liveWork.Height)
                : actual.Height;

            var target = ClampOuterRectToWorkingArea(new PixelRect(actual.X, actual.Y, targetW, targetH), liveWork);
            var sizeChanged = target.Width != actual.Width || target.Height != actual.Height;
            var posChanged = target.X != actual.X || target.Y != actual.Y;
            if (!sizeChanged && !posChanged)
                return false;

            var flags = SWP_NOZORDER | SWP_NOACTIVATE | (sizeChanged ? 0u : SWP_NOSIZE);
            SetWindowPos(hwnd, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, flags);

            var hMonAfter = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var dpiAfter = TryReadMonitorMetrics(hMonAfter, hwnd, out _, out var scalingAfter)
                ? scalingAfter
                : liveScaling;
            monitorOrDpiChanged = hMonAfter != hMonBefore || Math.Abs(dpiAfter - scaling) > 0.001;
            return true;
        }

        private static bool TryReadMonitorMetrics(IntPtr hMonitor, IntPtr refHwnd, out PixelRect workingArea, out double scaling)
        {
            if (hMonitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    var w = mi.rcWork.Right - mi.rcWork.Left;
                    var h = mi.rcWork.Bottom - mi.rcWork.Top;
                    if (w > 0 && h > 0)
                    {
                        workingArea = new PixelRect(mi.rcWork.Left, mi.rcWork.Top, w, h);
                        if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX >= 96)
                            scaling = dpiX / 96.0;
                        else if (refHwnd != IntPtr.Zero && GetDpiForWindow(refHwnd) is var winDpi && winDpi >= 96)
                            scaling = winDpi / 96.0;
                        else
                            scaling = 1.0;
                        return true;
                    }
                }
            }

            workingArea = default;
            scaling = 1.0;
            return false;
        }
    }
}
