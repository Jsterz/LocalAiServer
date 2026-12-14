using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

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

        var temp = Path.Combine(Path.GetTempPath(), "localaiserver_places_" + Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            CopyWithSidecars(places, temp);
            using var db = SqliteConnection.Open(temp);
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
        finally
        {
            TryDelete(temp);
            TryDelete(temp + "-wal");
            TryDelete(temp + "-shm");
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

    private static string? FindPlacesFile()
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

    private static void CopyWithSidecars(string source, string destination)
    {
        File.Copy(source, destination, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var from = source + suffix;
            if (File.Exists(from))
            {
                try { File.Copy(from, destination + suffix, overwrite: true); } catch { }
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // temp cleanup only
        }
    }

    /// <summary>A prepared winsqlite3 statement (UTF-8 text/64-bit integers only).</summary>
    private sealed class SqliteStatement : IDisposable
    {
        private readonly IntPtr _statement;
        public SqliteStatement(IntPtr statement) => _statement = statement;

        public bool Step() => Native.sqlite3_step(_statement) == Native.Row;

        public string Text(int column)
        {
            var pointer = Native.sqlite3_column_text(_statement, column);
            return pointer == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(pointer) ?? "";
        }

        public long Int64(int column) => Native.sqlite3_column_int64(_statement, column);

        public void Dispose() => Native.sqlite3_finalize(_statement);
    }

    /// <summary>An opened winsqlite3 database handle.</summary>
    private sealed class SqliteConnection : IDisposable
    {
        private readonly IntPtr _database;
        private SqliteConnection(IntPtr database) => _database = database;

        public static SqliteConnection? Open(string path)
        {
            if (Native.sqlite3_open_v2(path, out var database, Native.OpenReadOnly, IntPtr.Zero) != Native.Ok)
            {
                if (database != IntPtr.Zero) Native.sqlite3_close(database);
                return null;
            }
            return new SqliteConnection(database);
        }

        public SqliteStatement? Prepare(string sql)
        {
            return Native.sqlite3_prepare_v2(_database, sql, -1, out var statement, IntPtr.Zero) == Native.Ok &&
                   statement != IntPtr.Zero
                ? new SqliteStatement(statement)
                : null;
        }

        public void Dispose() => Native.sqlite3_close(_database);
    }

    private static class Native
    {
        public const int Ok = 0;
        public const int Row = 100;
        public const int OpenReadOnly = 0x00000001;

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_open_v2(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr database, int flags, IntPtr vfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_prepare_v2(
            IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int byteCount,
            out IntPtr statement, IntPtr tail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_step(IntPtr statement);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern long sqlite3_column_int64(IntPtr statement, int column);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_finalize(IntPtr statement);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_close(IntPtr database);
    }
}
