using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;

namespace LocalAiServer.Services;

/// <summary>Placed state of an app window as reported by the app monitor.</summary>
internal enum AppWindowState
{
    Normal,
    Minimized,
    Maximized,
    Fullscreen,
}

/// <summary>One app window annotated with its state, monitor and memory use.</summary>
internal sealed record AppWindowInfo(
    IntPtr Handle,
    string Title,
    string ProcessName,
    uint Pid,
    AppWindowState State,
    Rectangle Bounds,
    int MonitorNumber,
    string MonitorLabel,
    bool Active,
    bool IsTaskWindow,
    long WorkingSetBytes);

/// <summary>A point-in-time snapshot of all app windows.</summary>
internal sealed record AppMonitorSnapshot(DateTime TakenAt, IReadOnlyList<AppWindowInfo> Windows);

/// <summary>
/// Live "task manager" view of the open app windows: classifies each window's state,
/// resolves the monitor it is placed on (restore monitor when minimized), surfaces the
/// task's own window and orders everything so the task/active windows come first.
/// </summary>
internal static class SystemAppMonitor
{
    internal static AppMonitorSnapshot Build(
        IEnumerable<WindowTools.WindowInfo> windows,
        IReadOnlyList<DisplayInfo> layout,
        IntPtr taskWindowHandle,
        DateTime takenAt)
    {
        var built = new List<AppWindowInfo>();
        foreach (var w in windows)
        {
            var state =
                w.IsMinimized ? AppWindowState.Minimized :
                w.IsFullscreen ? AppWindowState.Fullscreen :
                w.IsMaximized ? AppWindowState.Maximized :
                AppWindowState.Normal;
            var placed = w.IsMinimized ? w.RestoreRect : w.Rect;
            var display = DisplayLayout.FindAt(placed, layout);
            built.Add(new AppWindowInfo(
                w.Handle,
                w.Title,
                w.ProcessName,
                w.Pid,
                state,
                placed,
                display?.MonitorNumber ?? 0,
                display is null ? "unknown monitor" : DisplayLayout.Label(display),
                w.IsActive,
                taskWindowHandle != IntPtr.Zero && w.Handle == taskWindowHandle,
                w.WorkingSetBytes));
        }

        var ordered = built
            .OrderByDescending(w => w.IsTaskWindow)
            .ThenByDescending(w => w.Active)
            .ThenBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Pid)
            .ToList();
        return new AppMonitorSnapshot(takenAt, ordered);
    }

    internal static AppMonitorSnapshot Capture(IntPtr taskWindowHandle = default)
    {
        try
        {
            return Build(
                WindowTools.SnapshotAll(),
                DisplayLayout.DescribeAll(),
                taskWindowHandle,
                DateTime.Now);
        }
        catch
        {
            return new AppMonitorSnapshot(DateTime.Now, Array.Empty<AppWindowInfo>());
        }
    }

    internal static string Format(AppMonitorSnapshot snapshot, int maxWindows = 8, int maxChars = 1200)
    {
        var header = $"App monitor (task manager, live): {snapshot.Windows.Count} app window(s).";
        if (snapshot.Windows.Count == 0) return header;

        var count = snapshot.Windows.Count;
        var sb = new StringBuilder(header);
        var limit = Math.Max(0, Math.Min(maxWindows, count));
        var shown = 0;
        for (var i = 0; i < limit; i++)
        {
            var line = FormatLine(snapshot.Windows[i]);
            // Room needed after appending this line: the suffix for the windows that
            // would still be hidden after it (none when it is the last window).
            var hiddenAfterAppend = count - (i + 1);
            var appendRoom = hiddenAfterAppend > 0 ? 1 + Suffix(hiddenAfterAppend).Length : 0;
            // Room needed if this line is omitted instead: the suffix reports count - i
            // windows, so reserve that now or omitting the line could overflow.
            var omitRoom = 1 + Suffix(count - i).Length;
            if (sb.Length + 1 + line.Length + Math.Max(appendRoom, omitRoom) > maxChars) break;
            sb.Append('\n').Append(line);
            shown++;
        }

        if (shown < count)
        {
            var suffix = "\n" + Suffix(count - shown);
            if (sb.Length + suffix.Length <= maxChars)
            {
                sb.Append(suffix);
            }
            else
            {
                // Last resort: never exceed maxChars (guaranteed for maxChars >= 200).
                var room = Math.Max(0, maxChars - sb.Length);
                if (room > 0) sb.Append(suffix.AsSpan(0, Math.Min(room, suffix.Length)));
            }
        }

        if (sb.Length > maxChars) sb.Length = Math.Max(0, maxChars);
        return sb.ToString();
    }

    private static string Suffix(int remaining) =>
        $"\u2026 (+{remaining} more; call app_monitor for more)";

    internal static string DescribeForTool(string? filter, int limit)
    {
        if (limit <= 0) limit = 12;
        else limit = Math.Clamp(limit, 1, 50);

        var snap = Capture(PcTools.ResolveTaskWindowHandle());
        var query = (filter ?? "").Trim();
        var matches = query.Length == 0
            ? snap.Windows.ToList()
            : snap.Windows.Where(w =>
                w.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        if (matches.Count == 0)
        {
            return query.Length == 0
                ? "App monitor: no visible app windows."
                : $"App monitor: no app windows matched \"{query}\".";
        }

        var shown = Math.Min(limit, matches.Count);
        var sb = new StringBuilder();
        sb.Append($"App monitor (task manager, live): showing {shown} of {matches.Count} matching app window(s) [{snap.Windows.Count} open]:");
        for (var i = 0; i < shown; i++)
        {
            sb.Append('\n').Append(FormatLine(matches[i]));
        }
        if (shown < matches.Count)
        {
            sb.Append('\n').Append($"\u2026 (+{matches.Count - shown} more matching windows; raise limit)");
        }
        return sb.ToString();
    }

    internal static IReadOnlyList<string> Diff(AppMonitorSnapshot before, AppMonitorSnapshot after)
    {
        var changes = new List<string>();
        var beforeByHandle = new Dictionary<IntPtr, AppWindowInfo>();
        foreach (var w in before.Windows) beforeByHandle[w.Handle] = w;
        var afterByHandle = new Dictionary<IntPtr, AppWindowInfo>();
        foreach (var w in after.Windows) afterByHandle[w.Handle] = w;

        foreach (var w in after.Windows)
        {
            if (beforeByHandle.ContainsKey(w.Handle)) continue;
            changes.Add($"new window \"{w.Title}\" ({w.ProcessName}, pid {w.Pid}): {State(w.State)} on {w.MonitorLabel}, rect {w.Bounds.X},{w.Bounds.Y} {w.Bounds.Width}x{w.Bounds.Height}");
        }

        foreach (var w in after.Windows)
        {
            if (!beforeByHandle.TryGetValue(w.Handle, out var old)) continue;
            var parts = new List<string>();
            if (old.State != w.State)
            {
                parts.Add($"state {State(old.State)} \u2192 {State(w.State)}");
            }
            var monitorChanged = old.MonitorNumber != w.MonitorNumber;
            if (monitorChanged)
            {
                parts.Add($"moved from {old.MonitorLabel} to {w.MonitorLabel}");
            }
            if (Math.Abs(old.Bounds.Width - w.Bounds.Width) > 1 || Math.Abs(old.Bounds.Height - w.Bounds.Height) > 1)
            {
                parts.Add($"resized {old.Bounds.Width}x{old.Bounds.Height} \u2192 {w.Bounds.Width}x{w.Bounds.Height}");
            }
            if (!monitorChanged && (Math.Abs(old.Bounds.X - w.Bounds.X) > 1 || Math.Abs(old.Bounds.Y - w.Bounds.Y) > 1))
            {
                parts.Add($"moved to {w.Bounds.X},{w.Bounds.Y}");
            }
            if (parts.Count > 0)
            {
                changes.Add($"\"{w.Title}\" ({w.ProcessName}): {string.Join(", ", parts)}");
            }
        }

        foreach (var w in before.Windows)
        {
            if (afterByHandle.ContainsKey(w.Handle)) continue;
            changes.Add($"closed \"{w.Title}\" ({w.ProcessName})");
        }

        var beforeActive = before.Windows.FirstOrDefault(w => w.Active);
        var afterActive = after.Windows.FirstOrDefault(w => w.Active);
        if (afterActive is not null && (beforeActive is null || beforeActive.Handle != afterActive.Handle))
        {
            changes.Add($"active window: \"{afterActive.Title}\" ({afterActive.ProcessName})");
        }

        return changes;
    }

    internal static string FormatDelta(AppMonitorSnapshot before, AppMonitorSnapshot after)
    {
        var changes = Diff(before, after);
        if (changes.Count == 0) return "";
        var text = "App monitor changes since your last step: " + string.Join("; ", changes) +
            ". Window views follow their window, so a view_id captured before the change still aims at the same relative spot in the window.";
        if (text.Length > 420) text = text.Substring(0, 419) + "\u2026";
        return text;
    }

    internal static string SummaryForPrompt(int maxWindows = 10, int maxChars = 900)
    {
        try
        {
            return Format(Capture(), maxWindows, maxChars) + "\n" +
                "Window rule: the user (or you) can move, resize or maximize any window at any time, even onto another monitor. " +
                "Window-scoped screenshots follow their window, and any window state/position change is reported at the end of tool results as \"App monitor changes since your last step\".";
        }
        catch
        {
            return "";
        }
    }

    private static string FormatLine(AppWindowInfo w)
    {
        var mem = w.WorkingSetBytes > 0 ? ", " + FormatBytes(w.WorkingSetBytes) : "";
        return $"{(w.IsTaskWindow ? "[task] " : "")}{(w.Active ? "[active] " : "")}\"{w.Title}\" ({w.ProcessName}, pid {w.Pid}{mem}): {State(w.State)}, {w.MonitorLabel}, rect {w.Bounds.X},{w.Bounds.Y} {w.Bounds.Width}x{w.Bounds.Height}";
    }

    private static string State(AppWindowState state) => state switch
    {
        AppWindowState.Minimized => "minimized",
        AppWindowState.Maximized => "maximized",
        AppWindowState.Fullscreen => "fullscreen",
        _ => "normal",
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return (bytes / 1073741824.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        }
        if (bytes >= 1024L * 1024)
        {
            return (bytes / (1024L * 1024)) + " MB";
        }
        return (bytes / 1024) + " KB";
    }
}
