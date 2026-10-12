using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace JeekPhoto.Client.Controls;

/// <summary>A card: a cover or face, a title that wraps, and a line under it.</summary>
/// <param name="Tag">What the card stands for (a folder, a person).</param>
/// <param name="Round">A round avatar (people) instead of a 4:3 cover (folders).</param>
public sealed record Card(object Tag, ImageRequest? Image, string Title, string Subtitle, bool Round = false);

public sealed class CardEventArgs(Card card, Point position) : EventArgs
{
    public Card Card { get; } = card;

    public Point Position { get; } = position;

    /// <summary>From the keyboard: menus open at the card.</summary>
    public bool FromKeyboard { get; init; }
}

/// <summary>
/// Album and people cards, drawn like <see cref="MediaGrid"/>: only the rows in the effective
/// viewport are drawn, so thousands of face groups stay cheap. Takes its full height.
/// </summary>
public sealed partial class CardGrid : Control
{
    private const double Gap = 12;
    private const double TitleSize = 14;
    private const double SubtitleSize = 12;

    public static readonly StyledProperty<IReadOnlyList<Card>?> CardsProperty =
        AvaloniaProperty.Register<CardGrid, IReadOnlyList<Card>?>(nameof(Cards));

    public static readonly StyledProperty<double> MinCardWidthProperty =
        AvaloniaProperty.Register<CardGrid, double>(nameof(MinCardWidth), 170);

    public static readonly StyledProperty<BrowserSession?> SessionProperty =
        AvaloniaProperty.Register<CardGrid, BrowserSession?>(nameof(Session));

