using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Net.Http;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Navigation;
using System.Windows.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>
/// The chat UI (header, messages, composer). The main window and the quick-chat
/// popup each host one instance bound to the same <see cref="ChatController"/>,
/// so both are live mirrors of the same conversation.
/// </summary>
public partial class ChatView : UserControl
{
    private ChatController? _controller;
    private bool _syncingInput;
    private bool _noEngineInstalled;
    private bool _scrollQueued;
    private bool _mediaProbed;
    private bool _hasMicrophone;
    private bool _hasCamera;
    private readonly DispatcherTimer _agentDeadlineTimer;
    private readonly DispatcherTimer _mediaHintTimer;

    /// <summary>Folder artifact references resolve against (AppSettings.ArtifactsFolder, set by the main window).</summary>
    public static string? ArtifactsRoot { get; set; }

    public ChatView()
    {
        InitializeComponent();
        _agentDeadlineTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _agentDeadlineTimer.Tick += (_, _) => UpdateAgentDeadlineText();
        _mediaHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _mediaHintTimer.Tick += (_, _) => { MediaHint.Visibility = Visibility.Collapsed; _mediaHintTimer.Stop(); };
        Loaded += ChatView_Loaded;
    }

    private async void ChatView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_mediaProbed) return;
        _mediaProbed = true;

        var availability = await MediaDeviceProbe.ProbeAsync();
        _hasMicrophone = availability.HasMicrophone;
        _hasCamera = availability.HasCamera;
        UpdateMediaButtons();
    }

    /// <summary>
    /// Whether the "Chat / state message / Export / Clear" heading row shows.
    /// The main window shows it; the quick-chat popup hides it.
    /// </summary>
    public bool ShowHeader
    {
        get => HeaderBorder.Visibility == Visibility.Visible;
        set
        {
            HeaderBorder.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateHintTexts();
            UpdateServerRunningUi();
            UpdateEmptyHint();
        }
    }

    /// <summary>
    /// True when no local AI engine (Basalt / llama.cpp) is installed on
    /// this PC. The composer and the header Export/Clear buttons stay disabled and
    /// the centered notice tells the user to install an engine (AI panel).
    /// </summary>
    public bool NoEngineInstalled
    {
        get => _noEngineInstalled;
        set
        {
            if (_noEngineInstalled == value) return;
            _noEngineInstalled = value;
            UpdateHintTexts();
            UpdateServerRunningUi();
            UpdateEmptyHint();
        }
    }

    private void UpdateHintTexts()
    {
        if (_noEngineInstalled)
        {
            var text =
                "No local AI engine installed.\n" +
                "Install one from the AI panel (☰ menu), then press Re-check in the main window.";
            ServerStoppedHint.Text = text;
            EmptyHint.Text = text;
            return;
        }

        if (_controller?.IsRemoteMode == true)
        {
            ServerStoppedHint.Text =
                "Remote mode is selected, but this profile is incomplete.\n" +
                "Finish it in the main window: Settings → AI settings (base URL, API key, model), then press Refresh.";
            EmptyHint.Text = "Send a message to start chatting.";
            return;
        }

        // Local mode: the centered hints describe the server state. The gated
        // block (ServerStoppedHint) covers not-started and starting; the empty
        // block (EmptyHint, shown only once chat is available) covers ready.
        // Recomputed on every state change (see Controller_PropertyChanged).
        var starting = _controller is { IsServerStarting: true };

        ServerStoppedHint.Text = starting
            ? "Server starting, please wait..."
            : "Begin service to start chatting.";

        // Ready (the only state EmptyHint shows in), same line in both windows.
        EmptyHint.Text = "Send a message to start chatting.";
    }

    /// <summary>Attaches the shared chat state. Reassigning detaches the previous controller.</summary>
    public ChatController? Controller
    {
        get => _controller;
        set
        {
            if (ReferenceEquals(_controller, value)) return;

            if (_controller is not null)
            {
                _controller.PropertyChanged -= Controller_PropertyChanged;
                _controller.ScrollRequested -= Controller_ScrollRequested;
                _controller.Messages.CollectionChanged -= Messages_CollectionChanged;
            }

            _controller = value;

            MessagesList.ItemsSource = value?.Messages;
            AttachmentList.ItemsSource = value?.Attachments;

            if (value is not null)
            {
                value.PropertyChanged += Controller_PropertyChanged;
                value.ScrollRequested += Controller_ScrollRequested;
                value.Messages.CollectionChanged += Messages_CollectionChanged;

                ChatSubtitle.Text = value.Subtitle;
                SyncDraftFromController();
                UpdateStreamingUi();
                UpdateSpeakUi();
                UpdateHintTexts();
                UpdateServerRunningUi();
                UpdateEmptyHint();
                UpdateChatLogUsage();
            }
            else
            {
                HideAgentDeadline();
            }
        }
    }

    public void FocusInput() => InputBox.Focus();

    /// <summary>Lets the hosting window highlight this composer's border while dragging files over it.</summary>
    public void SetDragHighlight(bool highlighted)
    {
        ComposerBorder.BorderBrush = (Brush)FindResource(highlighted ? "AccentBrush" : "BorderBrush");
    }

    private void Controller_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_controller is null) return;

        switch (e.PropertyName)
        {
            case nameof(ChatController.DraftText):
                SyncDraftFromController();
                break;
            case nameof(ChatController.IsStreaming):
                UpdateStreamingUi();
                UpdateChatLogUsage();
                break;
            case nameof(ChatController.HasAgentDeadline):
                UpdateAgentDeadlineUi();
                break;
            case nameof(ChatController.IsServerRunning):
            case nameof(ChatController.IsChatAvailable):
            case nameof(ChatController.IsServerStarting):
            case nameof(ChatController.ServerState):
                UpdateHintTexts();
                UpdateServerRunningUi();
                UpdateEmptyHint();
                break;
            case nameof(ChatController.IsRemoteMode):
                UpdateHintTexts();
                UpdateServerRunningUi();
                UpdateEmptyHint();
                break;
            case nameof(ChatController.SpeakReplies):
                UpdateSpeakUi();
                break;
            case nameof(ChatController.Subtitle):
                ChatSubtitle.Text = _controller.Subtitle;
                break;
            case null:
            case "":
                SyncDraftFromController();
                UpdateStreamingUi();
                UpdateChatLogUsage();
                ChatSubtitle.Text = _controller.Subtitle;
                break;
        }
    }

    private void Controller_ScrollRequested()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;

        // Capture "at bottom" now, before the queued callback runs: by then layout
        // has grown ExtentHeight for the new/updated bubble, which would make a
        // bottom-anchored view look scrolled-up and skip the scroll that follows it.
        var atBottom = ChatScroll.VerticalOffset + ChatScroll.ViewportHeight >= ChatScroll.ExtentHeight - 4;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollQueued = false;
            if (atBottom)
            {
                ChatScroll.ScrollToEnd();
            }
        }));
    }

    private void Messages_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateEmptyHint();
        UpdateChatLogUsage();
    }

    private static readonly Brush LogFullBrush = CreateLogFullBrush();

    private static Brush CreateLogFullBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
        brush.Freeze();
        return brush;
    }

    private void UpdateChatLogUsage()
    {
        if (ChatLogUsageText is null) return;
        var percent = _controller?.ChatLogFillPercent ?? 0;
        ChatLogUsageText.Text = $"Log {percent}% full";
        var muted = TryFindResource("MutedBrush") as Brush
                    ?? new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E));
        ChatLogUsageText.Foreground = ChatController.IsChatLogNearlyFull(percent) ? LogFullBrush : muted;
    }

    /// <summary>
    /// Both chat windows are only enabled while chat is available: remote mode is
    /// always available; local mode needs the server running. With the server
    /// stopped/starting/failed the composer is disabled and a centered notice
    /// explains how to start it.
    /// </summary>
    private bool IsComposerGated =>
        _noEngineInstalled || (_controller is not null && !_controller.IsChatAvailable);

    private void UpdateSendEnabled()
    {
        // Send turns into Stop while streaming, so it stays clickable then.
        SendBtn.IsEnabled = !IsComposerGated;
    }

    private void UpdateServerRunningUi()
    {
        var gated = IsComposerGated;

        // Don't cover an existing transcript with the "Begin service..." notice; keep it
        // for the empty-chat case (and always while starting, which is transient).
        var starting = _controller is { IsServerStarting: true };
        var showStoppedHint = gated && (starting || (_controller is null || _controller.Messages.Count == 0));
        ServerStoppedHint.Visibility = showStoppedHint ? Visibility.Visible : Visibility.Collapsed;

        // Gate the individual composer controls instead of the whole border.
        InputBox.IsEnabled = !gated;
        InputPlaceholder.Opacity = gated ? 0.5 : 1.0;
        AttachmentList.IsEnabled = !gated;
        // Read-replies-aloud toggle stays clickable even while the composer is
        // gated, mirroring the network chat speak button (default off).
        SpeakBtn.IsEnabled = true;
        UpdateMediaButtons();
        UpdateSendEnabled();

        // With no engine installed there is nothing to clear usefully.
        ClearChatBtn.IsEnabled = !_noEngineInstalled;
    }

    private void UpdateEmptyHint()
    {
        // The server-stopped notice replaces the empty hint in the middle of the popup.
        EmptyHint.Visibility = !IsComposerGated && (_controller is null || _controller.Messages.Count == 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateSpeakUi()
    {
        var on = _controller?.SpeakReplies == true;
        SpeakIcon.Source = (ImageSource)FindResource(on ? "SpeakOnIcon" : "SpeakOffIcon");
        SpeakBtn.Style = (Style)FindResource(on ? "AccentButton" : "BaseButton");
        SpeakBtn.ToolTip = on
            ? "Read replies aloud is ON: click to turn it off"
            : "Read replies aloud (text-to-speech), click to turn it on";
    }

    private void Speak_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        _controller.SpeakReplies = !_controller.SpeakReplies;
        UpdateSpeakUi();
    }

    /// <summary>Enables the voice/camera buttons only when the matching hardware exists and chat is usable.</summary>
    private void UpdateMediaButtons()
    {
        var gated = IsComposerGated;
        MicBtn.IsEnabled = _hasMicrophone && !gated;
        CamBtn.IsEnabled = _hasCamera && !gated;
        MicBtn.ToolTip = _hasMicrophone
            ? "Voice input (dictate a message)"
            : "No microphone detected on this PC";
        CamBtn.ToolTip = _hasCamera
            ? "Take a photo with the camera and attach it"
            : "No camera detected on this PC";
    }

    private void ShowMediaHint(string text)
    {
        MediaHint.Text = text;
        MediaHint.Visibility = Visibility.Visible;
        _mediaHintTimer.Stop();
        _mediaHintTimer.Start();
    }

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasMicrophone) return;
        // Desktop dictation is not wired in this build; show an explanatory hint so
        // the layout matches network chat.
        ShowMediaHint("Voice input is available in network chat (needs HTTPS).");
    }

    private void Cam_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasCamera) return;
        ShowMediaHint("Camera capture is available in network chat (needs HTTPS).");
    }

    private void UpdateStreamingUi()
    {
        // Single composer button: Send normally, Stop while a reply is running
        // (it stays enabled during streaming so the task can be interrupted;
        // the composer border gating still disables it when the server is down).
        var streaming = _controller?.IsStreaming == true;
        SendBtn.Content = streaming ? "Stop" : "Send";
        SendBtn.Style = (Style)FindResource(streaming ? "BaseButton" : "AccentButton");
        SendBtn.ToolTip = streaming ? "Stop the current reply or task" : null;
        UpdateSendEnabled();
        UpdateAgentDeadlineUi();
    }

    /// <summary>Shows the agent-task countdown while a reply with a finite no-progress timeout runs.</summary>
    private void UpdateAgentDeadlineUi()
    {
        if (_controller is { IsStreaming: true, HasAgentDeadline: true })
        {
            UpdateAgentDeadlineText();
            if (!_agentDeadlineTimer.IsEnabled) _agentDeadlineTimer.Start();
        }
        else
        {
            HideAgentDeadline();
        }
    }

    private void HideAgentDeadline()
    {
        _agentDeadlineTimer.Stop();
        AgentDeadlineText.Visibility = Visibility.Collapsed;
    }

    private void UpdateAgentDeadlineText()
    {
        if (_controller is not { IsStreaming: true, HasAgentDeadline: true })
        {
            HideAgentDeadline();
            return;
        }

        if (_controller.AgentDeadlinePaused)
        {
            AgentDeadlineText.Text = "Timeout paused while waiting for your confirmation";
            AgentDeadlineText.Foreground = (Brush)FindResource("LabelBrush");
            AgentDeadlineText.Visibility = Visibility.Visible;
            return;
        }

        var seconds = (int)Math.Ceiling(_controller.AgentDeadlineRemaining.TotalSeconds);
        AgentDeadlineText.Text =
            $"Timeout in {seconds / 60}:{seconds % 60:00} if no progress (completing a step resets it)";
        AgentDeadlineText.Foreground = (Brush)FindResource(seconds <= 10 ? "WarningBrush" : "LabelBrush");
        AgentDeadlineText.Visibility = Visibility.Visible;
    }

    private void SyncDraftFromController()
    {
        if (_controller is null) return;

        var text = _controller.DraftText;
        if (InputBox.Text == text) return;

        _syncingInput = true;
        try
        {
            InputBox.Text = text;
            InputBox.CaretIndex = text.Length;
        }
        finally
        {
            _syncingInput = false;
        }
        UpdatePlaceholder();
    }

    private void UpdatePlaceholder() =>
        InputPlaceholder.Visibility = string.IsNullOrEmpty(InputBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        if (_syncingInput || _controller is null) return;
        if (_controller.DraftText != InputBox.Text) _controller.DraftText = InputBox.Text;
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;

        // While a reply/agent task is running the button is Stop: interrupt it
        // (it flips back to Send automatically when streaming ends).
        if (_controller.IsStreaming)
        {
            _controller.Stop();
            return;
        }

        await _controller.SendAsync();
    }

    private void Chat_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // ESC anywhere in the chat view interrupts a running reply/task.
        // (While the input lock is active its hook intercepts ESC first and
        // cancels through the same path.)
        if (e.Key == Key.Escape && _controller?.IsStreaming == true)
        {
            e.Handled = true;
            _controller.Stop();
        }
    }

    private void ClearChat_Click(object sender, RoutedEventArgs e) => _controller?.Clear();

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_controller is null || IsComposerGated) return;

        // Enter sends; Shift+Enter inserts a newline (the TextBox default).
        // Handled here in the tunnel phase because the TextBox itself marks
        // Enter as handled, so a plain KeyDown handler would never see it.
        // While a reply is running, Enter interrupts it instead (like Esc).
        if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;

            e.Handled = true;
            if (_controller.IsStreaming) _controller.Stop();
            else _ = _controller.SendAsync();
            return;
        }

        if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;

        if (_controller.TryAddClipboardImage())
        {
            e.Handled = true;
        }
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PendingImage image })
        {
            _controller?.RemoveAttachment(image);
        }
    }

    // ---------------------------------------------------------------------
    // Copy from chat: right-click a bubble for its text, an image for the image.
    // (Bubbles are read-only RichTextBoxes: dragging highlights natively and
    // Ctrl+C works; with no highlight, "Copy selected text" falls back to the
    // whole message.)
    // ---------------------------------------------------------------------

    private void CopySelectedText_Click(object sender, RoutedEventArgs e)
    {
        var message = GetMenuPlacementTarget(sender)?.DataContext as ChatMessage;
        if (message is null) return;

        var richTextBox = FindMessageTextBox(GetMenuPlacementTarget(sender));
        var selected = richTextBox?.Selection.Text;
        var fullText = MessageTextConverter.ToPlainText(message.Text);
        CopyTextToClipboard(string.IsNullOrWhiteSpace(selected) ? fullText : selected);
    }

    private void CopyMessageText_Click(object sender, RoutedEventArgs e)
    {
        if (GetMenuPlacementTarget(sender)?.DataContext is ChatMessage message)
        {
            CopyTextToClipboard(MessageTextConverter.ToPlainText(message.Text));
        }
    }

    private void CopyImage_Click(object sender, RoutedEventArgs e)
    {
        var source = GetMenuPlacementTarget(sender)?.DataContext switch
        {
            ChatImage image => image.Thumbnail,
            PendingImage image => image.Thumbnail,
            _ => null
        };
        if (source is null) return;

        try
        {
            Clipboard.SetImage(source);
        }
        catch (Exception ex)
        {
            _controller?.AddSystemMessage("Could not copy image: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------------
    // Links and images: navigate by kind, thumbnails expand on click.
    // ---------------------------------------------------------------------

    private void MessageLink_RequestNavigate(object sender, RoutedEventArgs e)
    {
        if (e is RequestNavigateEventArgs { Uri: { } uri })
        {
            e.Handled = true;
            _ = OpenLinkAsync(uri.AbsoluteUri);
        }
    }

    private async Task OpenLinkAsync(string url)
    {
        try
        {
            if (!LinkOpener.IsHttpUrl(url))
            {
                _controller?.AddSystemMessage("Only http/https links can be opened from chat.");
                return;
            }

            switch (LinkOpener.Classify(url))
            {
                case LinkKind.Image:
                    try
                    {
                        var bitmap = await LinkOpener.LoadImageAsync(url);
                        ShowImageViewer(bitmap, LinkOpener.FileNameFromUrl(url));
                    }
                    catch
                    {
                        // Couldn't decode it here (e.g. an exotic format): let the browser have it.
                        LinkOpener.OpenInBrowser(url);
                    }

                    break;

                case LinkKind.File:
                {
                    try
                    {
                        var path = await LinkOpener.DownloadAsync(url);
                        _controller?.WriteLog($"[app] Downloaded {Path.GetFileName(path)} to {path}");
                        if (LinkOpener.IsSafeToOpenAfterDownload(path))
                        {
                            LinkOpener.OpenFile(path);
                        }
                    }
                    catch (HttpRequestException)
                    {
                        // Some sites refuse non-browser clients (e.g. bot protection):
                        // hand the link to the browser, which will download/open it there.
                        _controller?.WriteLog($"[app] Direct download failed; opening in browser instead: {url}");
                        LinkOpener.OpenInBrowser(url);
                    }

                    break;
                }

                default:
                    LinkOpener.OpenInBrowser(url);
                    break;
            }
        }
        catch (Exception ex)
        {
            _controller?.AddSystemMessage("Could not open link: " + ex.Message);
        }
    }

    private void BubbleImage_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatImage image })
        {
            ShowImageViewer(image.Thumbnail, "Image");
        }
    }

    private void AttachmentImage_Click(object sender, MouseButtonEventArgs e)
    {
        // The × remove button lives inside the same grid: let its click work alone.
        for (var d = e.OriginalSource as DependencyObject; d is not null && !ReferenceEquals(d, sender); d = VisualTreeHelper.GetParent(d))
        {
            if (d is Button) return;
        }

        if (sender is FrameworkElement { DataContext: PendingImage image })
        {
            ShowImageViewer(image.Thumbnail, image.Name);
        }
    }

    private void ArtifactImage_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ArtifactCard card }) return;
        e.Handled = true;

        try
        {
            var image = ArtifactCardConverter.LoadBitmap(card.FullPath, decodeWidth: 0);
            if (image is null)
            {
                _controller?.AddSystemMessage("Could not open artifact: " + card.RelativePath);
                return;
            }
            ShowImageViewer(image, Path.GetFileName(card.RelativePath));
        }
        catch (Exception ex)
        {
            _controller?.AddSystemMessage("Could not open artifact: " + ex.Message);
        }
    }

    private void ShowImageViewer(ImageSource source, string? title)
    {
        var viewer = new ImageViewerWindow(source, title);
        var owner = Window.GetWindow(this);
        if (owner is not null)
        {
            viewer.Owner = owner;
            viewer.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        viewer.Show();
    }

    private void CopyTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            _controller?.AddSystemMessage("Could not copy text: " + ex.Message);
        }
    }

    /// <summary>The element a context menu was opened on (its DataContext is the message/image).</summary>
    private static FrameworkElement? GetMenuPlacementTarget(object sender) =>
        (sender as MenuItem)?.Parent is ContextMenu menu
            ? menu.PlacementTarget as FrameworkElement
            : null;

    private static RichTextBox? FindMessageTextBox(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is RichTextBox richTextBox && richTextBox.Name == "MessageTextBlock")
        {
            return richTextBox;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindMessageTextBox(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }

        return null;
    }

    private void Chat_DragOver(object sender, DragEventArgs e)
    {
        var hasFiles = !IsComposerGated && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        SetDragHighlight(hasFiles);
        e.Handled = true;
    }

    private void Chat_DragLeave(object sender, DragEventArgs e) => SetDragHighlight(false);

    private void Chat_Drop(object sender, DragEventArgs e)
    {
        SetDragHighlight(false);

        if (_controller is null || IsComposerGated) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;

        foreach (var path in paths)
        {
            _controller.AttachFile(path, showErrors: true);
        }

        e.Handled = true;
    }
}

