using System.Windows;
using System.Windows.Input;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>Modal Allow/Deny prompt shown before any mutating tool runs.</summary>
public partial class ConfirmDialog : Window
{
    private bool _allowed;

    private ConfirmDialog(string title, string detail)
    {
        InitializeComponent();
        TitleText.Text = title;
        DetailText.Text = detail;
        SourceInitialized += (_, _) => WindowTheme.EnableDarkTitleBar(this);
    }

    public static bool Ask(Window owner, string title, string detail)
    {
        var dialog = new ConfirmDialog(title, detail) { Owner = owner };
        dialog.ShowDialog();
        return dialog._allowed;
    }

    private void Allow_Click(object sender, RoutedEventArgs e)
    {
        _allowed = true;
        Close();
    }

    private void Deny_Click(object sender, RoutedEventArgs e)
    {
        _allowed = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Enter allows, Esc denies - handled in the tunnel phase at window level, so
        // it works no matter which button/control currently has focus.
        if (e.Key is Key.Enter or Key.Return)
        {
            _allowed = true;
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Escape)
        {
            _allowed = false;
            e.Handled = true;
            Close();
        }
    }
}
