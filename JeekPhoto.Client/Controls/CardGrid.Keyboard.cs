using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace JeekPhoto.Client.Controls;

/// <summary>
/// The keyboard cursor of the cards: arrows, Home/End, PageUp/PageDown move it, Enter opens, the
/// menu key or Shift+F10 shows the card's menu. Past the first or last row the focus moves on
/// (<see cref="CursorExit"/>), e.g. from the albums down into the photos of the folder.
/// </summary>
public sealed partial class CardGrid
{
    private static readonly IPen CursorPen = new Pen(Brushes.White, 2);

    private int _cursor = -1;

    /// <summary>The cursor tried to leave: -1 above the first row, +1 below the last.</summary>
    public event Action<int>? CursorExit;

    /// <summary>Takes the focus, with the cursor on the last row when entering from below.</summary>
    public void FocusFrom(int direction)
    {
        if (direction < 0 && Cards is { Count: > 0 } cards)
            _cursor = Math.Min(cards.Count - 1, (cards.Count - 1) / _columns * _columns);
        else if (direction > 0)
            _cursor = 0;
        Focus(NavigationMethod.Directional);
        ScrollToCursor();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (_cursor < 0 && Cards is { Count: > 0 })
            _cursor = 0;
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Cards is not { Count: > 0 } cards)
            return;
        if (_cursor < 0)
            _cursor = 0;
        var visibleRows = Math.Max(1, (int)((_viewport.Height > 0 ? _viewport.Height : Bounds.Height) / RowHeight) - 1);
        var next = e.Key switch
        {
            Key.Left => _cursor - 1,
            Key.Right => _cursor + 1,
            Key.Up => _cursor - _columns,
            Key.Down => _cursor + _columns,
            Key.PageUp => Math.Max(_cursor % _columns, _cursor - visibleRows * _columns),
            Key.PageDown => Math.Min(cards.Count - 1, _cursor + visibleRows * _columns),
            Key.Home => 0,
            Key.End => cards.Count - 1,
            _ => _cursor,
        };
        switch (e.Key)
        {
            case Key.Left or Key.Right or Key.PageUp or Key.PageDown or Key.Home or Key.End:
                _cursor = Math.Clamp(next, 0, cards.Count - 1);
                break;
            case Key.Up when next < 0:
                CursorExit?.Invoke(-1);
                break;
            case Key.Down when next >= cards.Count:
                // A shorter last row: down from above it goes to its last card first.
                if (_cursor / _columns < (cards.Count - 1) / _columns)
                    _cursor = cards.Count - 1;
                else
                    CursorExit?.Invoke(1);
                break;
            case Key.Up or Key.Down:
                _cursor = next;
                break;
            case Key.Enter:
                CardInvoked?.Invoke(this, new CardEventArgs(cards[_cursor], CardRect(_cursor).Center) { FromKeyboard = true });
                break;
            case Key.Apps:
            case Key.F10 when e.KeyModifiers == KeyModifiers.Shift:
                CardContextRequested?.Invoke(this, new CardEventArgs(cards[_cursor], CardRect(_cursor).Center) { FromKeyboard = true });
                break;
            default:
                return;
        }

        e.Handled = true;
        ScrollToCursor();
        InvalidateVisual();
    }

    /// <summary>Height of a row of cards, for paging.</summary>
    private double RowHeight => _rowTops.Length > 1 ? Math.Max(1, _rowTops[1] - _rowTops[0]) : Math.Max(1, _cardWidth);

    private void ScrollToCursor()
    {
        if (Cards is { } cards && _cursor >= 0 && _cursor < cards.Count && _rowTops.Length > 1)
            this.BringIntoView(CardRect(_cursor).Inflate(8));
    }
}
