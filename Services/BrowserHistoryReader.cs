using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LocalAiServer.Services;

/// <summary>One visited URL from a browser history database.</summary>
internal sealed record BrowserHistoryVisit(
    string Browser, string Title, string Url, DateTimeOffset LastVisitedUtc, long VisitCount);

/// <summary>
/// Reads Firefox and Chromium-family browser history read-only from temp copies of
/// their SQLite databases, then ranks entries by recency, visit count and a popularity
/// weight that favours music/video services (YouTube highest). Used to choose where a
/// "play my playlist" request should go instead of assuming a bookmark exists.
/// </summary>
internal static class BrowserHistoryReader
{
    private const int MaxRowsPerDatabase = 20000;

    // Chrome/Chromium timestamps are microseconds since 1601-01-01 UTC; Firefox's
    // last_visit_date is microseconds since the Unix epoch.
    private const long ChromeEpochOffsetMicros = 11644473600000000L;

    public static List<BrowserHistoryVisit> ReadAll()
    {
        var results = new List<BrowserHistoryVisit>();
        results.AddRange(ReadFirefox());
        foreach (var (browser, file) in FindChromiumHistoryFiles())
        {
            results.AddRange(ReadChromium(browser, file));
        }
        return results;
    }

    public static List<BrowserHistoryVisit> ReadFirefox()
    {
        var results = new List<BrowserHistoryVisit>();
        var places = BookmarkReader.FindPlacesFile();
        if (places is null) return results;

        try
        {
            using var db = SqliteReadOnly.OpenCopyOf(places);
            if (db is null) return results;

            using var query = db.Prepare(
                "SELECT url, COALESCE(title,''), last_visit_date, visit_count FROM moz_places " +
                "WHERE last_visit_date IS NOT NULL AND (url LIKE 'http%' OR url LIKE 'HTTP%') " +
                "ORDER BY last_visit_date DESC LIMIT " + MaxRowsPerDatabase);
            if (query is null) return results;
            while (query.Step())
            {
                var url = query.Text(0).Trim();
                if (url.Length == 0) continue;
                var title = query.Text(1).Trim();
                if (title.Length == 0) title = url;
                var visited = FromUnixMicroseconds(query.Int64(2));
                if (visited is null) continue;
                var count = Math.Max(1, query.Int64(3));
                results.Add(new BrowserHistoryVisit("Firefox", title, url, visited.Value, count));
            }
        }
        catch
        {
            // Best effort: a locked/corrupt database simply contributes no history.
        }
        return results;
    }

