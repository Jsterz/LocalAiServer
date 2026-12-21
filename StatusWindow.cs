using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>
/// Pop-out of the Status tab: a second <see cref="StatusView"/>
/// (same live cards and server log as the docked panel) in its own window.
/// Opened from the Status panel's Pop out button; closing hides it (Esc too),
/// and only <see cref="ForceClose"/> really closes it on app exit. The
/// Always-on-top checkbox starts unticked so the pop-out does not cover apps
/// an agent task is operating; tick it to pin the window above the others
/// (the choice is kept while the window is hidden/reopened in the session).
/// </summary>
public sealed class StatusWindow : Window
{
    private readonly StatusView _statusView;
    private bool _forceClose;
    private bool _forceClosed;

    public StatusWindow(StatusView statusView)
    {
        _statusView = statusView;

        Title = "Local AI Server - Status";
        Width = 1020;
        Height = 780;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Topmost = false;
        Background = ResBrush("BgBrush", "#0A0A0A");
        Foreground = ResBrush("TextBrush", "#FFFFFF");
        SetResourceReference(BackgroundProperty, "BgBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        FontFamily = new FontFamily("Segoe UI");
        try { Icon = new BitmapImage(new Uri("pack://application:,,,/app.ico")); }
        catch { /* default icon is fine */ }

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header: title, always-on-top toggle, close.
        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock
        {
            Text = "Status",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (ResStyle("SectionLabel") is { } sectionStyle) title.Style = sectionStyle;
        header.Children.Add(title);

        var headerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var topmostCheck = new CheckBox
        {
            Content = "Always on top",
            IsChecked = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            ToolTip = "Keep this window above all others. Untick it while an agent task operates other apps."
        };
        topmostCheck.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        topmostCheck.Checked += (_, _) => Topmost = true;
        topmostCheck.Unchecked += (_, _) => Topmost = false;
        headerButtons.Children.Add(topmostCheck);

        var closeButton = new Button
        {
            Content = "Close  (Esc)",
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 4, 10, 4)
        };
        if (ResStyle("BaseButton") is { } baseStyle) closeButton.Style = baseStyle;
        closeButton.Click += (_, _) => HideStatus();
        headerButtons.Children.Add(closeButton);
        header.Children.Add(headerButtons);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Live status cards + server log (the shared StatusView owns both).
        Grid.SetRow(_statusView, 1);
        root.Children.Add(_statusView);

        Content = root;

        SourceInitialized += (_, _) => WindowTheme.ApplyTitleBar(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideStatus();
            }
        };
        Closing += (_, e) =>
        {
            if (_forceClose) return;
            e.Cancel = true;
            HideStatus();
        };
    }

    /// <summary>Shows (or reactivates) the pop-out and starts its live refresh.</summary>
    public void ShowStatus()
    {
        if (!IsVisible) Show();
        _statusView.SetActive(true);
        Activate();
    }

    /// <summary>Hides the pop-out and stops its refresh timer.</summary>
    public void HideStatus()
    {
        _statusView.SetActive(false);
        if (IsVisible) Hide();
    }

    /// <summary>Really closes the window (app exit), bypassing hide-on-close. Safe to call more than once.</summary>
    public void ForceClose()
    {
        if (_forceClosed) return;
        _forceClosed = true;
        _forceClose = true;
        _statusView.SetActive(false);
        Close();
    }

    private static Brush ResBrush(string key, string fallbackHex) =>
        Application.Current?.TryFindResource(key) as Brush
        ?? (Brush)new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallbackHex));

    private static Style? ResStyle(string key) =>
        Application.Current?.TryFindResource(key) as Style;
}
