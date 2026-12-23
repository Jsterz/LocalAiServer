using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using LocalAiServer.Models;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>
/// The menu Status panel: live app/engine (or remote API) usage and LAN network-chat
/// sessions, laid out as four cards (App Status, Engine / Remote API, Network Chat,
/// PC Environment) with label/value pairs, pills and bars. Refreshes on a timer
/// only while visible (see <see cref="SetActive"/>). The fuller counters that do not
/// fit the cards are kept in the copy-diagnostics text.
/// </summary>
public partial class StatusView : UserControl
{
    private const int MaxLogLength = 128_000;
    private const int MaxLogTrimKeepChars = 64_000;
    private const double MinLogHeight = 200;

    private static readonly Process CurrentProcess = Process.GetCurrentProcess();

    private readonly Func<AppSettings> _settingsProvider;
    private readonly EngineServerManager _server;
    private readonly WebChatServer _webChat;
    private readonly ChatController _chat;
    private readonly Func<string> _modelNameForChat;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly Queue<double> _memorySamples = new();

    private string _appText = "";
    private string _engineText = "";
    private string _webTextFull = "";
    private string _envText = "Loading environment…";
    private string _specsText = "";
    private string _gpuText = "not queried yet";
    private bool _gpuParsed;
    private double _gpuUsedMiB;
    private double _gpuTotalMiB;
    private double _gpuUtilPercent;
    private long _workingSetBytes;
    private long _privateBytes;
    private ulong _ramFreeBytes;
    private ulong _ramTotalBytes;
    private long _storageFreeBytes;
    private long _storageTotalBytes;
    private string _storageRoot = "";
    private DateTime _gpuAt = DateTime.MinValue;
    private bool _gpuLoading;
    private bool _envLoading;
    private int _logChars;

    public StatusView(
        Func<AppSettings> settingsProvider,
        EngineServerManager server,
        WebChatServer webChat,
        ChatController chat,
        Func<string> modelNameForChat)
    {
        InitializeComponent();
        _settingsProvider = settingsProvider;
        _server = server;
        _webChat = webChat;
        _chat = chat;
        _modelNameForChat = modelNameForChat;
        _timer.Tick += (_, _) => Refresh();

        // The page fills the viewport when it fits (the server log stretches to the
        // bottom); when it does not fit, the page keeps its natural minimum height and
        // the outer ScrollViewer provides the vertical scrollbar.
        StatusPageScroll.SizeChanged += (_, _) => UpdateStatusPageHeight();
        StatusCardsPanel.SizeChanged += (_, _) => UpdateStatusPageHeight();
        Loaded += (_, _) => UpdateStatusPageHeight();
    }

    private bool _updatingStatusPageHeight;

    private void UpdateStatusPageHeight()
    {
        if (_updatingStatusPageHeight || StatusPageScroll.ActualHeight <= 0) return;

        var cardsHeight = StatusCardsPanel.DesiredSize.Height;
        if (cardsHeight <= 0) return;

        var rows = StatusRoot.RowDefinitions;
        var minTotal = rows[0].ActualHeight + cardsHeight + rows[2].ActualHeight + MinLogHeight;
        var viewport = Math.Max(0, StatusPageScroll.ActualHeight
                                   - StatusRoot.Margin.Top - StatusRoot.Margin.Bottom);
        var target = Math.Max(viewport, minTotal);
        if (Math.Abs(StatusRoot.Height - target) <= 0.5) return;

        _updatingStatusPageHeight = true;
        try
        {
            StatusRoot.Height = target;
        }
        finally
        {
            _updatingStatusPageHeight = false;
        }
    }

    /// <summary>Raised by the close button in the Status header (the main window hides this panel).</summary>
    public event Action? CloseRequested;

    /// <summary>Raised by the Pop out button in the Status header (the main window opens the Status pop-out window).</summary>
    public event Action? PopOutRequested;

    /// <summary>Raised by the docked log's Expand button (the main window opens the full-window log overlay).</summary>
    public event Action? ExpandRequested;

    /// <summary>
    /// Whether the "Status / Pop out / X" heading row shows. The docked panel shows it;
    /// the pop-out window hides it, since the window's own title bar and Close (Esc)
    /// header already provide that chrome.
    /// </summary>
    public bool ShowHeader
    {
        get => HeaderGrid.Visibility == Visibility.Visible;
        set
        {
            HeaderGrid.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            // Expand is only useful from the docked panel; the pop-out is already a window.
            ExpandLogBtn.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Starts/stops live refreshing. Called when the panel shows/hides.</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            Refresh();
            _ = RefreshEnvironmentAsync();
            _ = RefreshGpuAsync(force: true);
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void PopOut_Click(object sender, RoutedEventArgs e) => PopOutRequested?.Invoke();

    private void ExpandLog_Click(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();

    /// <summary>Full system log export text (diagnostics header + the canonical condensed server log).</summary>
    public string BuildSystemLogExportText() => BuildDiagnostics() + Environment.NewLine + LogBox.Text;

    /// <summary>Log buffer fullness 0-100% (rounded) for the SERVER LOG header label.</summary>
    internal static int ComputeLogFillPercent(int chars, int maxChars)
    {
        if (maxChars <= 0 || chars <= 0) return 0;
        if (chars >= maxChars) return 100;
        return (int)Math.Clamp(Math.Round(chars * 100.0 / maxChars), 0, 100);
    }

    /// <summary>Fullness at which the log label turns red (normally muted gray).</summary>
    internal const int LogFullWarningPercent = 80;

    internal static bool IsLogNearlyFull(int percent) => percent >= LogFullWarningPercent;

    private static readonly Brush LogFullBrush = CreateLogFullBrush();

    private static Brush CreateLogFullBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
        brush.Freeze();
        return brush;
    }

    private void UpdateLogUsage()
    {
        if (LogUsageText is null) return;
        var percent = ComputeLogFillPercent(_logChars, MaxLogLength);
        LogUsageText.Text = $"Log {percent}% full";
        LogUsageText.Foreground = IsLogNearlyFull(percent) ? LogFullBrush : ResBrush("MutedBrush", "#9E9E9E");
    }

    /// <summary>Seeds the log box with the main window's current server log.</summary>
    public void SetLogText(string text)
    {
        LogBox.Text = text ?? "";
        _logChars = LogBox.Text.Length;
        UpdateLogUsage();
        LogBox.ScrollToEnd();
    }

    /// <summary>Appends one flushed log batch (called by the main window for every batch).</summary>
    public void AppendLogBatch(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        LogBox.AppendText(text);
        _logChars += text.Length;
        if (_logChars > MaxLogLength)
        {
            var current = LogBox.Text;
            var start = Math.Max(0, current.Length - MaxLogTrimKeepChars);
            if (start < current.Length && char.IsLowSurrogate(current[start])) start++;
            LogBox.Text = current[start..];
            _logChars = LogBox.Text.Length;
        }
        UpdateLogUsage();
        LogBox.ScrollToEnd();
    }

    // Wheel over any card control scrolls the page, so cards below the fold stay reachable.
    private void PageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer viewer) ResponsiveCardPanel.HandleMouseWheel(viewer, e);
    }

