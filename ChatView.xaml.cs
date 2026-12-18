using System;
using System.Collections.Specialized;
using System.Linq;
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
using Microsoft.Win32;

namespace LocalAiServer;

/// <summary>
/// The chat UI (header, messages, composer). The main window and the quick-chat
/// popup each host one instance bound to the same <see cref="ChatController"/>,
/// so both are live mirrors of the same conversation.
/// </summary>
public partial class ChatView : UserControl
{
    private static readonly Brush DragOverBrush = new SolidColorBrush(Color.FromRgb(0xED, 0xED, 0xED));

    // Agent-deadline countdown colours, matching WarningBrush / LabelBrush in App.xaml.
    private static readonly Brush DeadlineNormalBrush = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E));
    private static readonly Brush DeadlineWarningBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0xA6, 0x23));

    private ChatController? _controller;
    private bool _syncingInput;
    private bool _noEngineInstalled;
    private bool _scrollQueued;
    private readonly DispatcherTimer _agentDeadlineTimer;
    private readonly DispatcherTimer _mediaHintTimer;

    public ChatView()
    {
        InitializeComponent();
        _agentDeadlineTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _agentDeadlineTimer.Tick += (_, _) => UpdateAgentDeadlineText();
        _mediaHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _mediaHintTimer.Tick += (_, _) => { MediaHint.Visibility = Visibility.Collapsed; _mediaHintTimer.Stop(); };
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
    /// True when no local AI engine (Basalt / llama.cpp / Ollama) is installed on
    /// this PC. The composer and the header Export/Clear buttons stay disabled and
    /// the centered notice tells the user to install an engine (see About).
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
                "Install Basalt, llama.cpp or Ollama, then press Re-check in the main window: full steps are in About (☰ menu).";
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
        ComposerBorder.BorderBrush = highlighted
            ? DragOverBrush
            : (Brush)FindResource("BorderBrush");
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

    private void Messages_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyHint();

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
        var gated = IsComposerGated;
        var streaming = _controller?.IsStreaming == true;
        SendBtn.IsEnabled = !gated && !streaming;
    }

    private void UpdateServerRunningUi()
    {
        var gated = IsComposerGated;

        // Don't cover an existing transcript with the "Begin service..." notice; keep it
        // for the empty-chat case (and always while starting, which is transient).
        var starting = _controller is { IsServerStarting: true };
        var showStoppedHint = gated && (starting || (_controller is null || _controller.Messages.Count == 0));
        ServerStoppedHint.Visibility = showStoppedHint ? Visibility.Visible : Visibility.Collapsed;

        // Gate the individual composer controls instead of the whole border so the
        // (dimmed but clickable) mic button stays usable even while gated.
        InputBox.IsEnabled = !gated;
        InputPlaceholder.Opacity = gated ? 0.5 : 1.0;
        AttachmentList.IsEnabled = !gated;
        // Read-replies-aloud toggle stays clickable even while the composer is
        // gated, mirroring the browser chat speak button (default off).
        SpeakBtn.IsEnabled = true;
        CamBtn.IsEnabled = !gated;
        StopBtn.IsEnabled = !gated;
        // MicBtn stays enabled (dimmed) by design.
        UpdateSendEnabled();

        // With no engine installed there is nothing to export or clear usefully.
        ExportChatBtn.IsEnabled = !_noEngineInstalled;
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

    private void Stop_Click(object sender, RoutedEventArgs e) => _controller?.Stop();

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        // Desktop dictation is not wired in this build; keep the button clickable
        // but dimmed, with an explanatory hint so the layout matches browser chat.
        MicBtn.ToolTip = "Voice input is available in browser chat (needs HTTPS).";
        MediaHint.Text = MicBtn.ToolTip as string ?? string.Empty;
        MediaHint.Visibility = Visibility.Visible;
        _mediaHintTimer.Stop();
        _mediaHintTimer.Start();
    }

    private void Cam_Click(object sender, RoutedEventArgs e)
    {
        CamBtn.IsEnabled = false;
        CamBtn.ToolTip = "Camera capture is available in browser chat (needs HTTPS).";
    }

    private void UpdateStreamingUi()
    {
        // Single composer button: Send normally, Stop while a reply is running
        // (it stays enabled during streaming so the task can be interrupted;
        // the composer border gating still disables it when the server is down).
        var streaming = _controller?.IsStreaming == true;
        SendBtn.Content = "Send";
        UpdateSendEnabled();
        StopBtn.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;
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

        var seconds = (int)Math.Ceiling(_controller.AgentDeadlineRemaining.TotalSeconds);
        AgentDeadlineText.Text =
            $"Timeout in {seconds / 60}:{seconds % 60:00} if no progress (completing a step resets it)";
        AgentDeadlineText.Foreground = seconds <= 10 ? DeadlineWarningBrush : DeadlineNormalBrush;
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

    private void ExportChat_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;

        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
        {
            Title = "Export conversation",
            Filter = "Text files|*.txt|All files|*.*",
            FileName = AppInfo.ChatExportFileName,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };

        // Keep the quick-chat popup from hiding itself when this modal takes focus.
        (owner as QuickChatWindow)?.BeginModal();
        try
        {
            if (dialog.ShowDialog(owner) != true) return;

            try
            {
                File.WriteAllText(dialog.FileName, _controller.BuildExportText());
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            (owner as QuickChatWindow)?.EndModal();
        }
    }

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
        CopyTextToClipboard(string.IsNullOrWhiteSpace(selected) ? message.Text : selected);
    }

    private void CopyMessageText_Click(object sender, RoutedEventArgs e)
    {
        if (GetMenuPlacementTarget(sender)?.DataContext is ChatMessage message)
        {
            CopyTextToClipboard(message.Text);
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
