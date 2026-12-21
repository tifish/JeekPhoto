using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekPhoto.Client.Imaging;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;

namespace JeekPhoto.Client.Controls;

public sealed class MediaGridEventArgs(MediaSection section, int index, MediaItem? item, KeyModifiers modifiers, Point position) : EventArgs
{
    public MediaSection Section { get; } = section;

    /// <summary>Index within the section.</summary>
    public int Index { get; } = index;

    public MediaItem? Item { get; } = item;

    public KeyModifiers Modifiers { get; } = modifiers;

    /// <summary>Where the pointer was, relative to the grid.</summary>
    public Point Position { get; } = position;

    /// <summary>From the keyboard (Enter, Space, the menu key) rather than the mouse: menus open at the cell.</summary>
    public bool FromKeyboard { get; init; }

    /// <summary>True when the user clicked directly on the cell's corner selection check badge.</summary>
    public bool FromCheckBadge { get; init; }

    /// <summary>True when the user clicked the right-side action pill on a section header.</summary>
    public bool FromHeaderAction { get; init; }
}

/// <summary>
/// Square thumbnails in sections with optional headers, drawn rather than built from controls:
/// layout is arithmetic and only the cells inside the effective viewport (the part a parent
/// ScrollViewer shows) are drawn, so a timeline of a hundred thousand items scrolls smoothly.
/// The grid takes its full height; put it in a ScrollViewer.
/// </summary>
public sealed partial class MediaGrid : Control
{
    public const double Gap = 4;
    public const double HeaderHeight = 44;

    public static readonly StyledProperty<IReadOnlyList<MediaSection>?> SectionsProperty =
        AvaloniaProperty.Register<MediaGrid, IReadOnlyList<MediaSection>?>(nameof(Sections));

    public static readonly StyledProperty<double> CellSizeProperty =
        AvaloniaProperty.Register<MediaGrid, double>(nameof(CellSize), 180);

    public static readonly StyledProperty<BrowserSession?> SessionProperty =
        AvaloniaProperty.Register<MediaGrid, BrowserSession?>(nameof(Session));

    public static readonly StyledProperty<IReadOnlySet<long>?> SelectionProperty =
        AvaloniaProperty.Register<MediaGrid, IReadOnlySet<long>?>(nameof(Selection));

    /// <summary>Whether dragging on cells selects a range.</summary>
    public static readonly StyledProperty<bool> CanSelectProperty =
        AvaloniaProperty.Register<MediaGrid, bool>(nameof(CanSelect));

    /// <summary>Bump to redraw after the selection set changed.</summary>
    public static readonly StyledProperty<int> SelectionVersionProperty =
        AvaloniaProperty.Register<MediaGrid, int>(nameof(SelectionVersion));

    /// <summary>An item outlined for a moment, after jumping to it from another view.</summary>
    public static readonly StyledProperty<long> HighlightIdProperty =
        AvaloniaProperty.Register<MediaGrid, long>(nameof(HighlightId));

