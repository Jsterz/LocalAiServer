using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LocalAiServer.Services;

/// <summary>
/// Top-level window management (list / activate / move between monitors / maximize /
/// borderless fullscreen) via user32, the pieces an agent task needs to place and
/// fullscreen e.g. a video window on the right monitor. All failures come back as
/// "Error: …" strings for the model; nothing here throws to the caller.
/// </summary>
public static class WindowTools
{
    private sealed record WindowInfo(
        IntPtr Handle, string Title, uint Pid, string ProcessName,
        Rectangle Rect, Rectangle RestoreRect, bool IsMaximized, bool IsMinimized, bool IsActive);

    /// <summary>A window found by the launch auto-locate: title/process plus the monitor it is on.</summary>
    public sealed record LocatedWindow(
        IntPtr Handle, string Title, string ProcessName, uint Pid, string Monitor, string Region);

    private const int SwRestore = 9;
    private const int SwMaximize = 3;
    private const int SwMinimize = 6;
    private const uint GaRoot = 2;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpFrameChanged = 0x0020;
    private const int GwlStyle = -16;
    private const int WsCaption = 0x00C00000;
    private const int WsThickFrame = 0x00040000;
    private const int WsMinimizeBox = 0x00020000;
    private const int WsMaximizeBox = 0x00010000;

    // Saved placement/style for windows we put into borderless fullscreen, so
    // set_window_state(restore) can undo it exactly.
    private static readonly Dictionary<IntPtr, (WindowPlacement Placement, int Style)> FullscreenSaved = new();

    public static string ListWindows()
    {
        try
        {
            var windows = EnumerateWindows();
            if (windows.Count == 0) return "No visible windows with titles were found.";
            var fore = GetForegroundWindow();
            var lines = new List<string>();
            for (var i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                var state = w.IsMinimized ? "minimized" : w.IsMaximized ? "maximized" : "normal";
                // A minimized window's live rect is off-screen; report where it will
                // restore to (the monitor the user actually sees it on) instead.
                var placed = w.IsMinimized ? w.RestoreRect : w.Rect;
                var where = w.IsMinimized
                    ? $"{MonitorLabel(placed)} (minimized: activate_window restores it there)"
                    : MonitorLabel(placed);
                var active = w.Handle == fore ? " [active]" : "";
                // Browsers pop a playing video out into their own small always-on-top
                // window; label it so the agent does not treat it as the page (and does
                // not "fullscreen the video" by fullscreening the browser instead).
                var note = w.Title.Contains("picture-in-picture", StringComparison.OrdinalIgnoreCase) ||
                           w.Title.Contains("picture in picture", StringComparison.OrdinalIgnoreCase)
                    ? " [popped-out video player (picture-in-picture), not the page - use video_fullscreen or return to the watch page]"
                    : "";
                lines.Add($"[{i + 1}] \"{w.Title}\" ({w.ProcessName}, pid {w.Pid}), {state}, on {where}, rect {placed.X},{placed.Y} {placed.Width}x{placed.Height}{active}{note}");
            }
            return "Windows (refer to a window by title; the numbering can change as windows open/close):\n" + string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return "Error listing windows: " + ex.Message;
        }
    }

