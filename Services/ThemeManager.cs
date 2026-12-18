using System;
using System.Windows;
using System.Windows.Media;

namespace LocalAiServer.Services;

/// <summary>
/// Applies a <see cref="ThemePalette"/> to the application's brush resources. XAML and
/// code use DynamicResource for theme colours, so replacing the brushes updates every
/// open window live without restarting the app.
/// </summary>
public static class ThemeManager
{
    private static bool _applied;

    public static string CurrentThemeName { get; private set; } = ThemeCatalog.DefaultName;

    public static bool IsDark { get; private set; } = true;

    /// <summary>Raised after the active palette changes (not on repeated applies of the same theme).</summary>
    public static event Action? ThemeChanged;

    public static void Apply(string? themeName)
    {
        var palette = ThemeCatalog.Get(themeName);
        var changed = !_applied || !string.Equals(CurrentThemeName, palette.Name, StringComparison.OrdinalIgnoreCase);

        CurrentThemeName = palette.Name;
        IsDark = palette.IsDark;

        var app = Application.Current;
        if (app is not null)
        {
            foreach (var pair in palette.Brushes)
            {
                app.Resources[pair.Key] = CreateBrush(pair.Value);
            }

            WindowTheme.ApplyToAllWindows();
        }

        _applied = true;
        if (changed)
        {
            ThemeChanged?.Invoke();
        }
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
