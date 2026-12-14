using System;
using System.Drawing;
using LocalAiServer.Services;
using WinForms = System.Windows.Forms;

namespace LocalAiServer;

/// <summary>
/// Tray icon: single left-click toggles the quick-chat popup, double-click
/// restores the main window, right-click opens the menu with Exit.
/// A single click has to wait out the double-click interval (see MouseClick),
/// so the popup appears after a short beat instead of flashing on double-click.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _toggleItem;
    private readonly WinForms.ToolStripMenuItem _quickChatItem;
    private readonly WinForms.Timer _singleClickTimer;
    private ServerState _state = ServerState.Stopped;
    private bool _engineAvailable = true;
    private bool _remoteMode;
    private DateTime _lastDoubleClickUtc = DateTime.MinValue;
    private bool _disposed;

    /// <summary>Double left-click (or the "Open" menu item): show the main window.</summary>
    public event Action? OpenRequested;

    /// <summary>Single left-click: toggle the quick-chat popup.</summary>
    public event Action? QuickChatToggleRequested;

    public event Action? ExitRequested;

    public event Action? StartServerRequested;

    public event Action? StopServerRequested;

    public TrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();

        var openItem = new WinForms.ToolStripMenuItem("Open LocalAiServer", null, (_, _) => OpenRequested?.Invoke())
        {
            Font = new Font(menu.Font, FontStyle.Bold)
        };

        _toggleItem = new WinForms.ToolStripMenuItem("Start server", null, (_, _) =>
        {
            if (_state is ServerState.Running or ServerState.Starting)
            {
                StopServerRequested?.Invoke();
            }
            else
            {
                StartServerRequested?.Invoke();
            }
        });
        var exitItem = new WinForms.ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke());

        _quickChatItem = new WinForms.ToolStripMenuItem("Quick chat", null, (_, _) => QuickChatToggleRequested?.Invoke());

        menu.Items.Add(openItem);
        menu.Items.Add(_quickChatItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "Local AI Server - stopped",
            Visible = true,
            ContextMenuStrip = menu
        };

        // Single left-click toggles quick chat, but only after the double-click
        // interval passes with no second click; a double-click opens the main
        // window instead. The extra timestamp guard covers event orderings
        // where the second MouseClick arrives after MouseDoubleClick.
        var doubleClickInterval = TimeSpan.FromMilliseconds(
            Math.Clamp(WinForms.SystemInformation.DoubleClickTime, 200, 1000));
        _singleClickTimer = new WinForms.Timer
        {
            Interval = (int)doubleClickInterval.TotalMilliseconds
        };
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer.Stop();
            QuickChatToggleRequested?.Invoke();
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button != WinForms.MouseButtons.Left) return;
            if (DateTime.UtcNow - _lastDoubleClickUtc <= doubleClickInterval + TimeSpan.FromMilliseconds(150)) return;

            _singleClickTimer.Stop();
            _singleClickTimer.Start();
        };

        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button != WinForms.MouseButtons.Left) return;
            _lastDoubleClickUtc = DateTime.UtcNow;
            _singleClickTimer.Stop();
            OpenRequested?.Invoke();
        };
    }

    /// <summary>
    /// Reflects engine detection: with no local AI engine installed, the Start/Stop
    /// and Quick chat tray items are disabled so nothing looks usable.
    /// </summary>
    public void SetEngineAvailable(bool available)
    {
        _engineAvailable = available;
        _toggleItem.Enabled = available && !_remoteMode;
        _quickChatItem.Enabled = available;
        SetStatus(_state);
    }

    /// <summary>Remote mode: chat works without the local server, so Start/Stop is not offered.</summary>
    public void SetRemoteMode(bool remote)
    {
        _remoteMode = remote;
        _toggleItem.Enabled = !remote && _engineAvailable;
        SetStatus(_state);
    }

    public void SetStatus(ServerState state)
    {
        _state = state;

        if (_remoteMode)
        {
            _toggleItem.Text = "Remote API in use (no local server needed)";
            _toggleItem.Enabled = false;
            _quickChatItem.Enabled = true;
            _notifyIcon.Text = "Local AI Server - remote API mode";
            return;
        }

        if (!_engineAvailable)
        {
            _toggleItem.Text = "Start server (no engine installed)";
            _notifyIcon.Text = "Local AI Server - no AI engine installed";
            return;
        }

        _toggleItem.Text = state is ServerState.Running or ServerState.Starting
            ? "Stop server"
            : "Start server";

        var text = state switch
        {
            ServerState.Running => "Local AI Server - running",
            ServerState.Starting => "Local AI Server - starting...",
            ServerState.Failed => "Local AI Server - error",
            _ => "Local AI Server - stopped"
        };

        // NotifyIcon.Text is limited to 63 characters.
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
    }

    public void ShowBalloon(string title, string message)
    {
        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.BalloonTipIcon = WinForms.ToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(3000);
        }
        catch
        {
            // Balloons are cosmetic only.
        }
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var icon = Icon.ExtractAssociatedIcon(exe);
                if (icon is not null) return icon;
            }
        }
        catch
        {
            // Fall through to the generic icon.
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _singleClickTimer.Stop();
        _singleClickTimer.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
    }
}
