using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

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
    private const double Gap = 16;
    private const double EdgePad = 4;
    private const double TitleSize = 13.5;
    private const double SubtitleSize = 12;
    private const double CardTextPadX = 10;
    private const double CardTextPadTop = 8;
    private const double CardTextPadBottom = 10;

    public static readonly StyledProperty<IReadOnlyList<Card>?> CardsProperty =
        AvaloniaProperty.Register<CardGrid, IReadOnlyList<Card>?>(nameof(Cards));

    public static readonly StyledProperty<double> MinCardWidthProperty =
        AvaloniaProperty.Register<CardGrid, double>(nameof(MinCardWidth), 170);

    public static readonly StyledProperty<BrowserSession?> SessionProperty =
        AvaloniaProperty.Register<CardGrid, BrowserSession?>(nameof(Session));

    private static readonly IBrush DarkCardSurfaceBrush = new SolidColorBrush(Color.FromRgb(0x19, 0x1D, 0x27));
    private static readonly IBrush DarkCardSurfaceHoverBrush = new SolidColorBrush(Color.FromRgb(0x21, 0x26, 0x34));
    private static readonly IPen DarkCardBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x28, 0x2E, 0x3D)), 1);
    private static readonly IPen DarkCardHoverBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x4B, 0x6B, 0xA8)), 1.25);
    private static readonly IBrush DarkAvatarHoverBackdrop = new SolidColorBrush(Color.FromArgb(0x88, 0x1E, 0x24, 0x32));
    private static readonly IPen DarkAvatarRingPen = new Pen(new SolidColorBrush(Color.FromRgb(0x2F, 0x36, 0x48)), 1.5);
    private static readonly IPen DarkAvatarHoverRingPen = new Pen(new SolidColorBrush(Color.FromRgb(0x52, 0x94, 0xFF)), 2);
    private static readonly IBrush DarkPlaceholderBrush = new SolidColorBrush(Color.FromRgb(0x20, 0x25, 0x33));
    private static readonly IBrush DarkPlaceholderIconBrush = new SolidColorBrush(Color.FromRgb(0x4E, 0x57, 0x6B));
    private static readonly IBrush DarkHoverBrush = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush DarkTitleBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF8));
    private static readonly IBrush DarkSubtitleBrush = new SolidColorBrush(Color.FromRgb(0x8E, 0x97, 0xAA));

    private static readonly IBrush LightCardSurfaceBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly IBrush LightCardSurfaceHoverBrush = new SolidColorBrush(Color.FromRgb(0xF0, 0xF4, 0xFA));
    private static readonly IPen LightCardBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0xE2, 0xE6, 0xF0)), 1);
    private static readonly IPen LightCardHoverBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)), 1.25);
    private static readonly IBrush LightAvatarHoverBackdrop = new SolidColorBrush(Color.FromArgb(0xA0, 0xE8, 0xF0, 0xFE));
    private static readonly IPen LightAvatarRingPen = new Pen(new SolidColorBrush(Color.FromRgb(0xCF, 0xD6, 0xE4)), 1.5);
    private static readonly IPen LightAvatarHoverRingPen = new Pen(new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)), 2);
    private static readonly IBrush LightPlaceholderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEE, 0xF5));
    private static readonly IBrush LightPlaceholderIconBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA0, 0xB8));
    private static readonly IBrush LightHoverBrush = new SolidColorBrush(Color.FromArgb(0x10, 0x00, 0x00, 0x00));
    private static readonly IBrush LightTitleBrush = new SolidColorBrush(Color.FromRgb(0x15, 0x19, 0x23));
    private static readonly IBrush LightSubtitleBrush = new SolidColorBrush(Color.FromRgb(0x56, 0x60, 0x74));

    private bool IsLightTheme => ActualThemeVariant == ThemeVariant.Light;
    private IBrush CardSurfaceBrush => IsLightTheme ? LightCardSurfaceBrush : DarkCardSurfaceBrush;
    private IBrush CardSurfaceHoverBrush => IsLightTheme ? LightCardSurfaceHoverBrush : DarkCardSurfaceHoverBrush;
    private IPen CardBorderPen => IsLightTheme ? LightCardBorderPen : DarkCardBorderPen;
    private IPen CardHoverBorderPen => IsLightTheme ? LightCardHoverBorderPen : DarkCardHoverBorderPen;
    private IBrush AvatarHoverBackdrop => IsLightTheme ? LightAvatarHoverBackdrop : DarkAvatarHoverBackdrop;
    private IPen AvatarRingPen => IsLightTheme ? LightAvatarRingPen : DarkAvatarRingPen;
    private IPen AvatarHoverRingPen => IsLightTheme ? LightAvatarHoverRingPen : DarkAvatarHoverRingPen;
    private IBrush PlaceholderBrush => IsLightTheme ? LightPlaceholderBrush : DarkPlaceholderBrush;
    private IBrush PlaceholderIconBrush => IsLightTheme ? LightPlaceholderIconBrush : DarkPlaceholderIconBrush;
    private IBrush HoverBrush => IsLightTheme ? LightHoverBrush : DarkHoverBrush;
    private IBrush TitleBrush => IsLightTheme ? LightTitleBrush : DarkTitleBrush;
    private IBrush SubtitleBrush => IsLightTheme ? LightSubtitleBrush : DarkSubtitleBrush;

    private static readonly Typeface TitleFace = new(FontFamily.Default, weight: FontWeight.SemiBold);
    private static readonly Typeface SubtitleFace = new(FontFamily.Default);

    private int _columns = 1;
    private double _cardWidth = 1;
    private double _width;
    private double[] _rowTops = [];
    private FormattedText?[] _titles = [];
    private FormattedText?[] _subtitles = [];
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
        ActualThemeVariantChanged += (_, _) =>
        {
            Array.Clear(_titles);
            Array.Clear(_subtitles);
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
            _pressed = null;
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
        var innerWidth = Math.Max(1, _width - EdgePad * 2);
        _columns = Math.Max(1, (int)((innerWidth + Gap) / (MinCardWidth + Gap)));
        _cardWidth = Math.Max(1, (innerWidth - (_columns - 1) * Gap) / _columns);
        _titles = new FormattedText?[cards.Count];
        _subtitles = new FormattedText?[cards.Count];
        var rows = (cards.Count + _columns - 1) / _columns;
        _rowTops = new double[rows + 1];
        if (cards.Count == 0)
        {
            _rowTops[0] = EdgePad;
            _height = 0;
            return;
        }

        // Measure representative line heights once instead of shaping every offscreen card during layout.
        var titleLineHeight = new FormattedText("Ag中", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TitleFace, TitleSize, TitleBrush).Height;
        var subtitleHeight = new FormattedText("Ag中", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, SubtitleFace, SubtitleSize, SubtitleBrush).Height;
        var titleTwoLineHeight = titleLineHeight * 2;

        double y = EdgePad;
        for (var row = 0; row < rows; row++)
        {
            _rowTops[row] = y;
            double height = 0;
            for (var i = row * _columns; i < Math.Min(cards.Count, (row + 1) * _columns); i++)
            {
                var card = cards[i];
                var titleHeight = card.Round ? titleLineHeight : titleTwoLineHeight;
                var cardHeight = card.Round
                    ? 8 + ImageHeight(card) + 8 + titleHeight + 2 + subtitleHeight + 8
                    : ImageHeight(card) + CardTextPadTop + titleHeight + 3 + subtitleHeight + CardTextPadBottom;
                height = Math.Max(height, cardHeight);
            }

            y += height + Gap;
        }

        _rowTops[rows] = y;
        _height = rows == 0 ? 0 : Math.Max(0, y - Gap + EdgePad);
    }

    private (FormattedText Title, FormattedText Subtitle) GetCardText(Card card, int index)
    {
        var title = _titles[index];
        var subtitle = _subtitles[index];
        if (title is not null && subtitle is not null)
            return (title, subtitle);

        var textWidth = card.Round ? Math.Max(20, _cardWidth - 8) : Math.Max(20, _cardWidth - CardTextPadX * 2);
        title = new FormattedText(card.Title, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TitleFace, TitleSize, TitleBrush)
        {
            MaxTextWidth = textWidth,
            MaxLineCount = card.Round ? 1 : 2,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = card.Round ? TextAlignment.Center : TextAlignment.Left,
        };
        subtitle = new FormattedText(card.Subtitle, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, SubtitleFace, SubtitleSize, SubtitleBrush)
        {
            MaxTextWidth = textWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = card.Round ? TextAlignment.Center : TextAlignment.Left,
        };
        _titles[index] = title;
        _subtitles[index] = subtitle;
        return (title, subtitle);
    }

    private int RowAt(double y)
    {
        if (_rowTops.Length < 2 || y < _rowTops[0] || y >= _rowTops[^1])
            return -1;
        var index = Array.BinarySearch(_rowTops, 0, _rowTops.Length - 1, y);
        return index >= 0 ? index : ~index - 1;
    }

    private Rect CardRect(int index)
    {
        var row = index / _columns;
        return new Rect(EdgePad + index % _columns * (_cardWidth + Gap), _rowTops[row], _cardWidth, _rowTops[row + 1] - _rowTops[row] - Gap);
    }

    private int HitTest(Point point)
    {
        if (Cards is not { } cards || point.X < EdgePad)
            return -1;
        var row = RowAt(point.Y);
        var column = (int)((point.X - EdgePad) / (_cardWidth + Gap));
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
        var hovered = index == _hover;
        var imageHeight = ImageHeight(card);

        if (card.Round)
        {
            if (hovered)
                context.DrawRectangle(AvatarHoverBackdrop, CardHoverBorderPen, rect, 12, 12);

            var imageRect = new Rect(rect.X + (rect.Width - imageHeight) / 2, rect.Y + 8, imageHeight, imageHeight);
            using (context.PushClip(new RoundedRect(imageRect, imageRect.Width / 2)))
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
                    var iconSide = Math.Min(36, imageRect.Width * 0.42);
                    MediaGrid.DrawIcon(context, Views.Icons.People, PlaceholderIconBrush,
                        new Rect(imageRect.Center.X - iconSide / 2, imageRect.Center.Y - iconSide / 2, iconSide, iconSide));
                }

                if (hovered)
                    context.FillRectangle(HoverBrush, imageRect);
            }

            context.DrawEllipse(null, hovered ? AvatarHoverRingPen : AvatarRingPen, imageRect.Center, imageRect.Width / 2, imageRect.Height / 2);

            var (title, subtitle) = GetCardText(card, index);
            context.DrawText(title, new Point(rect.X + 4, imageRect.Bottom + 8));
            context.DrawText(subtitle, new Point(rect.X + 4, imageRect.Bottom + 10 + title.Height));
        }
        else
        {
            context.DrawRectangle(hovered ? CardSurfaceHoverBrush : CardSurfaceBrush, hovered ? CardHoverBorderPen : CardBorderPen, rect, 10, 10);

            var imageRect = new Rect(rect.X + 1, rect.Y + 1, Math.Max(1, rect.Width - 2), Math.Max(1, imageHeight - 1));
            using (context.PushClip(new RoundedRect(imageRect, 9, 9, 0, 0)))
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
                    var iconSide = Math.Min(42, imageRect.Height * 0.36);
                    MediaGrid.DrawIcon(context, Views.Icons.Folder, PlaceholderIconBrush,
                        new Rect(imageRect.Center.X - iconSide / 2, imageRect.Center.Y - iconSide / 2, iconSide, iconSide));
                }

                if (hovered)
                    context.FillRectangle(HoverBrush, imageRect);
            }

            var (title, subtitle) = GetCardText(card, index);
            context.DrawText(title, new Point(rect.X + CardTextPadX, imageRect.Bottom + CardTextPadTop));
            context.DrawText(subtitle, new Point(rect.X + CardTextPadX, imageRect.Bottom + CardTextPadTop + title.Height + 3));
        }

        if (index == _cursor && IsFocused)
            context.DrawRectangle(null, IsLightTheme ? LightCursorPen : CursorPen, rect.Inflate(3), 12, 12);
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
