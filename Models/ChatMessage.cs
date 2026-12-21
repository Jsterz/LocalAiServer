using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media.Imaging;

namespace LocalAiServer.Models;

public enum ChatRole
{
    User,
    Assistant
}

/// <summary>An image that was attached to a chat message.</summary>
public sealed class ChatImage
{
    public ChatImage(string dataUri, BitmapImage thumbnail)
    {
        DataUri = dataUri;
        Thumbnail = thumbnail;
    }

    /// <summary>data:image/png;base64,... - what gets sent to Basalt.</summary>
    public string DataUri { get; }

    public BitmapImage Thumbnail { get; }
}

/// <summary>A single bubble in the chat view.</summary>
public sealed class ChatMessage : INotifyPropertyChanged
{
    private string _text;
    private bool _isError;
    private bool _isThinking;
    private string _activity = "";
    private string _status = "";

    public ChatMessage(ChatRole role, string text, int epoch = 0, bool isThinking = false)
    {
        Role = role;
        _text = text;
        _isThinking = isThinking;
        Epoch = epoch;
        Time = DateTime.Now.ToString("HH:mm");
        Images = new ObservableCollection<ChatImage>();
    }

    /// <summary>
    /// Task/conversation epoch this bubble belongs to. The epoch advances when a tool
    /// task ends (finished, failed or paused) or the chat is cleared; it drives old
    /// image-data release and bookkeeping. Ordinary conversation is still carried across
    /// epochs by BuildHistory, while task and notice bubbles are excluded explicitly.
    /// </summary>
    public int Epoch { get; }

    /// <summary>
    /// True for a tool task's prompt/reply (or an oversized turn the engine rejected):
    /// the bubble stays visible on screen and in exports, but is never sent back to the
    /// model. A task's outcome is remembered separately as one compact result record.
    /// </summary>
    public bool IsTaskBubble { get; set; }

    /// <summary>
    /// True for informational app notices (e.g. the "task paused" bubble): visible on
    /// screen, but never part of the model's conversation history.
    /// </summary>
    public bool IsNotice { get; set; }

    public ChatRole Role { get; }

    public string RoleName => Role == ChatRole.User ? "user" : "assistant";

    public string DisplayName => Role == ChatRole.User ? "You" : "Assistant";

    /// <summary>Single-line bubble header ("22:34 · You") so name and time can never overlap.</summary>
    public string Header => $"{Time} · {DisplayName}";

    public bool IsUser => Role == ChatRole.User;

    public bool IsAssistant => Role == ChatRole.Assistant;

    public string Time { get; }

    public ObservableCollection<ChatImage> Images { get; }

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            _text = value;
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(ShowThinking));
            // The first streamed text replaces the thinking indicator.
            if (!string.IsNullOrWhiteSpace(value)) IsThinking = false;
        }
    }

    /// <summary>
    /// True while this bubble is a pending reply that has not produced any text yet
    /// (the model is still thinking / working). Display-only: it is never part of
    /// Text, so it cannot leak into history, export or read-aloud.
    /// </summary>
    public bool IsThinking
    {
        get => _isThinking;
        set
        {
            if (_isThinking == value) return;
            _isThinking = value;
            OnPropertyChanged(nameof(IsThinking));
            OnPropertyChanged(nameof(ShowThinking));
        }
    }

    /// <summary>Whether the animated "Thinking…" indicator shows instead of the (still empty) text.</summary>
    public bool ShowThinking => _isThinking && string.IsNullOrWhiteSpace(_text);

    public bool IsError
    {
        get => _isError;
        set
        {
            if (_isError == value) return;
            _isError = value;
            OnPropertyChanged(nameof(IsError));
        }
    }

    /// <summary>
    /// Live agent activity for this bubble (the set_plan/update_plan checklist, e.g.
    /// "Step 2/5 · Opening YouTube…"). Shown live; for a non-task assistant bubble the
    /// model history may prepend it as "Plan status from the previous attempt" (see
    /// ChatController.BuildHistory).
    /// </summary>
    public string Activity
    {
        get => _activity;
        set
        {
            if (_activity == value) return;
            _activity = value;
            OnPropertyChanged(nameof(Activity));
            OnPropertyChanged(nameof(HasActivity));
        }
    }

    public bool HasActivity => !string.IsNullOrWhiteSpace(_activity);

    /// <summary>
    /// Factual status of the last executed action (e.g. "✓ open_url: page loaded and settled
    /// - Title"). Display-only, except that the last action is copied into a failed task's
    /// continuation summary (see ChatController.BuildContinuationSummary).
    /// </summary>
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(HasStatus));
        }
    }

    public bool HasStatus => !string.IsNullOrWhiteSpace(_status);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>An image waiting in the composer, not yet sent.</summary>
public sealed class PendingImage
{
    public required string DataUri { get; init; }
    public required BitmapImage Thumbnail { get; init; }
    public required string Name { get; init; }
}

/// <summary>One turn of conversation handed to the HTTP client.</summary>
public sealed record ChatTurn(string Role, string Text, IReadOnlyList<string> Images);
