using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>
/// Pop-out of the Status tab. It hosts the SAME <see cref="StatusView"/> instance that
/// the docked menu tab uses, moving it between the main window panel and this window,
/// so the docked Status page and the pop-out are always exactly identical (one layout,
/// one live refresh, one server log, one set of cards).
/// </summary>
public sealed class StatusWindow : Window
{
    private readonly Grid _viewHost = new();
    private StatusView? _statusView;
    private bool _forceClose;
    private bool _forceClosed;

    /// <summary>Raised after the shared StatusView is removed from this window so the main window can dock it again.</summary>
    public event Action? ViewReleased;

    public StatusWindow()
    {
        Title = "Local AI Server - Status";
        Width = 1020;
        Height = 780;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        WindowSettings.ApplyAlwaysOnTop(this);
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

        // Header: title and close.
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

        Grid.SetRow(_viewHost, 1);
        root.Children.Add(_viewHost);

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

    public StatusWindow(StatusView statusView) : this()
    {
        ShowStatus(statusView);
    }

    /// <summary>
    /// Shows (or reactivates) the pop-out with the shared StatusView. The caller detaches
    /// the view from the docked StatusPanel first (Border.Child cannot have two parents).
    /// </summary>
    public void ShowStatus(StatusView view)
    {
        if (!ReferenceEquals(_statusView, view))
        {
            // Safety: detach from any previous parent before hosting in this window.
            switch (view.Parent)
            {
                case Decorator decorator when ReferenceEquals(decorator.Child, view):
                    decorator.Child = null;
                    break;
                case Panel panel when panel.Children.Contains(view):
                    panel.Children.Remove(view);
                    break;
            }

            if (_statusView is not null) _viewHost.Children.Remove(_statusView);
            _statusView = view;
            view.ShowHeader = false;
            _viewHost.Children.Add(view);
        }

        if (!IsVisible) Show();
        _statusView.SetActive(true);
        Activate();
    }

    /// <summary>Stops the refresh, hides the pop-out and releases the StatusView back to the main window.</summary>
    public void HideStatus()
    {
        _statusView?.SetActive(false);
        if (IsVisible) Hide();
        ReleaseView();
    }

    private void ReleaseView()
    {
        if (_statusView is null) return;
        var view = _statusView;
        _statusView = null;
        _viewHost.Children.Remove(view);
        view.ShowHeader = true;
        ViewReleased?.Invoke();
    }

    /// <summary>Really closes the window (app exit), bypassing hide-on-close. Safe to call more than once.</summary>
    public void ForceClose()
    {
        if (_forceClosed) return;
        _forceClosed = true;
        _forceClose = true;
        _statusView?.SetActive(false);
        ReleaseView();
        Close();
    }

    private static Brush ResBrush(string key, string fallbackHex) =>
        Application.Current?.TryFindResource(key) as Brush
        ?? (Brush)new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallbackHex));

    private static Style? ResStyle(string key) =>
        Application.Current?.TryFindResource(key) as Style;
}