    private static IEnumerable<(string Browser, string File)> FindChromiumHistoryFiles()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new (string Browser, string Root)[]
        {
            ("Chrome", Path.Combine(local, "Google", "Chrome", "User Data")),
            ("Edge", Path.Combine(local, "Microsoft", "Edge", "User Data")),
            ("Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data")),
            ("Vivaldi", Path.Combine(local, "Vivaldi", "User Data")),
            ("Chromium", Path.Combine(local, "Chromium", "User Data"))
        };

        var results = new List<(string Browser, string File)>();
        foreach (var (browser, root) in roots)
        {
            string[] profiles;
            try
            {
                if (!Directory.Exists(root)) continue;
                profiles = Directory.GetDirectories(root);
            }
            catch
            {
                continue;
            }

            foreach (var profile in profiles)
            {
                var history = Path.Combine(profile, "History");
                try
                {
                    if (File.Exists(history)) results.Add((browser, history));
                }
                catch
                {
                    // Ignore an unreadable profile folder.
                }
            }
        }
        return results;
    }

    private static List<BrowserHistoryVisit> ReadChromium(string browser, string file)
    {
        var results = new List<BrowserHistoryVisit>();
        try
        {
            using var db = SqliteReadOnly.OpenCopyOf(file);
            if (db is null) return results;

            using var query = db.Prepare(
                "SELECT url, COALESCE(title,''), last_visit_time, visit_count FROM urls " +
                "WHERE last_visit_time > 0 AND (url LIKE 'http%' OR url LIKE 'HTTP%') " +
                "ORDER BY last_visit_time DESC LIMIT " + MaxRowsPerDatabase);
            if (query is null) return results;
            while (query.Step())
            {
                var url = query.Text(0).Trim();
                if (url.Length == 0) continue;
                var title = query.Text(1).Trim();
                if (title.Length == 0) title = url;
                var visited = FromChromeMicroseconds(query.Int64(2));
                if (visited is null) continue;
                var count = Math.Max(1, query.Int64(3));
                results.Add(new BrowserHistoryVisit(browser, title, url, visited.Value, count));
            }
        }
        catch
        {
            // Best effort per browser.
        }
        return results;
    }

    private static DateTimeOffset? FromUnixMicroseconds(long micros)
    {
        try
        {
            return DateTimeOffset.UnixEpoch.AddTicks(checked(micros * 10));
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? FromChromeMicroseconds(long micros)
    {
        try
        {
            var unixMicros = checked(micros - ChromeEpochOffsetMicros);
            return DateTimeOffset.UnixEpoch.AddTicks(checked(unixMicros * 10));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Popularity weight for a host: YouTube is weighted highest, then music streaming
    /// services, then general video sites; everything else is 1 (not a media site).
    /// </summary>
    internal static double MediaSiteWeight(string? host)
    {
        var h = NormalizeHost(host);
        if (h.Length == 0) return 1.0;

        if (Matches(h, "youtube.com") || Matches(h, "youtu.be") || Matches(h, "music.youtube.com"))
        {
            return 6.0;
        }
        if (Matches(h, "spotify.com") || Matches(h, "soundcloud.com")) return 4.0;
        if (Matches(h, "music.apple.com") || Matches(h, "itunes.apple.com")) return 3.8;
        if (Matches(h, "bandcamp.com") || Matches(h, "deezer.com") || Matches(h, "tidal.com")) return 2.8;
        if (Matches(h, "pandora.com") || Matches(h, "audiomack.com") || Matches(h, "mixcloud.com")) return 2.4;
        if (Matches(h, "vimeo.com")) return 2.0;
        if (Matches(h, "dailymotion.com") || Matches(h, "twitch.tv")) return 1.8;
        if (Matches(h, "crunchyroll.com") || Matches(h, "netflix.com")) return 1.5;
        return 1.0;
    }

    internal static bool IsMediaHost(string? host) => MediaSiteWeight(host) > 1.0;

    internal static string MediaSiteLabel(string? host)
    {
        var h = NormalizeHost(host);
        if (h.Length == 0) return "";
        if (Matches(h, "youtube.com") || Matches(h, "youtu.be")) return "YouTube";
        if (Matches(h, "soundcloud.com")) return "SoundCloud";
        if (Matches(h, "spotify.com")) return "Spotify";
        if (Matches(h, "music.apple.com") || Matches(h, "itunes.apple.com")) return "Apple Music";
        if (Matches(h, "bandcamp.com")) return "Bandcamp";
        if (Matches(h, "deezer.com")) return "Deezer";
        if (Matches(h, "tidal.com")) return "Tidal";
        if (Matches(h, "pandora.com")) return "Pandora";
        if (Matches(h, "audiomack.com")) return "Audiomack";
        if (Matches(h, "mixcloud.com")) return "Mixcloud";
        if (Matches(h, "vimeo.com")) return "Vimeo";
        if (Matches(h, "dailymotion.com")) return "Dailymotion";
        if (Matches(h, "twitch.tv")) return "Twitch";
        if (Matches(h, "crunchyroll.com")) return "Crunchyroll";
        if (Matches(h, "netflix.com")) return "Netflix";
        return "";
    }

    internal static string? HostOf(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)) return null;
        return uri.Host;
    }

    /// <summary>
    /// Filters, deduplicates and ranks history entries. Score combines recency (older
    /// visits decay), visit frequency and the media-site popularity weight; YouTube
    /// therefore outranks a slightly newer non-media page when it appears in history.
    /// </summary>
    internal static List<BrowserHistoryVisit> Rank(
        IEnumerable<BrowserHistoryVisit> entries,
        string? query,
        bool mediaOnly,
        DateTimeOffset now,
        int limit)
    {
        var q = (query ?? "").Trim();
        var max = Math.Clamp(limit <= 0 ? 30 : limit, 1, 300);
        var byUrl = new Dictionary<string, (BrowserHistoryVisit Entry, DateTimeOffset Last, long Visits, HashSet<string> Browsers)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Url)) continue;
            var host = HostOf(entry.Url);
            if (host is null) continue;
            if (mediaOnly && !IsMediaHost(host)) continue;
            if (q.Length > 0 &&
                !entry.Title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !entry.Url.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !host.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (byUrl.TryGetValue(entry.Url, out var existing))
            {
                existing.Browsers.Add(entry.Browser);
                byUrl[entry.Url] = (
                    existing.Entry with
                    {
                        Title = existing.Entry.Title.Length >= entry.Title.Length ? existing.Entry.Title : entry.Title,
                        LastVisitedUtc = existing.Last >= entry.LastVisitedUtc ? existing.Last : entry.LastVisitedUtc,
                        VisitCount = existing.Visits + entry.VisitCount
                    },
                    existing.Last >= entry.LastVisitedUtc ? existing.Last : entry.LastVisitedUtc,
                    existing.Visits + entry.VisitCount,
                    existing.Browsers);
            }
            else
            {
                byUrl[entry.Url] = (entry, entry.LastVisitedUtc, entry.VisitCount,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.Browser });
            }
        }

        return byUrl.Values
            .Select(v => (Entry: v.Entry with
            {
                Browser = string.Join("/", v.Browsers.OrderBy(b => b, StringComparer.OrdinalIgnoreCase)),
                VisitCount = v.Visits,
                LastVisitedUtc = v.Last
            }, Score: Score(v.Entry with { LastVisitedUtc = v.Last, VisitCount = v.Visits }, now)))
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Entry.LastVisitedUtc)
            .Take(max)
            .Select(x => x.Entry)
            .ToList();
    }

    internal static double Score(BrowserHistoryVisit entry, DateTimeOffset now)
    {
        var host = HostOf(entry.Url);
        var weight = MediaSiteWeight(host);
        var ageDays = Math.Max(0, (now - entry.LastVisitedUtc).TotalDays);
        var recency = 1.0 / (1.0 + ageDays / 7.0);
        var frequency = 1.0 + Math.Log10(1.0 + Math.Max(0, entry.VisitCount));
        return weight * recency * frequency;
    }

    private static string NormalizeHost(string? host) =>
        (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();

    private static bool Matches(string host, string suffix) =>
        host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);
}