/// <summary>One generated-image artifact card in an assistant bubble.</summary>
public sealed class ArtifactCard
{
    public ArtifactCard(string relativePath, string fullPath, BitmapImage thumbnail)
    {
        RelativePath = relativePath;
        FullPath = fullPath;
        Thumbnail = thumbnail;
    }

    public string RelativePath { get; }
    public string FullPath { get; }
    public BitmapImage Thumbnail { get; }
}

/// <summary>
/// Finds compact [artifact:<id>] <relativePath> references in assistant message text and
/// turns kind "image" entries into cards loaded from AppSettings.ArtifactsFolder.
/// </summary>
public sealed class ArtifactCardConverter : IMultiValueConverter
{
    private static readonly Regex ArtifactRegex = new(
        @"\[artifact:(?<id>[0-9A-Fa-f]+)\]\s+(?<path>[^\s()]+)",
        RegexOptions.Compiled);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[1] is true || values[0] is not string text || text.Length == 0)
            return Array.Empty<ArtifactCard>();

        var root = ChatView.ArtifactsRoot;
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(AppContext.BaseDirectory, "Artifacts");

        List<ArtifactCard>? cards = null;
        foreach (Match match in ArtifactRegex.Matches(text))
        {
            var relative = match.Groups["path"].Value;
            if (!relative.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) continue;

            var fullPath = ResolveArtifactPath(root, relative);
            if (fullPath is null) continue;

            var thumbnail = LoadBitmap(fullPath, decodeWidth: 320);
            if (thumbnail is null) continue;

            cards ??= new List<ArtifactCard>();
            if (cards.Any(c => string.Equals(c.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))) continue;
            cards.Add(new ArtifactCard(relative, fullPath, thumbnail));
        }

        return cards is null ? Array.Empty<ArtifactCard>() : cards;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    internal static BitmapImage? LoadBitmap(string fullPath, int decodeWidth)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
            image.UriSource = new Uri(fullPath, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveArtifactPath(string root, string relativePath)
    {
        try
        {
            var rootFull = Path.GetFullPath(root.Trim());
            var prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }
}
