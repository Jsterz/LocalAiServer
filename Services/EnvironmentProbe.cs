using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LocalAiServer.Services;

/// <summary>
/// Live PC environment snapshot (monitors, audio, default browser, OS basics) injected
/// into the agent system prompt and returned by the display_info tool, so tasks can
/// target the right screen / volume without guessing. Best-effort: every piece degrades
/// to a "not detected" note instead of failing the reply.
/// </summary>
public static class EnvironmentProbe
{
    /// <summary>Multi-line environment summary for the system prompt / display_info.</summary>
    public static string Summary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("PC environment (live, measured just now):");
        foreach (var (label, value) in ProbeRows())
        {
            sb.AppendLine($"- {label}: {value}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Label/value rows for the Status page card. Drops OS / threads / RAM because the PC
    /// specs rows above them already cover those; keeps the session-specific facts
    /// (machine name + local time, displays as one row with a detail line, audio output,
    /// default browser). Values are formatted short and plain for the card (no working
    /// areas, no user name); the agent prompt keeps the fuller ProbeRows text via Summary().
    /// </summary>
    public static IReadOnlyList<(string Label, string Value)> DisplayRows() =>
        ProbeRows(display: true)
            .Where(row => row.Label is not ("OS" or "Threads" or "RAM"))
            .ToList();

    private static List<(string Label, string Value)> ProbeRows(bool display = false)
    {
        var rows = new List<(string Label, string Value)>
        {
            ("OS", $"{Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})"),
            (display ? "Machine Name" : "Machine", display ? Environment.MachineName : $"{Environment.MachineName}, user {Environment.UserName}"),
            ("Threads", $"{Environment.ProcessorCount} logical processors")
        };

        try
        {
            var totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            rows.Add(("RAM", $"{totalBytes / (1024.0 * 1024 * 1024):0.#} GB available to apps"));
        }
        catch { /* optional */ }

        rows.Add(("Local time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));

        // Displays.
        try
        {
            var screens = Screen.AllScreens;
            var virtualBounds = SystemInformation.VirtualScreen;
            if (display)
            {
                var segments = new List<string>();
                for (var i = 0; i < screens.Length; i++)
                {
                    var s = screens[i];
                    var b = s.Bounds;
                    var name = s.Primary ? "Primary" : i == 1 ? "Secondary" : $"Monitor {i + 1}";
                    segments.Add($"{name}: {b.Width}x{b.Height} @({b.X},{b.Y})");
                }
                if (screens.Length > 1)
                {
                    segments.Add($"Virtual: {virtualBounds.Width}x{virtualBounds.Height}");
                }
                var count = $"{screens.Length} {(screens.Length == 1 ? "Monitor" : "Monitors")}";
                rows.Add(("Displays", segments.Count > 0 ? $"{count}\n{string.Join(" | ", segments)}" : count));
            }
            else
            {
                rows.Add(("Displays", $"{screens.Length} monitor(s)"));
                for (var i = 0; i < screens.Length; i++)
                {
                    var s = screens[i];
                    var b = s.Bounds;
                    var wa = s.WorkingArea;
                    var primary = s.Primary ? ", primary" : "";
                    rows.Add(($"Monitor {i + 1}",
                        $"{b.Width}x{b.Height} at ({b.X},{b.Y}){primary}, working area {wa.Width}x{wa.Height} at ({wa.X},{wa.Y})"));
                }
                if (screens.Length > 1)
                {
                    rows.Add(("Virtual screen", $"{virtualBounds.Width}x{virtualBounds.Height} at {virtualBounds.X}, {virtualBounds.Y}"));
                }
            }
        }
        catch (Exception ex)
        {
            rows.Add(("Displays", display ? "not detected" : $"detection failed ({ex.Message})"));
        }

        // Audio.
        try
        {
            var volume = AudioControl.GetVolume();
            rows.Add((display ? "Audio Output" : "Audio output", display
                ? volume.Success
                    ? $"Default audio output (Volume {volume.Percent:0}%{(volume.Muted ? ", muted" : "")})"
                    : "unavailable"
                : volume.Success
                    ? $"{volume.Device}, volume {volume.Percent:0}%, {(volume.Muted ? "muted" : "not muted")}"
                    : "volume detection unavailable (use get_volume/set_volume to retry, or run_command)"));
        }
        catch
        {
            rows.Add((display ? "Audio Output" : "Audio output", display ? "unavailable" : "volume detection unavailable"));
        }

        // Default browser.
        var browser = DefaultBrowserName();
        rows.Add((display ? "Default Browser" : "Default browser", string.IsNullOrWhiteSpace(browser) ? "not detected" : browser));

        return rows;
    }

    /// <summary>Default http browser display name (Chrome / Edge / Firefox / …), or "" when unknown.</summary>
    public static string DefaultBrowserName()
    {
        var progId = DefaultBrowserProgId();
        return progId.ToLowerInvariant() switch
        {
            var p when p.Contains("chrome") => "Google Chrome",
            var p when p.Contains("edge") || p.Contains("msedge") => "Microsoft Edge",
            var p when p.Contains("firefox") => "Mozilla Firefox",
            var p when p.Contains("brave") => "Brave",
            var p when p.Contains("opera") => "Opera",
            var p when p.Contains("vivaldi") => "Vivaldi",
            _ => progId
        };
    }

    /// <summary>
    /// Raw default-browser ProgId from the http/https UserChoice association, or "".
    /// Windows 11 keeps the current choice under UserChoiceLatest\ProgId while the
    /// classic UserChoice\ProgId stays at the old value (e.g. MSEdgeHTM long after
    /// the user switched to Firefox), so Latest is tried first (http, then https)
    /// and the legacy UserChoice keys are only a fallback for older Windows.
    /// </summary>
    public static string DefaultBrowserProgId()
    {
        foreach (var scheme in new[] { "http", "https" })
        {
            var progId = ReadProgId($@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\UserChoiceLatest", subKey: true);
            if (progId.Length > 0) return progId;
        }

        foreach (var scheme in new[] { "http", "https" })
        {
            var progId = ReadProgId($@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\UserChoice", subKey: false);
            if (progId.Length > 0) return progId;
        }

        return "";
    }

    /// <summary>
    /// Reads a ProgId value under <paramref name="keyPath"/>. Windows 11 stores it in a
    /// "ProgId" subkey of UserChoiceLatest (value also named ProgId there); the legacy
    /// UserChoice key carries it directly. Both shapes are handled.
    /// </summary>
    private static string ReadProgId(string keyPath, bool subKey)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            if (key is null) return "";

            var direct = (key.GetValue("ProgId") as string ?? "").Trim();
            if (direct.Length > 0) return direct;
            if (!subKey) return "";

            using var progIdKey = key.OpenSubKey("ProgId");
            var viaSubKey = (progIdKey?.GetValue("ProgId") as string
                             ?? progIdKey?.GetValue("") as string
                             ?? "").Trim();
            return viaSubKey;
        }
        catch
        {
            return "";
        }
    }
}
