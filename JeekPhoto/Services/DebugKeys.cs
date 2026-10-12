using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace JeekPhoto.Services;

/// <summary>
/// Key presses for the Debug MCP send_keys tool, raised inside the app: KeyDown and KeyUp go
/// through the same tunnel, bubble and focus navigation as real keys, starting at the focused
/// element, but never leave the process, so a test cannot type into another application when
/// this window is not in front.
/// </summary>
internal static class DebugKeys
{
    /// <summary>Presses "Right Right Enter Ctrl+2 Shift+F10" one after another; returns what took them.</summary>
    public static async Task<List<string>> PressAsync(TopLevel top, string sequence)
    {
        var log = new List<string>();
        foreach (var chord in sequence.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var (key, modifiers) = Parse(chord);
            var target = top.FocusManager?.GetFocusedElement() as Interactive ?? top;
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers, Source = target });
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = key, KeyModifiers = modifiers, Source = target });
            var focused = top.FocusManager?.GetFocusedElement();
            log.Add($"{chord} -> {target.GetType().Name}{Named(target)}; focus now {focused?.GetType().Name}{Named(focused)}");
            // Let bindings, layout and posted work run between keys, as with a person typing.
            await Task.Delay(120);
        }

        return log;
    }

    private static string Named(object? element) => element is Control { Name.Length: > 0 } control ? $" #{control.Name}" : "";

    private static (Key Key, KeyModifiers Modifiers) Parse(string chord)
    {
        var modifiers = KeyModifiers.None;
        var parts = chord.Split('+');
        foreach (var part in parts[..^1])
        {
            modifiers |= part.ToLowerInvariant() switch
            {
                "ctrl" or "control" => KeyModifiers.Control,
                "shift" => KeyModifiers.Shift,
                "alt" => KeyModifiers.Alt,
                _ => throw new ArgumentException($"Unknown modifier '{part}' in '{chord}'."),
            };
        }

        var name = parts[^1];
        var key = name switch
        {
            "?" => Key.OemQuestion,
            "/" => Key.Oem2,
            "=" => Key.OemPlus,
            "-" => Key.OemMinus,
            "," => Key.OemComma,
            "Esc" => Key.Escape,
            "Backspace" => Key.Back,
            "Menu" => Key.Apps,
            _ when name.Length == 1 && char.IsDigit(name[0]) => Key.D0 + (name[0] - '0'),
            _ when Enum.TryParse<Key>(name, ignoreCase: true, out var parsed) => parsed,
            _ => throw new ArgumentException($"Unknown key '{name}' in '{chord}'."),
        };
        return (key, modifiers);
    }
}