    private static readonly IBrush PlaceholderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B));
    private static readonly IBrush HoverBrush = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush TitleBrush = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE));
    private static readonly IBrush SubtitleBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
    private static readonly Typeface TitleFace = new(FontFamily.Default, weight: FontWeight.Medium);
    private static readonly Typeface SubtitleFace = new(FontFamily.Default);

    private int _columns = 1;
    private double _cardWidth = 1;
    private double _width;
    private double[] _rowTops = [];
    private FormattedText[] _titles = [];
    private FormattedText[] _subtitles = [];
    private double _height;
    private Rect _viewport;
    private int _hover = -1;
    private (int Index, Point At)? _pressed;

    static CardGrid()
    {
        AffectsMeasure<CardGrid>(CardsProperty, MinCardWidthProperty);
        FocusableProperty.OverrideDefaultValue<CardGrid>(true);
    }

    public CardGrid()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        FocusAdorner = null;
        EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            InvalidateVisual();
        };
    }

    public IReadOnlyList<Card>? Cards
    {
        get => GetValue(CardsProperty);
        set => SetValue(CardsProperty, value);
    }

    public double MinCardWidth
    {
        get => GetValue(MinCardWidthProperty);
        set => SetValue(MinCardWidthProperty, value);
    }

    public BrowserSession? Session
    {
        get => GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    public event EventHandler<CardEventArgs>? CardInvoked;

    public event EventHandler<CardEventArgs>? CardContextRequested;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SessionProperty && VisualRoot is not null)
        {
            if (change.OldValue is BrowserSession old)
                Unsubscribe(old);
            if (change.NewValue is BrowserSession session)
                Subscribe(session);
        }
        else if (change.Property == CardsProperty)
        {
            _hover = -1;
            if (_cursor >= (Cards?.Count ?? 0))
                _cursor = (Cards?.Count ?? 0) - 1;
        }
    }

    private void Subscribe(BrowserSession session)
    {
        session.Images.Loaded += InvalidateVisual;
        session.Updates.Changed += InvalidateVisual;
    }

    private void Unsubscribe(BrowserSession session)
    {
        session.Images.Loaded -= InvalidateVisual;
        session.Updates.Changed -= InvalidateVisual;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Session is { } session)
            Subscribe(session);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Session is { } session)
            Unsubscribe(session);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _width = double.IsFinite(availableSize.Width) ? availableSize.Width : 800;
        Layout();
        return new Size(_width, _height);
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

    private double ImageHeight(Card card) => card.Round ? _cardWidth * 0.8 : _cardWidth * 0.75;

    private void Layout()
    {
        var cards = Cards ?? [];
        _columns = Math.Max(1, (int)((_width + Gap) / (MinCardWidth + Gap)));
        _cardWidth = Math.Max(1, (_width - (_columns - 1) * Gap) / _columns);
        _titles = new FormattedText[cards.Count];
        _subtitles = new FormattedText[cards.Count];
        var rows = (cards.Count + _columns - 1) / _columns;
        _rowTops = new double[rows + 1];
        double y = 0;
        for (var row = 0; row < rows; row++)
        {
            _rowTops[row] = y;
            double height = 0;
            for (var i = row * _columns; i < Math.Min(cards.Count, (row + 1) * _columns); i++)
            {
                var card = cards[i];
                var title = new FormattedText(card.Title, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TitleFace, TitleSize, TitleBrush)
                {
                    MaxTextWidth = _cardWidth,
                    MaxLineCount = 4,
                    Trimming = TextTrimming.CharacterEllipsis,
                    TextAlignment = card.Round ? TextAlignment.Center : TextAlignment.Left,
                };
                var subtitle = new FormattedText(card.Subtitle, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, SubtitleFace, SubtitleSize, SubtitleBrush)
                {
                    MaxTextWidth = _cardWidth,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                    TextAlignment = card.Round ? TextAlignment.Center : TextAlignment.Left,
                };
                _titles[i] = title;
                _subtitles[i] = subtitle;
                height = Math.Max(height, ImageHeight(card) + 6 + title.Height + 2 + subtitle.Height);
            }

            y += height + Gap;
        }

        _rowTops[rows] = y;
        _height = Math.Max(0, y - Gap);
    }

    private int RowAt(double y)
    {
        if (_rowTops.Length < 2 || y < 0 || y >= _rowTops[^1])
            return -1;
        var index = Array.BinarySearch(_rowTops, 0, _rowTops.Length - 1, y);
        return index >= 0 ? index : ~index - 1;
    }

    private Rect CardRect(int index)
    {
        var row = index / _columns;
        return new Rect(index % _columns * (_cardWidth + Gap), _rowTops[row], _cardWidth, _rowTops[row + 1] - _rowTops[row] - Gap);
    }

    private int HitTest(Point point)
    {
        if (Cards is not { } cards || point.X < 0)
            return -1;
        var row = RowAt(point.Y);
        var column = (int)(point.X / (_cardWidth + Gap));
        var index = row * _columns + column;
        return row >= 0 && column < _columns && index < cards.Count && CardRect(index).Contains(point) ? index : -1;
    }

    public override void Render(DrawingContext context)
    {
        if (Cards is not { Count: > 0 } cards || Session is not { } session || _titles.Length != cards.Count)
            return;
        var view = _viewport.Width > 0 && _viewport.Height > 0 ? _viewport : new Rect(0, 0, _width, _height);
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var first = Math.Max(0, RowAt(view.Top));
        for (var row = first; row < _rowTops.Length - 1 && _rowTops[row] < view.Bottom; row++)
        {
            for (var i = row * _columns; i < Math.Min(cards.Count, (row + 1) * _columns); i++)
                DrawCard(context, session, cards[i], i, (int)Math.Ceiling(_cardWidth * scaling));
        }
    }

    private void DrawCard(DrawingContext context, BrowserSession session, Card card, int index, int decodeSize)
    {
        var rect = CardRect(index);
        var imageHeight = ImageHeight(card);
        var imageRect = card.Round
            ? new Rect(rect.X + (rect.Width - imageHeight) / 2, rect.Y, imageHeight, imageHeight)
            : new Rect(rect.X, rect.Y, rect.Width, imageHeight);
        // A rounded rectangle clip (a circle for avatars); geometry clips misplace what follows in RenderTargetBitmap.
        using (context.PushClip(new RoundedRect(imageRect, card.Round ? imageRect.Width / 2 : 6)))
        {
            if (card.Image is { } request && session.Images.Get(request, decodeSize) is { } bitmap)
            {
                var size = bitmap.Size;
                var scale = Math.Max(imageRect.Width / size.Width, imageRect.Height / size.Height);
                var source = new Rect((size.Width - imageRect.Width / scale) / 2, (size.Height - imageRect.Height / scale) / 2,
                    imageRect.Width / scale, imageRect.Height / scale);
                context.DrawImage(bitmap, source, imageRect);
            }
            else
            {
                context.FillRectangle(PlaceholderBrush, imageRect);
            }

            if (index == _hover)
                context.FillRectangle(HoverBrush, imageRect);
        }

        var title = _titles[index];
        context.DrawText(title, new Point(rect.X, imageRect.Bottom + 6));
        context.DrawText(_subtitles[index], new Point(rect.X, imageRect.Bottom + 8 + title.Height));
        if (index == _cursor && IsFocused)
            context.DrawRectangle(null, CursorPen, rect.Inflate(4), 8, 8);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var hover = HitTest(e.GetPosition(this));
        if (hover != _hover)
        {
            _hover = hover;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover >= 0)
        {
            _hover = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetPosition(this);
        _pressed = HitTest(point) is var index and >= 0 ? (index, point) : null;
        if (_pressed is { } pressed)
        {
            _cursor = pressed.Index;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var point = e.GetPosition(this);
        var pressed = _pressed;
        _pressed = null;
        if (pressed is not { } p || Cards is not { } cards || HitTest(point) != p.Index || Vector.Distance(point, p.At) > 8)
            return;
        var args = new CardEventArgs(cards[p.Index], point);
        if (e.InitialPressMouseButton == MouseButton.Right)
            CardContextRequested?.Invoke(this, args);
        else if (e.InitialPressMouseButton == MouseButton.Left)
            CardInvoked?.Invoke(this, args);
        e.Handled = true;
    }
}
