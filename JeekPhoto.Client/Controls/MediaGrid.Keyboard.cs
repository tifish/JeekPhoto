using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using JeekPhoto.Client.Models;

namespace JeekPhoto.Client.Controls;

/// <summary>
/// The keyboard cursor of the grid: arrows/WASD, Home/End (Shift+Q/E) and PageUp/PageDown (Q/E)
/// move it across rows and day sections; Enter/F opens, Space selects (like Ctrl+click), the menu
/// key, Shift+F10 or C shows the context menu. Moving past the first or last row hands the focus on
/// (<see cref="CursorExit"/>).
/// </summary>
public sealed partial class MediaGrid
{
    private static readonly IPen CursorOuterPen = new Pen(Brushes.White, 3);
    private static readonly IPen CursorInnerPen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)), 1);

    private (int Section, int Index)? _cursor;

    /// <summary>The cell the keyboard cursor is on.</summary>
    public (int Section, int Index)? CursorCell => _cursor;

    /// <summary>Returns the first visible cell when sections are loaded, or null.</summary>
    internal (int Section, int Index)? FirstVisibleCellOrDefault() =>
        Sections is { Count: > 0 } sections ? FirstVisibleCell(sections) : null;

    /// <summary>The cursor tried to leave the grid: -1 above the first row, +1 below the last.</summary>
    public event Action<int>? CursorExit;

    /// <summary>Puts the cursor on a cell and scrolls it into view.</summary>
    public void MoveCursorTo(int section, int index)
    {
        if (Sections is not { } sections || section < 0 || section >= sections.Count || index < 0 || index >= sections[section].Count)
            return;
        _cursor = (section, index);
        ScrollToCursor();
        InvalidateVisual();
    }

    /// <summary>Takes the focus, with the cursor on the last row (entering from below) or where it was.</summary>
    public void FocusFrom(int direction)
    {
        if (Sections is { } sections)
            _cursor = direction < 0 ? LastCell(sections) : direction > 0 ? FirstCell(sections) : _cursor;
        Focus(NavigationMethod.Directional);
        ScrollToCursor();
    }

    private void ClampCursor()
    {
        if (_cursor is not { } cursor || Sections is not { } sections)
            return;
        if (cursor.Section >= sections.Count || sections[cursor.Section].Count == 0)
            _cursor = null;
        else if (cursor.Index >= sections[cursor.Section].Count)
            _cursor = (cursor.Section, sections[cursor.Section].Count - 1);
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        // Without a cursor yet, it starts on the first cell in view.
        if (_cursor is null && Sections is { } sections)
            _cursor = FirstVisibleCell(sections);
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    private (int Section, int Index)? FirstVisibleCell(IReadOnlyList<MediaSection> sections)
    {
        var top = _viewport.Height > 0 ? _viewport.Top : 0;
        for (var s = Math.Max(0, SectionAt(top)); s < sections.Count; s++)
        {
            if (sections[s].Count == 0)
                continue;
            var start = _tops[s] + (sections[s].Header is null ? 0 : HeaderHeight);
            var row = Math.Max(0, (int)Math.Ceiling((top - start) / Pitch));
            var index = row * _columns;
            return index < sections[s].Count ? (s, index) : (s, sections[s].Count - 1);
        }

        return FirstCell(sections);
    }

    private static (int Section, int Index)? FirstCell(IReadOnlyList<MediaSection> sections)
    {
        for (var s = 0; s < sections.Count; s++)
        {
            if (sections[s].Count > 0)
                return (s, 0);
        }

        return null;
    }

    private static (int Section, int Index)? LastCell(IReadOnlyList<MediaSection> sections)
    {
        for (var s = sections.Count - 1; s >= 0; s--)
        {
            if (sections[s].Count > 0)
                return (s, sections[s].Count - 1);
        }

        return null;
    }

    /// <summary>The cell one step left (-1) or right (+1), across sections; null at either end.</summary>
    private static (int Section, int Index)? Step((int Section, int Index) cell, int delta, IReadOnlyList<MediaSection> sections)
    {
        var (section, index) = (cell.Section, cell.Index + delta);
        while (index < 0 || index >= sections[section].Count)
        {
            section += delta;
            if (section < 0 || section >= sections.Count)
                return null;
            index = delta > 0 ? 0 : sections[section].Count - 1;
        }

        return (section, index);
    }

    /// <summary>The cell in the same column one row up (-1) or down (+1), into the next section when needed.</summary>
    private (int Section, int Index)? Row((int Section, int Index) cell, int delta, IReadOnlyList<MediaSection> sections)
    {
        var column = cell.Index % _columns;
        var row = cell.Index / _columns + delta;
        var section = cell.Section;
        var rows = (sections[section].Count + _columns - 1) / _columns;
        if (row >= 0 && row < rows)
            return (section, Math.Min(row * _columns + column, sections[section].Count - 1));
        // On to the nearest non-empty section that way: its first row going down, its last going up.
        do
        {
            section += delta;
            if (section < 0 || section >= sections.Count)
                return null;
        }
        while (sections[section].Count == 0);

        var count = sections[section].Count;
        var targetRow = delta > 0 ? 0 : (count - 1) / _columns;
        return (section, Math.Min(targetRow * _columns + column, count - 1));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Sections is not { Count: > 0 } sections || (_cursor ??= FirstVisibleCell(sections)) is not { } cursor)
            return;
        var pageRows = Math.Max(1, (int)((_viewport.Height > 0 ? _viewport.Height : Bounds.Height) / Pitch) - 1);
        var nav = LeftHandKeys.MapGridNavigation(e.Key, e.KeyModifiers);
        if (nav != Key.None)
        {
            (int Section, int Index)? next = nav switch
            {
                Key.Left => Step(cursor, -1, sections),
                Key.Right => Step(cursor, 1, sections),
                Key.Up => Row(cursor, -1, sections),
                Key.Down => Row(cursor, 1, sections),
                Key.PageUp => Repeat(cursor, -1, pageRows, sections),
                Key.PageDown => Repeat(cursor, 1, pageRows, sections),
                Key.Home => FirstCell(sections),
                Key.End => LastCell(sections),
                _ => cursor,
            };
            if (next is { } moved)
            {
                _cursor = moved;
                ScrollToCursor();
                InvalidateVisual();
            }
            else if (nav is Key.Up or Key.Down)
            {
                CursorExit?.Invoke(nav == Key.Up ? -1 : 1);
            }

            e.Handled = true;
            return;
        }

        if (LeftHandKeys.IsGridOpen(e.Key, e.KeyModifiers))
        {
            Raise(ItemInvoked, cursor, e.Key == Key.Enter ? e.KeyModifiers : KeyModifiers.None);
            e.Handled = true;
        }
        else if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            // Like Ctrl+click: selects where the page can, opens otherwise.
            Raise(ItemInvoked, cursor, KeyModifiers.Control);
            e.Handled = true;
        }
        else if (LeftHandKeys.IsContextMenu(e.Key, e.KeyModifiers))
        {
            Raise(ItemContextRequested, cursor, KeyModifiers.None);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _dragging)
        {
            CancelDrag();
            e.Handled = true;
        }
    }

    private (int Section, int Index)? Repeat((int Section, int Index) cell, int delta, int rows, IReadOnlyList<MediaSection> sections)
    {
        var current = cell;
        for (var i = 0; i < rows && Row(current, delta, sections) is { } next; i++)
            current = next;
        return current;
    }

    private void Raise(EventHandler<MediaGridEventArgs>? handler, (int Section, int Index) cell, KeyModifiers modifiers)
    {
        var section = Sections![cell.Section];
        var rect = CellRect(cell.Section, cell.Index);
        handler?.Invoke(this, new MediaGridEventArgs(section, cell.Index, section.ItemAt(cell.Index), modifiers, rect.Center) { FromKeyboard = true });
    }

    /// <summary>Keeps the cursor's cell in view, with its day header when it is in the first row.</summary>
    private void ScrollToCursor()
    {
        if (_cursor is not { } cursor || Sections is not { } sections || cursor.Section >= sections.Count)
            return;
        var rect = CellRect(cursor.Section, cursor.Index);
        if (cursor.Index < _columns && sections[cursor.Section].Header is not null)
            rect = rect.WithY(rect.Y - HeaderHeight).WithHeight(rect.Height + HeaderHeight);
        this.BringIntoView(rect.Inflate(new Thickness(0, Gap * 2)));
    }

    private void DrawCursor(DrawingContext context, IReadOnlyList<MediaSection> sections)
    {
        if (!IsFocused || _cursor is not { } cursor || cursor.Section >= sections.Count || cursor.Index >= sections[cursor.Section].Count)
            return;
        var rect = CellRect(cursor.Section, cursor.Index).Deflate(1.5);
        var radius = CellRadius;
        context.DrawRectangle(null, CursorOuterPen, rect, radius, radius);
        context.DrawRectangle(null, CursorInnerPen, rect.Deflate(2), Math.Max(2, radius - 1), Math.Max(2, radius - 1));
    }
}