    /// <summary>Title of the foreground window ("" when there is none); used to spot browser navigation after a click/Enter.</summary>
    public static string ForegroundTitle()
    {
        try
        {
            var handle = GetForegroundWindow();
            if (handle == IntPtr.Zero) return "";
            var length = GetWindowTextLength(handle);
            if (length <= 0) return "";
            var sb = new StringBuilder(length + 1);
            GetWindowText(handle, sb, sb.Capacity);
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Title of a specific window by handle ("" when the handle is gone or unreadable).
    /// A located window's own title is the reliable evidence for a navigation check -
    /// the foreground window may be a different app that took focus while a page loaded.
    /// </summary>
    public static string TitleByHandle(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return "";
            var length = GetWindowTextLength(hwnd);
            if (length <= 0) return "";
            var sb = new StringBuilder(length + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    public static string ActivateWindow(string? window)
    {
        try
        {
            var found = ResolveWindow(window, out var error);
            if (found is null) return error;
            return ActivateResolved(found.Value.Info);
        }
        catch (Exception ex)
        {
            return "Error activating window: " + ex.Message;
        }
    }

    /// <summary>Activates an already-located window by handle (the launch auto-locate knows the exact window).</summary>
    public static string ActivateWindowByHandle(IntPtr handle)
    {
        try
        {
            var info = EnumerateWindows().FirstOrDefault(w => w.Handle == handle);
            if (info is null) return "Error: the located window closed before it could be activated.";
            return ActivateResolved(info);
        }
        catch (Exception ex)
        {
            return "Error activating window: " + ex.Message;
        }
    }

    /// <summary>
    /// The window activate_window would resolve for this title/number, without activating it,
    /// or null. Used to check a browser window's state before the agent restores it.
    /// </summary>
    public static LocatedWindow? FindWindow(string? window)
    {
        try
        {
            var found = ResolveWindow(window, out _);
            return found is null ? null : ToLocated(found.Value.Info);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The visible top-level window at a screen point (the window a click there would hit),
    /// or null. Used to check a click/scroll target before sending input.
    /// </summary>
    public static LocatedWindow? FindWindowAtPoint(int x, int y)
    {
        try
        {
            var handle = WindowFromPoint(new POINT { X = x, Y = y });
            if (handle == IntPtr.Zero) return null;
            var root = GetAncestor(handle, GaRoot);
            if (root != IntPtr.Zero) handle = root;
            return FindWindowByHandle(handle);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The current screen rectangle of a window, or null when it cannot be read.</summary>
    internal static Rectangle? TryGetWindowRect(IntPtr handle)
    {
        try
        {
            if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return null;
            var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            return bounds.Width > 0 && bounds.Height > 0 ? bounds : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Whether the window is minimized right now (false when the handle is gone).</summary>
    public static bool IsWindowMinimized(IntPtr handle)
    {
        try
        {
            return handle != IntPtr.Zero && IsIconic(handle);
        }
        catch
        {
            return false;
        }
    }

    private static string ActivateResolved(WindowInfo w)
    {
        try
        {

            if (w.IsMinimized) ShowWindow(w.Handle, SwRestore);

            // SetForegroundWindow is restricted by Windows; attaching to the target
            // thread's input queue is the standard way around it for our own task.
            var currentThread = GetCurrentThreadId();
            var targetThread = GetWindowThreadProcessId(w.Handle, out _);
            var attached = currentThread != targetThread && AttachThreadInput(currentThread, targetThread, true);
            try
            {
                BringWindowToTop(w.Handle);
                SetForegroundWindow(w.Handle);
            }
            finally
            {
                if (attached) AttachThreadInput(currentThread, targetThread, false);
            }

            Thread.Sleep(80);
            GetWindowRect(w.Handle, out var nowRect);
            var now = Rectangle.FromLTRB(nowRect.Left, nowRect.Top, nowRect.Right, nowRect.Bottom);
            var where = MonitorLabel(now);
            return GetForegroundWindow() == w.Handle
                ? $"Activated \"{w.Title}\" (on {where}) - screenshot that monitor to see it; activating does not move it to the primary monitor."
                : $"Requested activation of \"{w.Title}\" (on {where}), but Windows kept focus elsewhere (foreground restrictions). It was brought to the top; click it or retry. Screenshot its monitor to check.";
        }
        catch (Exception ex)
        {
            return "Error activating window: " + ex.Message;
        }
    }

    /// <summary>"monitor N" for the display containing the rect's centre (1 = primary, matching screenshot/monitor numbering).</summary>
    private static string MonitorLabel(Rectangle rect)
    {
        var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        var screens = Screen.AllScreens;
        for (var i = 0; i < screens.Length; i++)
        {
            if (screens[i].Bounds.Contains(center)) return $"monitor {i + 1}";
        }
        return "unknown monitor";
    }

    public static string MoveWindow(string? window, string? monitor)
    {
        try
        {
            var found = ResolveWindow(window, out var error);
            if (found is null) return error;
            if (!TryGetMonitorBounds(monitor, out var bounds, out var wa, out var label, out var monError)) return monError;
            var w = found.Value.Info;

            if (w.IsMaximized || w.IsMinimized)
            {
                ShowWindow(w.Handle, SwRestore);
                Thread.Sleep(120);
            }

            GetWindowRect(w.Handle, out var rect);
            var width = Math.Min(Math.Max(rect.Right - rect.Left, 320), wa.Width);
            var height = Math.Min(Math.Max(rect.Bottom - rect.Top, 200), wa.Height);
            if (!SetWindowPos(w.Handle, IntPtr.Zero, wa.X, wa.Y, width, height, SwpNoZOrder | SwpShowWindow))
            {
                return $"Error: SetWindowPos failed for \"{w.Title}\" (Win32 {Marshal.GetLastWin32Error()}).";
            }

            return $"Moved \"{w.Title}\" to {label} (working area {wa.X},{wa.Y} {wa.Width}x{wa.Height}; full display {bounds.Width}x{bounds.Height}).";
        }
        catch (Exception ex)
        {
            return "Error moving window: " + ex.Message;
        }
    }

    public static string SetWindowState(string? window, string? state)
    {
        try
        {
            var found = ResolveWindow(window, out var error);
            if (found is null) return error;
            var w = found.Value.Info;
            var wanted = (state ?? "").Trim().ToLowerInvariant();

            switch (wanted)
            {
                case "maximize":
                case "maximise":
                    ShowWindow(w.Handle, SwMaximize);
                    return $"Maximized \"{w.Title}\".";
                case "minimize":
                case "minimise":
                    ShowWindow(w.Handle, SwMinimize);
                    return $"Minimized \"{w.Title}\".";
                case "restore":
                case "normal":
                    return RestoreWindow(w);
                case "fullscreen":
                case "full_screen":
                case "full-screen":
                    if (FullscreenSaved.ContainsKey(w.Handle)) return RestoreWindow(w);
                    return EnterFullscreen(w);
                default:
                    return $"Error: unknown window state '{state}' (use maximize, restore, minimize or fullscreen).";
            }
        }
        catch (Exception ex)
        {
            return "Error setting window state: " + ex.Message;
        }
    }

    private static string EnterFullscreen(WindowInfo w)
    {
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        GetWindowPlacement(w.Handle, ref placement);
        var style = GetWindowLong(w.Handle, GwlStyle);
        FullscreenSaved[w.Handle] = (placement, style);

        var center = new Point(w.Rect.X + w.Rect.Width / 2, w.Rect.Y + w.Rect.Height / 2);
        var screen = Screen.FromPoint(center);
        var b = screen.Bounds;

        var newStyle = style & ~(WsCaption | WsThickFrame | WsMinimizeBox | WsMaximizeBox);
        SetWindowLong(w.Handle, GwlStyle, newStyle);
        SetWindowPos(w.Handle, new IntPtr(-1), b.X, b.Y, b.Width, b.Height,
            SwpShowWindow | SwpFrameChanged);
        return $"\"{w.Title}\" is now fullscreen (borderless, covering {screen.DeviceName} {b.Width}x{b.Height}). Call set_window_state(restore) to undo." +
               " This makes the WINDOW borderless; if a video is playing, it does not enlarge the video player itself - call video_fullscreen for the video's own fullscreen.";
    }

    private static string RestoreWindow(WindowInfo w)
    {
        if (FullscreenSaved.TryGetValue(w.Handle, out var saved))
        {
            FullscreenSaved.Remove(w.Handle);
            SetWindowLong(w.Handle, GwlStyle, saved.Style);
            var placement = saved.Placement;
            SetWindowPlacement(w.Handle, ref placement);
            SetWindowPos(w.Handle, IntPtr.Zero, 0, 0, 0, 0,
                SwpShowWindow | SwpFrameChanged | 0x0001 /*SWP_NOMOVE*/ | 0x0002 /*SWP_NOSIZE*/);
            return $"Restored \"{w.Title}\" from fullscreen.";
        }

        ShowWindow(w.Handle, SwRestore);
        return $"Restored \"{w.Title}\".";
    }

    // ---- Resolution helpers -------------------------------------------------

    private readonly struct Resolved
    {
        public Resolved(WindowInfo info, int index) { Info = info; Index = index; }
        public WindowInfo Info { get; }
        public int Index { get; }
    }

    private static Resolved? ResolveWindow(string? window, out string error)
    {
        error = "";
        var query = (window ?? "").Trim().Trim('"');
        var windows = EnumerateWindows();
        if (windows.Count == 0)
        {
            error = "Error: no visible windows with titles were found.";
            return null;
        }
        if (query.Length == 0)
        {
            error = "Error: specify a window (title text, or its number from list_windows).";
            return null;
        }

        // 1-based number from list_windows.
        if (int.TryParse(query, out var number) && number >= 1 && number <= windows.Count)
        {
            return new Resolved(windows[number - 1], number - 1);
        }

        var fore = GetForegroundWindow();
        WindowInfo? best = null;
        var bestScore = -1;
        var bestIndex = -1;
        for (var i = 0; i < windows.Count; i++)
        {
            var title = windows[i].Title;
            var score =
                string.Equals(title, query, StringComparison.OrdinalIgnoreCase) ? 100 :
                title.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 50 :
                title.Contains(query, StringComparison.OrdinalIgnoreCase) ? 25 :
                windows[i].ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ? 10 :
                -1;
            if (score <= 0) continue;
            if (windows[i].Handle == fore) score += 5;
            if (score > bestScore)
            {
                best = windows[i];
                bestScore = score;
                bestIndex = i;
            }
        }

        if (best is null)
        {
            error = $"Error: no window matching \"{query}\" was found. Call list_windows to see the open windows.";
            return null;
        }

        return new Resolved(best, bestIndex);
    }

    private static bool TryGetMonitorBounds(string? monitor, out Rectangle bounds, out Rectangle workingArea, out string label, out string error)
    {
        bounds = Rectangle.Empty;
        workingArea = Rectangle.Empty;
        label = "";
        error = "";
        var spec = (monitor ?? "primary").Trim().ToLowerInvariant();
        var screens = Screen.AllScreens;

        Screen? screen = null;
        if (spec is "primary" or "main" or "")
        {
            screen = Screen.PrimaryScreen ?? (screens.Length > 0 ? screens[0] : null);
            label = "the primary monitor";
        }
        else if (spec is "virtual" or "all")
        {
            error = "Error: move_window needs one monitor ('primary', '1', '2', …), not 'virtual'.";
            return false;
        }
        else if (TryParseMonitorIndex(spec, out var index))
        {
            if (index < 1 || index > screens.Length)
            {
                error = $"Error: monitor {index} does not exist (this PC has {screens.Length} monitor(s)).";
                return false;
            }
            screen = screens[index - 1];
            label = $"monitor {index} ({screen.DeviceName})";
        }
        else if (spec == "secondary")
        {
            foreach (var s in screens)
            {
                if (!s.Primary) { screen = s; break; }
            }
            screen ??= Screen.PrimaryScreen ?? (screens.Length > 0 ? screens[0] : null);
            label = "the secondary monitor";
        }

        if (screen is null)
        {
            error = "Error: could not determine the monitors on this PC.";
            return false;
        }

        bounds = screen.Bounds;
        workingArea = screen.WorkingArea;
        if (label.Length == 0) label = screen.DeviceName;
        return true;
    }

    /// <summary>Parses "2", "monitor2", "monitor 2", "screen2" into a 1-based monitor number.</summary>
    internal static bool TryParseMonitorIndex(string? spec, out int index)
    {
        index = 0;
        var s = (spec ?? "").Trim().ToLowerInvariant().Replace(" ", "");
        if (s.StartsWith("monitor", StringComparison.Ordinal)) s = s["monitor".Length..];
        else if (s.StartsWith("screen", StringComparison.Ordinal)) s = s["screen".Length..];
        else if (s.StartsWith("display", StringComparison.Ordinal)) s = s["display".Length..];
        return int.TryParse(s, out index);
    }

    private static List<WindowInfo> EnumerateWindows()
    {
        var results = new List<WindowInfo>();
        var fore = GetForegroundWindow();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            var length = GetWindowTextLength(handle);
            if (length <= 0) return true;
            var sb = new StringBuilder(length + 1);
            GetWindowText(handle, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (title.Length == 0) return true;

            GetWindowThreadProcessId(handle, out var pid);
            var processName = "";
            try
            {
                if (pid != 0)
                {
                    using var process = Process.GetProcessById((int)pid);
                    processName = process.ProcessName;
                }
            }
            catch { /* process may have exited */ }

            GetWindowRect(handle, out var rect);
            var windowRect = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            var minimized = IsIconic(handle);
            var restoreRect = windowRect;
            if (minimized)
            {
                // Restore placement tells us the monitor (and position) the window will
                // return to, instead of the off-screen -32000 minimized rect.
                var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
                if (GetWindowPlacement(handle, ref placement))
                {
                    var normal = placement.NormalPosition;
                    restoreRect = Rectangle.FromLTRB(normal.Left, normal.Top, normal.Right, normal.Bottom);
                }
            }

            results.Add(new WindowInfo(
                handle, title, pid, processName,
                windowRect, restoreRect,
                IsZoomed(handle), minimized, handle == fore));
            return true;
        }, IntPtr.Zero);

        // Stable order: numbers must not move when a different window becomes active,
        // or a model that reuses the previous list's number would act on the wrong window.
        return results
            .OrderBy(w => w.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Pid)
            .ThenBy(w => w.Handle.ToInt64())
            .ToList();
    }

    /// <summary>Handles of the top-level windows open right now, for spotting a popup a click opened.</summary>
    public static HashSet<IntPtr> SnapshotHandles()
    {
        var handles = new HashSet<IntPtr>();
        try
        {
            foreach (var window in EnumerateWindows()) handles.Add(window.Handle);
        }
        catch
        {
            // Best effort: a failure just means no popup note.
        }

        return handles;
    }

    /// <summary>
    /// Note for the model when the last click/Enter opened a new window (usually an ad or
    /// popup), or an empty string when nothing new appeared. Compares window handles, so a
    /// page that only changed its title is not mistaken for a popup.
    /// </summary>
    public static string NewWindowNote(HashSet<IntPtr> before)
    {
        try
        {
            var opened = EnumerateWindows()
                .Where(window => !before.Contains(window.Handle))
                .Select(window => $"\"{window.Title}\" ({window.ProcessName})")
                .Take(3)
                .ToList();
            return opened.Count == 0
                ? ""
                : "\nNote: a new window appeared after that action: " + string.Join(", ", opened) +
                  ". If you did not intend to open it, it is probably an ad/popup: go back to the site window with list_windows + activate_window and do not click or type inside it (close it with ctrl+w only if it is the active window).";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Best new window (handle not in <paramref name="before"/>) for the launch auto-locate:
    /// prefers the launched pid, then the launched process name, then the foreground window.
    /// </summary>
    public static LocatedWindow? FindNewWindow(HashSet<IntPtr> before, int? pid, string? processName)
    {
        try
        {
            var candidates = EnumerateWindows().Where(w => !before.Contains(w.Handle)).ToList();
            return PickLocated(candidates, pid, processName);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Existing window of a launched process (e.g. a browser that reused its window for the
    /// URL instead of opening a new one), preferring the foreground/active one. This is the
    /// first (best) of <see cref="FindWindowsByProcess"/>.
    /// </summary>
    public static LocatedWindow? FindWindowByProcess(string? processName)
    {
        var windows = FindWindowsByProcess(processName);
        return windows.Count == 0 ? null : windows[0];
    }

    /// <summary>
    /// Every visible top-level window whose process matches <paramref name="processName"/>
    /// (".exe" and case insensitive), best candidate first with the same ordering
    /// <see cref="FindWindowByProcess"/> uses (launched pid, then process name, then the
    /// active window; minimized windows last). Empty when the name is blank or nothing
    /// matches. Callers that need "the one browser window" must treat more than one match
    /// as ambiguous.
    /// </summary>
    public static IReadOnlyList<LocatedWindow> FindWindowsByProcess(string? processName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(processName)) return Array.Empty<LocatedWindow>();
            var wanted = NormalizeProcessName(processName);
            var candidates = EnumerateWindows()
                .Where(w => NormalizeProcessName(w.ProcessName) == wanted)
                .ToList();
            return RankLocated(candidates, null, processName).Select(ToLocated).ToList();
        }
        catch
        {
            return Array.Empty<LocatedWindow>();
        }
    }

    /// <summary>The foreground (active) window handle, or <see cref="IntPtr.Zero"/> when none/unreadable.</summary>
    public static IntPtr ForegroundHandle()
    {
        try
        {
            return GetForegroundWindow();
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// A located window for <paramref name="hwnd"/> when that handle is still one of the
    /// visible titled windows (title/process/region refreshed), or null when it closed or is
    /// no longer a top-level window. Used to validate a remembered browser window.
    /// </summary>
    public static LocatedWindow? FindWindowByHandle(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return null;
            var info = EnumerateWindows().FirstOrDefault(w => w.Handle == hwnd);
            return info is null ? null : ToLocated(info);
        }
        catch
        {
            return null;
        }
    }

    private static LocatedWindow? PickLocated(List<WindowInfo> candidates, int? pid, string? processName)
    {
        if (candidates.Count == 0) return null;
        var ranked = RankLocated(candidates, pid, processName);
        return ranked.Count == 0 ? null : ToLocated(ranked[0]);
    }

    /// <summary>
    /// The candidates ordered best first (stable for equal scores). Shared by the single
    /// pick (<see cref="PickLocated"/>) and the full list (<see cref="FindWindowsByProcess"/>),
    /// so both agree on which window is "best".
    /// </summary>
    private static List<WindowInfo> RankLocated(List<WindowInfo> candidates, int? pid, string? processName)
    {
        if (candidates.Count == 0) return candidates;
        var wanted = string.IsNullOrWhiteSpace(processName) ? "" : NormalizeProcessName(processName);
        return candidates
            .Select((window, index) => (Window: window, Index: index, Score: LocatedScore(window, pid, wanted)))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Select(x => x.Window)
            .ToList();
    }

    private static int LocatedScore(WindowInfo w, int? pid, string wanted)
    {
        var score = 0;
        if (pid is { } launched && w.Pid == (uint)launched) score += 100;
        if (wanted.Length > 0 && NormalizeProcessName(w.ProcessName) == wanted) score += 50;
        if (w.IsActive) score += 10;
        if (w.IsMinimized) score -= 5;
        return score;
    }

    private static string NormalizeProcessName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^4];
        return trimmed.ToLowerInvariant();
    }

    private static LocatedWindow ToLocated(WindowInfo w)
    {
        var placed = w.IsMinimized ? w.RestoreRect : w.Rect;
        var monitor = MonitorLabel(placed);
        return new LocatedWindow(w.Handle, w.Title, w.ProcessName, w.Pid, monitor, RegionFromMonitorLabel(monitor));
    }

    /// <summary>"monitor 2" -> "2" (a region PcTools.GetScreenBounds understands); anything else -> "primary".</summary>
    private static string RegionFromMonitorLabel(string label)
    {
        const string prefix = "monitor ";
        if (label.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(label[prefix.Length..], out var index) && index >= 1)
        {
            return index.ToString();
        }
        return "primary";
    }

    // ---- Win32 --------------------------------------------------------------

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr param);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public POINT MinPosition;
        public POINT MaxPosition;
        public RECT NormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr handle, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr handle, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr handle, int index, int newLong);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr handle, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr handle, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachFlag);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