    private static readonly IBrush DarkPlaceholderBrush = new SolidColorBrush(Color.FromRgb(0x1D, 0x21, 0x2C));
    private static readonly IBrush LightPlaceholderBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xEB, 0xF3));
    private static readonly IBrush DarkFailedBrush = new SolidColorBrush(Color.FromRgb(0x36, 0x20, 0x24));
    private static readonly IBrush LightFailedBrush = new SolidColorBrush(Color.FromRgb(0xFD, 0xE8, 0xE8));
    private static readonly IBrush HoverBrush = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
    private static readonly IPen HoverBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)), 1.5);
    private static readonly IPen LightHoverBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0x25, 0x63, 0xEB)), 1.5);
    private static readonly IBrush SelectedFrameBrush = new SolidColorBrush(Color.FromArgb(0x28, 0x3B, 0x82, 0xF6));
    private static readonly IBrush ShadowBrush = new SolidColorBrush(Color.FromArgb(0xB4, 0x0A, 0x0C, 0x10));
    private static readonly IBrush StarBackBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x0A, 0x0C, 0x10));
    private static readonly IBrush HdrBadgeBrush = new SolidColorBrush(Color.FromArgb(0x9A, 0x0D, 0x10, 0x17));
    private static readonly IBrush CheckHoverBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x0A, 0x0C, 0x10));
    private static readonly IBrush CheckHoverFillBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x3B, 0x82, 0xF6));
    private static readonly IPen CheckRingPen = new Pen(new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF)), 1.6);
    private static readonly IBrush DarkHeaderBrush = new SolidColorBrush(Color.FromRgb(0xF0, 0xF3, 0xF8));
    private static readonly IBrush LightHeaderBrush = new SolidColorBrush(Color.FromRgb(0x15, 0x19, 0x23));
    private static readonly IBrush DarkHeaderCountBrush = new SolidColorBrush(Color.FromRgb(0x8E, 0x97, 0xAA));
    private static readonly IBrush LightHeaderCountBrush = new SolidColorBrush(Color.FromRgb(0x56, 0x60, 0x74));
    private static readonly IBrush HeaderHoverBrush = new SolidColorBrush(Color.FromArgb(0x18, 0x82, 0xB4, 0xFF));
    private static readonly IBrush HeaderActionBgBrush = new SolidColorBrush(Color.FromArgb(0x1C, 0x3B, 0x82, 0xF6));
    private static readonly IBrush HeaderActionHoverBgBrush = new SolidColorBrush(Color.FromArgb(0x34, 0x3B, 0x82, 0xF6));
    private static readonly IPen HeaderActionBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0x3B, 0x82, 0xF6)), 1);
    private static readonly IBrush DarkHeaderActionTextBrush = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));
    private static readonly IBrush LightHeaderActionTextBrush = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));

    private bool IsLightTheme => ActualThemeVariant == ThemeVariant.Light;
    private IBrush PlaceholderBrush => IsLightTheme ? LightPlaceholderBrush : DarkPlaceholderBrush;
    private IBrush FailedBrush => IsLightTheme ? LightFailedBrush : DarkFailedBrush;
    private IPen EffectiveHoverBorderPen => IsLightTheme ? LightHoverBorderPen : HoverBorderPen;
    private IBrush HeaderBrush => IsLightTheme ? LightHeaderBrush : DarkHeaderBrush;
    private IBrush HeaderCountBrush => IsLightTheme ? LightHeaderCountBrush : DarkHeaderCountBrush;
    private IBrush HeaderActionTextBrush => IsLightTheme ? LightHeaderActionTextBrush : DarkHeaderActionTextBrush;
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.FromArgb(0xEE, 0x1A, 0x1E, 0x28));
    private static readonly IPen LabelBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), 1);
    internal static readonly IBrush FavoriteBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));
    private static readonly IPen SelectedPen = new Pen(AccentBrush, 2);
    private static readonly IPen HighlightPen = new Pen(new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)), 3);
    private static readonly Typeface TextFace = new(FontFamily.Default);
    private static readonly Typeface BadgeFace = new(FontFamily.Default, weight: FontWeight.SemiBold);
    private static readonly Typeface HeaderFace = new(FontFamily.Default, weight: FontWeight.SemiBold);

    private readonly Dictionary<string, FormattedText> _texts = [];
    private readonly HashSet<IMediaList> _watched = [];
    private double[] _tops = [];
    private int[] _sectionStarts = [];
    private int _totalItems;
    private int _columns = 1;
    private double _cell = 1;
    private double _width;
    private double _height;
    private Rect _viewport;
    private (int Section, int Index)? _hover;
    private bool _hoverOnCheck;
    private int _hoverHeader = -1;
    private bool _hoverHeaderAction;
    private int? _selectionAnchorFlat;
    private (int Section, int Index, Point At, MouseButton Button)? _pressed;
    private readonly DragSelectionTracker<long> _dragTracker = new();
    private bool _dragging;
    private ScrollViewer? _dragScroller;
    private Point _dragScrollerPoint;
    private IPointer? _dragPointer;
    private DateTime _lastAutoScrollAt;
    private DateTime _scrolledAt;
    private readonly DispatcherTimer _labelTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly DispatcherTimer _autoScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };

    private const double DragThreshold = 8;
    private const double AutoScrollEdge = 48;
    private const double AutoScrollMaxSpeed = 1400;

    static MediaGrid()
    {
        AffectsMeasure<MediaGrid>(SectionsProperty, CellSizeProperty);
        AffectsRender<MediaGrid>(SelectionVersionProperty, SelectionProperty, HighlightIdProperty);
        FocusableProperty.OverrideDefaultValue<MediaGrid>(true);
    }

    public MediaGrid()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        // The keyboard cursor is drawn on its cell; a rectangle around the whole grid would say nothing.
        FocusAdorner = null;
        EffectiveViewportChanged += OnEffectiveViewportChanged;
        ActualThemeVariantChanged += (_, _) =>
        {
            _texts.Clear();
            InvalidateVisual();
        };
        _labelTimer.Tick += (_, _) =>
        {
            _labelTimer.Stop();
            InvalidateVisual();
        };
        _autoScrollTimer.Tick += OnAutoScrollTick;
    }

    public IReadOnlyList<MediaSection>? Sections
    {
        get => GetValue(SectionsProperty);
        set => SetValue(SectionsProperty, value);
    }

    /// <summary>Wanted cell width; the actual width fills the row.</summary>
    public double CellSize
    {
        get => GetValue(CellSizeProperty);
        set => SetValue(CellSizeProperty, value);
    }

    public BrowserSession? Session
    {
        get => GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    public IReadOnlySet<long>? Selection
    {
        get => GetValue(SelectionProperty);
        set => SetValue(SelectionProperty, value);
    }

    public bool CanSelect
    {
        get => GetValue(CanSelectProperty);
        set => SetValue(CanSelectProperty, value);
    }

    public int SelectionVersion
    {
        get => GetValue(SelectionVersionProperty);
        set => SetValue(SelectionVersionProperty, value);
    }

    public long HighlightId
    {
        get => GetValue(HighlightIdProperty);
        set => SetValue(HighlightIdProperty, value);
    }

    /// <summary>A cell was clicked.</summary>
    public event EventHandler<MediaGridEventArgs>? ItemInvoked;

    /// <summary>A cell was right-clicked.</summary>
    public event EventHandler<MediaGridEventArgs>? ItemContextRequested;

    /// <summary>The section header was clicked (e.g. to keep a day offline).</summary>
    public event EventHandler<MediaGridEventArgs>? HeaderInvoked;

    /// <summary>Raised during drag-selection with the full updated set of selected item ids.</summary>
    public event EventHandler<IReadOnlySet<long>>? SelectionReplaced;

    public int Columns => _columns;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SectionsProperty)
        {
            StopDrag(null);
            _pressed = null;
            Watch();
            _hover = null;
            _hoverOnCheck = false;
            _hoverHeader = -1;
            _selectionAnchorFlat = null;
            ClampCursor();
        }
        else if (change.Property == SelectionVersionProperty && Selection is not { Count: > 0 })
        {
            _selectionAnchorFlat = null;
        }
        else if (change.Property == SessionProperty)
        {
            if (change.OldValue is BrowserSession old)
            {
                old.Images.Loaded -= InvalidateVisual;
                old.Updates.Changed -= InvalidateVisual;
            }

            if (change.NewValue is BrowserSession session && VisualRoot is not null)
            {
                session.Images.Loaded += InvalidateVisual;
                session.Updates.Changed += InvalidateVisual;
            }
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Session is { } session)
        {
            session.Images.Loaded += InvalidateVisual;
            session.Updates.Changed += InvalidateVisual;
        }

        Watch();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Session is { } session)
        {
            session.Images.Loaded -= InvalidateVisual;
            session.Updates.Changed -= InvalidateVisual;
        }

        Unwatch();
        StopDrag(null);
        _pressed = null;
        _labelTimer.Stop();
    }

    /// <summary>Lists whose items arrive later (the timeline's months) redraw the grid when they do.</summary>
    private void Watch()
    {
        Unwatch();
        if (VisualRoot is null || Sections is not { } sections)
            return;
        foreach (var section in sections)
        {
            if (_watched.Add(section.List))
                section.List.ItemsChanged += OnListItemsChanged;
        }
    }

    private void Unwatch()
    {
        foreach (var list in _watched)
            list.ItemsChanged -= OnListItemsChanged;
        _watched.Clear();
    }

    private void OnListItemsChanged()
    {
        if (_dragging && _dragTracker.IsActive)
            SelectionReplaced?.Invoke(this, _dragTracker.Recompute(TryGetItemIdAtFlat));
        InvalidateVisual();
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var moved = Math.Abs(e.EffectiveViewport.Y - _viewport.Y) > 0.5;
        _viewport = e.EffectiveViewport;
        if (moved && _viewport.Height > 0 && _height > _viewport.Height * 2)
        {
            _scrolledAt = DateTime.UtcNow;
            _labelTimer.Stop();
            _labelTimer.Start();
        }

        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _width = double.IsFinite(availableSize.Width) ? availableSize.Width : 800;
        Layout();
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : _width, _height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Math.Abs(finalSize.Width - _width) > 0.5)
        {
            _width = finalSize.Width;
            Layout();
            InvalidateMeasure();
        }

        return new Size(finalSize.Width, _height);
    }

    private void Layout()
    {
        var wanted = Math.Max(48, CellSize);
        _columns = Math.Max(1, (int)((_width + Gap) / (wanted + Gap)));
        _cell = Math.Max(1, (_width - (_columns - 1) * Gap) / _columns);
        var sections = Sections ?? [];
        _tops = new double[sections.Count + 1];
        _sectionStarts = new int[sections.Count + 1];
        double y = 0;
        var count = 0;
        for (var i = 0; i < sections.Count; i++)
        {
            _tops[i] = y;
            _sectionStarts[i] = count;
            y += SectionHeight(sections[i]);
            count += sections[i].Count;
        }

        _tops[sections.Count] = y;
        _sectionStarts[sections.Count] = count;
        _height = y;
        _totalItems = count;
    }

    private double SectionHeight(MediaSection section)
    {
        var rows = (section.Count + _columns - 1) / _columns;
        return (section.Header is null ? 0 : HeaderHeight) + rows * (_cell + Gap);
    }

    private double Pitch => _cell + Gap;

    private static readonly IPen CheckSelectedPen = new Pen(Brushes.White, 1.5);

    /// <summary>Area of one cell, relative to the grid.</summary>
    public Rect CellRect(int section, int index)
    {
        var sections = Sections!;
        if (_tops.Length != sections.Count + 1 || section < 0 || section >= sections.Count)
            return default;
        var top = _tops[section] + (sections[section].Header is null ? 0 : HeaderHeight);
        return new Rect(index % _columns * Pitch, top + index / _columns * Pitch, _cell, _cell);
    }

    /// <summary>Scrolls a cell into the middle of the view and outlines it for a moment.</summary>
    public void ScrollToItem(int section, int index, bool highlight)
    {
        if (Sections is not { } sections || section >= sections.Count)
            return;
        var rect = CellRect(section, index);
        var room = Math.Max(0, (_viewport.Height - rect.Height) / 2);
        this.BringIntoView(rect.Inflate(new Thickness(0, room)));
        if (highlight && sections[section].ItemAt(index) is { } item)
            Flash(item.Id);
    }

    /// <summary>Outlines an item for two seconds.</summary>
    public void Flash(long id)
    {
        HighlightId = id;
        DispatcherTimer.RunOnce(() =>
        {
            if (HighlightId == id)
                HighlightId = 0;
        }, TimeSpan.FromSeconds(2));
    }

    /// <summary>The section and index of the cell at a point, if any.</summary>
    public (int Section, int Index)? HitTest(Point point)
    {
        if (Sections is not { Count: > 0 } sections || point.X < 0 || point.X > _width)
            return null;
        var section = SectionAt(point.Y);
        if (section < 0)
            return null;
        var y = point.Y - _tops[section] - (sections[section].Header is null ? 0 : HeaderHeight);
        if (y < 0)
            return (section, -1);
        var row = (int)(y / Pitch);
        var column = Math.Min(_columns - 1, (int)(point.X / Pitch));
        var index = row * _columns + column;
        return index < sections[section].Count && y - row * Pitch <= _cell ? (section, index) : null;
    }

    private int SectionAt(double y)
    {
        if (_tops.Length < 2 || y < 0 || y >= _tops[^1])
            return -1;
        var index = Array.BinarySearch(_tops, 0, _tops.Length - 1, y);
        return index >= 0 ? index : ~index - 1;
    }

    public override void Render(DrawingContext context)
    {
        if (Sections is not { Count: > 0 } sections || Session is not { } session || _tops.Length != sections.Count + 1)
            return;
        var view = _viewport.Width > 0 && _viewport.Height > 0 ? _viewport.Intersect(new Rect(0, 0, _width, _height)) : new Rect(0, 0, _width, _height);
        if (view.Height <= 0)
            return;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var decodeSize = (int)Math.Ceiling(_cell * scaling);
        var selection = Selection;
        var highlight = HighlightId;

        var first = Math.Max(0, SectionAt(view.Top));
        for (var s = first; s < sections.Count && _tops[s] < view.Bottom; s++)
        {
            var section = sections[s];
            var top = _tops[s];
            if (section.Header is { } header)
            {
                if (top + HeaderHeight > view.Top)
                {
                    var split = header.IndexOf("  ", StringComparison.Ordinal);
                    if (split > 0)
                    {
                        var mainText = Text(header[..split], 14.5, HeaderBrush, HeaderFace);
                        var subText = Text(header[(split + 2)..], 12.5, HeaderCountBrush, TextFace);
                        var totalW = mainText.Width + 10 + subText.Width;
                        if (_hoverHeader == s && !_hoverHeaderAction && HeaderInvoked is not null)
                        {
                            var pill = new Rect(0, top + 9, totalW + 16, mainText.Height + 10);
                            context.DrawRectangle(HeaderHoverBrush, null, pill, 6, 6);
                        }
                        context.DrawText(mainText, new Point(6, top + 14));
                        context.DrawText(subText, new Point(6 + mainText.Width + 10, top + 14 + (mainText.Height - subText.Height) / 2));
                    }
                    else
                    {
                        var text = Text(header, 14.5, HeaderBrush, HeaderFace);
                        if (_hoverHeader == s && !_hoverHeaderAction && HeaderInvoked is not null)
                        {
                            var pill = new Rect(0, top + 9, text.Width + 16, text.Height + 10);
                            context.DrawRectangle(HeaderHoverBrush, null, pill, 6, 6);
                        }
                        context.DrawText(text, new Point(6, top + 14));
                    }

                    if (!string.IsNullOrEmpty(section.ActionLabel))
                    {
                        var actionText = Text(section.ActionLabel, 12.5, HeaderActionTextBrush, BadgeFace);
                        var actionRect = HeaderActionRect(top, actionText);
                        var hoveredAction = _hoverHeader == s && _hoverHeaderAction;
                        context.DrawRectangle(hoveredAction ? HeaderActionHoverBgBrush : HeaderActionBgBrush, HeaderActionBorderPen, actionRect, 12, 12);
                        context.DrawText(actionText, new Point(actionRect.X + 12, actionRect.Y + (actionRect.Height - actionText.Height) / 2));
                    }
                }
                top += HeaderHeight;
            }

            var firstRow = Math.Max(0, (int)((view.Top - top) / Pitch));
            var lastRow = (int)((view.Bottom - top) / Pitch);
            for (var row = firstRow; row <= lastRow; row++)
            {
                for (var column = 0; column < _columns; column++)
                {
                    var index = row * _columns + column;
                    if (index >= section.Count)
                        break;
                    var rect = new Rect(column * Pitch, top + row * Pitch, _cell, _cell);
                    var raw = section.ItemAt(index);
                    var hovered = _hover == (s, index);
                    DrawCell(context, session, rect, raw is null ? null : session.Updates.Latest(raw), decodeSize, selection, highlight,
                        hovered, hovered && _hoverOnCheck);
                }
            }
        }

        DrawCursor(context, sections);
        DrawScrollLabel(context, sections, view);
    }

    private double CellRadius => _cell >= 90 ? 6 : 3;

    private static Point CheckBadgeCenter(Rect rect) => new(rect.Right - 16, rect.Top + 16);

    private bool IsInCheckBadge(int section, int index, Point point)
    {
        if (!CanSelect || _cell < 64)
            return false;
        var center = CheckBadgeCenter(CellRect(section, index));
        return Vector.Distance(point, center) <= 13;
    }

    private void DrawCell(DrawingContext context, BrowserSession session, Rect rect, MediaItem? item, int decodeSize,
        IReadOnlySet<long>? selection, long highlight, bool hovered, bool hoverOnCheck)
    {
        var radius = CellRadius;
        if (item is null)
        {
            context.DrawRectangle(PlaceholderBrush, null, rect, radius, radius);
            return;
        }

        var hasSelection = selection is { Count: > 0 };
        var selected = hasSelection && selection!.Contains(item.Id);

        var imageRect = selected && _cell >= 72 ? rect.Deflate(5) : rect;
        var imageRadius = selected && _cell >= 72 ? Math.Max(3, radius - 1) : radius;

        if (selected)
        {
            context.DrawRectangle(SelectedFrameBrush, SelectedPen, rect.Deflate(1), radius, radius);
        }

        var request = ImageRequest.Thumb(item);
        using (context.PushClip(new RoundedRect(imageRect, imageRadius)))
        {
            if (session.Images.Get(request, decodeSize) is { } bitmap)
            {
                var size = bitmap.Size;
                var side = Math.Min(size.Width, size.Height);
                var source = new Rect((size.Width - side) / 2, (size.Height - side) / 2, side, side);
                context.DrawImage(bitmap, source, imageRect);
            }
            else
            {
                context.FillRectangle(session.Images.HasFailed(request, decodeSize) ? FailedBrush : PlaceholderBrush, imageRect);
            }

            if (hovered && !selected)
                context.FillRectangle(HoverBrush, imageRect);
        }

        if (hovered && !selected)
            context.DrawRectangle(null, EffectiveHoverBorderPen, imageRect.Deflate(0.75), imageRadius, imageRadius);

        if (item.Hdr && _cell >= 105)
        {
            var hdrText = Text("HDR", 10, Brushes.White, BadgeFace);
            var hdrBox = new Rect(imageRect.X + 6, imageRect.Y + 6, hdrText.Width + 10, hdrText.Height + 4);
            context.DrawRectangle(HdrBadgeBrush, null, hdrBox, 4, 4);
            context.DrawText(hdrText, new Point(hdrBox.X + 5, hdrBox.Y + 2));
        }

        if (item.Kind == MediaKind.Video)
        {
            // A play icon and the duration, both centred on the pill badge's middle line.
            var text = Text(Format.Duration(item.DurationMs), 11.5, Brushes.White, BadgeFace);
            const double IconSize = 12;
            var boxWidth = text.Width + IconSize + 14;
            var boxHeight = text.Height + 5;
            var box = new Rect(imageRect.Right - boxWidth - 6, imageRect.Bottom - boxHeight - 6, boxWidth, boxHeight);
            var pillRadius = boxHeight / 2;
            context.DrawRectangle(ShadowBrush, null, box, pillRadius, pillRadius);
            DrawIcon(context, Views.Icons.Play, Brushes.White, new Rect(box.X + 5, box.Center.Y - IconSize / 2, IconSize, IconSize));
            context.DrawText(text, new Point(box.X + IconSize + 7, box.Center.Y - text.Height / 2));
        }

        if (item.Favorite)
        {
            var starCenter = new Point(imageRect.X + 16, imageRect.Bottom - 16);
            context.DrawEllipse(StarBackBrush, null, starCenter, 11, 11);
            DrawIcon(context, Views.Icons.Star, FavoriteBrush, new Rect(starCenter.X - 7.5, starCenter.Y - 7.5, 15, 15));
        }

        if (CanSelect && (hasSelection || (hovered && _cell >= 64)))
        {
            var center = CheckBadgeCenter(rect);
            if (selected)
            {
                context.DrawEllipse(AccentBrush, CheckSelectedPen, center, 10, 10);
                DrawIcon(context, Views.Icons.Check, Brushes.White, new Rect(center.X - 7, center.Y - 7, 14, 14));
            }
            else
            {
                context.DrawEllipse(hoverOnCheck ? CheckHoverFillBrush : CheckHoverBrush, CheckRingPen, center, 10, 10);
                if (hoverOnCheck)
                    DrawIcon(context, Views.Icons.Check, Brushes.White, new Rect(center.X - 6.5, center.Y - 6.5, 13, 13));
            }
        }

        if (item.Id == highlight)
            context.DrawRectangle(null, HighlightPen, rect.Deflate(1.5), radius, radius);
    }

    /// <summary>Draws a 24×24 icon path scaled into a square.</summary>
    internal static void DrawIcon(DrawingContext context, Geometry icon, IBrush brush, Rect target)
    {
        using (context.PushTransform(Matrix.CreateScale(target.Width / 24, target.Height / 24) * Matrix.CreateTranslation(target.X, target.Y)))
            context.DrawGeometry(brush, null, icon);
    }

    /// <summary>While scrolling a long grid, the date of the top row floats at the right edge.</summary>
    private void DrawScrollLabel(DrawingContext context, IReadOnlyList<MediaSection> sections, Rect view)
    {
        if (DateTime.UtcNow - _scrolledAt > TimeSpan.FromMilliseconds(850))
            return;
        var section = SectionAt(view.Top + 1);
        if (section < 0 || sections[section].ScrollLabel is not { } label)
            return;
        var text = Text(label, 13.5, Brushes.White, HeaderFace);
        var fraction = _height > view.Height ? view.Top / (_height - view.Height) : 0;
        var y = view.Top + 10 + fraction * Math.Max(0, view.Height - text.Height - 28);
        var box = new Rect(view.Right - text.Width - 44, y, text.Width + 24, text.Height + 10);
        context.DrawRectangle(LabelBrush, LabelBorderPen, box, 14, 14);
        context.DrawText(text, new Point(box.X + 12, box.Y + 5));
    }

    private FormattedText Text(string text, double size, IBrush brush, Typeface face)
    {
        var key = $"{size}|{face.Weight}|{brush.GetHashCode()}|{text}";
        if (_texts.TryGetValue(key, out var cached))
            return cached;
        if (_texts.Count > 2000)
            _texts.Clear();
        return _texts[key] = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        var hit = HitTest(point);
        var hover = hit is { Index: >= 0 } ? hit : null;
        var hoverHeader = hit is { Index: -1 } ? hit.Value.Section : -1;
        var hoverHeaderAction = hoverHeader >= 0 && IsInHeaderAction(hoverHeader, point);
        var hoverOnCheck = hover is { } h && IsInCheckBadge(h.Section, h.Index, point);
        if (hover != _hover || hoverOnCheck != _hoverOnCheck || hoverHeader != _hoverHeader || hoverHeaderAction != _hoverHeaderAction)
        {
            _hover = hover;
            _hoverOnCheck = hoverOnCheck;
            _hoverHeader = hoverHeader;
            _hoverHeaderAction = hoverHeaderAction;
            InvalidateVisual();
        }

        if (_dragging || (_pressed is { Index: >= 0, Button: MouseButton.Left }))
        {
            HandlePointerMove(point, e.GetCurrentPoint(this).Properties.IsLeftButtonPressed, e.Pointer);
            if (_dragging)
                e.Handled = true;
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover is not null || _hoverOnCheck || _hoverHeader >= 0 || _hoverHeaderAction)
        {
            _hover = null;
            _hoverOnCheck = false;
            _hoverHeader = -1;
            _hoverHeaderAction = false;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var button = props.IsLeftButtonPressed ? MouseButton.Left
            : props.IsRightButtonPressed ? MouseButton.Right
            : MouseButton.None;
        BeginPointerPress(point, button, e.KeyModifiers);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (HandlePointerRelease(e.GetPosition(this), e.InitialPressMouseButton, e.KeyModifiers, e.Pointer))
            e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragging)
        {
            StopDrag(null);
            _pressed = null;
        }
    }

    internal void BeginPointerPress(Point point, MouseButton button, KeyModifiers modifiers)
    {
        _ = modifiers;
        if (button is not (MouseButton.Left or MouseButton.Right))
        {
            _pressed = null;
            return;
        }

        _pressed = HitTest(point) is { } hit ? (hit.Section, hit.Index, point, button) : null;
        if (_pressed is { Index: >= 0 } pressed)
        {
            _cursor = (pressed.Section, pressed.Index);
            InvalidateVisual();
        }
    }

    internal void HandlePointerMove(Point point, bool leftButtonPressed, IPointer? pointer)
    {
        if (!leftButtonPressed)
        {
            if (_dragging)
            {
                StopDrag(pointer);
                _pressed = null;
            }

            return;
        }

        if (!_dragging)
        {
            if (!CanSelect || Sections is not { Count: > 0 } sections || _pressed is not { Index: >= 0, Button: MouseButton.Left } pressed
                || Vector.Distance(point, pressed.At) <= DragThreshold)
            {
                return;
            }

            var anchorItem = sections[pressed.Section].ItemAt(pressed.Index);
            if (anchorItem is null)
                return;

            var anchorFlat = FlatIndex(pressed.Section, pressed.Index);
            var anchorSelected = Selection?.Contains(anchorItem.Id) == true;
            _dragTracker.Start(anchorFlat, Selection ?? (IReadOnlySet<long>)new HashSet<long>(), anchorSelected);
            _dragging = true;
            _dragPointer = pointer;
            pointer?.Capture(this);
            _dragScroller = this.FindAncestorOfType<ScrollViewer>();
            _lastAutoScrollAt = DateTime.UtcNow;
            if (_dragScroller is not null)
                _autoScrollTimer.Start();
            Focus(NavigationMethod.Pointer);
        }

        if (_dragScroller is not null && this.TranslatePoint(point, _dragScroller) is { } scrollerPoint)
            _dragScrollerPoint = scrollerPoint;
        UpdateDragTarget(point);
    }

    internal bool HandlePointerRelease(Point point, MouseButton button, KeyModifiers modifiers, IPointer? pointer)
    {
        if (_dragging)
        {
            UpdateDragTarget(point);
            StopDrag(pointer);
            _pressed = null;
            return true;
        }

        if (_pressed is not { } pressed || Sections is not { } sections || HitTest(point) is not { } hit
            || hit != (pressed.Section, pressed.Index) || Vector.Distance(point, pressed.At) > DragThreshold)
        {
            _pressed = null;
            return false;
        }

        _pressed = null;
        var section = sections[hit.Section];
        var fromCheck = hit.Index >= 0 && button == MouseButton.Left && IsInCheckBadge(hit.Section, hit.Index, point);
        var fromHeaderAction = hit.Index < 0 && button == MouseButton.Left && IsInHeaderAction(hit.Section, point);
        var args = new MediaGridEventArgs(section, hit.Index, hit.Index >= 0 ? section.ItemAt(hit.Index) : null, modifiers, point)
        {
            FromCheckBadge = fromCheck,
            FromHeaderAction = fromHeaderAction,
        };
        if (hit.Index < 0)
        {
            if (button == MouseButton.Left)
                HeaderInvoked?.Invoke(this, args);
        }
        else if (button == MouseButton.Right)
        {
            ItemContextRequested?.Invoke(this, args);
        }
        else if (button == MouseButton.Left)
        {
            var flat = FlatIndex(hit.Section, hit.Index);
            if (CanSelect && (modifiers & KeyModifiers.Shift) != 0 && _selectionAnchorFlat is { } anchor)
            {
                SelectFlatRange(anchor, flat);
                return true;
            }

            if (CanSelect && (fromCheck || (modifiers & KeyModifiers.Control) != 0 || Selection is { Count: > 0 }))
                _selectionAnchorFlat = flat;

            ItemInvoked?.Invoke(this, args);
        }

        return true;
    }

    private Rect HeaderActionRect(double headerTop, FormattedText actionText)
    {
        var pillW = actionText.Width + 24;
        var pillH = Math.Max(26, actionText.Height + 8);
        var x = Math.Max(140, _width - pillW - 4);
        var y = headerTop + (HeaderHeight - pillH) / 2;
        return new Rect(x, y, pillW, pillH);
    }

    private bool IsInHeaderAction(int sectionIndex, Point point)
    {
        if (Sections is not { } sections || sectionIndex < 0 || sectionIndex >= sections.Count || sectionIndex >= _tops.Length)
            return false;
        var label = sections[sectionIndex].ActionLabel;
        if (string.IsNullOrEmpty(label))
            return false;
        var actionText = Text(label, 12.5, HeaderActionTextBrush, BadgeFace);
        return HeaderActionRect(_tops[sectionIndex], actionText).Contains(point);
    }

    private void SelectFlatRange(int anchorFlat, int targetFlat)
    {
        var updated = Selection is not null ? new HashSet<long>(Selection) : new HashSet<long>();
        var start = Math.Min(anchorFlat, targetFlat);
        var end = Math.Max(anchorFlat, targetFlat);
        for (var i = start; i <= end; i++)
        {
            if (TryGetItemIdAtFlat(i, out var id))
                updated.Add(id);
        }

        SelectionReplaced?.Invoke(this, updated);
        InvalidateVisual();
    }

    /// <summary>Maps any point (including gaps, headers and past edges) to the nearest cell in reading order.</summary>
    public (int Section, int Index)? HitTestForDrag(Point point)
    {
        if (Sections is not { Count: > 0 } sections || _totalItems == 0)
            return null;
        if (point.Y <= 0)
            return FirstCell(sections);
        if (point.Y >= _height)
            return LastCell(sections);

        var s = SectionAt(point.Y);
        if (s < 0)
            return FirstCell(sections);
        if (sections[s].Count == 0)
            return NearestNonEmpty(sections, s);

        var headerHeight = sections[s].Header is null ? 0 : HeaderHeight;
        var y = point.Y - _tops[s] - headerHeight;
        if (y < 0)
        {
            if (point.Y - _tops[s] < headerHeight / 2)
            {
                for (var prev = s - 1; prev >= 0; prev--)
                {
                    if (sections[prev].Count > 0)
                        return (prev, sections[prev].Count - 1);
                }
            }

            return (s, 0);
        }

        var rows = (sections[s].Count + _columns - 1) / _columns;
        var row = Math.Clamp((int)(y / Pitch), 0, rows - 1);
        var column = Math.Clamp((int)(Math.Max(0, point.X) / Pitch), 0, _columns - 1);
        var index = Math.Min(row * _columns + column, sections[s].Count - 1);
        return (s, index);
    }

    private static (int Section, int Index)? NearestNonEmpty(IReadOnlyList<MediaSection> sections, int start)
    {
        for (var s = start + 1; s < sections.Count; s++)
        {
            if (sections[s].Count > 0)
                return (s, 0);
        }

        for (var s = start - 1; s >= 0; s--)
        {
            if (sections[s].Count > 0)
                return (s, sections[s].Count - 1);
        }

        return null;
    }

    private int FlatIndex(int section, int index) => _sectionStarts[section] + index;

    private bool TryGetItemIdAtFlat(int flatIndex, out long id)
    {
        id = 0;
        if (Sections is not { Count: > 0 } sections || flatIndex < 0 || flatIndex >= _totalItems)
            return false;
        var s = Array.BinarySearch(_sectionStarts, 0, sections.Count, flatIndex);
        if (s < 0)
            s = ~s - 1;
        while (s < sections.Count && sections[s].Count == 0)
            s++;
        if (s < 0 || s >= sections.Count)
            return false;
        var item = sections[s].ItemAt(flatIndex - _sectionStarts[s]);
        if (item is null)
            return false;
        id = item.Id;
        return true;
    }

    private void UpdateDragTarget(Point point)
    {
        if (!_dragging || !_dragTracker.IsActive || HitTestForDrag(point) is not { } target)
            return;
        _cursor = target;
        var flat = FlatIndex(target.Section, target.Index);
        var updated = _dragTracker.Update(flat, TryGetItemIdAtFlat);
        SelectionReplaced?.Invoke(this, updated);
        InvalidateVisual();
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_dragging || _dragScroller is not { } scroller)
        {
            _autoScrollTimer.Stop();
            return;
        }

        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastAutoScrollAt).TotalSeconds, 0.001, 0.1);
        _lastAutoScrollAt = now;
        var viewportHeight = scroller.Viewport.Height;
        if (viewportHeight <= 0)
            return;

        double velocity = 0;
        if (_dragScrollerPoint.Y < AutoScrollEdge)
        {
            var factor = Math.Clamp((AutoScrollEdge - _dragScrollerPoint.Y) / AutoScrollEdge, 0, 2.0);
            velocity = -AutoScrollMaxSpeed * factor;
        }
        else if (_dragScrollerPoint.Y > viewportHeight - AutoScrollEdge)
        {
            var factor = Math.Clamp((_dragScrollerPoint.Y - (viewportHeight - AutoScrollEdge)) / AutoScrollEdge, 0, 2.0);
            velocity = AutoScrollMaxSpeed * factor;
        }

        if (Math.Abs(velocity) <= 0.1)
            return;

        var maxY = Math.Max(0, scroller.Extent.Height - viewportHeight);
        var newY = Math.Clamp(scroller.Offset.Y + velocity * dt, 0, maxY);
        if (Math.Abs(newY - scroller.Offset.Y) > 0.1)
        {
            scroller.Offset = new Vector(scroller.Offset.X, newY);
            if (scroller.TranslatePoint(_dragScrollerPoint, this) is { } gridPoint)
                UpdateDragTarget(gridPoint);
        }
    }

    private void CancelDrag()
    {
        if (!_dragging)
            return;
        var restored = _dragTracker.Cancel();
        StopDrag(_dragPointer);
        _pressed = null;
        SelectionReplaced?.Invoke(this, restored);
        InvalidateVisual();
    }

    private void StopDrag(IPointer? pointer)
    {
        _dragging = false;
        _autoScrollTimer.Stop();
        _dragScroller = null;
        var active = pointer ?? _dragPointer;
        _dragPointer = null;
        if (active?.Captured == this)
            active.Capture(null);
        _dragTracker.End();
    }

    /// <summary>Drives a drag-selection through the grid's real pointer handlers (for Debug MCP tests).</summary>
    public void SimulateDragSelect(int fromSection, int fromIndex, int toSection, int toIndex,
        (int Section, int Index)? through = null, int steps = 8, bool cancelWithEsc = false)
    {
        if (Sections is not { Count: > 0 } sections)
            throw new InvalidOperationException("Grid has no sections.");
        var start = CellRect(fromSection, fromIndex).Center;
        var end = CellRect(toSection, toIndex).Center;
        BeginPointerPress(start, MouseButton.Left, KeyModifiers.None);

        var waypoints = new List<Point> { start };
        if (through is { } mid)
            waypoints.Add(CellRect(mid.Section, mid.Index).Center);
        waypoints.Add(end);

        steps = Math.Max(2, steps);
        for (var w = 0; w < waypoints.Count - 1; w++)
        {
            var a = waypoints[w];
            var b = waypoints[w + 1];
            for (var i = 1; i <= steps; i++)
            {
                var t = (double)i / steps;
                HandlePointerMove(new Point(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t), leftButtonPressed: true, pointer: null);
            }
        }

        if (cancelWithEsc)
            CancelDrag();
        else
            HandlePointerRelease(end, MouseButton.Left, KeyModifiers.None, pointer: null);
    }
}
