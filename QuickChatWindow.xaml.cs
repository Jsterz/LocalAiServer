using System;
using System.Windows;
using System.Windows.Input;
using LocalAiServer.Services;
using WinForms = System.Windows.Forms;

namespace LocalAiServer;

/// <summary>
/// Borderless quick-chat popup anchored above the system tray (bottom-right
/// corner of the screen the tray/cursor is on). Hosts a headerless
/// <see cref="ChatView"/> bound to the same controller as the main window,
/// so it is an exact mirror of the main chat. Like a search box it hides
/// itself when it loses focus; closing hides it too, and only
/// <see cref="ForceClose"/> really closes it.
/// </summary>
public partial class QuickChatWindow : Window
{
    private bool _forceClose;
    private int _modalOpen;

    public QuickChatWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowTheme.EnableDarkTitleBar(this);
        Deactivated += (_, _) => HideOnFocusLoss();
    }

    /// <summary>The shared chat state (same instance the main window uses).</summary>
    public ChatController? Controller
    {
        get => QuickChatView.Controller;
        set => QuickChatView.Controller = value;
    }

    /// <summary>True when no local AI engine is installed; mirrors the main window's no-engine state.</summary>
    public bool NoEngineInstalled
    {
        get => QuickChatView.NoEngineInstalled;
        set => QuickChatView.NoEngineInstalled = value;
    }

    /// <summary>Positions the popup in the bottom-right of the cursor's screen work area and shows it.</summary>
    public void ShowNearTray()
    {
        var area = WinForms.Screen.FromPoint(WinForms.Cursor.Position).WorkingArea;

        // Never larger than the work area (small screens / big taskbars).
        Width = Math.Min(Width, Math.Max(280, area.Width - 16));
        Height = Math.Min(Height, Math.Max(320, area.Height - 16));

        Left = area.Right - Width - 12;
        Top = area.Bottom - Height - 12;

        if (!IsVisible) Show();
        Activate();
        QuickChatView.FocusInput();
    }

    public void HideQuickChat()
    {
        if (IsVisible) Hide();
    }

    /// <summary>
    /// While a modal dialog owned by this window is open (tool confirmation,
    /// export), losing activation must not hide the popup underneath it.
    /// Callers wrap the dialog in BeginModal/EndModal.
    /// </summary>
    public void BeginModal() => _modalOpen++;

    public void EndModal()
    {
        if (_modalOpen > 0) _modalOpen--;
    }

    private void HideOnFocusLoss()
    {
        if (_forceClose || _modalOpen > 0 || !IsVisible) return;
        // "Keep window on top while a task is running": stay visible (the popup is
        // already topmost) while the agent operates other apps, so plan/activity
        // progress can be watched live. Focus loss is exactly what task window
        // activations cause, so without this the popup vanished moments after sending.
        if (Controller is { IsStreaming: true, KeepWindowOnTopDuringTask: true }) return;
        Hide();
    }

    /// <summary>Really closes the window (app exit), bypassing the hide-on-close behaviour.</summary>
    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceClose) return;
        e.Cancel = true;
        Hide();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }
}
