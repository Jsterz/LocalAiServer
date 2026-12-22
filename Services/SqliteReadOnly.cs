using System;
using System.IO;
using System.Runtime.InteropServices;

namespace LocalAiServer.Services;

/// <summary>
/// Minimal read-only winsqlite3 wrapper over a temp copy of a browser database
/// (places.sqlite / History). Windows ships winsqlite3.dll, so no NuGet SQLite
/// dependency is needed, and copying first means a running/locked browser is never
/// touched. Disposing removes the temp copy and its WAL/SHM sidecars.
/// </summary>
internal sealed class SqliteReadOnly : IDisposable
{
    private readonly IntPtr _database;
    private readonly string _tempPath;

    private SqliteReadOnly(IntPtr database, string tempPath)
    {
        _database = database;
        _tempPath = tempPath;
    }

    public static SqliteReadOnly? OpenCopyOf(string sourcePath)
    {
        var temp = Path.Combine(
            Path.GetTempPath(), "localaiserver_sqlite_" + Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            File.Copy(sourcePath, temp, overwrite: true);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var from = sourcePath + suffix;
                if (!File.Exists(from)) continue;
                try { File.Copy(from, temp + suffix, overwrite: true); } catch { /* sidecar best effort */ }
            }

            if (SqliteNative.sqlite3_open_v2(temp, out var database, SqliteNative.OpenReadOnly, IntPtr.Zero) != SqliteNative.Ok)
            {
                if (database != IntPtr.Zero) SqliteNative.sqlite3_close(database);
                DeleteTemp(temp);
                return null;
            }

            return new SqliteReadOnly(database, temp);
        }
        catch
        {
            DeleteTemp(temp);
            return null;
        }
    }

    public SqliteStatement? Prepare(string sql)
    {
        return SqliteNative.sqlite3_prepare_v2(_database, sql, -1, out var statement, IntPtr.Zero) == SqliteNative.Ok &&
               statement != IntPtr.Zero
            ? new SqliteStatement(statement)
            : null;
    }

    public void Dispose()
    {
        SqliteNative.sqlite3_close(_database);
        DeleteTemp(_tempPath);
    }

    private static void DeleteTemp(string path)
    {
        foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
        {
            try
            {
                if (File.Exists(candidate)) File.Delete(candidate);
            }
            catch
            {
                // temp cleanup only
            }
        }
    }
}

/// <summary>A prepared winsqlite3 statement (UTF-8 text and 64-bit integers only).</summary>
internal sealed class SqliteStatement : IDisposable
{
    private readonly IntPtr _statement;

    public SqliteStatement(IntPtr statement) => _statement = statement;

    public bool Step() => SqliteNative.sqlite3_step(_statement) == SqliteNative.Row;

    public string Text(int column)
    {
        var pointer = SqliteNative.sqlite3_column_text(_statement, column);
        return pointer == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(pointer) ?? "";
    }

    public long Int64(int column) => SqliteNative.sqlite3_column_int64(_statement, column);

    public void Dispose() => SqliteNative.sqlite3_finalize(_statement);
}

internal static class SqliteNative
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