    private async Task RefreshEnvironmentAsync()
    {
        if (_envLoading) return;
        _envLoading = true;
        try
        {
            var rows = await Task.Run(() => EnvironmentProbe.DisplayRows());
            // The probe runs off-thread (Core Audio); we may be back before render.
            ShowEnvironmentRows(rows);
        }
        catch
        {
            ShowEnvironmentError("Environment detection failed.");
        }
        finally
        {
            _envLoading = false;
        }
    }

    private void ShowEnvironmentRows(IReadOnlyList<(string Label, string Value)> rows)
    {
        _envText = string.Join("\n", rows.Select(row => $"{row.Label}: {row.Value}"));
        EnvRowsPanel.Children.Clear();
        foreach (var (label, value) in rows)
        {
            AddInfoRow(EnvRowsPanel, label, value);
        }
    }

    private void ShowEnvironmentError(string message)
    {
        _envText = message;
        EnvRowsPanel.Children.Clear();
        EnvRowsPanel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 12,
            Foreground = ResBrush("DangerBrush", "#E5484D"),
            TextWrapping = TextWrapping.Wrap
        });
    }

    /// <summary>Shows the "reading specs" placeholder in the PC ENVIRONMENT section.</summary>
    public void SetPcSpecsLoading()
    {
        PcSpecsPanel.Children.Clear();
        PcSpecsPanel.Children.Add(new TextBlock
        {
            Text = "Loading PC specs…",
            FontSize = 12,
            Foreground = ResBrush("MutedBrush", "#D2D2D2")
        });
    }

    /// <summary>
    /// Shows the full THIS-PC spec rows (moved here from About) as the top of the
    /// PC Environment list. All rows are plain label/value (Storage here is just the
    /// drive's total capacity; the live used-space gauge is in App Status).
    /// </summary>
    public void ShowPcSpecs(IReadOnlyList<(string Label, string Value)> specs)
    {
        _specsText = string.Join("\n", specs.Select(s => $"{s.Label}: {s.Value}"));
        PcSpecsPanel.Children.Clear();
        foreach (var (label, value) in specs)
        {
            AddInfoRow(PcSpecsPanel, label, value);
        }
        if (specs.Count == 0)
        {
            PcSpecsPanel.Children.Add(new TextBlock
            {
                Text = "No specs detected on this PC.",
                FontSize = 12,
                Foreground = ResBrush("MutedBrush", "#D2D2D2")
            });
        }
    }

    /// <summary>Shows a spec-read failure in the PC ENVIRONMENT section.</summary>
    public void SetPcSpecsError(string message)
    {
        _specsText = "Could not read PC specs: " + message;
        PcSpecsPanel.Children.Clear();
        PcSpecsPanel.Children.Add(new TextBlock
        {
            Text = _specsText,
            FontSize = 12,
            Foreground = ResBrush("DangerBrush", "#E5484D"),
            TextWrapping = TextWrapping.Wrap
        });
    }

    /// <summary>One PC Environment row: icon + label on the left, value on the right.</summary>
    private void AddInfoRow(StackPanel panel, string label, string value)
    {
        var row = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelCell = LabelCell(label, PcIconFor(label));
        Grid.SetColumn(labelCell, 0);
        row.Children.Add(labelCell);

        var valueCell = new StackPanel();
        var lines = (value ?? "").Split('\n');
        valueCell.Children.Add(new TextBlock
        {
            Text = lines[0],
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        for (var i = 1; i < lines.Length; i++)
        {
            valueCell.Children.Add(new TextBlock
            {
                Text = lines[i],
                Foreground = ResBrush("MutedBrush", "#D2D2D2"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
        Grid.SetColumn(valueCell, 1);
        row.Children.Add(valueCell);
        panel.Children.Add(row);
    }

    private StackPanel LabelCell(string label, string icon)
    {
        var cell = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        cell.Children.Add(new TextBlock
        {
            Text = icon,
            Width = 20,
            FontSize = 11.5,
            Foreground = ResBrush("LabelBrush", "#9E9E9E"),
            VerticalAlignment = VerticalAlignment.Center
        });
        cell.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = ResBrush("LabelBrush", "#9E9E9E"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        return cell;
    }

    private static string PcIconFor(string label) => label switch
    {
        "OS" => "⊞",
        "CPU" => "▦",
        "GPU" => "▩",
        "RAM" => "▥",
        "Storage" => "▤",
        "Machine Name" => "❏",
        "Local Time" => "◷",
        "Displays" => "▭",
        "Audio Output" => "♪",
        "Default Browser" => "⊕",
        _ => "▸"
    };

    public void Refresh()
    {
        RefreshAppCard();
        RefreshEngineCard();
        RefreshNetworkCard(out var sessions);

        RenderAppMeters();
        RenderEngineMeters();
        RenderWebSessions(sessions);

        _ = RefreshGpuAsync(force: false);
    }

    private void SetEnginePill()
    {
        var settings = _settingsProvider();
        if (settings.IsRemoteMode)
        {
            SetPill(EngineStatePill, EngineStatePillText, "Remote", "SuccessPillBrush", "#14351F", "SuccessBrush", "#3DD68C");
            return;
        }
        var (label, bgKey, bgFallback, fgKey, fgFallback) = _server.State switch
        {
            ServerState.Running => ("Running", "SuccessPillBrush", "#14351F", "SuccessBrush", "#3DD68C"),
            ServerState.Starting => ("Starting", "WarningPillBrush", "#3A2E12", "WarningBrush", "#F5A623"),
            ServerState.Failed => ("Error", "ErrorPillBrush", "#3A1F24", "DangerBrush", "#E5484D"),
            _ => ("Stopped", "ErrorPillBrush", "#3A1F24", "DangerBrush", "#E5484D")
        };
        SetPill(EngineStatePill, EngineStatePillText, label, bgKey, bgFallback, fgKey, fgFallback);
    }

    private void SetNetworkPill()
    {
        SetPill(NetworkOnlinePill, NetworkOnlinePillText, "Online Mode: ON", "SuccessPillBrush", "#14351F", "SuccessBrush", "#3DD68C");
    }

    private void SetPill(Border pill, TextBlock text, string label,
        string bgKey, string bgFallback, string fgKey, string fgFallback)
    {
        pill.Background = ResBrush(bgKey, bgFallback);
        text.Text = label;
        text.Foreground = ResBrush(fgKey, fgFallback);
    }

    // ---------------------------------------------------------------------
    // App Status card
    // ---------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    /// <summary>
    /// Live system RAM (total and available physical) and storage (models-folder drive
    /// total and available) for the App Status gauges, which show used-of-total.
    /// Best-effort: fields stay 0 when a query fails and the gauge pair then shows
    /// "not available" without a bar.
    /// </summary>
    private void RefreshSystemMemoryAndStorage()
    {
        _ramFreeBytes = 0;
        _ramTotalBytes = 0;
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                _ramTotalBytes = status.TotalPhys;
                _ramFreeBytes = status.AvailPhys;
            }
        }
        catch { /* best effort */ }

        _storageFreeBytes = 0;
        _storageTotalBytes = 0;
        _storageRoot = "";
        try
        {
            string? root = null;
            try { root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(_settingsProvider().ModelsFolder)); }
            catch { /* fall back to the system drive below */ }
            root ??= System.IO.Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    _storageRoot = root;
                    _storageTotalBytes = drive.TotalSize;
                    _storageFreeBytes = drive.AvailableFreeSpace;
                }
            }
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Describes the app's own memory use against the RAM still available on this PC
    /// (not total physical RAM): value text, percentage note and the gauge fraction.
    /// The app process excludes the separately launched local engine process.
    /// </summary>
    internal static (string Value, string? Note, double? Fraction) DescribeAppUsage(long appBytes, ulong freeRamBytes)
    {
        if (appBytes <= 0 || freeRamBytes == 0) return ("not available", null, null);

        var freeBytes = freeRamBytes > long.MaxValue ? long.MaxValue : (long)freeRamBytes;
        var fraction = appBytes / (double)freeRamBytes;
        return ($"{FormatSize(appBytes)} of {FormatSize(freeBytes)} free RAM",
                $"{fraction * 100:0}% of free",
                fraction);
    }

    /// <summary>
    /// Describes the GPU's VRAM usage (nvidia-smi MiB values) as used/total text,
    /// used fraction and percentage note (the Engine card shows VRAM; App Status
    /// no longer duplicates it). Not available without a parsed NVIDIA GPU reading.
    /// </summary>
    internal static (string Value, double? Fraction, string? Note) DescribeVram(double usedMiB, double totalMiB, bool parsed)
    {
        if (!parsed || totalMiB <= 0) return ("not available", null, null);

        var used = Math.Max(0, usedMiB);
        var usedBytes = (long)Math.Round(used * 1024 * 1024);
        var totalBytes = (long)Math.Round(totalMiB * 1024 * 1024);
        var fraction = used / totalMiB;
        return ($"{FormatSize(usedBytes)} used of {FormatSize(totalBytes)}",
                fraction,
                $"{fraction * 100:0}% used");
    }

    /// <summary>
    /// Latest prompt token count as "used / configured context tokens" so the Engine
    /// card can show context occupancy as a bar against the Settings context size.
    /// Zero/negative context sizes yield a zero fraction and a 0 maximum.
    /// </summary>
    internal static (string Value, double Fraction) DescribeContextUsage(long? promptTokens, int contextSize)
    {
        var max = Math.Max(0, contextSize);
        var used = Math.Max(0, promptTokens ?? 0);
        var fraction = max > 0 ? used / (double)max : 0.0;
        return ($"{used:N0} / {max:N0} tokens", fraction);
    }

    private void RefreshAppCard()
    {
        RefreshSystemMemoryAndStorage();
        string uptimeText = "Process info unavailable";
        var processError = "";
        try
        {
            CurrentProcess.Refresh();
            var uptime = DateTime.Now - CurrentProcess.StartTime;
            uptimeText = $"Active • Uptime: {FormatUptime(uptime)} (Started {CurrentProcess.StartTime:HH:mm:ss})";
            _workingSetBytes = CurrentProcess.WorkingSet64;
            _privateBytes = CurrentProcess.PrivateMemorySize64;
            _memorySamples.Enqueue(_workingSetBytes / (1024.0 * 1024));
            while (_memorySamples.Count > 40) _memorySamples.Dequeue();
        }
        catch (Exception ex)
        {
            processError = ex.Message;
        }

        AppUptimeText.Text = processError.Length > 0
            ? $"Process info unavailable: {processError}"
            : uptimeText;

        var ramUsedBytes = _ramTotalBytes > _ramFreeBytes ? _ramTotalBytes - _ramFreeBytes : 0UL;
        var appUsage = DescribeAppUsage(_workingSetBytes, _ramFreeBytes);

        // Row 1: RAM next to Storage. Row 2: App usage next to the memory trend chart.
        AppRamPanel.Children.Clear();
        AddGaugePair(AppRamPanel, "▥", "RAM",
            _ramTotalBytes > 0
                ? $"{FormatSize((long)ramUsedBytes)} used of {FormatSize((long)_ramTotalBytes)}"
                : "not available",
            _ramTotalBytes > 0 ? ramUsedBytes / (double)_ramTotalBytes : null);

        // App usage is the app process (chat, network chat, logs and UI), which excludes
        // the separately launched engine process, shown against the RAM still free.
        AppUsagePanel.Children.Clear();
        AddGaugePair(AppUsagePanel, "↻", "App usage", appUsage.Value, appUsage.Fraction, appUsage.Note);

        var storageUsedBytes = _storageTotalBytes > _storageFreeBytes ? _storageTotalBytes - _storageFreeBytes : 0L;
        AppStoragePanel.Children.Clear();
        AddGaugePair(AppStoragePanel, "▤", "Storage",
            _storageTotalBytes > 0
                ? $"{_storageRoot} {FormatSize(storageUsedBytes)} used of {FormatSize(_storageTotalBytes)}"
                : "not available",
            _storageTotalBytes > 0 ? storageUsedBytes / (double)_storageTotalBytes : null);

        // Diagnostics text: the card numbers above plus the fuller counters, so
        // Copy Diagnostics keeps them.
        var left = new StringBuilder();
        var right = new StringBuilder();
        if (processError.Length > 0)
        {
            left.AppendLine("Process info unavailable: " + processError);
        }
        else
        {
            try
            {
                var startTime = CurrentProcess.StartTime;
                left.AppendLine($"Uptime: {FormatUptime(DateTime.Now - startTime)} (started {startTime:yyyy-MM-dd HH:mm:ss})");
            }
            catch { /* best effort */ }
        }
        left.AppendLine($"Memory (working set): {FormatSize(_workingSetBytes)}");
        right.AppendLine($"Private bytes: {FormatSize(_privateBytes)}");
        if (_ramTotalBytes > 0)
        {
            left.AppendLine($"RAM: {FormatSize((long)ramUsedBytes)} used of {FormatSize((long)_ramTotalBytes)} ({ramUsedBytes * 100.0 / _ramTotalBytes:0}% used)");
        }
        if (appUsage.Fraction is { } appFraction)
        {
            var freeBytes = _ramFreeBytes > long.MaxValue ? long.MaxValue : (long)_ramFreeBytes;
            left.AppendLine($"App usage: {FormatSize(_workingSetBytes)} of {FormatSize(freeBytes)} free RAM ({appFraction * 100:0}% of free)");
        }
        if (_storageTotalBytes > 0)
        {
            right.AppendLine($"Storage: {_storageRoot} {FormatSize(storageUsedBytes)} used of {FormatSize(_storageTotalBytes)} ({storageUsedBytes * 100.0 / _storageTotalBytes:0}% used)");
        }

        var chatChars = _chat.Messages.Sum(m => (m.Text?.Length ?? 0) + m.Images.Count * 1500);
        left.AppendLine($"Desktop chat: {_chat.Messages.Count} message(s), ~{chatChars:N0} chars, {_chat.Attachments.Count} attachment(s) waiting" +
                      (_chat.IsStreaming ? ", reply streaming…" : "") +
                      (_chat.SpeakReplies ? ", read-aloud on" : ""));
        try
        {
            var logPath = System.IO.Path.Combine(SettingsService.SettingsDirectory, AppInfo.SystemLogExportFileName);
            if (File.Exists(logPath)) right.AppendLine($"Log file ({AppInfo.SystemLogExportFileName}): {FormatSize(new FileInfo(logPath).Length)}");
        }
        catch { /* best effort */ }

        left.AppendLine($"Chat requests this run: {AppStatusService.ChatRequests} ({AppStatusService.ChatErrors} errors)" +
                      (AppStatusService.LastLatencyMs is { } ms ? $", last took {ms:N0} ms" : "") +
                      (string.IsNullOrWhiteSpace(AppStatusService.LastChatTarget) ? "" : $" ({AppStatusService.LastChatTarget})"));
        right.AppendLine($"Chars this run: sent ~{AppStatusService.PromptCharsSent:N0}, received ~{AppStatusService.ReplyCharsReceived:N0}");
        if (AppStatusService.TotalPromptTokens + AppStatusService.TotalCompletionTokens > 0)
        {
            right.AppendLine($"Provider tokens: prompt {AppStatusService.TotalPromptTokens:N0} total" +
                          (AppStatusService.LastPromptTokens is { } lp ? $" (last {lp:N0})" : "") +
                          $", completion {AppStatusService.TotalCompletionTokens:N0} total" +
                          (AppStatusService.LastCompletionTokens is { } lc ? $" (last {lc:N0})" : ""));
        }
        _appText = left + "\n" + right;
    }

    // ---------------------------------------------------------------------
    // Engine / Remote API card
    // ---------------------------------------------------------------------

    private void RefreshEngineCard()
    {
        var settings = _settingsProvider();
        SetEnginePill();
        EngineLeftPanel.Children.Clear();
        EngineRightPanel.Children.Clear();
        EngineErrorText.Visibility = Visibility.Collapsed;
        EngineErrorText.Text = "";

        var diagLeft = new StringBuilder();
        var diagRight = new StringBuilder();

        if (settings.IsRemoteMode)
        {
            var target = ChatTargetResolver.Resolve(settings, _server.Port, "");
            var host = "";
            try { host = new Uri(target.BaseUrl).Host; } catch { /* keep empty */ }
            EngineSourceText.Text = $"Source: Remote API, {target.ProviderName}";

            AddPair(EngineLeftPanel, "⚙", "Provider", target.ProviderName);
            AddPair(EngineLeftPanel, "⚙", "Model",
                string.IsNullOrWhiteSpace(target.Model) ? "(none picked, see Settings)" : target.Model);
            var reason = ChatTargetResolver.UnavailableReason(settings, localRunning: true);
            AddPair(EngineRightPanel, "◎", "Ready", reason is null ? "Yes" : $"No, {reason}");
            AddPair(EngineRightPanel, "▥", "API Key",
                string.IsNullOrWhiteSpace(settings.RemoteApiKeyProtected) ? "Not set" : "Set (encrypted for this Windows user)");

            diagLeft.AppendLine("Source: Remote API (cloud model, no local server needed)");
            diagLeft.AppendLine($"Provider: {target.ProviderName}   Host: {(host.Length > 0 ? host : target.BaseUrl)}");
            diagLeft.AppendLine($"Model: {(string.IsNullOrWhiteSpace(target.Model) ? "(none picked, see Settings)" : target.Model)}");
            diagLeft.AppendLine($"API key: {(string.IsNullOrWhiteSpace(settings.RemoteApiKeyProtected) ? "not set" : "set (encrypted for this Windows user)")}");
            diagRight.AppendLine($"Ready: {(reason is null ? "yes" : "no, " + reason)}");
            diagRight.AppendLine("Remote PC tools: on (prompts/screenshots/file contents go to the provider)");
            diagRight.AppendLine($"Local engine (idle): {EngineCatalog.Get(settings.EngineKindValue).DisplayName}, state {_server.State}" +
                          (_server.ProcessId is { } pid ? $", pid {pid}" : "") +
                          (_server.Port > 0 ? $", port {_server.Port}" : ""));
        }
        else
        {
            var descriptor = EngineCatalog.Get(settings.EngineKindValue);
            var model = SafeModelName();
            EngineSourceText.Text = $"Source: Local engine, {descriptor.DisplayName}";

            AddPair(EngineLeftPanel, "⌁", "Port", (_server.Port > 0 ? _server.Port : settings.Port).ToString());
            AddPair(EngineLeftPanel, "⚙", "Model",
                string.IsNullOrWhiteSpace(model) ? "(none selected)" : model);
            AddPair(EngineRightPanel, "◎", "PID",
                _server.ProcessId?.ToString() ?? "(Not launched / adopted)");

            if (!string.IsNullOrWhiteSpace(_server.LastError))
            {
                EngineErrorText.Text = $"Last error: {_server.LastError}";
                EngineErrorText.Visibility = Visibility.Visible;
            }

            diagLeft.AppendLine($"Source: Local engine, {descriptor.DisplayName}");
            diagLeft.AppendLine($"Port: {(_server.Port > 0 ? _server.Port : settings.Port)}");
            diagLeft.AppendLine($"Model: {(string.IsNullOrWhiteSpace(model) ? "(none selected)" : model)}");
            if (!string.IsNullOrWhiteSpace(_server.ResolvedExePath))
            {
                diagLeft.AppendLine($"Executable: {_server.ResolvedExePath}");
            }
            if (!string.IsNullOrWhiteSpace(_server.LastError))
            {
                diagLeft.AppendLine($"Last error: {_server.LastError}");
            }
            diagLeft.AppendLine($"GPU: {_gpuText}");

            diagRight.AppendLine($"State: {_server.State}" +
                          (_server.LoadPercent is { } pct && _server.State == ServerState.Starting ? $" (loading {pct}%)" : ""));
            diagRight.AppendLine(_server.ProcessId is { } pid2
                ? $"PID: {pid2}"
                : "PID: (not launched by this app / adopted)");
            diagRight.AppendLine($"Context budget: {FormatContextBudget(settings)}");
        }

        AddPair(EngineRightPanel, "▚", "Token", DescribeTokensPerSecond(AppStatusService.LastTokensPerSecond));
        diagRight.AppendLine($"Token (last known): {DescribeTokensPerSecond(AppStatusService.LastTokensPerSecond)}");

        if (AppStatusService.LastChatAt is { } at)
        {
            diagRight.AppendLine($"Last chat request: {at:HH:mm:ss} to {AppStatusService.LastChatTarget}" +
                          (AppStatusService.LastLatencyMs is { } lat ? $" in {lat:N0} ms" : ""));
        }
        _engineText = diagLeft + "\n" + diagRight;
    }

    internal static string DescribeTokensPerSecond(double? tokensPerSecond) =>
        tokensPerSecond is { } rate && rate > 0 && !double.IsNaN(rate) && !double.IsInfinity(rate)
            ? $"{rate:0.0} tok/s"
            : "not measured yet";

    private static string FormatContextBudget(AppSettings settings) =>
        $"{settings.ContextSize:N0} tokens (Temp {settings.Temperature:0.#}, Max {(settings.MaxTokens < 0 ? "auto" : settings.MaxTokens.ToString("N0"))})";

    internal const string NetworkChatAccessNote =
        "Network chat has READ-ONLY access to these folders (Engines, Models, Resources, Training) on this PC.";

    // ---------------------------------------------------------------------
    // Network Chat card
    // ---------------------------------------------------------------------

    private void RefreshNetworkCard(out List<WebClientSession> sessions)
    {
        sessions = AppStatusService.WebSessionsSnapshot();
        var settings = _settingsProvider();
        SetNetworkPill();

        var accessNote = NetworkChatAccessNote;
        if (_webChat.IsRunning)
        {
            WebServingText.Text = $"Serving: {_webChat.Url ?? $"port {_webChat.Port}"} (Port {_webChat.Port}, {(settings.WebChatUseHttps ? "HTTPS, trusted local CA" : "HTTP")})";
            WebNoteText.Text = accessNote;
        }
        else
        {
            WebServingText.Text = settings.WebChatEnabled
                ? "Enabled in Settings but not listening right now (check the server log)."
                : "Off (Settings, Network chat, enables it). The page is served only while the app is open.";
            WebNoteText.Text = accessNote;
        }

        FillTile(WebModePanel, "⚙", "Mode", settings.IsRemoteMode ? "Remote API" : "Local Engine");
        FillTile(WebSearchPanel, "⌕", "Web Search", "On");

        WebClientsPanel.Children.Clear();
        WebClientsPanel.Children.Add(TileHeader("♙", "Clients Connected"));
        WebClientsPanel.Children.Add(new TextBlock
        {
            Text = $"Clients Seen: {sessions.Count}",
            FontSize = 12,
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            Margin = new Thickness(20, 3, 0, 0)
        });
        WebClientsPanel.Children.Add(new TextBlock
        {
            Text = $"Replying Now: {AppStatusService.WebActiveGenerations}",
            FontSize = 12,
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            Margin = new Thickness(20, 1, 0, 0)
        });

        WebMessagesPanel.Children.Clear();
        WebMessagesPanel.Children.Add(TileHeader("✉", "Messages This Run"));
        WebMessagesPanel.Children.Add(new TextBlock
        {
            Text = $"{AppStatusService.WebMessages:N0}",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            Margin = new Thickness(20, 2, 0, 0)
        });
        WebMessagesPanel.Children.Add(new TextBlock
        {
            Text = $"{AppStatusService.WebCharsStreamed:N0} chars streamed",
            FontSize = 11,
            Foreground = ResBrush("MutedBrush", "#D2D2D2"),
            Margin = new Thickness(20, 1, 0, 0)
        });

        WebActiveRepliesValue.Text = AppStatusService.WebActiveGenerations.ToString();

        var left = new StringBuilder();
        var right = new StringBuilder();
        if (_webChat.IsRunning)
        {
            left.AppendLine($"Serving: {_webChat.Url ?? $"port {_webChat.Port}"} (port {_webChat.Port}, {(settings.WebChatUseHttps ? "HTTPS, trusted local CA" : "HTTP")})");
            left.AppendLine($"Mode: {(settings.IsRemoteMode ? "remote API" : "local engine")}");
            right.AppendLine("Online mode (web search): on");
        }
        else
        {
            left.AppendLine(settings.WebChatEnabled
                ? "Enabled in Settings but not listening right now (check the server log)."
                : "Off (Settings, Network chat, enables it). The page is served only while the app is open.");
        }
        left.AppendLine($"Network chat clients seen: {sessions.Count}");
        right.AppendLine($"Active replies: {AppStatusService.WebActiveGenerations}");
        left.AppendLine($"Network chat this run: {AppStatusService.WebMessages} message(s), ~{AppStatusService.WebCharsStreamed:N0} chars streamed");
        _webTextFull = left + "\n" + right;
    }

    private StackPanel TileHeader(string icon, string label)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new TextBlock
        {
            Text = icon,
            Width = 20,
            FontSize = 11,
            Foreground = ResBrush("LabelBrush", "#9E9E9E"),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = ResBrush("LabelBrush", "#9E9E9E"),
            VerticalAlignment = VerticalAlignment.Center
        });
        return header;
    }

    private void FillTile(StackPanel panel, string icon, string label, string value)
    {
        panel.Children.Clear();
        panel.Children.Add(TileHeader(icon, label));
        panel.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(20, 3, 0, 0)
        });
    }

    private StackPanel PairHeader(string icon, string label)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new TextBlock
        {
            Text = icon,
            Width = 20,
            FontSize = 11,
            Foreground = ResBrush("LabelBrush", "#9E9E9E"),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = ResBrush("LabelBrush", "#9E9E9E"),
            VerticalAlignment = VerticalAlignment.Center
        });
        return header;
    }

    /// <summary>Label/value pair used in the App and Engine cards: small label over its value.</summary>
    private void AddPair(StackPanel panel, string icon, string label, string value)
    {
        var pair = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        pair.Children.Add(PairHeader(icon, label));
        pair.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(20, 2, 0, 0)
        });
        panel.Children.Add(pair);
    }

    /// <summary>
    /// Label/value pair with a used-space gauge (used fraction bar + percentage note),
    /// used for the App Status RAM, App usage and Storage items.
    /// </summary>
    private void AddGaugePair(StackPanel panel, string icon, string label, string value, double? usedFraction, string? percentText = null)
    {
        var pair = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        pair.Children.Add(PairHeader(icon, label));

        var valueRow = new Grid { Margin = new Thickness(20, 2, 0, 0) };
        valueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        valueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var valueBlock = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(valueBlock, 0);
        valueRow.Children.Add(valueBlock);
        if (usedFraction is { } fraction)
        {
            var percentBlock = new TextBlock
            {
                Text = percentText ?? $"{fraction * 100:0}% used",
                FontSize = 10.5,
                Foreground = ResBrush("MutedBrush", "#D2D2D2"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(8, 0, 0, 1)
            };
            Grid.SetColumn(percentBlock, 1);
            valueRow.Children.Add(percentBlock);
        }
        pair.Children.Add(valueRow);

        if (usedFraction is { } barFraction)
        {
            var bar = BarElement(barFraction, "MeterBrush", "#EDEDED", height: 7);
            bar.Margin = new Thickness(20, 6, 0, 0);
            pair.Children.Add(bar);
        }

        panel.Children.Add(pair);
    }

    private void RenderWebSessions(List<WebClientSession> sessions)
    {
        WebSessionsPanel.Children.Clear();
        if (sessions.Count == 0) return;

        var maxSessionChars = sessions.Max(s => s.CharsStreamed);
        foreach (var session in sessions)
        {
            var border = new Border
            {
                Background = ResBrush("CardBrush", "#1A1A1A"),
                BorderBrush = ResBrush("BorderBrush", "#2B2B2B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6)
            };
            var text = new TextBlock
            {
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ResBrush("TextBrush", "#FFFFFF"),
                Text =
                    $"{session.Device} · {session.Ip}\n" +
                    $"{session.Id} · first {session.FirstSeen:HH:mm:ss} · last seen {FormatAgo(session.LastSeen)} · " +
                    $"{session.Messages} message(s), ~{session.CharsStreamed:N0} chars" +
                    (session.IsGenerating ? " · generating…" : "")
            };
            var content = new StackPanel();
            content.Children.Add(text);
            if (maxSessionChars > 0)
            {
                var bar = session.IsGenerating
                    ? BarElement(session.CharsStreamed / (double)maxSessionChars,
                        "SuccessBrush", "#3DD68C", height: 6)
                    : BarElement(session.CharsStreamed / (double)maxSessionChars,
                        "MeterBrush", "#EDEDED", height: 6);
                bar.Margin = new Thickness(0, 6, 0, 0);
                content.Children.Add(bar);
            }
            border.Child = content;
            WebSessionsPanel.Children.Add(border);
        }
    }

    // ---------------------------------------------------------------------
    // Charts / meters (rebuilt on each refresh; panel is only live while open)
    // ---------------------------------------------------------------------

    private void RenderAppMeters()
    {
        AppChartPanel.Children.Clear();
        AppChartPanel.Children.Add(MemoryChartElement());
    }

    private void RenderEngineMeters()
    {
        EngineMetersPanel.Children.Clear();
        var settings = _settingsProvider();

        if (settings.IsRemoteMode)
        {
            if (AppStatusService.LastLatencyMs is { } latency)
            {
                EngineMetersPanel.Children.Add(FullWidthMeter(
                    "Last request",
                    latency >= 1000 ? $"{latency / 1000.0:0.#} s" : $"{latency:N0} ms",
                    Math.Min(1, latency / 30000.0),
                    "MeterBrush", "#EDEDED"));
            }

            var maxTokens = Math.Max(AppStatusService.TotalPromptTokens, AppStatusService.TotalCompletionTokens);
            if (maxTokens > 0)
            {
                EngineMetersPanel.Children.Add(FullWidthMeter(
                    "Prompt tokens",
                    AppStatusService.TotalPromptTokens.ToString("N0"),
                    AppStatusService.TotalPromptTokens / (double)maxTokens,
                    "MeterBrush", "#EDEDED"));
                EngineMetersPanel.Children.Add(FullWidthMeter(
                    "Completion tokens",
                    AppStatusService.TotalCompletionTokens.ToString("N0"),
                    AppStatusService.TotalCompletionTokens / (double)maxTokens,
                    "SuccessBrush", "#3DD68C"));
            }
            return;
        }

        if (_gpuParsed && _gpuTotalMiB > 0)
        {
            EngineMetersPanel.Children.Add(GpuMetersRow(
                $"{_gpuUsedMiB / 1024:0.#} / {_gpuTotalMiB / 1024:0.#} GB",
                _gpuUsedMiB / _gpuTotalMiB,
                $"{_gpuUtilPercent:0}%",
                _gpuUtilPercent / 100.0));
        }

        // Context usage: latest prompt tokens out of the configured context size.
        var contextUsage = DescribeContextUsage(AppStatusService.LastPromptTokens, settings.ContextSize);
        EngineMetersPanel.Children.Add(FullWidthMeter(
            "Context",
            contextUsage.Value,
            contextUsage.Fraction,
            "MeterBrush", "#EDEDED"));
    }

    /// <summary>Label left, value right on one line, with the bar filling the row below.</summary>
    private FrameworkElement FullWidthMeter(string label, string value, double fraction, string colorKey, string colorFallback)
    {
        return MeterElement(label, value, fraction, colorKey, colorFallback, new Thickness(0, 12, 0, 0));
    }

    /// <summary>GPU VRAM and load gauges side by side, like RAM and Storage in App Status.</summary>
    private FrameworkElement GpuMetersRow(string vramValue, double vramFraction, string loadValue, double loadFraction)
    {
        const double gap = 18;

        var row = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(gap) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var vram = MeterElement("GPU VRAM", vramValue, vramFraction, "MeterBrush", "#EDEDED", new Thickness(0));
        Grid.SetColumn(vram, 0);
        row.Children.Add(vram);

        var load = MeterElement("GPU Load", loadValue, loadFraction, "MeterBrush", "#EDEDED", new Thickness(0));
        Grid.SetColumn(load, 2);
        row.Children.Add(load);
        return row;
    }

    private FrameworkElement MeterElement(string label, string value, double fraction, string colorKey, string colorFallback,
        Thickness margin)
    {
        var container = new StackPanel { Margin = margin };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = ResBrush("MutedBrush", "#D2D2D2"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(labelBlock, 0);
        header.Children.Add(labelBlock);
        var valueBlock = new TextBlock
        {
            Text = value,
            FontSize = 11.5,
            Foreground = ResBrush("TextBrush", "#FFFFFF"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(valueBlock, 1);
        header.Children.Add(valueBlock);
        container.Children.Add(header);

        var bar = BarElement(fraction, colorKey, colorFallback, height: 8);
        bar.Margin = new Thickness(0, 6, 0, 0);
        container.Children.Add(bar);
        return container;
    }

    /// <summary>
    /// A progress bar that sizes itself to its current container width. It must
    /// not bake in a width at render time: the status cards reflow between one
    /// and two columns, and a bar built with the previous card width would spill
    /// outside its card until the next refresh tick (the broken-layout flash).
    /// </summary>
    private FrameworkElement BarElement(double fraction, string colorKey, string colorFallback, double height)
    {
        var clamped = Math.Clamp(fraction, 0, 1);
        var grid = new Grid { Height = height };

        grid.Children.Add(new Rectangle
        {
            Height = height,
            RadiusX = height / 2,
            RadiusY = height / 2,
            // Visible against the card surface (the hover brush matches it).
            Fill = ResBrush("MeterTrackBrush", "#444444")
        });

        var fill = new Rectangle
        {
            Height = height,
            RadiusX = height / 2,
            RadiusY = height / 2,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = ResBrush(colorKey, colorFallback),
            Visibility = clamped > 0 ? Visibility.Visible : Visibility.Collapsed
        };
        grid.Children.Add(fill);

        void Resize(double width)
        {
            if (clamped <= 0 || width <= 0)
            {
                fill.Width = 0;
                return;
            }

            var minimum = Math.Min(height, width);
            fill.Width = Math.Clamp(width * clamped, minimum, width);
        }

        grid.SizeChanged += (_, e) => Resize(e.NewSize.Width);
        grid.Loaded += (_, _) => Resize(grid.ActualWidth);
        return grid;
    }

    /// <summary>Line chart of working-set samples (MB in <see cref="_memorySamples"/>) with min/max/current labels.</summary>
    private FrameworkElement MemoryChartElement()
    {
        var container = new Grid { Margin = new Thickness(0) };
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = "Memory Trend",
            FontSize = 10.5,
            Foreground = ResBrush("LabelBrush", "#9E9E9E"),
            Margin = new Thickness(0, 0, 0, 3)
        };
        Grid.SetRow(title, 0);
        container.Children.Add(title);

        const double chartHeight = 52;
        var border = new Border
        {
            Background = ResBrush("CardBrush", "#1A1A1A"),
            BorderBrush = ResBrush("BorderBrush", "#2B2B2B"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Height = chartHeight + 2
        };
        Grid.SetRow(border, 1);

        var canvas = new Canvas { Width = 200, Height = chartHeight, ClipToBounds = true };
        border.Child = canvas;
        container.Children.Add(border);

        var samples = _memorySamples.ToArray();
        var min = samples.Length > 0 ? samples.Min() : 0;
        var max = samples.Length > 0 ? samples.Max() : 0;
        var range = max - min;
        if (range <= 0) range = Math.Max(1, max * 0.05);
        var successBrush = ResBrush("SuccessBrush", "#3DD68C");
        var successColor = successBrush is SolidColorBrush solidSuccess ? solidSuccess.Color : Color.FromRgb(0x3D, 0xD6, 0x8C);
        var areaBrush = new SolidColorBrush(Color.FromArgb(45, successColor.R, successColor.G, successColor.B));
        areaBrush.Freeze();

        void Render(double chartWidth)
        {
            if (chartWidth < 20) chartWidth = 200;
            canvas.Children.Clear();

            if (samples.Length < 2)
            {
                var collecting = new TextBlock
                {
                    Text = "Collecting samples…",
                    FontSize = 11,
                    Foreground = ResBrush("MutedBrush", "#D2D2D2")
                };
                Canvas.SetLeft(collecting, 12);
                Canvas.SetTop(collecting, chartHeight / 2 - 8);
                canvas.Children.Add(collecting);
                return;
            }

            var points = new PointCollection();
            for (var i = 0; i < samples.Length; i++)
            {
                var x = 8 + i * ((chartWidth - 16) / Math.Max(1, samples.Length - 1));
                var normalized = (samples[i] - min) / range;
                var y = chartHeight - 6 - normalized * (chartHeight - 12);
                points.Add(new Point(x, y));
            }

            var line = new Polyline
            {
                Points = points,
                Stroke = successBrush,
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round
            };
            var fillPoints = new PointCollection(points);
            fillPoints.Add(new Point(points[^1].X, chartHeight - 2));
            fillPoints.Add(new Point(points[0].X, chartHeight - 2));
            canvas.Children.Add(new Polygon { Points = fillPoints, Fill = areaBrush });
            canvas.Children.Add(line);

            var lastPoint = points[^1];
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = successBrush
            };
            Canvas.SetLeft(dot, lastPoint.X - 3.5);
            Canvas.SetTop(dot, lastPoint.Y - 3.5);
            canvas.Children.Add(dot);

            void AddChartLabel(string text, double left, double top, bool rightAlign)
            {
                var label = new TextBlock
                {
                    Text = text,
                    FontSize = 9.5,
                    Foreground = ResBrush("MutedBrush", "#D2D2D2"),
                    Width = rightAlign ? 96 : double.NaN,
                    TextAlignment = rightAlign ? TextAlignment.Right : TextAlignment.Left
                };
                Canvas.SetLeft(label, rightAlign ? chartWidth - 100 : left);
                Canvas.SetTop(label, top);
                canvas.Children.Add(label);
            }

            AddChartLabel(FormatSize((long)(max * 1024 * 1024)), 6, 1, rightAlign: false);
            AddChartLabel(FormatSize((long)(min * 1024 * 1024)), 6, chartHeight - 14, rightAlign: false);
            AddChartLabel(FormatSize((long)(samples[^1] * 1024 * 1024)), 0, chartHeight - 14, rightAlign: true);
        }

        double renderedWidth = -1;
        void FitAndRender(double borderWidth)
        {
            var width = borderWidth > 20 ? borderWidth - 2 : 200;
            if (Math.Abs(width - renderedWidth) <= 0.5) return;
            renderedWidth = width;
            canvas.Width = width;
            Render(width);
        }

        border.SizeChanged += (_, e) => FitAndRender(e.NewSize.Width);
        FitAndRender(200);
        return container;
    }

    private void ParseGpu(string text)
    {
        _gpuParsed = false;
        try
        {
            var parts = text.Split(',');
            if (parts.Length < 4) return;
            if (ParseFirstDouble(parts[1], out var used) &&
                ParseFirstDouble(parts[2], out var total) && total > 0 &&
                ParseFirstDouble(parts[3], out var util))
            {
                _gpuUsedMiB = used;
                _gpuTotalMiB = total;
                _gpuUtilPercent = util;
                _gpuParsed = true;
            }
        }
        catch { /* keep previous parsed values */ }
    }

    private static bool ParseFirstDouble(string text, out double value)
    {
        value = 0;
        var cleaned = new string((text ?? "").Where(c => char.IsDigit(c) || c == '.').ToArray());
        return cleaned.Length > 0 &&
               double.TryParse(cleaned, System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var color = (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Theme brush by resource key, with a literal fallback (never throws).</summary>
    private Brush ResBrush(string key, string fallbackHex)
    {
        if (TryFindResource(key) is Brush brush) return brush;
        return FrozenBrush(fallbackHex);
    }

    private string SafeModelName()
    {
        try { return _modelNameForChat(); }
        catch { return ""; }
    }

    private async Task RefreshGpuAsync(bool force)
    {
        if (_gpuLoading) return;
        if (!force && DateTime.Now - _gpuAt < TimeSpan.FromSeconds(15)) return;
        _gpuLoading = true;
        try
        {
            var text = await Task.Run(QueryGpu);
            if (!string.IsNullOrWhiteSpace(text))
            {
                _gpuText = text;
                _gpuAt = DateTime.Now;
                ParseGpu(text);
            }
        }
        catch { /* keep previous text */ }
        finally
        {
            _gpuLoading = false;
        }
    }

    private static string QueryGpu()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,memory.used,memory.total,utilization.gpu --format=csv,noheader",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(startInfo);
            if (process is null) return "nvidia-smi not found (non-NVIDIA GPU or driver not installed)";
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return "nvidia-smi timed out";
            }
            var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            return line.Length > 0 ? line : "no NVIDIA GPU reported";
        }
        catch (Exception ex)
        {
            return "nvidia-smi unavailable (" + ex.Message + ")";
        }
    }

    private void OpenPage_Click(object sender, RoutedEventArgs e)
    {
        var url = _webChat.Url;
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* nothing useful to show here; the log has the URL */ }
    }

    private void WebServingText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        OpenPage_Click(sender, e);
        e.Handled = true;
    }

    private string BuildDiagnostics()
    {
        var settings = _settingsProvider();
        var sb = new StringBuilder();
        sb.AppendLine($"Local AI Server {AppInfo.VersionText}: diagnostics {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine(_appText);
        sb.AppendLine();
        sb.AppendLine(_engineText);
        sb.AppendLine();
        sb.AppendLine(_webTextFull);
        foreach (var session in AppStatusService.WebSessionsSnapshot())
        {
            sb.AppendLine($"- {session.Device} · {session.Ip} · {session.Id} · {session.Messages} msg · ~{session.CharsStreamed:N0} chars · last {FormatAgo(session.LastSeen)}");
        }
        sb.AppendLine();
        if (_specsText.Length > 0) sb.AppendLine(_specsText);
        sb.AppendLine(_envText);
        sb.AppendLine();
        sb.AppendLine($"Source: {(settings.IsRemoteMode ? "Remote" : "Local")}, provider/engine: {(settings.IsRemoteMode ? settings.RemoteProvider : settings.EngineKind)}, online mode: on");
        return sb.ToString();
    }

    private static string FormatAgo(DateTime when)
    {
        var ago = DateTime.Now - when;
        if (ago < TimeSpan.FromSeconds(10)) return "just now";
        if (ago < TimeSpan.FromMinutes(1)) return $"{(int)ago.TotalSeconds}s ago";
        if (ago < TimeSpan.FromHours(1)) return $"{(int)ago.TotalMinutes}m ago";
        if (ago < TimeSpan.FromDays(1)) return $"{(int)ago.TotalHours}h ago";
        return when.ToString("yyyy-MM-dd HH:mm");
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalDays >= 1) return $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m";
        if (uptime.TotalHours >= 1) return $"{(int)uptime.TotalHours}h {uptime.Minutes}m {uptime.Seconds}s";
        if (uptime.TotalMinutes >= 1) return $"{(int)uptime.TotalMinutes}m {uptime.Seconds}s";
        return $"{Math.Max(0, (int)uptime.TotalSeconds)}s";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 0) return "?";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }
}
