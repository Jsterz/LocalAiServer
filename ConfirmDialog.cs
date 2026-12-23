using System;
using System.Windows;
using System.Windows.Input;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>Result of a confirmation dialog: Deny cancels, Approve confirms the primary action, Everything confirms the optional full/destructive action.</summary>
public enum ConfirmResult
{
    Deny,
    Approve,
    Everything
}

/// <summary>
/// Modal Allow/Deny prompt shown before any mutating tool runs. Restore defaults can
/// opt into a third "Everything" button between Deny and Approve; Enter always picks
/// Approve and Esc always picks Deny.
/// </summary>
public partial class ConfirmDialog : Window
{
    private ConfirmResult _result = ConfirmResult.Deny;

    private ConfirmDialog(
        string title,
        string detail,
        bool showEverything,
        string approveText,
        string denyText)
    {
        InitializeComponent();
        TitleText.Text = title;
        DetailText.Text = detail;
        ApproveButton.Content = approveText;
        DenyButton.Content = denyText;
        EverythingButton.Visibility = showEverything ? Visibility.Visible : Visibility.Collapsed;
        SourceInitialized += (_, _) => WindowTheme.ApplyTitleBar(this);
    }

    public static ConfirmResult Ask(
        Window owner,
        string title,
        string detail,
        bool showEverything = false,
        string approveText = "Approve (Enter)",
        string denyText = "Deny (Esc)")
    {
        // Capture the window that owned focus before the modal dialog: closing the dialog
        // must not leave focus on this app's chat/owner window for the caller's next input.
        var foregroundBefore = WindowTools.ForegroundHandle();
        var dialog = new ConfirmDialog(title, detail, showEverything, approveText, denyText) { Owner = owner };
        WindowSettings.ApplyAlwaysOnTop(dialog);
        dialog.ShowDialog();
        if (foregroundBefore != IntPtr.Zero &&
            WindowTools.ForegroundHandle() != foregroundBefore &&
            WindowTools.FindWindowByHandle(foregroundBefore) is not null)
        {
            WindowTools.ActivateWindowByHandle(foregroundBefore);
        }
        return dialog._result;
    }

    private void Approve_Click(object sender, RoutedEventArgs e)
    {
        _result = ConfirmResult.Approve;
        Close();
    }

    private void Everything_Click(object sender, RoutedEventArgs e)
    {
        _result = ConfirmResult.Everything;
        Close();
    }

    private void Deny_Click(object sender, RoutedEventArgs e)
    {
        _result = ConfirmResult.Deny;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Enter approves the primary (settings-only) action, Esc denies - handled in the
        // tunnel phase at window level, so it works no matter which button has focus.
        // Everything is mouse-only so the destructive permission-clearing choice is never
        // triggered by a default key press.
        if (e.Key is Key.Enter or Key.Return)
        {
            _result = ConfirmResult.Approve;
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Escape)
        {
            _result = ConfirmResult.Deny;
            e.Handled = true;
            Close();
        }
    }
}
