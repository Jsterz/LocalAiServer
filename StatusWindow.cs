using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>
/// Pop-out of the Status tab: a second <see cref="StatusView"/>
/// (same live data as the docked panel) with the server log underneath.
/// Opened from the Status panel's Pop out button; closing hides it (Esc too),
/// and only <see cref="ForceClose"/> really closes it on app exit. The
/// Always-on-top checkbox starts unticked so the pop-out does not cover apps
/// an agent task is operating; tick it to pin the window above the others
/// (the choice is kept while the window is hidden/reopened in the session).
/// </summary>
public sealed class StatusWindow : Window
{
    private const int MaxLogLength = 200_000;
    private const double MinLogHeight = 200;

    private readonly StatusView _statusView;
    private readonly TextBox _logBox;
    private readonly RowDefinition _statusRow;
    private int _logChars;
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

        _logBox = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD9, 0xD9, 0xD9)),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        _logBox.SetResourceReference(Control.ForegroundProperty, "LogTextBrush");

        var root = new Grid { Margin = new Thickness(14) };
        _statusRow = new RowDefinition { Height = GridLength.Auto };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(_statusRow);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = MinLogHeight });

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

        // Live status cards.
        Grid.SetRow(_statusView, 1);
        root.Children.Add(_statusView);

        // Server log header (label + copy/export).
        var logHeader = new Grid { Margin = new Thickness(0, 12, 0, 6) };
        var logLabel = new TextBlock
        {
            Text = "SERVER LOG",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ResBrush("MutedBrush", "#D2D2D2")
        };
        if (ResStyle("SectionLabel") is { } logStyle) logLabel.Style = logStyle;
        logLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        logHeader.Children.Add(logLabel);

        var logButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var copyButton = new Button { Content = "Copy", Padding = new Thickness(8, 3, 8, 3), FontSize = 11, Margin = new Thickness(0, 0, 6, 0) };
        if (ResStyle("GhostButton") is { } ghostStyle) copyButton.Style = ghostStyle;
        copyButton.Click += (_, _) =>
        {
            try { Clipboard.SetText(_logBox.Text); } catch { /* clipboard busy: ignore */ }
        };
        logButtons.Children.Add(copyButton);

        var exportButton = new Button { Content = "Export", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
        if (ResStyle("GhostButton") is { } ghostStyle2) exportButton.Style = ghostStyle2;
        exportButton.Click += (_, _) => ExportLog();
        logButtons.Children.Add(exportButton);
        logHeader.Children.Add(logButtons);
        Grid.SetRow(logHeader, 2);
        root.Children.Add(logHeader);

        var logBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0C)),
            BorderBrush = ResBrush("BorderBrush", "#2B2B2B"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Child = _logBox
        };
        logBorder.SetResourceReference(Border.BackgroundProperty, "LogBackgroundBrush");
        logBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Grid.SetRow(logBorder, 3);
        root.Children.Add(logBorder);

        Content = root;

        // Row 1 is Auto so short windows size to content; cap it so the log keeps MinLogHeight.
        root.SizeChanged += (_, _) => UpdateStatusRowCap(root, header, logHeader);
        root.LayoutUpdated += OnFirstLayout;
        UpdateStatusRowCap(root, header, logHeader);

        void OnFirstLayout(object? sender, EventArgs e)
        {
            root.LayoutUpdated -= OnFirstLayout;
            UpdateStatusRowCap(root, header, logHeader);
        }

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

    /// <summary>Seeds the log box with the main window's current server log.</summary>
    public void SetLogText(string text)
    {
        _logBox.Text = text ?? "";
        _logChars = _logBox.Text.Length;
        _logBox.ScrollToEnd();
    }

    /// <summary>Appends one flushed log batch (called by the main window while visible).</summary>
    public void AppendLogBatch(string text)
    {
        if (!IsVisible || string.IsNullOrEmpty(text)) return;

        _logBox.AppendText(text);
        _logChars += text.Length;
        if (_logChars > MaxLogLength)
        {
            var current = _logBox.Text;
            var start = Math.Max(0, current.Length - 100_000);
            if (start < current.Length && char.IsLowSurrogate(current[start])) start++;
            _logBox.Text = current[start..];
            _logChars = _logBox.Text.Length;
        }
        _logBox.ScrollToEnd();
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

    /// <summary>
    /// Caps the Auto status row so the log row always keeps at least <see cref="MinLogHeight"/>.
    /// Short windows stay at content height and scroll inside StatusView.
    /// </summary>
    private void UpdateStatusRowCap(Grid root, FrameworkElement header, FrameworkElement logHeader)
    {
        if (root.ActualHeight <= 0) return;

        // Auto rows include their elements' margins, so count those as fixed chrome too.
        var chrome = header.ActualHeight + header.Margin.Top + header.Margin.Bottom
            + logHeader.ActualHeight + logHeader.Margin.Top + logHeader.Margin.Bottom;
        var newValue = Math.Max(0, root.ActualHeight - chrome - MinLogHeight);
        if (Math.Abs(newValue - _statusRow.MaxHeight) > 0.5) _statusRow.MaxHeight = newValue;
    }

    private void ExportLog()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export server log",
            Filter = "Log files|*.log|Text files|*.txt|All files|*.*",
            FileName = AppInfo.SystemLogExportFileName,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            File.WriteAllText(dialog.FileName, _logBox.Text);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static Brush ResBrush(string key, string fallbackHex) =>
        Application.Current?.TryFindResource(key) as Brush
        ?? (Brush)new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallbackHex));

    private static Style? ResStyle(string key) =>
        Application.Current?.TryFindResource(key) as Style;
}
