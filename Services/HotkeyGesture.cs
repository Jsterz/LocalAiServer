using System;
using System.Windows.Input;

namespace LocalAiServer.Services;

/// <summary>
/// Converts between the stored hotkey string (e.g. "Ctrl+Shift+OemTilde") and WPF
/// <see cref="ModifierKeys"/>/<see cref="Key"/> pairs. The stored form uses
/// <see cref="Key"/> enum names ("D1" for the 1 key, "OemTilde" for the backtick key);
/// the display form is prettier ("Ctrl+Shift+`"). A literal backtick is accepted
/// when parsing as an alias for "OemTilde". A usable global hotkey needs at least
/// Ctrl, Alt or Windows so it never swallows plain typing.
/// </summary>
public static class HotkeyGesture
{
    public const string DefaultGesture = "Ctrl+Shift+OemTilde";

    public static bool HasRequiredModifier(ModifierKeys modifiers) =>
        (modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0;

    /// <summary>Parses a stored gesture. Returns false for empty/invalid gestures (empty = disabled).</summary>
    public static bool TryParse(string? gesture, out ModifierKeys modifiers, out Key key)
    {
        modifiers = ModifierKeys.None;
        key = Key.None;

        if (string.IsNullOrWhiteSpace(gesture)) return false;

        var parts = gesture.Split('+');
        if (parts.Length < 2) return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            var part = parts[i].Trim();
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Control;
            }
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Shift;
            }
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Alt;
            }
            else if (part.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                     part.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Windows;
            }
            else
            {
                return false;
            }
        }

        var keyToken = parts[^1].Trim();
        if (keyToken == "`")
        {
            // Accept the displayed backtick as an alias for the stored OemTilde key.
            keyToken = nameof(Key.OemTilde);
        }
        else if (keyToken.Length == 1 && char.IsDigit(keyToken[0]))
        {
            keyToken = "D" + keyToken;
        }

        if (!Enum.TryParse<Key>(keyToken, ignoreCase: true, out key)) return false;
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System)
        {
            return false;
        }

        return HasRequiredModifier(modifiers);
    }

    /// <summary>Stored form, e.g. modifiers Ctrl+Shift + Key.OemTilde → "Ctrl+Shift+OemTilde".</summary>
    public static string Format(ModifierKeys modifiers, Key key) => FormatCore(modifiers, key, display: false);

    /// <summary>UI form, e.g. "Ctrl+Shift+`", digit keys shown without the enum's "D" prefix.</summary>
    public static string FormatDisplay(ModifierKeys modifiers, Key key) => FormatCore(modifiers, key, display: true);

    /// <summary>UI form of a stored gesture; empty/invalid gestures display as "None".</summary>
    public static string DisplayFor(string? gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return "None (disabled)";
        return TryParse(gesture, out var modifiers, out var key)
            ? FormatDisplay(modifiers, key)
            : gesture.Trim();
    }

    private static string FormatCore(ModifierKeys modifiers, Key key, bool display)
    {
        var parts = "";
        if ((modifiers & ModifierKeys.Control) != 0) parts += "Ctrl+";
        if ((modifiers & ModifierKeys.Alt) != 0) parts += "Alt+";
        if ((modifiers & ModifierKeys.Shift) != 0) parts += "Shift+";
        if ((modifiers & ModifierKeys.Windows) != 0) parts += "Win+";

        // Key.OemTilde has a duplicate Oem3 enum name; pin the canonical
        // stored token to "OemTilde" instead of relying on Enum.ToString().
        var keyName = key == Key.OemTilde ? nameof(Key.OemTilde) : key.ToString();
        if (display)
        {
            if (key == Key.OemTilde)
            {
                keyName = "`";
            }
            else if (keyName.Length == 2 && keyName[0] == 'D' && char.IsDigit(keyName[1]))
            {
                keyName = keyName[1].ToString();
            }
        }

        return parts + keyName;
    }
}
