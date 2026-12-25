using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Controls;

/// <summary>
/// One photo, fitted to the control, zoomed with the wheel around the pointer, panned by
/// dragging, and toggled between fit and 1:1 by a double click. Every bitmap (thumbnail,
/// preview, original) is drawn into the same content rectangle, the photo's displayed size,
/// so swapping a sharper bitmap in keeps the zoom. Originals stored sideways are turned by
/// their EXIF <see cref="Orientation"/>; <see cref="Turn"/> shows a rotation not yet saved.
/// </summary>
public sealed class ZoomImage : Control, ICustomHitTest
{
    public static readonly StyledProperty<Bitmap?> SourceProperty =
        AvaloniaProperty.Register<ZoomImage, Bitmap?>(nameof(Source));

    /// <summary>The photo's displayed size (already upright); the bitmaps are scaled into it.</summary>
    public static readonly StyledProperty<Size> ContentSizeProperty =
        AvaloniaProperty.Register<ZoomImage, Size>(nameof(ContentSize));

    /// <summary>EXIF orientation (1-8) of the pixels in <see cref="Source"/>.</summary>
    public static readonly StyledProperty<int> OrientationProperty =
        AvaloniaProperty.Register<ZoomImage, int>(nameof(Orientation), 1);

    /// <summary>Clockwise degrees shown on top (a quarter turn per click before it is saved).</summary>
    public static readonly StyledProperty<int> TurnProperty =
        AvaloniaProperty.Register<ZoomImage, int>(nameof(Turn));

    /// <summary>When true, keeps hit-testing and ViewMatrix updates but skips bitmap drawing (e.g. while an opaque HDR overlay draws on top).</summary>
    public static readonly StyledProperty<bool> SuppressDrawProperty =
        AvaloniaProperty.Register<ZoomImage, bool>(nameof(SuppressDraw));

    /// <summary>Device pixels per content pixel: above what the preview holds, the original is worth loading.</summary>
    public static readonly DirectProperty<ZoomImage, double> PixelZoomProperty =
        AvaloniaProperty.RegisterDirect<ZoomImage, double>(nameof(PixelZoom), o => o.PixelZoom);

    /// <summary>Human-readable zoom badge text ("适应" or e.g. "125%").</summary>
    public static readonly DirectProperty<ZoomImage, string> ZoomTextProperty =
        AvaloniaProperty.RegisterDirect<ZoomImage, string>(nameof(ZoomText), o => o.ZoomText);

    private double _scale;
    private Vector _offset;
    private bool _fitted = true;
    private double _shownTurn;
    private Point? _dragFrom;
    private Vector _dragOffset;
    private double _pixelZoom;
    private string _zoomText = Localizer.Get(LocKeys.Viewer_ZoomFit);
    private readonly DispatcherTimer _turnTimer = new() { Interval = TimeSpan.FromMilliseconds(15) };
    private readonly ImageClickGestureTracker _clickTracker = new();
    private readonly DispatcherTimer _singleClickTimer = new() { Interval = ImageClickGestureTracker.DefaultDoubleClickDelay };

    static ZoomImage()
    {
        AffectsRender<ZoomImage>(SourceProperty, OrientationProperty, SuppressDrawProperty);
        FocusableProperty.OverrideDefaultValue<ZoomImage>(true);
        ClipToBoundsProperty.OverrideDefaultValue<ZoomImage>(true);
    }

