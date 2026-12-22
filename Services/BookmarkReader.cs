using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LocalAiServer.Services;

/// <summary>
/// Reads Firefox bookmarks straight from its live <c>places.sqlite</c> (Windows ships
/// <c>winsqlite3.dll</c>, so no NuGet SQLite dependency is needed). This sees bookmarks added
/// since the last weekly JSON backup, which is why it is preferred over the backup file.
/// Read-only: the database is copied to a temp file first so a running Firefox is not touched.
/// </summary>
internal static class BookmarkReader
{
    internal sealed record Bookmark(string Folder, string Title, string Url);

    private static readonly HashSet<string> GenericFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "menu", "toolbar", "unfiled", "root",
        "bookmarks menu", "bookmarks toolbar", "other bookmarks", "mobile bookmarks"
    };

    public static List<Bookmark> ReadFirefoxPlaces()
    {
        var results = new List<Bookmark>();
        var places = FindPlacesFile();
        if (places is null) return results;

        try
        {
            using var db = SqliteReadOnly.OpenCopyOf(places);
            if (db is null) return results;

            var folders = new Dictionary<long, (string Title, long Parent)>();
            using (var folderQuery = db.Prepare("SELECT id, COALESCE(title,''), parent FROM moz_bookmarks WHERE type = 2"))
            {
                if (folderQuery is not null)
                {
                    while (folderQuery.Step())
                    {
                        folders[folderQuery.Int64(0)] = (folderQuery.Text(1), folderQuery.Int64(2));
                    }
                }
            }

            using var query = db.Prepare(
                "SELECT COALESCE(b.title,''), p.url, b.parent " +
                "FROM moz_bookmarks b JOIN moz_places p ON b.fk = p.id " +
                "WHERE b.type = 1 AND p.url IS NOT NULL AND (p.url LIKE 'http%' OR p.url LIKE 'HTTP%')");
            if (query is null) return results;
            while (query.Step())
            {
                var title = query.Text(0).Trim();
                var url = query.Text(1).Trim();
                if (url.Length == 0) continue;
                if (title.Length == 0) title = url;
                results.Add(new Bookmark(FolderPath(query.Int64(2), folders), title, url));
                if (results.Count >= 20000) break;
            }
        }
        catch
        {
            // Best effort: a locked/corrupt database just means the JSON backup is used instead.
            return new List<Bookmark>();
        }

        return results;
    }

    private static string FolderPath(long parent, Dictionary<long, (string Title, long Parent)> folders)
    {
        var parts = new List<string>();
        var guard = 0;
        while (parent != 0 && guard++ < 16 && folders.TryGetValue(parent, out var folder))
        {
            var title = folder.Title.Trim();
            if (!GenericFolders.Contains(title)) parts.Add(title);
            parent = folder.Parent;
        }
        parts.Reverse();
        return string.Join(" / ", parts);
    }

    internal static string? FindPlacesFile()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var profiles = Path.Combine(appData, "Mozilla", "Firefox", "Profiles");
            if (!Directory.Exists(profiles)) return null;
            return Directory.EnumerateDirectories(profiles)
                .Select(profile => Path.Combine(profile, "places.sqlite"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

}
