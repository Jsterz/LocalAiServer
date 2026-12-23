using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace LocalAiServer.Services;

/// <summary>One monitor as reported by <see cref="Screen.AllScreens"/>, in app monitor-number order.</summary>
internal sealed record DisplaySnapshot(
    int MonitorNumber, bool IsPrimary, string DeviceName, Rectangle Bounds, Rectangle WorkingArea);

/// <summary>One monitor annotated with its physical position/orientation for the agent.</summary>
internal sealed record DisplayInfo(
    int MonitorNumber,
    bool IsPrimary,
    string DeviceName,
    int? WindowsDisplayNumber,
    Rectangle Bounds,
    Rectangle WorkingArea,
    string Orientation,
    string Position);

/// <summary>
/// Live description of the PC's monitor layout. The app's monitor numbers follow
/// <see cref="Screen.AllScreens"/> order (the same order screenshot/wait/type_text use) and
/// are not necessarily Windows Settings display numbers, so both are reported along with
/// spatial position and orientation. Works for any monitor count/arrangement; nothing here
/// assumes three monitors or a portrait screen.
/// </summary>
internal static class DisplayLayout
{
    private static readonly Regex WindowsDisplayRegex = new(
        @"DISPLAY\s*(\d+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static IReadOnlyList<DisplaySnapshot> Snapshot()
    {
        try
        {
            var screens = Screen.AllScreens;
            var list = new List<DisplaySnapshot>(screens.Length);
            for (var i = 0; i < screens.Length; i++)
            {
                var s = screens[i];
                list.Add(new DisplaySnapshot(
                    i + 1, s.Primary, s.DeviceName ?? "", s.Bounds, s.WorkingArea));
            }
            return list;
        }
        catch
        {
            return Array.Empty<DisplaySnapshot>();
        }
    }

    internal static IReadOnlyList<DisplayInfo> DescribeAll() => Describe(Snapshot());

    internal static IReadOnlyList<DisplayInfo> Describe(IReadOnlyList<DisplaySnapshot> displays)
    {
        if (displays.Count == 0) return Array.Empty<DisplayInfo>();

        // Windows Settings display numbers are assigned 1..N to the active monitors in
        // their GDI device-name order (\\.\DISPLAY1, DISPLAY2, ...), skipping inactive
        // gaps (e.g. active DISPLAY1, DISPLAY2, DISPLAY5 -> Windows displays 1, 2, 3).
        var windowsNumbers = displays
            .Select(d => (d.MonitorNumber, Suffix: ParseGdiDisplaySuffix(d.DeviceName)))
            .OrderBy(x => x.Suffix ?? int.MaxValue)
            .ThenBy(x => x.MonitorNumber)
            .Select((x, i) => (x.MonitorNumber, Number: i + 1))
            .ToDictionary(x => x.MonitorNumber, x => x.Number);

        var stackedVertically =
            displays.Count > 1 &&
            displays.Select(d => d.Bounds.X).Distinct().Count() == 1 &&
            displays.Select(d => d.Bounds.Y).Distinct().Count() > 1;

        var ordered = (stackedVertically
                ? displays.OrderBy(d => d.Bounds.Y).ThenBy(d => d.Bounds.X)
                : displays.OrderBy(d => d.Bounds.X).ThenBy(d => d.Bounds.Y))
            .ToList();

        var result = new List<DisplayInfo>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var display = ordered[i];
            var bounds = display.Bounds;
            var orientation = bounds.Height > bounds.Width
                ? "portrait"
                : bounds.Width > bounds.Height ? "landscape" : "square";

            string position;
            if (ordered.Count == 1)
            {
                position = "only monitor";
            }
            else if (stackedVertically)
            {
                position = i == 0 ? "top" : i == ordered.Count - 1 ? "bottom" : "middle";
            }
            else if (i == 0)
            {
                position = "left side";
            }
            else if (i == ordered.Count - 1)
            {
                position = "right side";
            }
            else
            {
                position = ordered.Count == 3
                    ? "middle"
                    : $"between left and right ({i + 1} of {ordered.Count} from left)";
            }

            result.Add(new DisplayInfo(
                display.MonitorNumber,
                display.IsPrimary,
                display.DeviceName,
                windowsNumbers.TryGetValue(display.MonitorNumber, out var windowsNumber) ? windowsNumber : null,
                bounds,
                display.WorkingArea,
                orientation,
                position));
        }

        return result;
    }

    private static int? ParseGdiDisplaySuffix(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return null;
        var match = WindowsDisplayRegex.Match(deviceName.Trim());
        return match.Success && int.TryParse(match.Groups[1].Value, out var number) && number > 0
            ? number
            : null;
    }

    /// <summary>The monitor containing the centre of <paramref name="rect"/>, or null when none does.</summary>
    internal static DisplayInfo? FindAt(Rectangle rect) => FindAt(rect, DescribeAll());

    internal static DisplayInfo? FindAt(Rectangle rect, IReadOnlyList<DisplayInfo> layout)
    {
        var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        foreach (var display in layout)
        {
            if (display.Bounds.Contains(center)) return display;
        }
        return null;
    }

    /// <summary>
    /// Compact status-card display summary in spatial layout order: just
    /// "WindowsDisplayId: WxH" entries, e.g. "3: 1920x1080, 2: 1080x1920, 1: 1920x1080".
    /// </summary>
    internal static string FormatStatusResolutions(IReadOnlyList<DisplayInfo> layout)
    {
        if (layout.Count == 0) return "No monitors";
        return string.Join(", ", layout.Select(d =>
            $"{d.WindowsDisplayNumber ?? d.MonitorNumber}: {d.Bounds.Width}x{d.Bounds.Height}"));
    }

    internal static string FormatChain(IReadOnlyList<DisplayInfo> layout)
    {
        if (layout.Count == 0) return "no monitors detected";
        var order = layout.Count > 1 && layout.Select(d => d.Bounds.X).Distinct().Count() == 1
            ? "top to bottom"
            : "left to right";
        var parts = layout.Select(display =>
            $"monitor \"{display.MonitorNumber}\"" +
            (display.IsPrimary ? " primary" : "") +
            $" ({display.Position}, {display.Orientation}" +
            (display.WindowsDisplayNumber is { } number ? $", Windows display {number}" : "") +
            $", {display.Bounds.Width}x{display.Bounds.Height} at ({display.Bounds.X},{display.Bounds.Y}))");
        return $"{layout.Count} monitor(s), {order}: " + string.Join(" | ", parts);
    }

    /// <summary>Compact label safe for model messages and logs, e.g. "monitor 2 (right side, landscape, Windows display 1)".</summary>
    internal static string Label(DisplayInfo display)
    {
        var extra = new List<string> { display.Position, display.Orientation };
        if (display.WindowsDisplayNumber is { } number) extra.Add($"Windows display {number}");
        return $"monitor {display.MonitorNumber} ({string.Join(", ", extra)})";
    }
}