    public ZoomImage()
    {
        _turnTimer.Tick += (_, _) => StepTurn();
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer.Stop();
            if (_clickTracker.OnSingleClickTimerElapsed())
                SingleClicked?.Invoke();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Localizer.LanguageChanged += OnLanguageChanged;
        if (_fitted || PixelZoom <= 0)
            ZoomText = Localizer.Get(LocKeys.Viewer_ZoomFit);
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_fitted || PixelZoom <= 0)
            ZoomText = Localizer.Get(LocKeys.Viewer_ZoomFit);
    });

    public Bitmap? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public Size ContentSize
    {
        get => GetValue(ContentSizeProperty);
        set => SetValue(ContentSizeProperty, value);
    }

    public int Orientation
    {
        get => GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    public int Turn
    {
        get => GetValue(TurnProperty);
        set => SetValue(TurnProperty, value);
    }

    public bool SuppressDraw
    {
        get => GetValue(SuppressDrawProperty);
        set => SetValue(SuppressDrawProperty, value);
    }

    public double PixelZoom
    {
        get => _pixelZoom;
        private set => SetAndRaise(PixelZoomProperty, ref _pixelZoom, value);
    }

    public string ZoomText
    {
        get => _zoomText;
        private set => SetAndRaise(ZoomTextProperty, ref _zoomText, value);
    }

    /// <summary>Maps the pixels of <see cref="Source"/> to this control (as last drawn); the HDR view draws with it.</summary>
    public Matrix ViewMatrix { get; private set; } = Matrix.Identity;

    /// <summary>Raised after each render with the view it used: zoom, pan, turn or a new bitmap.</summary>
    public event Action? ViewChanged;

    /// <summary>Raised after a confirmed left single-click (not a drag or double-click).</summary>
    public event Action? SingleClicked;

    /// <summary>Cancels any pending single-click confirmation timer (e.g. when a popup opens or media changes).</summary>
    public void CancelPendingSingleClick()
    {
        _singleClickTimer.Stop();
        _clickTracker.Cancel();
    }

    /// <summary>True while zoomed in beyond fitting the window; the viewer then leaves the arrow keys alone.</summary>
    public bool IsZoomed => !_fitted;

    internal Vector PanOffset => _offset;

    internal bool HasPendingSingleClick => _clickTracker.HasPendingSingleClick;

    internal void FlushSingleClickForTest()
    {
        _singleClickTimer.Stop();
        if (_clickTracker.OnSingleClickTimerElapsed())
            SingleClicked?.Invoke();
    }

    bool ICustomHitTest.HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentSizeProperty)
        {
            CancelPendingSingleClick();
            Fit();
        }
        else if (change.Property == TurnProperty)
        {
            // Back to 0 means the rotated photo itself took over: no animation.
            if (Turn == 0)
            {
                _turnTimer.Stop();
                _shownTurn = 0;
                Fit();
            }
            else
            {
                _turnTimer.Start();
            }
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_fitted)
            Fit();
        else
            ClampOffset();
    }

    /// <summary>Content size as it stands on screen: a quarter turn swaps the sides.</summary>
    private Size TurnedSize(double turn)
    {
        var size = ContentSize;
        var sin = Math.Abs(Math.Sin(turn * Math.PI / 180));
        var cos = Math.Abs(Math.Cos(turn * Math.PI / 180));
        return new Size(size.Width * cos + size.Height * sin, size.Width * sin + size.Height * cos);
    }

    private double FitScale(double turn)
    {
        var size = TurnedSize(turn);
        if (size.Width <= 0 || size.Height <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
            return 1;
        return Math.Min(Bounds.Width / size.Width, Bounds.Height / size.Height);
    }

    public void Fit()
    {
        _fitted = true;
        _scale = FitScale(_shownTurn);
        _offset = default;
        Changed();
    }

    /// <summary>Zooms by <paramref name="factor"/> keeping the content under <paramref name="at"/> (control coordinates) in place.</summary>
    public void ZoomBy(double factor, Point? at = null)
    {
        var fit = FitScale(_shownTurn);
        if (_scale <= 0)
            _scale = fit;
        var max = Math.Max(fit * 2, 8.0 / Math.Max(1, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1));
        var scale = Math.Clamp(_scale * factor, fit, max);
        if (scale <= fit * 1.001)
        {
            Fit();
            return;
        }

        var center = Bounds.Size / 2;
        var point = at ?? new Point(center.Width, center.Height);
        // Keep the content point under the pointer: offset' = p - c - (p - c - offset) * ratio.
        var ratio = scale / _scale;
        var fromCenter = new Vector(point.X - center.Width, point.Y - center.Height);
        _offset = fromCenter - (fromCenter - _offset) * ratio;
        _scale = scale;
        _fitted = false;
        ClampOffset();
        Changed();
    }

    /// <summary>Moves the zoomed photo by this many pixels (the keyboard's arrows).</summary>
    public void PanBy(double dx, double dy)
    {
        if (_fitted)
            return;
        _offset += new Vector(dx, dy);
        ClampOffset();
        Changed();
    }

    /// <summary>Fit, or one device pixel per photo pixel around the point.</summary>
    public void ToggleActualSize(Point? at = null)
    {
        if (!_fitted)
        {
            Fit();
            return;
        }

        var actual = 1 / (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        ZoomBy(Math.Max(actual, FitScale(_shownTurn) * 2) / _scale, at);
    }

    private void ClampOffset()
    {
        var size = TurnedSize(_shownTurn) * _scale;
        var x = Math.Max(0, (size.Width - Bounds.Width) / 2);
        var y = Math.Max(0, (size.Height - Bounds.Height) / 2);
        _offset = new Vector(Math.Clamp(_offset.X, -x, x), Math.Clamp(_offset.Y, -y, y));
    }

    private void Changed()
    {
        // Before the first layout there is nothing to fit to: no zoom to report yet.
        var zoom = Bounds.Width > 0 && Bounds.Height > 0 ? _scale * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1) : 0;
        PixelZoom = zoom;
        ZoomText = _fitted || zoom <= 0 ? Localizer.Get(LocKeys.Viewer_ZoomFit) : $"{Math.Round(zoom * 100):0}%";
        InvalidateVisual();
    }

    private void StepTurn()
    {
        var target = (double)Turn;
        var step = Math.Sign(target - _shownTurn) * Math.Max(6, Math.Abs(target - _shownTurn) * 0.25);
        _shownTurn = Math.Abs(target - _shownTurn) <= Math.Abs(step) ? target : _shownTurn + step;
        if (_shownTurn == target)
            _turnTimer.Stop();
        // Keep the turned photo fitted while it turns, like the phone.
        _scale = FitScale(_shownTurn);
        _offset = default;
        _fitted = true;
        Changed();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Source is not { } bitmap || ContentSize.Width <= 0 || ContentSize.Height <= 0)
        {
            ViewChanged?.Invoke();
            return;
        }

        var pixels = bitmap.Size;
        var swapped = Orientation is >= 5 and <= 8;
        var upright = swapped ? new Size(pixels.Height, pixels.Width) : pixels;
        var content = ContentSize;
        var matrix = OrientationMatrix(Orientation, pixels)
                     * Matrix.CreateScale(content.Width / upright.Width, content.Height / upright.Height)
                     * Matrix.CreateTranslation(-content.Width / 2, -content.Height / 2)
                     * Matrix.CreateScale(_scale, _scale)
                     * Matrix.CreateRotation(_shownTurn * Math.PI / 180)
                     * Matrix.CreateTranslation(Bounds.Width / 2 + _offset.X, Bounds.Height / 2 + _offset.Y);
        if (!SuppressDraw)
        {
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            using (context.PushTransform(matrix))
                context.DrawImage(bitmap, new Rect(pixels));
        }
        ViewMatrix = matrix;
        ViewChanged?.Invoke();
    }

    /// <summary>Maps stored pixels to the upright picture for an EXIF orientation.</summary>
    internal static Matrix OrientationMatrix(int orientation, Size size)
    {
        double w = size.Width, h = size.Height;
        return orientation switch
        {
            2 => new Matrix(-1, 0, 0, 1, w, 0),
            3 => new Matrix(-1, 0, 0, -1, w, h),
            4 => new Matrix(1, 0, 0, -1, 0, h),
            5 => new Matrix(0, 1, 1, 0, 0, 0),
            6 => new Matrix(0, 1, -1, 0, h, 0),
            7 => new Matrix(0, -1, -1, 0, h, w),
            8 => new Matrix(0, -1, 1, 0, 0, w),
            _ => Matrix.Identity,
        };
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Delta.Y == 0)
            return;
        CancelPendingSingleClick();
        ZoomBy(Math.Pow(1.25, e.Delta.Y), e.GetPosition(this));
        e.Handled = true;
    }

    private static Cursor? _panCursor;

    private Cursor? TryGetPanCursor()
    {
        if (_panCursor is not null)
            return _panCursor;
        if (TopLevel.GetTopLevel(this) is null)
            return null;
        return _panCursor = new(StandardCursorType.SizeAll);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (HandlePointerPressed(
            e.GetPosition(this),
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed,
            e.ClickCount,
            capture: () => e.Pointer.Capture(this),
            releaseCapture: () =>
            {
                if (ReferenceEquals(e.Pointer.Captured, this))
                    e.Pointer.Capture(null);
            }))
        {
            e.Handled = true;
        }
    }

    internal bool HandlePointerPressed(Point pos, bool isLeftButtonPressed, int clickCount, Action? capture, Action? releaseCapture)
    {
        if (!isLeftButtonPressed)
        {
            CancelPendingSingleClick();
            _dragFrom = null;
            Cursor = null;
            releaseCapture?.Invoke();
            return false;
        }
        Focus();
        var action = _clickTracker.OnLeftPressed(pos, clickCount);
        _singleClickTimer.Stop();
        if (action == ImageClickAction.DoubleClick)
        {
            _dragFrom = null;
            ToggleActualSize(pos);
            return true;
        }

        if (clickCount > 2)
        {
            _dragFrom = null;
            return true;
        }

        _dragFrom = pos;
        _dragOffset = _offset;
        capture?.Invoke();
        return false;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        HandlePointerMoved(e.GetPosition(this));
    }

    internal void HandlePointerMoved(Point pos)
    {
        if (_dragFrom is not { } from)
            return;
        var dragging = _clickTracker.OnPointerMoved(pos);
        if (_fitted || !dragging)
            return;
        _offset = _dragOffset + (pos - from);
        ClampOffset();
        InvalidateVisual();
        if (TryGetPanCursor() is { } panCursor)
            Cursor = panCursor;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        HandlePointerReleased(
            e.GetPosition(this),
            e.InitialPressMouseButton,
            releaseCapture: () =>
            {
                if (ReferenceEquals(e.Pointer.Captured, this))
                    e.Pointer.Capture(null);
            });
    }

    internal void HandlePointerReleased(Point pos, MouseButton initialPressButton, Action? releaseCapture)
    {
        var shouldScheduleSingleClick = initialPressButton == MouseButton.Left
            && _clickTracker.OnLeftReleased(pos, new Rect(Bounds.Size));
        _dragFrom = null;
        Cursor = null;
        releaseCapture?.Invoke();
        if (shouldScheduleSingleClick)
        {
            _singleClickTimer.Stop();
            _singleClickTimer.Start();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        HandlePointerCaptureLost();
    }

    internal void HandlePointerCaptureLost()
    {
        // Releasing capture at the end of PointerReleased raises PointerCaptureLost synchronously
        // (or immediately after in MouseDevice). Only abort an in-progress press/drag, never an
        // already-released pending single click.
        _clickTracker.CancelActivePress();
        _dragFrom = null;
        Cursor = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Localizer.LanguageChanged -= OnLanguageChanged;
        _turnTimer.Stop();
        CancelPendingSingleClick();
    }
}
