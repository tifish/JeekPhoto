using Avalonia.Input;

namespace JeekPhoto.Client.Controls;

/// <summary>
/// Normalizes left-hand keyboard equivalents to their canonical navigation/action keys
/// without disturbing modifier chords (e.g. Ctrl+A, Alt+A) or existing right-hand keys.
/// </summary>
internal static class LeftHandKeys
{
    /// <summary>
    /// Maps grid movement keys (WASD → arrows, Q/E → PageUp/PageDown, Shift+Q/E → Home/End).
    /// Returns <see cref="Key.None"/> for non-navigation keys or chords with other modifiers.
    /// </summary>
    public static Key MapGridNavigation(Key key, KeyModifiers modifiers)
    {
        if (modifiers == KeyModifiers.None)
        {
            return key switch
            {
                Key.Left or Key.A => Key.Left,
                Key.Right or Key.D => Key.Right,
                Key.Up or Key.W => Key.Up,
                Key.Down or Key.S => Key.Down,
                Key.PageUp or Key.Q => Key.PageUp,
                Key.PageDown or Key.E => Key.PageDown,
                Key.Home => Key.Home,
                Key.End => Key.End,
                _ => Key.None,
            };
        }

        if (modifiers == KeyModifiers.Shift)
        {
            return key switch
            {
                Key.Q => Key.Home,
                Key.E => Key.End,
                _ => Key.None,
            };
        }

        return Key.None;
    }

    /// <summary>Maps WASD and F inside an open context menu to arrow keys and Enter.</summary>
    public static Key MapMenuNavigation(Key key, KeyModifiers modifiers) =>
        modifiers == KeyModifiers.None
            ? key switch
            {
                Key.W => Key.Up,
                Key.S => Key.Down,
                Key.A => Key.Left,
                Key.D => Key.Right,
                Key.F => Key.Enter,
                _ => Key.None,
            }
            : Key.None;

    public static bool IsGridOpen(Key key, KeyModifiers modifiers, bool spaceOpens = false) =>
        key == Key.Enter
        || (modifiers == KeyModifiers.None && (key == Key.F || (spaceOpens && key == Key.Space)));

    public static bool IsContextMenu(Key key, KeyModifiers modifiers) =>
        key == Key.Apps
        || (key == Key.F10 && modifiers == KeyModifiers.Shift)
        || (key == Key.C && modifiers == KeyModifiers.None);
}
