using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LocalAiServer.Services;

/// <summary>
/// Local PC information tools for the model: hardware/OS specs via CIM, plus
/// folder listing, file search and text-file reading on this machine.
/// </summary>
public static partial class PcTools
{
    private const int MaxFindResults = 100;
    private const int MaxFindFolders = 5000;
    private const int MaxListEntries = 100;
    private const int MaxReadChars = 8000;
    internal const double MonitorChangeThreshold = 0.005;
    internal const double WindowChangeThreshold = 0.002;
    internal const int WindowFingerprintSide = 160;

    internal static bool IsSignificantChange(double fraction, bool windowScoped) =>
        fraction > (windowScoped ? WindowChangeThreshold : MonitorChangeThreshold);

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".venv", "__pycache__", ".git", "node_modules"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".cs", ".log", ".xml", ".yaml", ".yml", ".csv", ".ini",
        ".ps1", ".py", ".xaml", ".html", ".htm", ".toml", ".bat", ".cmd",
        ".js", ".jsx", ".ts", ".tsx", ".css", ".scss", ".java", ".c", ".h", ".cpp",
        ".hpp", ".go", ".rs", ".rb", ".php", ".sh", ".sql", ".sln", ".slnx", ".csproj",
        ".props", ".targets", ".config", ".conf", ".env", ".gitignore", ".dockerfile"
    };

    /// <summary>Full hardware/OS report. Uses CIM via PowerShell; falls back to basic native info.</summary>
    public static async Task<string> SystemInfoAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var report = await RunPowerShellAsync(SystemInfoScript, cancellationToken);
            if (!string.IsNullOrWhiteSpace(report)) return report;
        }
        catch
        {
            // Fall through to the native fallback below.
        }

        return NativeFallbackInfo();
    }

    /// <summary>
    /// The specs that decide which AI engine to install (OS, CPU, GPU + VRAM, RAM, disk capacity),
    /// as label/value rows for the About page. Uses CIM via PowerShell; falls back to native info.
    /// </summary>
    public static async Task<List<(string Label, string Value)>> KeySpecsAsync(string? modelsFolder, CancellationToken cancellationToken = default)
    {
        var rows = new List<(string Label, string Value)>();

        try
        {
            var report = await RunPowerShellAsync(KeySpecsScript, cancellationToken);
            foreach (var line in report.Split('\n'))
            {
                var separator = line.IndexOf('|');
                if (separator <= 0) continue;

                var label = line[..separator].Trim();
                var value = line[(separator + 1)..].Trim();
                if (label.Length > 0 && value.Length > 0) rows.Add((label, value));
            }
        }
        catch
        {
            rows.Clear();
        }

        if (rows.Count == 0) rows = NativeKeySpecs();

        var disk = StorageRow(modelsFolder);
        if (disk is not null) rows.Add(disk.Value);

        return rows;
    }

    private static List<(string Label, string Value)> NativeKeySpecs()
    {
        var rows = new List<(string Label, string Value)>
        {
            ("OS", $"{Environment.OSVersion}, {(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")}"),
            ("Threads", Environment.ProcessorCount.ToString()),
            ("RAM", FormatSize((long)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes))
        };

        try
        {
            using var cpuKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = cpuKey?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(name))
            {
                rows.Insert(1, ("CPU", name.Trim()));
            }
        }
        catch
        {
            // Registry is best effort.
        }

        return rows;
    }

    /// <summary>Total capacity of the drive holding the models folder (system drive fallback), shown as the PC Environment "Storage" spec.</summary>
    private static (string Label, string Value)? StorageRow(string? modelsFolder)
    {
        try
        {
            string? root = null;
            if (!string.IsNullOrWhiteSpace(modelsFolder))
            {
                root = Path.GetPathRoot(Path.GetFullPath(modelsFolder));
            }

            root ??= Path.GetPathRoot(Environment.SystemDirectory);
            if (string.IsNullOrWhiteSpace(root)) return null;

            var drive = new DriveInfo(root);
            if (!drive.IsReady) return null;

            return ("Storage", FormatSize(drive.TotalSize));
        }
        catch
        {
            return null;
        }
    }

    public static string ListDirectory(string path) => ListDirectory(path, allowedRoots: null);

    public static string ListDirectory(string path, IReadOnlyList<string>? allowedRoots)
    {
        if (allowedRoots is not null)
        {
            if (!TryResolveRestrictedPath(path, allowedRoots, out path, out var denied)) return denied;
        }
        else
        {
            path = ResolveFolder(path);
        }

        if (!Directory.Exists(path)) return $"Error: folder not found: {path}";

        List<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(path)
                .EnumerateFileSystemInfos()
                .OrderByDescending(e => e is DirectoryInfo)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxListEntries + 1)
                .ToList();
        }
        catch (Exception ex)
        {
            return $"Error: could not list {path}: {ex.Message}";
        }

        var lines = entries
            .Take(MaxListEntries)
            .Select(e => e switch
            {
                DirectoryInfo => $"[folder] {e.Name}",
                FileInfo fi => $"[file]   {e.Name} ({FormatSize(fi.Length)})",
                _ => $"[file]   {e.Name}"
            });

        var header = $"Contents of {path} ({entries.Count} shown):";
        var footer = entries.Count > MaxListEntries ? "\n…[truncated]" : "";
        return header + "\n" + string.Join("\n", lines) + footer;
    }

    public static string FindFiles(string folder, string pattern) => FindFiles(folder, pattern, allowedRoots: null);

    public static string FindFiles(string folder, string pattern, IReadOnlyList<string>? allowedRoots)
    {
        if (allowedRoots is not null)
        {
            if (!TryResolveRestrictedPath(folder, allowedRoots, out folder, out var denied)) return denied;
        }
        else
        {
            folder = ResolveFolder(folder);
        }

        if (!Directory.Exists(folder)) return $"Error: folder not found: {folder}";
        if (string.IsNullOrWhiteSpace(pattern)) pattern = "*";
        pattern = pattern.Trim();

        var matcher = new Regex(
            "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(folder);
        var visited = 0;

        while (pending.Count > 0 && results.Count < MaxFindResults && visited < MaxFindFolders)
        {
            var dir = pending.Pop();
            visited++;

            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (entry is FileInfo)
                    {
                        if (allowedRoots is not null && (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (matcher.IsMatch(entry.Name))
                        {
                            results.Add(Path.Combine(dir, entry.Name));
                            if (results.Count >= MaxFindResults) break;
                        }
                    }
                    else if (entry is DirectoryInfo)
                    {
                        if (SkippedFolders.Contains(entry.Name)) continue;
                        if (allowedRoots is not null && (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        pending.Push(Path.Combine(dir, entry.Name));
                    }
                }
            }
            catch
            {
                continue;
            }
        }

        if (results.Count == 0)
        {
            return $"No files matching '{pattern}' found under {folder}.";
        }

        var footer = results.Count >= MaxFindResults ? "\n…[more results exist; showing the first 100]" : "";
        return $"Files matching '{pattern}' under {folder}:\n" + string.Join("\n", results) + footer;
    }

    public static string ReadTextFile(string path) => ReadTextFile(path, allowedRoots: null);

    public static string ReadTextFile(string path, IReadOnlyList<string>? allowedRoots)
    {
        if (allowedRoots is not null)
        {
            if (!TryResolveRestrictedPath(path, allowedRoots, out path, out var denied)) return denied;
        }
        else
        {
            path = ResolvePath(path);
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return $"Error: file not found: {path}";

        var extension = Path.GetExtension(path);
        if (!TextExtensions.Contains(extension))
        {
            return $"Error: '{Path.GetFileName(path)}' does not look like a text file (extension '{extension}').";
        }

        if (new FileInfo(path).Length > 2_000_000)
        {
            return "Error: the file is too large to read as text.";
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"Error: could not read {path}: {ex.Message}";
        }

        if (text.Length > MaxReadChars)
        {
            text = text[..MaxReadChars] + "\n…[truncated]";
        }

        return $"Content of {path}:\n\n{text}";
    }

    /// <summary>Metadata for one file or folder (size, timestamps, attributes). Read-only.</summary>
    public static string GetFileInfo(string path) => GetFileInfo(path, allowedRoots: null);

    public static string GetFileInfo(string path, IReadOnlyList<string>? allowedRoots)
    {
        if (allowedRoots is not null)
        {
            if (!TryResolveRestrictedPath(path, allowedRoots, out path, out var denied)) return denied;
        }
        else
        {
            path = ResolvePath(path);
        }

        if (string.IsNullOrWhiteSpace(path)) return "Error: empty path.";
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                var attributes = info.Attributes;
                var readOnlyFlag = (attributes & FileAttributes.ReadOnly) != 0 ? "yes" : "no";
                return $"File: {info.FullName}\n" +
                       $"Size: {info.Length} bytes ({FormatSize(info.Length)})\n" +
                       $"Created: {info.CreationTime:yyyy-MM-dd HH:mm:ss}\n" +
                       $"Modified: {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}\n" +
                       $"Accessed: {info.LastAccessTime:yyyy-MM-dd HH:mm:ss}\n" +
                       $"Attributes: {attributes}\n" +
                       $"Read-only: {readOnlyFlag}";
            }

            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                return $"Folder: {info.FullName}\n" +
                       $"Created: {info.CreationTime:yyyy-MM-dd HH:mm:ss}\n" +
                       $"Modified: {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}\n" +
                       $"Attributes: {info.Attributes}";
            }

            return $"Error: path not found: {path}";
        }
        catch (Exception ex)
        {
            return $"Error: could not inspect {path}: {ex.Message}";
        }
    }

    /// <summary>
    /// Case-insensitive (by default) text content search under a folder, returning
    /// matching file:line snippets. Read-only and bounded in folders, files and results.
    /// </summary>
    public static string SearchTextFiles(
        string folder, string query, string? pattern = null, int maxResults = 50, bool caseSensitive = false,
        IReadOnlyList<string>? allowedRoots = null)
    {
        if (allowedRoots is not null)
        {
            if (!TryResolveRestrictedPath(folder, allowedRoots, out folder, out var denied)) return denied;
        }
        else
        {
            folder = ResolveFolder(folder);
        }

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return $"Error: folder not found: {folder}";
        if (string.IsNullOrWhiteSpace(query)) return "Error: query is empty.";

        pattern = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();
        maxResults = Math.Clamp(maxResults <= 0 ? 50 : maxResults, 1, 200);
        var matcher = new Regex(
            "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        var hits = new List<string>();
        var filesScanned = 0;
        var pending = new Stack<string>();
        pending.Push(folder);
        var visited = 0;

        while (pending.Count > 0 && hits.Count < maxResults && visited < MaxFindFolders)
        {
            var dir = pending.Pop();
            visited++;
            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (hits.Count >= maxResults) break;
                    if (entry is DirectoryInfo dirInfo)
                    {
                        if (SkippedFolders.Contains(dirInfo.Name)) continue;
                        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        pending.Push(dirInfo.FullName);
                        continue;
                    }

                    if (entry is not FileInfo file) continue;
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (!matcher.IsMatch(file.Name)) continue;
                    if (!TextExtensions.Contains(file.Extension)) continue;
                    if (file.Length <= 0 || file.Length > 2_000_000) continue;

                    filesScanned++;
                    string[] lines;
                    try
                    {
                        lines = File.ReadAllLines(file.FullName, Encoding.UTF8);
                    }
                    catch
                    {
                        continue;
                    }

                    for (var i = 0; i < lines.Length && hits.Count < maxResults; i++)
                    {
                        var line = lines[i];
                        if (line.IndexOf(query, comparison) < 0) continue;
                        var snippet = line.Trim();
                        if (snippet.Length > 240) snippet = snippet[..240] + "…";
                        hits.Add($"{file.FullName}:{i + 1}: {snippet}");
                    }
                }
            }
            catch
            {
                continue;
            }
        }

        if (hits.Count == 0)
        {
            return $"No text matches for '{query}' in {filesScanned} file(s) matching '{pattern}' under {folder}.";
        }

        var footer = hits.Count >= maxResults ? $"\n…[showing first {maxResults} matches]" : "";
        return $"Matches for '{query}' under {folder} ({hits.Count} shown, {filesScanned} file(s) scanned):\n" +
               string.Join("\n", hits) + footer;
    }

    /// <summary>Lists running processes with PID, name, memory and optional main window title.</summary>
    public static string ListProcesses(string? name = null, int limit = 50)
    {
        var filter = (name ?? "").Trim();
        if (filter.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) filter = filter[..^4];
        limit = Math.Clamp(limit <= 0 ? 50 : limit, 1, 200);

        var rows = new List<(string Name, int Pid, long WorkingSet, string Title)>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processName = process.ProcessName;
                    if (filter.Length > 0 && !processName.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                    var title = "";
                    try { title = process.MainWindowTitle ?? ""; } catch { /* no window */ }
                    rows.Add((processName, process.Id, process.WorkingSet64, title));
                }
                catch
                {
                    // Access can be denied for elevated or exiting processes.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            return $"Error: could not list processes: {ex.Message}";
        }

        var selected = rows.OrderByDescending(r => r.WorkingSet).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Take(limit).ToList();
        if (selected.Count == 0)
        {
            return filter.Length == 0
                ? "No running processes were readable."
                : $"No running processes match '{filter}'.";
        }

        var lines = selected.Select(r =>
            $"{r.Name} (pid {r.Pid}, {FormatSize(r.WorkingSet)})" +
            (string.IsNullOrWhiteSpace(r.Title) ? "" : $" — {r.Title}"));
        return $"Running processes ({selected.Count} shown{(filter.Length > 0 ? $", filter '{filter}'" : "")}):\n" +
               string.Join("\n", lines);
    }

    public static string CreateDirectory(string path)
    {
        path = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(path)) return "Error: empty path.";
        try
        {
            var existed = Directory.Exists(path);
            Directory.CreateDirectory(path);
            return existed ? $"Folder already exists: {Path.GetFullPath(path)}" : $"Created folder {Path.GetFullPath(path)}.";
        }
        catch (Exception ex)
        {
            return $"Error creating folder {path}: {ex.Message}";
        }
    }

    public static string CopyFile(string source, string destination, bool overwrite = false)
    {
        source = ResolvePath(source);
        destination = ResolvePath(destination);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination))
            return "Error: source and destination are required.";
        if (!File.Exists(source)) return $"Error: source file not found: {source}";
        if (File.Exists(destination) && !overwrite)
            return $"Error: destination already exists: {destination} (pass overwrite=true to replace it).";
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.Copy(source, destination, overwrite);
            return $"Copied {source} to {destination}.";
        }
        catch (Exception ex)
        {
            return $"Error copying {source} to {destination}: {ex.Message}";
        }
    }

    public static string MoveFile(string source, string destination, bool overwrite = false)
    {
        source = ResolvePath(source);
        destination = ResolvePath(destination);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination))
            return "Error: source and destination are required.";
        if (!File.Exists(source)) return $"Error: source file not found: {source}";
        if (File.Exists(destination) && !overwrite)
            return $"Error: destination already exists: {destination} (pass overwrite=true to replace it).";
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.Move(source, destination, overwrite);
            return $"Moved {source} to {destination}.";
        }
        catch (Exception ex)
        {
            return $"Error moving {source} to {destination}: {ex.Message}";
        }
    }

    public static string AppendTextFile(string path, string content)
    {
        path = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(path)) return "Error: empty path.";
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(path, content ?? "", Encoding.UTF8);
            return $"Appended {content?.Length ?? 0} character(s) to {path}.";
        }
        catch (Exception ex)
        {
            return $"Error appending to {path}: {ex.Message}";
        }
    }

    /// <summary>Opens a local file or folder with the Windows default handler.</summary>
    public static string OpenFile(string path)
    {
        path = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(path)) return "Error: empty path.";
        if (!File.Exists(path) && !Directory.Exists(path)) return $"Error: path not found: {path}";
        try
        {
            var before = AgentProcessTracker.SnapshotProcessIds();
            using var process = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            AgentProcessTracker.TrackStarted(process, before, "open_file");
            return $"Opened {path} with the default application.";
        }
        catch (Exception ex)
        {
            return $"Error opening {path}: {ex.Message}";
        }
    }

    public static string WriteTextFile(string path, string content)
    {
        path = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(path)) return "Error: empty path.";

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            File.WriteAllText(path, content ?? "", Encoding.UTF8);
            var size = new FileInfo(path).Length;
            return $"Wrote {size} bytes to {path}.";
        }
        catch (Exception ex)
        {
            return $"Error writing {path}: {ex.Message}";
        }
    }

    public static string EditTextFile(string path, string oldText, string newText)
    {
        path = ResolvePath(path);
        if (!File.Exists(path)) return $"Error: file not found: {path}";
        if (string.IsNullOrEmpty(oldText)) return "Error: old_text is empty.";

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"Error: could not read {path}: {ex.Message}";
        }

        var count = CountOccurrences(text, oldText);
        if (count == 0) return "Error: the text to replace was not found in the file.";
        if (count > 1) return $"Error: the text to replace occurs {count} times; use a longer unique snippet so the edit is unambiguous.";

        try
        {
            File.WriteAllText(path, text.Replace(oldText, newText ?? ""), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"Error writing {path}: {ex.Message}";
        }

        return $"Edited {path} (replaced 1 occurrence).";
    }

    public static string DeleteFile(string path)
    {
        path = ResolvePath(path);
        if (!File.Exists(path)) return $"Error: file not found: {path}";

        try
        {
            File.Delete(path);
            return $"Deleted {path}.";
        }
        catch (Exception ex)
        {
            return $"Error deleting {path}: {ex.Message}";
        }
    }

    public static async Task<string> DownloadFileAsync(string? url, string destination, CancellationToken cancellationToken = default)
    {
        destination = ResolvePath(destination);
        if (string.IsNullOrWhiteSpace(destination)) return "Error: empty destination path.";

        try
        {
            var fullPath = Path.GetFullPath(destination);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            if (string.IsNullOrWhiteSpace(url))
            {
                return await GenerateTestFileAsync(fullPath, cancellationToken);
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                return "Error: only http/https URLs can be downloaded.";
            }

            // SendPublicAsync validates the host - and every redirect target - against
            // private addresses before any request is sent; validation failures throw
            // InvalidOperationException, handled by the catch below.
            long total = 0;
            using (var response = await WebTools.SendPublicAsync(uri, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > 100_000_000)
                    {
                        await output.DisposeAsync();
                        try { File.Delete(fullPath); } catch { }
                        return "Error: download exceeded 100 MB and was aborted.";
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            return $"Downloaded {total} bytes from {uri} to {fullPath}.";
        }
        catch (OperationCanceledException)
        {
            return "Error: download cancelled.";
        }
        catch (Exception ex)
        {
            return $"Error downloading: {ex.Message}";
        }
    }

    private static async Task<string> GenerateTestFileAsync(string fullPath, CancellationToken cancellationToken)
    {
        const int targetBytes = 1024 * 1024;
        var rng = new Random();
        var sb = new StringBuilder(targetBytes + 128);
        sb.AppendLine("Random test file generated by Local AI Server");

        while (sb.Length < targetBytes)
        {
            var line = new char[64];
            for (var i = 0; i < line.Length; i++)
            {
                line[i] = "0123456789abcdef"[rng.Next(16)];
            }

            sb.AppendLine(new string(line));
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        if (bytes.Length > targetBytes) Array.Resize(ref bytes, targetBytes);

        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);
        return $"Generated a {bytes.Length}-byte test file at {fullPath}.";
    }

    public static string OpenApplication(string nameOrPath, string? arguments) =>
        OpenApplicationCore(nameOrPath, arguments).Text;

    /// <summary>Launches an app and reports the pid/process name so the caller can auto-locate its window.</summary>
    private static (string Text, int? Pid, string? ProcessHint) OpenApplicationCore(string nameOrPath, string? arguments)
    {
        var target = (nameOrPath ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(target)) return ("Error: empty application name/path.", null, null);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = target,
                Arguments = arguments ?? "",
                UseShellExecute = true
            };

            var before = AgentProcessTracker.SnapshotProcessIds();
            using var process = Process.Start(startInfo);
            AgentProcessTracker.TrackStarted(process, before, "open_application");
            int? pid = null;
            string? hint = null;
            if (process is not null)
            {
                try { pid = process.Id; } catch { /* process may have exited */ }
                try { hint = process.ProcessName; } catch { /* fall back to the file name below */ }
                var text = $"Started '{target}' (pid {process.Id}).";
                return (text, pid, hint ?? Path.GetFileNameWithoutExtension(target));
            }
            return ($"Started '{target}'.", null, Path.GetFileNameWithoutExtension(target));
        }
        catch (Exception ex)
        {
            return ($"Error starting '{target}': {ex.Message}", null, null);
        }
    }

    public static string OpenUrl(string url) => OpenUrlCore(url).Text;

    /// <summary>Opens a URL in the default browser and reports a process hint so the caller can auto-locate the window.</summary>
    private static (string Text, int? Pid, string? ProcessHint) OpenUrlCore(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return ("Error: only http/https URLs can be opened.", null, null);
        }

        try
        {
            var before = AgentProcessTracker.SnapshotProcessIds();
            var process = Process.Start(new ProcessStartInfo { FileName = uri.ToString(), UseShellExecute = true });
            AgentProcessTracker.TrackStarted(process, before, "open_url");
            int? pid = null;
            string? hint = null;
            if (process is not null)
            {
                try { pid = process.Id; } catch { /* stub may have exited */ }
                try { hint = process.ProcessName; } catch { /* hint falls back below */ }
            }
            hint ??= ProcessNameForBrowserKey(BrowserFromProgId(EnvironmentProbe.DefaultBrowserProgId()));
            return ($"Opened {uri} in the default browser.", pid, hint);
        }
        catch (Exception ex)
        {
            return ($"Error opening URL: {ex.Message}", null, null);
        }
    }

    public static async Task<string> RunCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command)) return "Error: empty command.";

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        using var process = new Process { StartInfo = startInfo };
        var beforeLaunch = AgentProcessTracker.SnapshotProcessIds();
        process.Start();
        AgentProcessTracker.TrackStarted(process, beforeLaunch, "run_command");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return "Error: command was stopped (its 120-second timeout or the agent task time limit was reached).";
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        var combined = stdout.Trim();
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            combined += (combined.Length > 0 ? "\n" : "") + "[stderr]\n" + stderr.Trim();
        }

        if (combined.Length == 0) combined = "(no output)";
        if (combined.Length > 8000) combined = combined[..8000] + "\n…[truncated]";

        return $"Exit code {process.ExitCode}\n{combined}";
    }

    // Load-aware wait/settle polling: checks about once per second; when the browser
    // still reports loading at the end of the current allowance, the poll grants one
    // more second (bounded by the extension cap) instead of returning "settled" and
    // letting the model press/click too early.
    internal static readonly TimeSpan LoadPollInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan LoadExtensionStep = TimeSpan.FromSeconds(1);
    internal const double WaitMaxExtensionSeconds = 15;

    // Unified post-action settle contract: every action result waits at least 1.0 s
    // before capturing its screenshot, then extends 1 second at a time while concrete
    // pending-state signals remain (the browser still reports loading). There is no
    // arbitrary short upper cap: the wait is bounded by the agent inactivity deadline
    // token, the user's Stop/cancellation, and a generous fallback ceiling so a stuck
    // settle can never hang forever when the inactivity timeout is 0 (no limit).
    internal static readonly TimeSpan SettleMinWait = TimeSpan.FromSeconds(1.0);
    internal static readonly TimeSpan SettleMotionWindow = TimeSpan.FromSeconds(2);
    internal const double SettleFallbackCeilingSeconds = 300;
    internal static TimeSpan SettleMaxExtension => TimeSpan.FromSeconds(SettleFallbackCeilingSeconds);

    /// <summary>
    /// Clock-free time allowance for the load-aware polls: starts at the requested
    /// seconds and extends by one <see cref="ExtensionStep"/> whenever a poll still
    /// finds the browser loading (or one confirmation second after loading finished),
    /// never past requested + max extension. Pure arithmetic so it can be tested.
    /// </summary>
    internal sealed class LoadWaitBudget
    {
        public TimeSpan Deadline { get; private set; }
        public TimeSpan HardCap { get; }
        public TimeSpan ExtensionStep { get; }
        public int LoadingExtensions { get; private set; }
        public int ConfirmationExtensions { get; private set; }

        public LoadWaitBudget(TimeSpan requested, TimeSpan maxExtension, TimeSpan? extensionStep = null)
        {
            Deadline = requested < TimeSpan.Zero ? TimeSpan.Zero : requested;
            HardCap = Deadline + (maxExtension < TimeSpan.Zero ? TimeSpan.Zero : maxExtension);
            ExtensionStep = extensionStep is { } step && step > TimeSpan.Zero ? step : LoadExtensionStep;
        }

        /// <summary>
        /// A poll at <paramref name="elapsed"/> found the browser still loading: if the
        /// current deadline would end by now, grant one more second (capped at HardCap).
        /// Returns true when the deadline moved.
        /// </summary>
        public bool ExtendWhileLoading(TimeSpan elapsed)
        {
            if (elapsed >= HardCap)
            {
                Deadline = HardCap;
                return false;
            }
            var proposed = elapsed + ExtensionStep;
            if (proposed > HardCap) proposed = HardCap;
            if (proposed <= Deadline) return false;
            Deadline = proposed;
            LoadingExtensions++;
            return true;
        }

        /// <summary>One extra confirmation second after loading finished, bounded by HardCap.</summary>
        public bool ExtendForConfirmation(TimeSpan elapsed)
        {
            if (elapsed >= HardCap)
            {
                Deadline = HardCap;
                return false;
            }
            var proposed = elapsed + ExtensionStep;
            if (proposed > HardCap) proposed = HardCap;
            if (proposed <= Deadline) return false;
            Deadline = proposed;
            ConfirmationExtensions++;
            return true;
        }

        /// <summary>Moves the deadline later (for a detected navigation), capped at HardCap.</summary>
        public bool EnsureDeadline(TimeSpan target)
        {
            if (target <= Deadline) return false;
            Deadline = target > HardCap ? HardCap : target;
            return true;
        }

        public bool Expired(TimeSpan elapsed) => elapsed >= Deadline;
        public bool AtHardCap(TimeSpan elapsed) => elapsed >= HardCap;
        public TimeSpan DelayUntilNextPoll(TimeSpan elapsed, TimeSpan pollInterval)
        {
            var remaining = Deadline - elapsed;
            if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
            return pollInterval < remaining ? pollInterval : remaining;
        }
    }

    internal sealed record SettlePollResult(
        TimeSpan Elapsed, bool SettledEarly, bool? SawChange, bool Navigated, string? TitleAfter,
        BrowserPageInfo.BrowserLoadState LoadState, int LoadingExtensions,
        double? ChangedFraction = null);

    /// <summary>
    /// Browser window whose loading state a wait/settle poll checks: the explicit
    /// target window (when it is a browser), else the live task tab's window, else the
    /// foreground window when it is a browser. Zero when there is no browser to check.
    /// </summary>
    private static IntPtr BrowserLoadCheckHandle(IntPtr preferred = default)
    {
        if (preferred != IntPtr.Zero)
        {
            var preferredWindow = WindowTools.FindWindowByHandle(preferred);
            return preferredWindow is not null && IsBrowserWindow(preferredWindow) ? preferred : IntPtr.Zero;
        }
        if (HasLiveTaskTab() && _taskBrowserHandle != IntPtr.Zero) return _taskBrowserHandle;
        var foreground = WindowTools.FindWindowByHandle(WindowTools.ForegroundHandle());
        return foreground is not null && IsBrowserWindow(foreground) ? foreground.Handle : IntPtr.Zero;
    }

    private static async Task<BrowserPageInfo.BrowserLoadState> ProbeBrowserLoadStateAsync(
        IntPtr handle, CancellationToken cancellationToken)
    {
        if (handle == IntPtr.Zero) return BrowserPageInfo.BrowserLoadState.Unknown;
        try
        {
            return await BrowserPageInfo.TryGetLoadStateAsync(
                handle, TimeSpan.FromMilliseconds(800), cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return BrowserPageInfo.BrowserLoadState.Unknown;
        }
    }

    /// <summary>
    /// Waits before the next agent step (e.g. letting an app or page load), polling about
    /// once per second instead of sleeping blindly. When the browser still reports loading
    /// at the end of the requested seconds, the wait is EXTENDED by another second at a
    /// time (bounded) and keeps checking, instead of returning while the page is still
    /// loading and inviting a premature press/click. It returns early once the page is
    /// loaded and the screen is stable. A screenshot of the screen is attached to the
    /// result, so the model does not need a separate screenshot round to check.
    /// Capped per call; a screen that never settles (video, animation) waits in full.
    /// </summary>
    public static async Task<ToolResult> WaitAsync(
        double seconds, string? region = null, CancellationToken cancellationToken = default,
        double? maxTotalSeconds = null)
    {
        if (double.IsNaN(seconds) || seconds < 0) return "Error: seconds must be a number >= 0.";

        var clamped = Math.Min(seconds, 60);
        var shown = clamped % 1 == 0 ? clamped.ToString("0") : clamped.ToString("0.#");
        string head;
        bool? sawChange = null;
        var settledEarlyAny = false;
        if (clamped > 0)
        {
            var requested = TimeSpan.FromSeconds(clamped);
            var maxExtensionSeconds = WaitMaxExtensionSeconds;
            if (maxTotalSeconds is { } maxTotal && double.IsFinite(maxTotal))
            {
                var cap = Math.Min(60, Math.Max(0, maxTotal));
                maxExtensionSeconds = Math.Max(0, Math.Min(maxExtensionSeconds, cap - clamped));
            }

            var poll = await PollPageAsync(
                region, requested, TimeSpan.FromSeconds(maxExtensionSeconds),
                minWait: TimeSpan.FromSeconds(1), unchangedExitAfter: null, baseline: null,
                watchTitle: false, titleBefore: null, targetHandle: IntPtr.Zero,
                cancellationToken);
            sawChange = poll.SawChange;
            var elapsed = poll.Elapsed;
            var loadState = poll.LoadState;
            var extensions = poll.LoadingExtensions;
            var returnedEarly = poll.SettledEarly &&
                                elapsed < requested - TimeSpan.FromMilliseconds(100);
            settledEarlyAny = poll.SettledEarly && loadState != BrowserPageInfo.BrowserLoadState.Loading;

            var parts = new List<string>();
            if (returnedEarly)
            {
                parts.Add($"Waited {elapsed.TotalSeconds:0.#} seconds (requested {shown}; the page was ready and the screen stopped changing, so it returned early instead of waiting in full).");
            }
            else
            {
                var line = $"Waited {elapsed.TotalSeconds:0.#} seconds";
                if (clamped < seconds) line += $" (requested {seconds:0.#}, capped at 60 per call)";
                parts.Add(line + ".");
            }
            if (extensions > 0)
            {
                parts.Add($"The browser still reported loading, so the wait was extended by {extensions} second(s), checking about once per second.");
            }
            if (loadState == BrowserPageInfo.BrowserLoadState.Loading)
            {
                parts.Add("The browser tab STILL reports loading. Choose DO-NOTHING: call wait again with 1-2 seconds (it extends by another second) and do not click, type or press yet; only act after it reports loading finished and the screen is settled.");
            }
            else if (loadState == BrowserPageInfo.BrowserLoadState.Loaded)
            {
                parts.Add("The browser reports loading finished. If the click/input/app/command response is still pending, choose DO-NOTHING and call wait with 1 second again; once the effect/response has arrived, CHECK THE TASK RESULT from this screenshot: if the latest step succeeded, mark it done with update_plan and move to the next step; if it failed or is unverified, try a different approach. If the screen is still moving, call wait again with 1 second (do nothing) instead of acting.");
            }
            else if (sawChange == true && !poll.SettledEarly)
            {
                parts.Add("The screen was still changing during the wait. Choose DO-NOTHING: call wait again with 1 second (extend another second) instead of clicking/pressing; only act once the screen is settled and the result is verified.");
            }
            else
            {
                parts.Add("If you are waiting for a click/mouse input/app/command response that has not arrived yet, choose DO-NOTHING and call wait again with 1 second; once it has arrived, CHECK THE TASK RESULT from the screenshot (success -> mark the step done and move on; failed/unverified -> try a different approach).");
            }
            head = string.Join(" ", parts);
        }
        else
        {
            head = "Waited 0 seconds.";
        }

        string? image = null;
        string? viewId = null;
        var captureError = "";
        try
        {
            var shot = await TakeScreenshotAsync(region);
            image = shot.ImageDataUri;
            viewId = shot.ViewId;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // No screen to capture (locked/session): the wait itself still happened.
            captureError = ex.Message;
        }

        var tail = captureError.Length == 0
            ? $" A screenshot of the screen now is attached (view_id=\"{viewId}\"; pass it with mouse_move/click_at/scroll_at aimed from this image): " +
              "DO-NOTHING is valid after any action while its response/effect is still pending - call wait again with 1 second; once it has arrived, CHECK THE TASK RESULT - success means mark the step done and move to the next step, failure/unverified means try a different approach, still loading means keep waiting instead of clicking (take a separate screenshot only if you need a different monitor or a closer look)."
            : $" (Screenshot capture failed: {captureError})";
        return new ToolResult(
            head + tail, image, ScreenChanged: sawChange, Settled: settledEarlyAny, ViewId: viewId);
    }

    /// <summary>
    /// Before a browser click, navigation key or Enter submit, confirms the task tab has
    /// finished loading: checks about once per second and keeps waiting while the browser
    /// still reports loading, up to <paramref name="maxWait"/> (default 4 seconds). Returns
    /// null when it is safe to act; otherwise a message saying the action was NOT sent
    /// because the page is still loading, so the caller can show a fresh screenshot and
    /// have the model wait and re-aim instead of pressing prematurely.
    /// </summary>
    internal static async Task<string?> BrowserLoadingBlockAsync(
        CancellationToken cancellationToken, TimeSpan? maxWait = null)
    {
        if (!HasLiveTaskTab() || _taskBrowserHandle == IntPtr.Zero)
        {
            return null;
        }
        var limit = maxWait ?? TimeSpan.FromSeconds(4);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var state = await ProbeBrowserLoadStateAsync(_taskBrowserHandle, cancellationToken);
            if (state != BrowserPageInfo.BrowserLoadState.Loading)
            {
                return null;
            }
            if (stopwatch.Elapsed >= limit)
            {
                var elapsed = stopwatch.Elapsed.TotalSeconds.ToString("0.#");
                return $"Not sent: the task tab STILL reports loading after {elapsed}s of about-1-second checks, so clicking or pressing now could mis-click on a moving page. " +
                       "The action was not performed. Choose DO-NOTHING: call wait (1-2 seconds; it checks about once per second and extends while the page is still loading), verify the fresh screenshot below, then aim again with its new view_id.";
            }
            await Task.Delay(LoadPollInterval, cancellationToken);
        }
    }

    /// <summary>A tiny grayscale-ish frame used only to tell "still changing" from "settled".</summary>
    internal readonly struct ScreenFingerprint(byte[] bgra, int stride, int width, int height)
    {
        public byte[] Bgra { get; } = bgra;
        public int Stride { get; } = stride;
        public int Width { get; } = width;
        public int Height { get; } = height;

        /// <summary>Fraction of pixels whose colour changed significantly since <paramref name="other"/>.</summary>
        public double ChangeFraction(ScreenFingerprint other)
        {
            if (Width != other.Width || Height != other.Height) return 1;
            var changed = 0;
            for (var y = 0; y < Height; y++)
            {
                var row = y * Stride;
                var otherRow = y * other.Stride;
                for (var x = 0; x < Width; x++)
                {
                    var i = row + x * 4;
                    var j = otherRow + x * 4;
                    var diff = Math.Abs(Bgra[i] - other.Bgra[j])
                             + Math.Abs(Bgra[i + 1] - other.Bgra[j + 1])
                             + Math.Abs(Bgra[i + 2] - other.Bgra[j + 2]);
                    if (diff > 60) changed++;
                }
            }
            return (double)changed / (Width * Height);
        }
    }

    internal static object? CaptureScreenBaselineFrame(string? region) =>
        CaptureScreenFingerprint(region) is { } frame ? frame : null;

    private static ScreenFingerprint? CaptureScreenFingerprint(string? region)
    {
        var bounds = GetScreenBounds(region);
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;

        using var full = new Bitmap(bounds.Width, bounds.Height);
        using (var g = Graphics.FromImage(full))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        using var thumb = new Bitmap(96, 54);
        using (var g = Graphics.FromImage(thumb))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(full, 0, 0, thumb.Width, thumb.Height);
        }

        var data = thumb.LockBits(new Rectangle(0, 0, thumb.Width, thumb.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return new ScreenFingerprint(bytes, data.Stride, thumb.Width, thumb.Height);
        }
        finally
        {
            thumb.UnlockBits(data);
        }
    }

    internal static ScreenFingerprint? CaptureRectFingerprint(Rectangle bounds)
    {
        bounds = WindowTools.ClipToVirtualScreen(bounds);
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;

        using var full = new Bitmap(bounds.Width, bounds.Height);
        using (var g = Graphics.FromImage(full))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        var longest = Math.Max(bounds.Width, bounds.Height);
        var scale = (double)WindowFingerprintSide / longest;
        var thumbW = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        var thumbH = Math.Max(1, (int)Math.Round(bounds.Height * scale));

        using var thumb = new Bitmap(thumbW, thumbH);
        using (var g = Graphics.FromImage(thumb))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(full, 0, 0, thumbW, thumbH);
        }

        var data = thumb.LockBits(new Rectangle(0, 0, thumb.Width, thumb.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return new ScreenFingerprint(bytes, data.Stride, thumb.Width, thumb.Height);
        }
        finally
        {
            thumb.UnlockBits(data);
        }
    }

    internal static ScreenFingerprint? CaptureWindowFingerprint(IntPtr handle)
    {
        var t = WindowTools.DescribeTarget(handle);
        if (t is null || t.Minimized) return null;
        return CaptureRectFingerprint(WindowTools.ClipToVirtualScreen(t.Bounds));
    }

    /// <summary>
    /// Load-aware settle poll: polls about once per second until the screen settles, the
    /// time allowance runs out, or (when given) the screen has not changed at all for
    /// <paramref name="unchangedExitAfter"/>. While the browser reports loading the poll
    /// clears stability, extends the deadline by another second (bounded by
    /// <paramref name="maxExtension"/>) and keeps checking, so a mid-load frame or still
    /// loading page is never reported as settled. When <paramref name="watchTitle"/> is
    /// set, a target-window title change marks a navigation and grants a longer allowance.
    /// A screen that was already stable from the start with an unknown load state never
    /// settles early, so a wait issued just before a slow app window appears still waits
    /// in full.
    /// </summary>
    internal static async Task<SettlePollResult> PollPageAsync(
        string? region, TimeSpan baseWait, TimeSpan maxExtension, TimeSpan minWait,
        TimeSpan? unchangedExitAfter, ScreenFingerprint? baseline,
        bool watchTitle, string? titleBefore, IntPtr targetHandle,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<BrowserPageInfo.BrowserLoadState>>? loadProbe = null,
        Func<CancellationToken, Task<double?>>? changeProbe = null,
        TimeSpan? pollInterval = null,
        IntPtr windowHandle = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var budget = new LoadWaitBudget(baseWait, maxExtension);
        var interval = pollInterval is { } pi && pi > TimeSpan.Zero ? pi : LoadPollInterval;
        var windowScoped = windowHandle != IntPtr.Zero;
        var loadHandle = BrowserLoadCheckHandle(targetHandle);
        string TargetTitle() => targetHandle != IntPtr.Zero ? WindowTools.TitleByHandle(targetHandle) : "";

        ScreenFingerprint? previous = baseline;
        if (changeProbe is null && previous is null)
        {
            try
            {
                previous = await Task.Run(() => windowScoped
                    ? CaptureWindowFingerprint(windowHandle)
                    : CaptureScreenFingerprint(region), cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch { previous = null; }
        }
        var canObserve = changeProbe is not null || previous is not null;
        bool? sawChange = null;
        double? maxFraction = null;
        void TrackFraction(double? fraction)
        {
            if (!windowScoped || fraction is null) return;
            maxFraction = maxFraction is { } m ? Math.Max(m, fraction.Value) : fraction.Value;
        }
        var stablePolls = 0;
        var navigated = false;
        TimeSpan? navigatedAt = null;
        string? titleAfter = titleBefore;
        var loadState = BrowserPageInfo.BrowserLoadState.Unknown;

        while (true)
        {
            var delay = budget.DelayUntilNextPoll(stopwatch.Elapsed, interval);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);

            if (changeProbe is not null)
            {
                double? fraction;
                try { fraction = await changeProbe(cancellationToken); }
                catch (OperationCanceledException) { throw; }
                catch { fraction = null; }
                if (fraction is null)
                {
                    canObserve = false;
                }
                else
                {
                    TrackFraction(fraction);
                    if (IsSignificantChange(fraction.Value, windowScoped))
                    {
                        sawChange = true;
                        stablePolls = 0;
                    }
                    else
                    {
                        sawChange ??= false;
                        stablePolls++;
                    }
                }
            }
            else if (canObserve)
            {
                ScreenFingerprint? current;
                try
                {
                    current = await Task.Run(() => windowScoped
                        ? CaptureWindowFingerprint(windowHandle)
                        : CaptureScreenFingerprint(region), cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch { current = null; }

                if (current is null)
                {
                    canObserve = false;
                }
                else
                {
                    var fraction = previous!.Value.ChangeFraction(current.Value);
                    previous = current;
                    TrackFraction(fraction);
                    // >0.5% of pixels changing significantly: page loads/layout shifts clear
                    // this easily, while a blinking caret, clock or taskbar widget stays below it.
                    if (IsSignificantChange(fraction, windowScoped))
                    {
                        sawChange = true;
                        stablePolls = 0;
                    }
                    else
                    {
                        // A successful poll with no visible change is the first real evidence.
                        sawChange ??= false;
                        stablePolls++;
                    }
                }
            }

            if (watchTitle)
            {
                var title = TargetTitle();
                if (title.Length > 0)
                {
                    if (!navigated && !string.IsNullOrWhiteSpace(titleBefore) &&
                        !string.Equals(title, titleBefore, StringComparison.Ordinal))
                    {
                        navigated = true;
                        navigatedAt = stopwatch.Elapsed;
                        // A navigating page is often blank/mid-layout for a moment: allow
                        // a longer (still bounded) settle window after the title changed.
                        budget.EnsureDeadline(navigatedAt.Value + TimeSpan.FromSeconds(2));
                    }
                    titleAfter = title;
                }
            }

            loadState = loadProbe is not null
                ? await loadProbe(cancellationToken)
                : await ProbeBrowserLoadStateAsync(loadHandle, cancellationToken);
            var loading = loadState == BrowserPageInfo.BrowserLoadState.Loading;
            var elapsed = stopwatch.Elapsed;

            if (loading)
            {
                // Never call the page settled while the browser still loads: grant another
                // second (up to the hard cap) and check again about a second later.
                stablePolls = 0;
                budget.ExtendWhileLoading(elapsed);
                elapsed = stopwatch.Elapsed;
            }
            else
            {
                var requiredStable = watchTitle && navigated &&
                                     loadState != BrowserPageInfo.BrowserLoadState.Loaded ? 2 : 1;
                var sinceNavigation = navigatedAt is { } at ? elapsed - at : TimeSpan.Zero;
                var minSinceNavigation = watchTitle && navigated
                    ? TimeSpan.FromSeconds(1) - TimeSpan.FromMilliseconds(50)
                    : TimeSpan.Zero;

                if (canObserve && elapsed >= minWait &&
                    (sawChange == true || (watchTitle && navigated)) &&
                    stablePolls >= requiredStable && sinceNavigation >= minSinceNavigation)
                {
                    return new SettlePollResult(elapsed, true, sawChange, navigated, titleAfter,
                        loadState, budget.LoadingExtensions, windowScoped ? maxFraction : null);
                }
                if (canObserve && sawChange != true && !navigated &&
                    unchangedExitAfter is { } limit && elapsed >= limit)
                {
                    return new SettlePollResult(elapsed, true, sawChange, navigated, titleAfter,
                        loadState, budget.LoadingExtensions, windowScoped ? maxFraction : null);
                }
                if (loadState == BrowserPageInfo.BrowserLoadState.Loaded &&
                    sawChange != true && stablePolls >= 2 && elapsed >= minWait)
                {
                    return new SettlePollResult(elapsed, true, false, navigated, titleAfter,
                        loadState, budget.LoadingExtensions, windowScoped ? maxFraction : null);
                }
            }

            elapsed = stopwatch.Elapsed;
            if (budget.Expired(elapsed))
            {
                if (loading)
                {
                    // Extended up to the hard cap and still loading: report unsettled.
                    return new SettlePollResult(elapsed, false, sawChange, navigated, titleAfter,
                        loadState, budget.LoadingExtensions, windowScoped ? maxFraction : null);
                }
                // Loading just finished at the deadline: allow one confirmation poll so the
                // settled frame is observed instead of reporting a freshly changed screen.
                if (budget.LoadingExtensions > 0 && budget.ConfirmationExtensions == 0 && canObserve &&
                    (sawChange == true || navigated || loadState == BrowserPageInfo.BrowserLoadState.Loaded) &&
                    budget.ExtendForConfirmation(elapsed))
                {
                    continue;
                }
                return new SettlePollResult(elapsed, false, sawChange, navigated, titleAfter,
                    loadState, budget.LoadingExtensions, windowScoped ? maxFraction : null);
            }
        }
    }

    /// <summary>
    /// Polls until the screen settles (briefly, for action results like clicks) and attaches
    /// a screenshot of the result, so verifying an action does not cost the model extra
    /// wait + screenshot rounds. The result says whether the screen changed (and, when
    /// <paramref name="navigationPossible"/>, whether the foreground window title changed -
    /// a browser navigation - in which case the settle window is longer: up to ~4s with
    /// three stable polls, so a mid-load frame is not presented as final).
    /// A failed screenshot capture only removes the image: the settle evidence
    /// (screen changed / navigated / title / settled) is always reported.
    /// </summary>
    private static async Task<ToolResult> SettleAndScreenshotAsync(
        string resultText, string? region, ScreenFingerprint? baseline, CancellationToken cancellationToken,
        string? titleBefore = null, bool navigationPossible = false, bool reportNoChange = true,
        ToolResult? semantics = null, IntPtr targetHandle = default, string? addressBefore = null,
        IntPtr windowHandle = default, (int X, int Y)? pointer = null)
    {
        var note = "";
        bool? sawChange = null;
        double? changedFraction = null;
        var settledEarly = false;
        var navigated = false;
        string? titleAfter = titleBefore;
        bool? navigationVerified = null;
        var loadState = BrowserPageInfo.BrowserLoadState.Unknown;
        var loadingExtensions = 0;
        var settleWatch = Stopwatch.StartNew();
        try
        {
            TimeSpan elapsed;
            if (navigationPossible)
            {
                var poll = await PollPageAsync(
                    region, SettleMotionWindow, SettleMaxExtension,
                    minWait: SettleMinWait, unchangedExitAfter: SettleMotionWindow,
                    baseline, watchTitle: true, titleBefore, targetHandle, cancellationToken,
                    windowHandle: windowHandle);
                elapsed = poll.Elapsed;
                settledEarly = poll.SettledEarly;
                sawChange = poll.SawChange;
                changedFraction = poll.ChangedFraction;
                navigated = poll.Navigated;
                titleAfter = poll.TitleAfter;
                loadState = poll.LoadState;
                loadingExtensions = poll.LoadingExtensions;
                if (targetHandle != IntPtr.Zero)
                {
                    // Navigation is only verified within the verified selected task tab:
                    // if the selected tab changed, before/after URIs would belong to
                    // different tabs and prove nothing.
                    if (await SelectedTaskTabStillMatchesAsync(targetHandle, cancellationToken))
                    {
                        var addressAfter = await ReadTargetAddressAsync(targetHandle, cancellationToken);
                        navigationVerified = BrowserUrlVerifier.NavigationFromAddresses(addressBefore, addressAfter);
                    }
                    else
                    {
                        navigationVerified = false;
                    }
                }
            }
            else
            {
                var poll = await PollPageAsync(
                    region, SettleMotionWindow, SettleMaxExtension,
                    minWait: SettleMinWait, unchangedExitAfter: SettleMotionWindow,
                    baseline, watchTitle: false, titleBefore: null, targetHandle, cancellationToken,
                    windowHandle: windowHandle);
                elapsed = poll.Elapsed;
                settledEarly = poll.SettledEarly;
                sawChange = poll.SawChange;
                changedFraction = poll.ChangedFraction;
                loadState = poll.LoadState;
                loadingExtensions = poll.LoadingExtensions;
            }

            note = ActionChangeNote(sawChange, settledEarly, elapsed, navigated, titleAfter, reportNoChange,
                navigationVerified, loadState, loadingExtensions, changedFraction);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Settle polling itself failed (locked session etc.): the screen was not
            // observed, so report it as unknown rather than as "no change".
            note = ActionChangeNote(null, false, TimeSpan.Zero, false, null, reportNoChange, null);
        }
        settleWatch.Stop();
        var settleMs = settleWatch.ElapsedMilliseconds;

        string? image = null;
        string? viewId = null;
        long mediaMs = 0;
        var shotNote = "A screenshot of the screen after the action is attached, so you can verify the result from it.";
        var mediaWatch = Stopwatch.StartNew();
        try
        {
            if (windowHandle != IntPtr.Zero)
            {
                var windowShot = await CaptureWindowViewAsync(null, null, null, cancellationToken, explicitHandle: windowHandle, pointerMarker: pointer);
                if (windowShot.ImageDataUri is not null)
                {
                    image = windowShot.ImageDataUri;
                    viewId = windowShot.ViewId;
                    shotNote = $"A screenshot of the window after the action is attached (view_id=\"{viewId}\"; pass it with mouse_move/click_at/scroll_at aimed from this image), so you can verify the result from it.";
                    if (pointer is { } windowPointer && windowShot.Bounds.Contains(windowPointer.X, windowPointer.Y))
                        shotNote += $" A red target ring in the image marks the pointer at screen ({windowPointer.X},{windowPointer.Y}); check the ring sits on the target before acting again.";
                }
                else
                {
                    shotNote = windowShot.Text;
                }
            }
            else
            {
                var shot = await TakeScreenshotAsync(region, pointerMarker: pointer);
                image = shot.ImageDataUri;
                viewId = shot.ViewId;
                shotNote = $"A screenshot of the screen after the action is attached (view_id=\"{viewId}\"; pass it with mouse_move/click_at/scroll_at aimed from this image), so you can verify the result from it.";
                if (pointer is { } screenPointer && shot.ImageDataUri is not null && shot.ViewBounds.Contains(screenPointer.X, screenPointer.Y))
                    shotNote += $" A red target ring in the image marks the pointer at screen ({screenPointer.X},{screenPointer.Y}); check the ring sits on the target before acting again.";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Only the capture failed: keep the settle evidence and say the image is missing.
            shotNote = $"(Screenshot capture failed: {ex.Message})";
        }
        finally
        {
            mediaWatch.Stop();
            mediaMs = mediaWatch.ElapsedMilliseconds;
        }
        VisionLog?.Invoke($"[app] action settle settle_ms={settleMs}, media_ms={mediaMs}");

        var sem = semantics ?? new ToolResult("");
        return new ToolResult(
            resultText + note + " " + shotNote,
            image,
            ScreenChanged: sawChange,
            Navigated: navigationPossible ? navigated : sem.Navigated,
            PageTitle: navigationPossible ? titleAfter : sem.PageTitle,
            Settled: settledEarly,
            InputApplied: sem.InputApplied,
            SubmitAttempted: sem.SubmitAttempted,
            SubmitBlocked: sem.SubmitBlocked,
            AddressMatch: sem.AddressMatch,
            AddressClass: sem.AddressClass,
            FocusKind: sem.FocusKind,
            ViewId: viewId ?? sem.ViewId,
            NavigationVerified: navigationVerified ?? sem.NavigationVerified,
            Dispatched: sem.Dispatched,
            TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : sem.TargetHwnd);
    }

    private static async Task<string?> ReadTargetAddressAsync(IntPtr targetHandle, CancellationToken cancellationToken)
    {
        if (targetHandle == IntPtr.Zero) return null;
        try
        {
            return await BrowserPageInfo.TryGetAddressBarAsync(
                targetHandle, TimeSpan.FromMilliseconds(1000), cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    /// <summary>Human/model-facing summary of what a settle poll observed after an action.</summary>
    internal static string FormatWindowChangeNote(double? changedFraction, bool? sawChange)
    {
        if (changedFraction is null) return "";
        if (changedFraction > 0)
            return $" Changed {changedFraction.Value * 100:0.0}% of the window's pixels.";
        if (changedFraction == 0 && sawChange == false)
            return " The window did not visibly change after this action: if you expected a change, take a zoomed screenshot of the target (view_id + crop_*) and check the coordinates before acting again.";
        return "";
    }

    private static string ActionChangeNote(
        bool? sawChange, bool settledEarly, TimeSpan elapsed, bool navigated, string? titleAfter,
        bool reportNoChange, bool? navigationVerified = null,
        BrowserPageInfo.BrowserLoadState loadState = BrowserPageInfo.BrowserLoadState.Unknown,
        int loadingExtensions = 0, double? changedFraction = null)
    {
        var seconds = $"{elapsed.TotalSeconds:0.#}";
        var loading = loadState == BrowserPageInfo.BrowserLoadState.Loading;
        var loadSuffix = loading
            ? " The browser tab STILL reports loading: choose DO-NOTHING - call wait (1-2 seconds; it checks about once per second and extends by another second while loading), do not click or press yet, and verify from a fresh screenshot before acting."
            : loadingExtensions > 0
                ? $" The poll checked about once per second and extended by {loadingExtensions} second(s) while the browser still reported loading."
                : "";
        string core;
        if (navigationVerified == true)
        {
            core = $" (the target tab's address changed - navigation verified from the full URI after {seconds}s; check the screenshot for the page state).";
        }
        else if (navigated)
        {
            var title = (titleAfter ?? "").Replace("\"", "'");
            core = $" (the target window title changed to \"{title}\" after {seconds}s - a hint only; the title change alone does not prove navigation, verify the page/address and wait if it is not settled).";
        }
        else if (sawChange is null)
        {
            // The poll could not read the screen: the action's effect is unknown.
            core = " (the screen could not be observed after this action - take a screenshot to verify the result before acting).";
        }
        else if (loading)
        {
            core = $" (the browser tab still reports loading after {seconds}s - it may still be loading; verify from the screenshot before acting).";
        }
        else if (sawChange == true && settledEarly)
        {
            core = $" (screen changed, then settled after {seconds}s; pixel change is a hint, not proof of the action's result).";
        }
        else if (sawChange == true)
        {
            core = $" (the screen was still changing after {seconds}s, so it may still be loading or playing; choose DO-NOTHING - call wait with 1 second instead of clicking/pressing until it settles, or check the task result from the screenshot).";
        }
        else
        {
            core = reportNoChange
                ? " (no visible pixel change after this action - changed=false is only a hint and does not prove failure; verify target-specific evidence before repeating it)."
                : "";
        }
        return core + loadSuffix + (reportNoChange ? FormatWindowChangeNote(changedFraction, sawChange) : "");
    }

    /// <summary>
    /// Waits for a just-opened page to settle, for the URL-open verification in the launch
    /// auto-locate (<see cref="LocateLaunchedWindowAsync"/>): polls the screen (a fresh frame
    /// unless a pre-navigation <paramref name="baseline"/> is given, so a page that is already
    /// up still gets a moment) until it changed and then stopped,
    /// and gives up early after <paramref name="maxWait"/>. <paramref name="unchangedExitAfter"/>
    /// sets the unchanged-screen exit limit; pass null when the window may still be blank
    /// (a freshly opened page) - first paint arrives later than the unchanged window, so
    /// exiting early would report "no change" for a page that is still loading.
    /// </summary>
    /// <param name="baseline">
    /// A frame captured before the navigation this wait is verifying (the reuse path takes
    /// one before touching the address bar), so a page that loads is seen as a change even
    /// when the new tab/window looked the same at the start of the poll. Null captures a
    /// fresh frame (the launch path, where the window may still be blank).
    /// </param>
    private static async Task<SettlePollResult> WaitForPageSettleAsync(
        string? region, TimeSpan maxWait, CancellationToken cancellationToken,
        TimeSpan? unchangedExitAfter, ScreenFingerprint? baseline = null,
        IntPtr targetHandle = default, TimeSpan? maxExtension = null)
    {
        return await PollPageAsync(
            region, maxWait, maxExtension ?? SettleMaxExtension,
            minWait: SettleMinWait, unchangedExitAfter, baseline,
            watchTitle: false, titleBefore: null, targetHandle, cancellationToken);
    }

    // ---------------------------------------------------------------------
    // Screen capture + input (computer-use tools). Coordinates crossing the
    // model boundary are normalized 0-1000 over the screenshot; everything
    // here maps them into the same physical pixel space the screenshot was
    // captured in (the app is PerMonitorV2 DPI-aware, so bounds and cursor
    // positions agree). Action methods validate before touching the mouse
    // or keyboard, so bad coordinates never move the cursor.
    // ---------------------------------------------------------------------

    private const int MaxScreenshotDimension = 1280;

    /// <summary>
    /// Bounds of a capture region: the primary screen, every monitor for "virtual", or one
    /// physical monitor for "1"/"2"/"monitor2"/"secondary" (see display_info for numbering).
    /// </summary>
    public static Rectangle GetScreenBounds(string? region)
    {
        var spec = (region ?? "").Trim().ToLowerInvariant();
        if (spec is "virtual" or "all" or "all monitors" or "allmonitors")
        {
            return SystemInformation.VirtualScreen;
        }

        var screens = Screen.AllScreens;
        if (screens.Length == 0)
        {
            return Screen.PrimaryScreen?.Bounds ?? SystemInformation.VirtualScreen;
        }

        if (WindowTools.TryParseMonitorIndex(spec, out var index))
        {
            return index >= 1 && index <= screens.Length
                ? screens[index - 1].Bounds
                : (Screen.PrimaryScreen?.Bounds ?? screens[0].Bounds);
        }

        if (spec == "secondary")
        {
            foreach (var screen in screens)
            {
                if (!screen.Primary) return screen.Bounds;
            }
        }

        return Screen.PrimaryScreen?.Bounds ?? screens[0].Bounds;
    }

    /// <summary>Maps normalized 0-1000 screenshot coordinates to screen pixels inside <paramref name="bounds"/>.</summary>
    public static (int X, int Y) MapNormalizedToScreen(double x, double y, Rectangle bounds)
    {
        var px = bounds.Left + (int)Math.Round(Math.Clamp(x, 0, 1000) / 1000.0 * Math.Max(0, bounds.Width - 1));
        var py = bounds.Top + (int)Math.Round(Math.Clamp(y, 0, 1000) / 1000.0 * Math.Max(0, bounds.Height - 1));
        return (px, py);
    }

    private static string RegionLabel(string? region)
    {
        var spec = (region ?? "").Trim();
        if (string.Equals(spec, "virtual", StringComparison.OrdinalIgnoreCase))
        {
            return "virtual (all monitors)";
        }

        var layout = DisplayLayout.DescribeAll();
        if (WindowTools.TryParseMonitorIndex(spec, out var index) && index >= 1)
        {
            var display = layout.FirstOrDefault(d => d.MonitorNumber == index);
            if (display is not null) return DisplayLayout.Label(display);
            var name = index <= Screen.AllScreens.Length ? Screen.AllScreens[index - 1].DeviceName : "";
            return string.IsNullOrWhiteSpace(name) ? $"monitor {index}" : $"monitor {index} ({name})";
        }

        if (string.Equals(spec, "secondary", StringComparison.OrdinalIgnoreCase))
        {
            var secondary = layout.FirstOrDefault(d => !d.IsPrimary);
            return secondary is null ? "secondary monitor" : $"secondary monitor - {DisplayLayout.Label(secondary)}";
        }

        var primary = layout.FirstOrDefault(d => d.IsPrimary);
        return primary is null ? "primary" : $"primary ({DisplayLayout.Label(primary)})";
    }

    /// <summary>Human-readable monitor label for logs/messages (includes position/orientation and Windows display number).</summary>
    public static string DescribeRegion(string? region) => RegionLabel(region);

    // ---- Two-tier vision (overview + native zoom) and dynamic image tokens ----

    /// <summary>Longest side of overview/crop images sent to the vision model (configurable via AppSettings.VisionOverviewMaxSide).</summary>
    public static int VisionOverviewMaxSide { get; set; } = 1280;

    /// <summary>True for NativeFullMonitor mode: send the native full-resolution frame every time.</summary>
    public static bool VisionNativeFullMonitor { get; set; }

    /// <summary>Optional log sink for capture diagnostics (follows the app's "[app] ..." style).</summary>
    public static Action<string>? VisionLog { get; set; }

    /// <summary>Applies AppSettings.VisionMode / VisionOverviewMaxSide to screenshot capture.</summary>
    public static void ApplyVisionSettings(string? mode, int overviewMaxSide)
    {
        VisionNativeFullMonitor = string.Equals(mode?.Trim(), "NativeFullMonitor", StringComparison.OrdinalIgnoreCase);
        VisionOverviewMaxSide = overviewMaxSide is >= 320 and <= 8192 ? overviewMaxSide : 1280;
    }

    /// <summary>
    /// Overview image size: downscaled to fit <paramref name="maxSide"/> on the longest side
    /// (never upscaled), or native full resolution in NativeFullMonitor mode.
    /// </summary>
    internal static (int Width, int Height) ComputeOverviewSize(int nativeWidth, int nativeHeight, int maxSide, bool nativeFullMonitor)
    {
        var w = Math.Max(1, nativeWidth);
        var h = Math.Max(1, nativeHeight);
        if (nativeFullMonitor) return (w, h);
        var cap = maxSide >= 1 ? maxSide : 1280;
        var maxDim = Math.Max(w, h);
        if (maxDim <= cap) return (w, h);
        var scale = (double)cap / maxDim;
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
    }

    /// <summary>
    /// Crop image size from the native bitmap: upscaled up to 4x for small crops and
    /// always capped at <paramref name="maxSide"/> on the longest side.
    /// </summary>
    internal static (int Width, int Height) ComputeCropSize(int cropWidth, int cropHeight, int maxSide)
    {
        var w = Math.Max(1, cropWidth);
        var h = Math.Max(1, cropHeight);
        var cap = maxSide >= 1 ? maxSide : 1280;
        var maxDim = Math.Max(w, h);
        var scale = maxDim > cap ? (double)cap / maxDim : Math.Min(4.0, (double)cap / maxDim);
        if (Math.Abs(scale - 1.0) < 0.001) return (w, h);
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
    }

    /// <summary>
    /// A zoomed sub-rectangle of a monitor, in normalized 0-1000 coordinates over that
    /// monitor (the same space the model uses for click_at/scroll_at). A cropped
    /// screenshot shows only this rectangle, upscaled so small controls are readable;
    /// clicks aimed from it map back inside the rectangle.
    /// </summary>
    public readonly record struct ScreenshotCrop(double X, double Y, double Width, double Height)
    {
        /// <summary>The crop as physical screen pixels inside <paramref name="regionBounds"/>.</summary>
        public Rectangle ToBounds(Rectangle regionBounds)
        {
            if (regionBounds.Width <= 0 || regionBounds.Height <= 0) return regionBounds;
            var x = Math.Clamp(X, 0, 999);
            var y = Math.Clamp(Y, 0, 999);
            var w = Math.Clamp(Width, 1, 1000 - x);
            var h = Math.Clamp(Height, 1, 1000 - y);
            var left = regionBounds.Left + (int)Math.Round(x / 1000.0 * Math.Max(0, regionBounds.Width - 1));
            var top = regionBounds.Top + (int)Math.Round(y / 1000.0 * Math.Max(0, regionBounds.Height - 1));
            var right = regionBounds.Left + (int)Math.Round((x + w) / 1000.0 * Math.Max(0, regionBounds.Width - 1));
            var bottom = regionBounds.Top + (int)Math.Round((y + h) / 1000.0 * Math.Max(0, regionBounds.Height - 1));
            var width = Math.Max(1, Math.Min(right - left, regionBounds.Right - left));
            var height = Math.Max(1, Math.Min(bottom - top, regionBounds.Bottom - top));
            return new Rectangle(left, top, width, height);
        }

        /// <summary>
        /// Normalizes optional crop_* values (missing x/y default to 0, missing width/height
        /// extend to the monitor's far edge). Returns false with an error message when any
        /// supplied value is out of range or the crop would be unusably small.
        /// </summary>
        public static bool TryNormalize(double? x, double? y, double? width, double? height,
            out ScreenshotCrop crop, out string error)
        {
            crop = default;
            error = "";
            if (x is null && y is null && width is null && height is null)
            {
                error = "no crop values were given.";
                return false;
            }
            foreach (var (name, value) in new[] { ("crop_x", x), ("crop_y", y), ("crop_width", width), ("crop_height", height) })
            {
                if (value is { } v && (!double.IsFinite(v) || v < 0 || v > 1000))
                {
                    error = $"{name} must be between 0 and 1000.";
                    return false;
                }
            }
            var left = x ?? 0;
            var top = y ?? 0;
            var w = width ?? (1000 - left);
            var h = height ?? (1000 - top);
            if (w <= 0 || h <= 0)
            {
                error = "crop_width/crop_height must be positive (the crop would start at or past the far edge).";
                return false;
            }
            w = Math.Min(w, 1000 - left);
            h = Math.Min(h, 1000 - top);
            if (w < 5 || h < 5)
            {
                error = "the crop is too small (at least 5x5 normalized units); widen crop_width/crop_height.";
                return false;
            }
            crop = new ScreenshotCrop(left, top, w, h);
            return true;
        }

        /// <summary>
        /// Normalized 0-1000 crop over <paramref name="monitorBounds"/> that maps back to
        /// exactly <paramref name="targetBounds"/> via <see cref="ToBounds"/> (used to compose
        /// chained zooms into a monitor-relative crop so geometry checks stay exact).
        /// </summary>
        public static ScreenshotCrop FromBounds(Rectangle monitorBounds, Rectangle targetBounds)
        {
            if (monitorBounds.Width <= 1 || monitorBounds.Height <= 1)
                return new ScreenshotCrop(0, 0, 1000, 1000);
            var left = Math.Clamp(targetBounds.Left, monitorBounds.Left, monitorBounds.Right - 1);
            var top = Math.Clamp(targetBounds.Top, monitorBounds.Top, monitorBounds.Bottom - 1);
            var right = Math.Clamp(targetBounds.Right, left + 1, monitorBounds.Right);
            var bottom = Math.Clamp(targetBounds.Bottom, top + 1, monitorBounds.Bottom);
            double x = Math.Clamp((left - monitorBounds.Left) * 1000.0 / (monitorBounds.Width - 1), 0, 999);
            double y = Math.Clamp((top - monitorBounds.Top) * 1000.0 / (monitorBounds.Height - 1), 0, 999);
            double w = Math.Clamp((right - left) * 1000.0 / (monitorBounds.Width - 1), 1, 1000 - x);
            double h = Math.Clamp((bottom - top) * 1000.0 / (monitorBounds.Height - 1), 1, 1000 - y);
            return new ScreenshotCrop(x, y, w, h);
        }
    }

    /// <summary>Physical bounds a screenshot/action view covers: the whole region, or its zoomed crop.</summary>
    public static Rectangle GetViewBounds(string? region, ScreenshotCrop? crop)
    {
        var bounds = GetScreenBounds(region);
        return crop?.ToBounds(bounds) ?? bounds;
    }

    /// <summary>The monitor region name ("primary"/"secondary"/…) a screen rectangle lies on, if any.</summary>
    internal static string? RegionForBounds(System.Drawing.Rectangle bounds) => DisplayLayout.FindAt(bounds)?.MonitorNumber.ToString();

    /// <summary>Reads the real cursor position in screen pixels, falling back to the intended point.</summary>
    internal static (int X, int Y) ReadCursorScreenPosition(int fallbackX, int fallbackY)
    {
        try { if (GetCursorPos(out var p)) return (p.X, p.Y); }
        catch { }
        return (fallbackX, fallbackY);
    }

    /// <summary>
    /// The zoomed crop rectangle (screen pixels) centred on the click point, clamped inside
    /// <paramref name="bounds"/> and capped at 360x240.
    /// </summary>
    internal static Rectangle ComputeClickZoomRect(Rectangle bounds, int x, int y)
    {
        var w = Math.Min(360, Math.Max(1, bounds.Width));
        var h = Math.Min(240, Math.Max(1, bounds.Height));
        var left = Math.Clamp(x - w / 2, bounds.Left, Math.Max(bounds.Left, bounds.Right - w));
        var top = Math.Clamp(y - h / 2, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - h));
        return new Rectangle(left, top, w, h);
    }

    /// <summary>Short label for a crop, for tool results/logs: "crop 750,100 250x120".</summary>
    public static string DescribeCrop(ScreenshotCrop crop) =>
        $"crop {crop.X:0},{crop.Y:0} {crop.Width:0}x{crop.Height:0}";

    /// <summary>
    /// Captures a screen region as a JPEG data URI for the model's vision. With a crop,
    /// only that zoomed rectangle is captured (upscaled up to 4x, to at most 1280px on its
    /// longest side); without one the full monitor is downscaled to fit 1280px as before.
    /// </summary>
    public static Task<(string Text, string ImageDataUri, int Width, int Height, Rectangle ViewBounds, ScreenshotCrop? Crop, string ViewId, int NativeWidth, int NativeHeight, long EncodeMs)>
        TakeScreenshotAsync(string? region, ScreenshotCrop? crop = null, (int X, int Y)? pointerMarker = null) =>
        CaptureScreenshotAsync(region, crop, null, pointerMarker);

    /// <summary>
    /// Captures the native monitor bitmap once, then produces either the overview
    /// (downscaled to the vision cap, or native full-res in NativeFullMonitor mode) or a
    /// crop taken from that native bitmap (upscaled up to 4x, capped on the longest side).
    /// With a <paramref name="parent"/> view the crop is normalized 0-1000 over the parent's
    /// bounds (chained zoom); the composed crop stays monitor-relative for geometry checks.
    /// </summary>
    internal static async Task<(string Text, string ImageDataUri, int Width, int Height, Rectangle ViewBounds, ScreenshotCrop? Crop, string ViewId, int NativeWidth, int NativeHeight, long EncodeMs)>
        CaptureScreenshotAsync(string? region, ScreenshotCrop? crop, BrowserViewRecord? parent, (int X, int Y)? pointerMarker = null) =>
        await Task.Run(() =>
        {
            var effectiveRegion = parent is { } parentView
                ? parentView.Region
                : (string.IsNullOrWhiteSpace(region) ? "primary" : region.Trim());
            var monitorBounds = GetScreenBounds(effectiveRegion);
            Rectangle viewBounds;
            ScreenshotCrop? effectiveCrop;
            string? parentViewId = null;
            if (parent is { } pv)
            {
                parentViewId = pv.ViewId;
                var child = crop ?? throw new InvalidOperationException("A chained zoom requires crop_x/crop_y/crop_width/crop_height.");
                viewBounds = child.ToBounds(pv.Bounds);
                effectiveCrop = ScreenshotCrop.FromBounds(monitorBounds, viewBounds);
            }
            else
            {
                effectiveCrop = crop;
                viewBounds = GetViewBounds(effectiveRegion, crop);
            }

            var view = RegisterScreenshotView(effectiveRegion, effectiveCrop, viewBounds, parentViewId);
            var cap = VisionOverviewMaxSide;
            var nativeFull = VisionNativeFullMonitor;
            using var native = new Bitmap(Math.Max(1, monitorBounds.Width), Math.Max(1, monitorBounds.Height));
            using (var graphics = Graphics.FromImage(native))
            {
                graphics.CopyFromScreen(monitorBounds.Left, monitorBounds.Top, 0, 0, monitorBounds.Size, CopyPixelOperation.SourceCopy);
            }

            Bitmap? cropped = null;
            Bitmap? resized = null;
            Bitmap source;
            var isCrop = crop is not null || parent is not null;
            if (isCrop)
            {
                var rel = new Rectangle(
                    viewBounds.X - monitorBounds.X, viewBounds.Y - monitorBounds.Y,
                    viewBounds.Width, viewBounds.Height);
                rel.Intersect(new Rectangle(0, 0, native.Width, native.Height));
                if (rel.Width <= 0 || rel.Height <= 0) rel = new Rectangle(0, 0, native.Width, native.Height);
                cropped = native.Clone(rel, native.PixelFormat);
                var size = ComputeCropSize(cropped.Width, cropped.Height, cap);
                if (size.Width != cropped.Width || size.Height != cropped.Height)
                {
                    resized = new Bitmap(size.Width, size.Height);
                    using var g = Graphics.FromImage(resized);
                    g.InterpolationMode = size.Width > cropped.Width || size.Height > cropped.Height
                        ? System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic
                        : System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(cropped, 0, 0, resized.Width, resized.Height);
                    source = resized;
                }
                else
                {
                    source = cropped;
                }
            }
            else
            {
                var size = ComputeOverviewSize(native.Width, native.Height, cap, nativeFull);
                if (size.Width != native.Width || size.Height != native.Height)
                {
                    resized = new Bitmap(size.Width, size.Height);
                    using var g = Graphics.FromImage(resized);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(native, 0, 0, resized.Width, resized.Height);
                    source = resized;
                }
                else
                {
                    source = native;
                }
            }

            try
            {
                DrawNormalizedGrid(source);
                if (pointerMarker is { } pointerMarkerPoint &&
                    MapScreenPointToImage(viewBounds, source.Width, source.Height, pointerMarkerPoint.X, pointerMarkerPoint.Y) is { } mappedPointer)
                {
                    DrawPointerMarker(source, mappedPointer.X, mappedPointer.Y);
                }
                using var stream = new MemoryStream();
                var encoder = ImageCodecInfo.GetImageEncoders().First(e => string.Equals(e.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
                var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 65L);
                var encodeWatch = System.Diagnostics.Stopwatch.StartNew();
                source.Save(stream, encoder, parameters);
                encodeWatch.Stop();
                var encodeMs = encodeWatch.ElapsedMilliseconds;
                var dataUri = "data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray());
                ImageCostRegistry.Register(dataUri, source.Width, source.Height);
                var imageTokens = ChatClient.EstimateImageTokens(source.Width, source.Height);
                VisionLog?.Invoke(
                    $"[app] screenshot capture native {native.Width}x{native.Height}, shown {source.Width}x{source.Height}, " +
                    $"encode {encodeMs}ms, image_tokens={imageTokens}");

                var spec = string.IsNullOrWhiteSpace(effectiveRegion) ? "primary" : effectiveRegion.Trim();
                string text;
                var viewHint =
                    $" view_id=\"{view.ViewId}\": pass this exact view_id with mouse_move/click_at/scroll_at aimed from this image; " +
                    "coordinates are normalized 0-1000 across this view (0,0 top-left). A newer screenshot/action image makes this view_id stale and it is rejected. " +
                    "The image carries a labelled 10x10 grid: lines mark normalized 100-900 (x labels along the top, y labels down the left).";
                if (isCrop)
                {
                    var zoom = effectiveCrop ?? ScreenshotCrop.FromBounds(monitorBounds, viewBounds);
                    var originDesc = parent is { } parentForText
                        ? $"chained zoom {DescribeCrop(crop!.Value)} normalized over parent view_id=\"{parentForText.ViewId}\" " +
                          $"(bounds origin {parentForText.Bounds.Left},{parentForText.Bounds.Top} size {parentForText.Bounds.Width}x{parentForText.Bounds.Height}), " +
                          $"effective {DescribeCrop(zoom)} over the monitor"
                        : $"{DescribeCrop(zoom)} normalized over that monitor";
                    text = $"Zoomed screenshot of the {RegionLabel(effectiveRegion)} screen ({originDesc}, " +
                           $"covering screen rect origin {viewBounds.Left},{viewBounds.Top} size {viewBounds.Width}x{viewBounds.Height} native pixels, shown at {source.Width}x{source.Height})." +
                           viewHint +
                           $" This view carries crop_x={zoom.X:0}, crop_y={zoom.Y:0}, crop_width={zoom.Width:0}, crop_height={zoom.Height:0}, region=\"{spec}\"" +
                           (parent is { } parentMeta ? $", parent_view_id=\"{parentMeta.ViewId}\"" : "") +
                           "; you do not need to resend crop_* (and conflicting crop_* values are rejected). " +
                           $"For a tighter look, take another screenshot with view_id=\"{view.ViewId}\" and crop_* normalized 0-1000 over this view.";
                }
                else
                {
                    text = $"Screenshot of the {RegionLabel(effectiveRegion)} screen ({source.Width}x{source.Height} pixels, origin {viewBounds.Left},{viewBounds.Top}; native {native.Width}x{native.Height})." +
                           viewHint +
                           $" This view is region=\"{spec}\" (omit region or pass the same value). To read a small control (dropdown, bookmark label), take another screenshot with crop_x/crop_y/crop_width/crop_height, " +
                           $"or pass view_id=\"{view.ViewId}\" with crop_* to zoom relative to this image (normalized 0-1000 over this view). " +
                           "This shows only this monitor: an app missing here is on another monitor, not necessarily behind other windows - check list_windows/display_info for which monitor it is on.";
                }
                return (text, dataUri, source.Width, source.Height, viewBounds, effectiveCrop, view.ViewId, native.Width, native.Height, encodeMs);
            }
            finally
            {
                resized?.Dispose();
                cropped?.Dispose();
            }
        });

    /// <summary>Result of a window-scoped screenshot: image (when captured) plus window metadata.</summary>
    internal sealed record WindowCapture(
        string Text, string? ImageDataUri, int Width, int Height, string? ViewId, string Region,
        Rectangle Bounds, IntPtr WindowHandle, string Title, string Monitor, bool Minimized,
        int NativeWidth, int NativeHeight, long EncodeMs);

    /// <summary>
    /// Plans the visible window rect and the captured view rect for a window screenshot.
    /// A parent view chains the crop relative to the parent's bounds; otherwise the crop is
    /// normalized over the window rect. Both are intersected with the on-screen window.
    /// </summary>
    internal static bool TryPlanWindowView(
        Rectangle windowRect, Rectangle virtualScreen, ScreenshotCrop? crop, Rectangle? parentBounds,
        out Rectangle visibleWindow, out Rectangle viewBounds, out string error)
    {
        visibleWindow = WindowTools.ClipToVirtualScreen(windowRect, virtualScreen);
        viewBounds = Rectangle.Empty;
        error = "";
        if (visibleWindow.Width <= 0 || visibleWindow.Height <= 0)
        {
            error = "the window is off-screen";
            return false;
        }
        if (parentBounds is { } pb)
        {
            viewBounds = crop is { } c ? c.ToBounds(pb) : pb;
            viewBounds.Intersect(visibleWindow);
        }
        else if (crop is { } c2)
        {
            viewBounds = c2.ToBounds(windowRect);
            viewBounds.Intersect(visibleWindow);
        }
        else
        {
            viewBounds = visibleWindow;
        }
        if (viewBounds.Width <= 0 || viewBounds.Height <= 0)
        {
            error = "the requested crop is outside the visible window";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Captures a window's on-screen rectangle (or a crop of it) as a window-scoped view:
    /// coordinates are normalized 0-1000 across the returned image and the view is anchored
    /// to the window's visible screen rect so it is refused when the window moves/resizes.
    /// Minimized, off-screen, missing or bad-crop windows return text only (no image).
    /// </summary>
    internal static async Task<WindowCapture> CaptureWindowViewAsync(
        string? windowSpec, ScreenshotCrop? crop, BrowserViewRecord? parent,
        CancellationToken cancellationToken = default, IntPtr explicitHandle = default,
        (int X, int Y)? pointerMarker = null)
    {
        var spec = windowSpec?.Trim();
        IntPtr handle;
        if (explicitHandle != IntPtr.Zero)
            handle = explicitHandle;
        else if (parent is { WindowScoped: true } pw)
            handle = pw.WindowHandle;
        else if (string.IsNullOrEmpty(spec) ||
                 spec.Equals("task", StringComparison.OrdinalIgnoreCase) ||
                 spec.Equals("target", StringComparison.OrdinalIgnoreCase))
            handle = ResolveTaskWindowHandle();
        else if (spec.Equals("active", StringComparison.OrdinalIgnoreCase) ||
                 spec.Equals("foreground", StringComparison.OrdinalIgnoreCase))
            handle = WindowTools.ForegroundHandle();
        else
            handle = WindowTools.FindWindow(spec)?.Handle ?? IntPtr.Zero;

        var target = WindowTools.DescribeTarget(handle);
        if (target is null)
        {
            return new WindowCapture(
                $"Error: window \"{windowSpec}\" was not found (it may be closed). Use list_windows to see open windows.",
                null, 0, 0, null, "", Rectangle.Empty, handle, "", "", false, 0, 0, 0);
        }
        if (target.Minimized)
        {
            var restore = target.RestoreBounds;
            return new WindowCapture(
                $"Window \"{target.Title}\" ({target.ProcessName}) is minimized on {target.Monitor}; it restores at {restore.X},{restore.Y} {restore.Width}x{restore.Height}. It cannot be scanned while minimized: call activate_window \"{target.Title}\", then screenshot window=\"task\".",
                null, 0, 0, null, target.Region, Rectangle.Empty, handle, target.Title, target.Monitor, true, 0, 0, 0);
        }
        if (!TryPlanWindowView(target.Bounds, SystemInformation.VirtualScreen, crop, parent?.Bounds,
                out var visibleWindow, out var bounds, out var planError))
        {
            return new WindowCapture(
                $"Window \"{target.Title}\": {planError}.",
                null, 0, 0, null, target.Region, Rectangle.Empty, handle, target.Title, target.Monitor, false, 0, 0, 0);
        }

        int? contentTopScreen = null;
        if (IsBrowserProcess(target.ProcessName))
        {
            try
            {
                var cb = await BrowserPageInfo.TryGetPageContentBoundsAsync(
                    handle, TimeSpan.FromMilliseconds(900), cancellationToken);
                contentTopScreen = cb?.Top;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // UIA read is best-effort; fall back to the default band height.
            }
        }

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cap = VisionOverviewMaxSide;
            var nativeFull = VisionNativeFullMonitor;
            var nativeW = Math.Max(1, bounds.Width);
            var nativeH = Math.Max(1, bounds.Height);
            Bitmap? resized = null;
            try
            {
                using var native = new Bitmap(nativeW, nativeH);
                using (var graphics = Graphics.FromImage(native))
                {
                    graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                }
                var isCrop = crop is not null || parent is not null;
                var size = isCrop
                    ? ComputeCropSize(nativeW, nativeH, cap)
                    : ComputeOverviewSize(nativeW, nativeH, cap, nativeFull);
                Bitmap source;
                if (size.Width != nativeW || size.Height != nativeH)
                {
                    resized = new Bitmap(size.Width, size.Height);
                    using var g = Graphics.FromImage(resized);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(native, 0, 0, resized.Width, resized.Height);
                    source = resized;
                }
                else
                {
                    source = native;
                }
                DrawNormalizedGrid(source);
                Rectangle chromeBand = Rectangle.Empty;
                if (contentTopScreen is not null || IsBrowserProcess(target.ProcessName))
                {
                    chromeBand = ComputeChromeBandImageRect(visibleWindow, bounds, source.Width, source.Height, contentTopScreen);
                    if (chromeBand.Height > 0)
                        DrawChromeBand(source, chromeBand);
                }
                if (pointerMarker is { } pointerMarkerPoint &&
                    MapScreenPointToImage(bounds, source.Width, source.Height, pointerMarkerPoint.X, pointerMarkerPoint.Y) is { } mappedPointer)
                {
                    DrawPointerMarker(source, mappedPointer.X, mappedPointer.Y);
                }
                using var stream = new MemoryStream();
                var encoder = ImageCodecInfo.GetImageEncoders().First(e => string.Equals(e.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
                var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 65L);
                var encodeWatch = System.Diagnostics.Stopwatch.StartNew();
                source.Save(stream, encoder, parameters);
                encodeWatch.Stop();
                var encodeMs = encodeWatch.ElapsedMilliseconds;
                var dataUri = "data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray());
                ImageCostRegistry.Register(dataUri, source.Width, source.Height);
                var view = RegisterScreenshotView(target.Region, crop, bounds, parent?.ViewId,
                    windowScoped: true, windowHandle: handle, windowAnchorBounds: visibleWindow);
                var sb = new StringBuilder();
                sb.Append($"Screenshot of window \"{target.Title}\" ({target.ProcessName}) on {target.Monitor}: window at screen ({target.Bounds.Left},{target.Bounds.Top}) size {target.Bounds.Width}x{target.Bounds.Height}, visible {visibleWindow.Width}x{visibleWindow.Height}, shown {source.Width}x{source.Height} (native {nativeW}x{nativeH}).{(chromeBand.Height > 0 ? $" Browser controls: the red-hatched band at the top of this image (normalized y 0-{chromeBand.Bottom * 1000 / source.Height}) is the browser's own tabs/address bar/bookmarks bar and is NOT clickable; aim at page content below it." : "")} view_id=\"{view.ViewId}\": pass this exact view_id with mouse_move/click_at/scroll_at aimed from this image; coordinates are normalized 0-1000 across this window image (0,0 = window top-left). The image carries a labelled 10x10 grid: lines mark normalized 100-900 (x labels along the top, y labels down the left). A newer screenshot/action image makes this view_id stale and it is rejected. If the window is moved, resized or maximized (even onto another monitor) after this screenshot, clicks/scrolls aimed from this view_id are automatically re-mapped onto the window's new position, so the same relative spot (button) is still hit and the result names the window's current monitor. If the window is minimized or closed the action is refused - restore it and take a fresh window screenshot.");
                var zoom = crop is not null || parent is not null
                    ? ScreenshotCrop.FromBounds(target.Bounds, bounds)
                    : (ScreenshotCrop?)null;
                if (zoom is { } z)
                    sb.Append($" Zoomed window view: crop_x={z.X:0}, crop_y={z.Y:0}, crop_width={z.Width:0}, crop_height={z.Height:0} of the window (omit crop_* when you pass this view_id).");
                return new WindowCapture(sb.ToString(), dataUri, source.Width, source.Height, view.ViewId,
                    target.Region, bounds, handle, target.Title, target.Monitor, false, nativeW, nativeH, encodeMs);
            }
            finally
            {
                resized?.Dispose();
            }
        });
    }

    /// <summary>
    /// Moves the cursor to a normalized point in the view WITHOUT clicking, then returns a
    /// settled screenshot with a fresh view_id so the model can inspect the placement and
    /// use that view_id for click_at. Placement is read back; failure returns the actual
    /// error and reports Dispatched=false.
    /// </summary>
    public static async Task<ToolResult> MoveCursorAsync(double x, double y, string? region, CancellationToken cancellationToken = default, ScreenshotCrop? crop = null, System.Drawing.Rectangle? storedViewBounds = null, IntPtr observedWindow = default)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || x < 0 || x > 1000 || y < 0 || y > 1000)
        {
            return new ToolResult("Error: x and y must be numbers between 0 and 1000 (normalized screenshot coordinates).",
                Dispatched: false, InputApplied: false);
        }

        if (!BrowserViewGeometry.TryResolveDispatchBounds(storedViewBounds, GetViewBounds(region, crop), observedWindow != IntPtr.Zero, out var bounds, out var boundsError))
        {
            return new ToolResult(boundsError, Dispatched: false, InputApplied: false);
        }
        var (px, py) = MapNormalizedToScreen(x, y, bounds);
        var targetHandle = ResolveActionTargetHandle(WindowTools.FindWindowAtPoint(px, py)?.Handle ?? IntPtr.Zero);

        ScreenFingerprint? baseline = null;
        try { baseline = await Task.Run(() => CaptureScreenFingerprint(region), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { /* settle falls back to the timed poll */ }

        string result;
        InputLock.Begin();
        try
        {
            var dispatch = await BrowserPointerDispatcher.MoveAsync(
                RealBrowserUiBackend.Instance, px, py, cancellationToken);
            if (!dispatch.Dispatched)
            {
                return new ToolResult(dispatch.Error,
                    Dispatched: false, InputApplied: false,
                    TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
            }

            result = $"Moved the cursor to screen ({px},{py}) [normalized {x:0},{y:0}] on the {RegionLabel(region)} screen" +
                     (crop is { } zoom ? $" inside the zoomed view ({DescribeCrop(zoom)})." : ".");
        }
        finally
        {
            InputLock.End();
        }

        var actualPointer = ReadCursorScreenPosition(px, py);
        return await SettleAndScreenshotAsync(result, region, baseline, cancellationToken,
            navigationPossible: false, reportNoChange: false,
            semantics: new ToolResult("", InputApplied: true, Dispatched: true), targetHandle: targetHandle,
            pointer: actualPointer);
    }

    public static async Task<ToolResult> ClickAtAsync(double x, double y, string? button, bool doubleClick, string? region, CancellationToken cancellationToken = default, ScreenshotCrop? crop = null, System.Drawing.Rectangle? storedViewBounds = null, IntPtr observedWindow = default)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || x < 0 || x > 1000 || y < 0 || y > 1000)
        {
            return new ToolResult("Error: x and y must be numbers between 0 and 1000 (normalized screenshot coordinates).",
                Dispatched: false, InputApplied: false);
        }

        // Dispatch maps through the exact same bounds validated/resolved for the view and
        // checked by the target/chrome guards (never a recomputed different region).
        if (!BrowserViewGeometry.TryResolveDispatchBounds(storedViewBounds, GetViewBounds(region, crop), observedWindow != IntPtr.Zero, out var bounds, out var boundsError))
        {
            return new ToolResult(boundsError, Dispatched: false, InputApplied: false);
        }
        var (px, py) = MapNormalizedToScreen(x, y, bounds);

        var btn = (button ?? "").Trim().ToLowerInvariant();
        if (btn.Length == 0) btn = "left";
        if (MouseButtonFlags(btn) is null) return new ToolResult($"Error: unknown button '{button}' (use left, right or middle).",
            Dispatched: false, InputApplied: false);

        // Observe the target window the click lands in (the task tab when live), not
        // whatever happened to be foreground: a foreground switch is not navigation.
        var pointWindow = WindowTools.FindWindowAtPoint(px, py)?.Handle ?? IntPtr.Zero;
        var targetHandle = ResolveActionTargetHandle(pointWindow);
        var observeHandle = observedWindow != IntPtr.Zero && WindowTools.FindWindowByHandle(observedWindow) is not null
            ? observedWindow
            : pointWindow != IntPtr.Zero && WindowTools.FindWindowByHandle(pointWindow) is not null
                ? pointWindow
                : targetHandle != IntPtr.Zero && WindowTools.FindWindowByHandle(targetHandle) is not null
                    ? targetHandle
                    : IntPtr.Zero;
        var titleBefore = targetHandle != IntPtr.Zero ? WindowTools.TitleByHandle(targetHandle) : "";
        var addressBefore = await ReadTargetAddressAsync(targetHandle, cancellationToken);

        // Baseline frame before the click, so the settle poll below can tell the
        // click's effect (a change, then stillness) from a screen that never moved.
        ScreenFingerprint? baseline = null;
        try
        {
            baseline = await Task.Run(() => observeHandle != IntPtr.Zero
                ? CaptureWindowFingerprint(observeHandle)
                : CaptureScreenFingerprint(region), cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* settling just falls back to the timed poll */ }

        // Brief input lock for the click burst only (see InputLock): physical
        // mouse/keyboard input is swallowed for these few hundred ms so a stray
        // movement cannot steal the click, then released immediately. The user
        // keeps control for the rest of the task (thinking, screenshots, waits).
        string result;
        (int X, int Y) actualPointer = (px, py);
        InputLock.Begin();
        try
        {
            var dispatch = await BrowserPointerDispatcher.ClickAsync(
                RealBrowserUiBackend.Instance, px, py, btn, doubleClick, cancellationToken);
            if (!dispatch.Dispatched)
            {
                return new ToolResult(dispatch.Error,
                    Dispatched: false, InputApplied: false,
                    TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
            }

            actualPointer = ReadCursorScreenPosition(px, py);
            result = $"Clicked {btn} at screen ({px},{py}) [normalized {x:0},{y:0}] on the {RegionLabel(region)} screen" +
                     (crop is { } zoom ? $" inside the zoomed view ({DescribeCrop(zoom)})." : ".");
        }
        finally
        {
            InputLock.End();
        }

        // Let the click's effect land (navigation, menus) and attach a screenshot of
        // the settled screen, saving the model a separate wait + screenshot round.
        // A click may navigate, so settle with the navigation-aware poll (full-monitor
        // screenshot, which also clears any zoom the click was aimed from).
        var clickSemantics = new ToolResult("", InputApplied: true, Dispatched: true);
        var outcome = await SettleAndScreenshotAsync(result, region, baseline, cancellationToken, titleBefore,
            navigationPossible: true, semantics: clickSemantics, targetHandle: targetHandle, addressBefore: addressBefore,
            windowHandle: observeHandle, pointer: actualPointer);
        if (outcome.ScreenChanged == false && outcome.Navigated != true && outcome.InputApplied == true && outcome.Dispatched == true && outcome.SubmitBlocked != true)
        {
            try
            {
                var landedRegion = RegionForBounds(bounds) ?? region;
                var mon = GetViewBounds(landedRegion, null);
                var zoomRect = ComputeClickZoomRect(mon, actualPointer.X, actualPointer.Y);
                var zoomCrop = ScreenshotCrop.FromBounds(mon, zoomRect);
                var zoom = await TakeScreenshotAsync(landedRegion, zoomCrop, pointerMarker: actualPointer);
                if (zoom.ImageDataUri is not null)
                {
                    outcome = outcome with
                    {
                        ImageDataUri = zoom.ImageDataUri, ViewId = zoom.ViewId, ImageWidth = zoom.Width, ImageHeight = zoom.Height,
                        Text = outcome.Text + $" No visible change at the clicked point: the attached zoomed view (view_id=\"{zoom.ViewId}\") is centered on the pointer (red ring); check the red ring sits on the intended control and re-aim from this view, or use a different approach instead of repeating the click."
                    };
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* keep the settle result when the zoom capture fails */ }
        }
        return outcome;
    }

    public static string TypeText(string? text)
    {
        var result = TypeTextDetailed(text);
        if (result.Error is not null && result.InsertedEvents == 0)
        {
            return result.Error;
        }
        if (result.InsertedEvents < result.TotalEvents)
        {
            return $"Error: typing partially failed (SendInput inserted {result.InsertedEvents} of {result.TotalEvents} key events).";
        }
        return $"Typed {(text ?? "").Length} characters.";
    }

    /// <summary>Sends Unicode key events and reports the actual SendInput insertion counts (partial-safe).</summary>
    internal static BrowserTextInputResult TypeTextDetailed(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new BrowserTextInputResult(false, 0, 0, "Error: empty text.");
        }
        if (text.Length > 1000)
        {
            return new BrowserTextInputResult(false, 0, 0, "Error: text is too long (1000 characters max per call).");
        }

        var inputs = new List<INPUT>();
        foreach (var ch in text)
        {
            inputs.Add(UnicodeKeyInput(ch, keyUp: false));
            inputs.Add(UnicodeKeyInput(ch, keyUp: true));
        }

        InputLock.Begin();
        try
        {
            var array = inputs.ToArray();
            var inserted = (int)SendInputCount(array);
            var dispatched = inserted > 0;
            var error = inserted == array.Length
                ? null
                : $"SendInput inserted {inserted} of {array.Length} key events";
            return new BrowserTextInputResult(dispatched, inserted, array.Length, error);
        }
        finally
        {
            InputLock.End();
        }
    }

    public static string KeyPress(string? keys)
    {
        var result = KeyPressDetailed(keys);
        if (result.TotalEvents == 0)
        {
            return result.Error ?? $"Error: key press failed (SendInput).";
        }
        if (result.InsertedEvents < result.TotalEvents)
        {
            return $"Error: key press partially failed (SendInput inserted {result.InsertedEvents} of {result.TotalEvents} key events).";
        }
        return $"Pressed {keys!.Trim()}.";
    }

    /// <summary>Sends a key combination and reports the actual SendInput insertion counts.</summary>
    internal static BrowserKeyInputResult KeyPressDetailed(string? keys)
    {
        if (!TryParseKeyCombo(keys, out var vks, out var error))
        {
            return new BrowserKeyInputResult(false, 0, 0, error);
        }

        var inputs = new List<INPUT>();
        foreach (var vk in vks) inputs.Add(VirtualKeyInput(vk, keyUp: false));
        for (var i = vks.Count - 1; i >= 0; i--) inputs.Add(VirtualKeyInput(vks[i], keyUp: true));

        InputLock.Begin();
        try
        {
            var array = inputs.ToArray();
            var inserted = (int)SendInputCount(array);
            var dispatched = inserted > 0;
            var sendError = inserted == array.Length
                ? null
                : $"SendInput inserted {inserted} of {array.Length} key events";
            return new BrowserKeyInputResult(dispatched, inserted, array.Length, sendError);
        }
        finally
        {
            InputLock.End();
        }
    }

    /// <summary>
    /// Types text, then settles briefly and attaches a screenshot of the region the model
    /// was last looking at, so a typo or wrong-field typing is visible in the same round
    /// instead of costing a separate screenshot call. Typing itself is unchanged, except
    /// that shortcut notation ("ctrl+l", "alt+Tab") is sent as a key combination: typing
    /// it as literal characters left the field/page untouched while the model believed it
    /// had focused something (a real log showed "ctrl+l" typed as text before every URL).
    /// With <paramref name="submit"/> the typed text is submitted with Enter in the same
    /// round and the result reports whether the page navigated/settled, so a search box or
    /// address bar is verified without a separate key_press round (an unsubmitted query
    /// looked like "no results" in a real log). A shortcut never gets that Enter (it would
    /// combine with the shortcut) and the result says the submit was ignored.
    /// </summary>
    public static async Task<ToolResult> TypeTextAndObserveAsync(
        string? text, string? region, CancellationToken cancellationToken = default, bool submit = false,
        BrowserTypingTarget target = BrowserTypingTarget.Any)
    {
        var targetHandle = ResolveActionTargetHandle();
        if (target != BrowserTypingTarget.Any && (!HasLiveTaskTab() || _taskBrowserHandle == IntPtr.Zero))
        {
            return new ToolResult(
                "Refused: this browser task has no dedicated task tab, so site-search/page-field typing is not allowed in the user's browser tab. " +
                "Create the task tab with open_url or key_press 'ctrl+t' first.",
                Dispatched: false, InputApplied: false, SubmitAttempted: false, SubmitBlocked: false);
        }
        if (target != BrowserTypingTarget.Any) targetHandle = _taskBrowserHandle;
        var titleBefore = targetHandle != IntPtr.Zero ? WindowTools.TitleByHandle(targetHandle) : "";
        var addressBeforeAction = await ReadTargetAddressAsync(targetHandle, cancellationToken);
        ScreenFingerprint? initialBaseline = null;
        try { initialBaseline = await Task.Run(() => targetHandle != IntPtr.Zero ? CaptureWindowFingerprint(targetHandle) : CaptureScreenFingerprint(region), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { /* settle falls back to the timed poll */ }

        var shortcut = (text ?? "").Trim();
        if (IsShortcutNotation(shortcut))
        {
            var pressed = KeyPress(shortcut);
            if (pressed.StartsWith("Error:", StringComparison.Ordinal))
            {
                return new ToolResult(pressed, Dispatched: false, InputApplied: false,
                    TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
            }
            var shortcutText = pressed + $" (\"{shortcut}\" was sent as a key combination, not typed as text.)";
            if (shortcut.ToLowerInvariant().Replace(" ", "").Replace("control", "ctrl", StringComparison.Ordinal) == "ctrl+l")
            {
                shortcutText += " Ctrl+L focuses the browser address bar; its highlight may barely change the screen. " +
                                "Type the URL/search text with type_text target=\"address_bar\", then press Enter once (or use open_url) - this key press alone did not navigate.";
            }
            if (submit)
            {
                shortcutText += " Note: submit=true was ignored because this is a keyboard shortcut - no Enter was pressed after it.";
            }
            return await SettleAndScreenshotAsync(
                shortcutText, region, initialBaseline, cancellationToken, titleBefore,
                navigationPossible: IsNavigationKey(shortcut), reportNoChange: false,
                semantics: new ToolResult("", InputApplied: true, Dispatched: true), targetHandle: targetHandle,
                addressBefore: addressBeforeAction, windowHandle: targetHandle);
        }

        // Backward-compatible target="any" for non-browser apps keeps the original direct
        // typing behavior (select-all replacement is only for browser fields/site search).
        var typingWindow = targetHandle != IntPtr.Zero ? WindowTools.FindWindowByHandle(targetHandle) : null;
        var isBrowserTypingTarget = typingWindow is not null && IsBrowserWindow(typingWindow);
        if (target == BrowserTypingTarget.Any && !isBrowserTypingTarget)
        {
            var legacy = TypeTextDetailed(text);
            if (!legacy.Dispatched && legacy.InsertedEvents == 0)
            {
                return new ToolResult(legacy.Error ?? "Error: typing failed (SendInput).",
                    Dispatched: false, InputApplied: false,
                    TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
            }
            if (legacy.InsertedEvents < legacy.TotalEvents)
            {
                return new ToolResult(
                    $"PARTIAL input: SendInput inserted only {legacy.InsertedEvents} of {legacy.TotalEvents} key events; " +
                    "the text is not verified as complete and was not retried.",
                    InputApplied: false, SubmitAttempted: false, SubmitBlocked: submit,
                    Dispatched: true,
                    TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
            }
            var legacySemantics = new ToolResult("", InputApplied: true, Dispatched: true);
            var legacyText = $"Typed {(text ?? "").Length} characters.";
            if (submit)
            {
                try { initialBaseline = await Task.Run(() => targetHandle != IntPtr.Zero ? CaptureWindowFingerprint(targetHandle) : CaptureScreenFingerprint(region), cancellationToken); }
                catch (OperationCanceledException) { throw; }
                catch { /* settle falls back */ }
                var enterResult = KeyPressDetailed("enter");
                if (!enterResult.Dispatched)
                {
                    return new ToolResult(legacyText + " Enter could not be sent.",
                        InputApplied: true, SubmitAttempted: false, SubmitBlocked: true, Dispatched: true,
                        TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
                }
                if (enterResult.InsertedEvents < enterResult.TotalEvents)
                {
                    // Partial key delivery: records that Enter was attempted, but marked
                    // blocked/partial so it is never reported as clean success and never
                    // verifies progress or resets guards.
                    return new ToolResult(
                        legacyText + $" PARTIAL Enter input: SendInput inserted {enterResult.InsertedEvents} of {enterResult.TotalEvents} key events; " +
                        "the submit is not verified as a clean success and was not retried.",
                        InputApplied: true, SubmitAttempted: true, SubmitBlocked: true, Dispatched: true,
                        TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
                }
                legacySemantics = legacySemantics with { SubmitAttempted = true, SubmitBlocked = false };
                legacyText += " Pressed Enter.";
            }
            return await SettleAndScreenshotAsync(
                legacyText, region, initialBaseline, cancellationToken, titleBefore,
                navigationPossible: false, reportNoChange: false,
                semantics: legacySemantics, targetHandle: targetHandle, addressBefore: addressBeforeAction,
                windowHandle: targetHandle);
        }

        // Browser/site typing runs through the fail-safe flow: target validation before
        // typing, ValuePattern.SetValue+exact readback when available, bounded chunked
        // keyboard fallback with one correction, partial SendInput reporting, post-type
        // pre-Enter baseline, and exact-field validation immediately before one Enter.
        // If the site's visible search field is not focused yet (a click slightly missed
        // browser chrome), focus the likely page search box inside the task tab first.
        var autoFocused = target != BrowserTypingTarget.AddressBar &&
                          await TryAutoFocusPageFieldAsync(targetHandle, cancellationToken);
        var flow = await BrowserTypingFlow.TypeAndMaybeSubmitAsync(
            RealBrowserUiBackend.Instance, new ScreenBaselineFrameProvider(targetHandle),
            targetHandle, text ?? "", region, target, submit, cancellationToken);
        var semantics = new ToolResult("",
            InputApplied: flow.InputApplied,
            SubmitAttempted: flow.SubmitAttempted,
            SubmitBlocked: flow.SubmitBlocked,
            FocusKind: flow.FocusKind.ToString(),
            Dispatched: flow.Dispatched);
        var resultText = (autoFocused ? "Auto-focused the page's visible search field via UI Automation. " : "") +
                         flow.Message + (string.IsNullOrWhiteSpace(flow.RecoveryHint) ? "" : " " + flow.RecoveryHint);

        if (flow.Refused)
        {
            return new ToolResult(resultText,
                InputApplied: flow.InputApplied,
                SubmitAttempted: flow.SubmitAttempted,
                SubmitBlocked: flow.SubmitBlocked,
                FocusKind: flow.FocusKind.ToString(),
                Dispatched: false,
                TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
        }

        ScreenFingerprint? settleBaseline;
        if (submit)
        {
            // For a submit, only the NEW post-type/pre-Enter baseline captured after field
            // readback is used: pixel changes caused by typing alone must never verify it.
            settleBaseline = flow.PostTypeBaseline is ScreenFingerprint captured ? captured : null;
        }
        else
        {
            settleBaseline = initialBaseline;
        }

        var navigationPossible = submit && flow.SubmitAttempted && !flow.SubmitBlocked;
        return await SettleAndScreenshotAsync(
            resultText, region, settleBaseline, cancellationToken, titleBefore,
            navigationPossible: navigationPossible,
            reportNoChange: submit ? !navigationPossible : false,
            semantics: semantics, targetHandle: targetHandle, addressBefore: addressBeforeAction,
            windowHandle: targetHandle);
    }

    /// <summary>True for explicit key notation like "ctrl+a", "ctrl+shift+t" or "alt+Tab" (not plain words).</summary>
    internal static bool IsShortcutNotation(string text) =>
        !string.IsNullOrWhiteSpace(text) &&
        ShortcutNotationRegex.IsMatch(text) &&
        TryParseKeyCombo(text, out _, out _);

    // Named keys the parser knows (plus, minus, comma, play_pause, volume_up, ...) are
    // also shortcut main keys, so "_" is allowed in the key part - otherwise "ctrl+plus"
    // or "ctrl+volume_up" would be typed as literal text instead of pressed.
    private static readonly Regex ShortcutNotationRegex = new(
        @"^\s*(?:(?:ctrl|control|alt|shift|win|windows)\s*\+\s*)+[a-z0-9_]+\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Toggles the VIDEO PLAYER's own fullscreen (the 'f' shortcut YouTube and most web
    /// players bind) instead of borderless-fullscreening the browser window, which leaves
    /// the page layout - and any miniplayer - exactly as it was. Activates the named window
    /// first when given, then verifies with a screenshot.
    /// </summary>
    public static async Task<ToolResult> VideoFullscreenAndObserveAsync(
        string? window, string? region, CancellationToken cancellationToken = default, IntPtr intendedHandle = default)
    {
        var activation = "";
        var fullscreenTarget = intendedHandle;
        if (!string.IsNullOrWhiteSpace(window))
        {
            activation = fullscreenTarget != IntPtr.Zero
                ? WindowTools.ActivateWindowByHandle(fullscreenTarget)
                : WindowTools.ActivateWindow(window);
            if (activation.StartsWith("Error", StringComparison.Ordinal))
            {
                return new ToolResult(activation + " No fullscreen key was sent; call list_windows to find the window playing the video.",
                    Dispatched: false, InputApplied: false);
            }
            if (activation.Contains("kept focus elsewhere", StringComparison.OrdinalIgnoreCase))
            {
                // Windows refused to hand focus to the player: the 'f' would land on whatever
                // window is foreground instead (typing "f" into another app's field). A refusal
                // must read as an error, not a successful (screen unchanged) fullscreen.
                return new ToolResult("Error: " + activation +
                       " No fullscreen key was sent; call list_windows to find the window playing the video.",
                    Dispatched: false, InputApplied: false);
            }

            activation += " ";
            try { await Task.Delay(150, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            if (fullscreenTarget == IntPtr.Zero && WindowTools.FindWindow(window) is { } located)
            {
                fullscreenTarget = located.Handle;
            }
        }
        else if (fullscreenTarget != IntPtr.Zero && WindowTools.ForegroundHandle() != fullscreenTarget)
        {
            activation = WindowTools.ActivateWindowByHandle(fullscreenTarget);
            if (activation.StartsWith("Error", StringComparison.Ordinal) ||
                activation.Contains("kept focus elsewhere", StringComparison.OrdinalIgnoreCase))
            {
                return new ToolResult("Error: " + activation +
                       " No fullscreen key was sent; call list_windows to find the window playing the video.",
                    Dispatched: false, InputApplied: false);
            }
            activation += " ";
            try { await Task.Delay(150, cancellationToken); }
            catch (OperationCanceledException) { throw; }
        }

        // The fullscreen key must go to the captured/intended target window, never to the
        // chat/owner window that might own focus after confirmation.
        if (fullscreenTarget != IntPtr.Zero && WindowTools.ForegroundHandle() != fullscreenTarget)
        {
            return new ToolResult(
                "Error: the video fullscreen target window is not in the foreground (input would go to another window); " +
                "No fullscreen key was sent. Activate the playing window and retry.",
                Dispatched: false, InputApplied: false,
                TargetHwnd: fullscreenTarget.ToInt64());
        }
        if (fullscreenTarget == IntPtr.Zero) fullscreenTarget = ResolveActionTargetHandle();

        ScreenFingerprint? baseline = null;
        try { baseline = await Task.Run(() => CaptureScreenFingerprint(region), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { /* settle falls back to the timed poll */ }

        var pressed = KeyPress("f");
        if (pressed.StartsWith("Error:", StringComparison.Ordinal))
        {
            return new ToolResult(pressed, Dispatched: false, InputApplied: false,
                TargetHwnd: fullscreenTarget != IntPtr.Zero ? fullscreenTarget.ToInt64() : null);
        }

        var text = activation +
                   "Sent the player fullscreen key ('f') to toggle the video's own fullscreen" +
                   (string.IsNullOrWhiteSpace(window) ? "" : $" in \"{window}\"") +
                   ". If the screenshot does not show the video filling the screen - for example the player is still a small " +
                   "floating/miniplayer window - open the video's own watch page again and retry, or click the player's fullscreen " +
                   "button (usually at the bottom-right of the video).";
        return await SettleAndScreenshotAsync(text, region, baseline, cancellationToken,
            semantics: new ToolResult("", InputApplied: true, Dispatched: true),
            targetHandle: fullscreenTarget);
    }

    /// <summary>
    /// Keys that can press/click content in the page (submit with Enter, reload, history
    /// navigation). Those must wait for browser loading to finish so a still-loading page
    /// does not receive a premature press. Tab-management keys (Ctrl+W/T/L/Tab) and
    /// shortcuts that do not act on page content are not gated.
    /// </summary>
    internal static bool NeedsBrowserLoadGateForKeys(string? keys)
    {
        var normalized = (keys ?? "").Trim().ToLowerInvariant().Replace(" ", "")
            .Replace("control", "ctrl", StringComparison.Ordinal);
        return normalized is "enter" or "return" or "f5" or "ctrl+r"
            or "alt+left" or "alt+right" or "space";
    }

    /// <summary>
    /// Keys whose effect needs observing in the same round: submits, reloads, history
    /// navigation and browser tab/address-bar keys (Enter, F5, Ctrl+R, Alt+Left/Right,
    /// Ctrl+L/T/W, Ctrl+Shift+T, Ctrl+Tab) may navigate or change the page, so their
    /// results carry a settled screenshot and a title-changed note.
    /// </summary>
    private static bool IsNavigationKey(string? keys)
    {
        var normalized = (keys ?? "").Trim().ToLowerInvariant().Replace(" ", "")
            .Replace("control", "ctrl", StringComparison.Ordinal);
        return normalized is "enter" or "return" or "f5" or "ctrl+r"
            or "alt+left" or "alt+right" or "ctrl+l" or "ctrl+t" or "ctrl+w"
            or "ctrl+shift+t" or "ctrl+tab" or "ctrl+shift+tab";
    }

    /// <summary>
    /// Presses a key; for navigation keys (Enter, F5, Ctrl+R) it then settles (navigation-aware)
    /// and attaches a screenshot of <paramref name="region"/>, so a search submit or reload is
    /// verified from the result instead of a separate wait + screenshot round. Other keys
    /// return immediately as before. Ctrl+L only focuses the address bar, so its settle does
    /// not report "screen did not change" and says what to do next instead.
    /// </summary>
    public static async Task<ToolResult> PressKeyAndObserveAsync(string? keys, string? region, CancellationToken cancellationToken = default)
    {
        if (!IsNavigationKey(keys))
        {
            var plain = KeyPress(keys);
            return new ToolResult(plain,
                Dispatched: !plain.StartsWith("Error", StringComparison.Ordinal),
                InputApplied: !plain.StartsWith("Error", StringComparison.Ordinal));
        }

        var targetHandle = ResolveActionTargetHandle();
        var titleBefore = targetHandle != IntPtr.Zero ? WindowTools.TitleByHandle(targetHandle) : "";
        var addressBeforeAction = await ReadTargetAddressAsync(targetHandle, cancellationToken);
        ScreenFingerprint? baseline = null;
        try { baseline = await Task.Run(() => targetHandle != IntPtr.Zero ? CaptureWindowFingerprint(targetHandle) : CaptureScreenFingerprint(region), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { /* settle falls back to the timed poll */ }

        var pressed = KeyPress(keys);
        if (pressed.StartsWith("Error:", StringComparison.Ordinal))
        {
            return new ToolResult(pressed, Dispatched: false, InputApplied: false,
                TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
        }

        var keySemantics = new ToolResult("", InputApplied: true, Dispatched: true);
        var normalized = (keys ?? "").Trim().ToLowerInvariant()
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace("control", "ctrl", StringComparison.Ordinal);
        if (normalized == "ctrl+l")
        {
            // Chrome/Edge/Firefox select the URL without visibly changing the page, so
            // "changed=false" here is expected and does NOT mean the key was ignored.
            return await SettleAndScreenshotAsync(
                pressed + " Ctrl+L focuses the browser address bar; its highlight may barely change the screen; " +
                "type the query with type_text target=\"address_bar\" (a deliberate browser web search), then press Enter once, " +
                "or use open_url - this key press alone did not navigate.",
                region, baseline, cancellationToken, titleBefore,
                navigationPossible: true, reportNoChange: false, semantics: keySemantics, targetHandle: targetHandle,
                addressBefore: addressBeforeAction, windowHandle: targetHandle);
        }

        return await SettleAndScreenshotAsync(pressed, region, baseline, cancellationToken, titleBefore,
            navigationPossible: true, semantics: keySemantics, targetHandle: targetHandle,
            addressBefore: addressBeforeAction, windowHandle: targetHandle);
    }

    /// <summary>
    /// Parses combos like "ctrl+l", "alt+Tab", "enter", "F5" into virtual-key codes.
    /// Letters/digits/F-keys and named punctuation keys (plus, minus, comma, period,
    /// slash, semicolon, backtick/grave) are supported; use type_text for other punctuation.
    /// </summary>
    public static bool TryParseKeyCombo(string? keys, out List<ushort> vks, out string error)
    {
        vks = new List<ushort>();
        error = "";

        if (string.IsNullOrWhiteSpace(keys))
        {
            error = "Error: empty key combination.";
            return false;
        }

        var hasMainKey = false;
        foreach (var rawPart in keys.Split('+'))
        {
            var part = rawPart.Trim().ToLowerInvariant();
            if (part.Length == 0)
            {
                error = $"Error: empty part in key combination '{keys}'.";
                return false;
            }

            ushort vk = part switch
            {
                "ctrl" or "control" => 0x11,
                "alt" => 0x12,
                "shift" => 0x10,
                "win" or "windows" => 0x5B,
                "enter" or "return" => 0x0D,
                "escape" or "esc" => 0x1B,
                "tab" => 0x09,
                "space" => 0x20,
                "backspace" => 0x08,
                "delete" or "del" => 0x2E,
                "insert" => 0x2D,
                "home" => 0x24,
                "end" => 0x23,
                "pageup" => 0x21,
                "pagedown" => 0x22,
                "up" => 0x26,
                "down" => 0x28,
                "left" => 0x25,
                "right" => 0x27,
                "playpause" or "play_pause" or "play" or "pause" => 0xB3,
                "nexttrack" or "next_track" or "next" => 0xB0,
                "prevtrack" or "previous" or "prev" or "previous_track" => 0xB1,
                "mediastop" or "stop" => 0xB2,
                "volumedown" or "volume_down" => 0xAE,
                "volumeup" or "volume_up" => 0xAF,
                "volumemute" or "mute" => 0xAD,
                // OEM punctuation, so combos like "ctrl+plus" (browser zoom) work.
                "plus" => 0xBB,
                "minus" => 0xBD,
                "comma" => 0xBC,
                "period" => 0xBE,
                "slash" => 0xBF,
                "semicolon" => 0xBA,
                "backtick" or "grave" => 0xC0,
                _ => 0
            };

            if (vk == 0 && part.Length == 2 && part[0] == 'f' && char.IsDigit(part[1]))
            {
                vk = (ushort)(0x70 + (part[1] - '1'));
            }
            else if (vk == 0 && part.Length == 3 && part[0] == 'f' && part[1] == '1' && char.IsDigit(part[2]))
            {
                vk = (ushort)(0x70 + 9 + (part[2] - '0'));
            }
            else if (vk == 0 && part.Length == 1 && char.IsLetterOrDigit(part[0]))
            {
                vk = (ushort)char.ToUpperInvariant(part[0]);
            }
            else if (vk == 0)
            {
                error = $"Error: unknown key '{rawPart.Trim()}' in '{keys}'. Use type_text for other punctuation.";
                return false;
            }

            if (vk is not (0x11 or 0x12 or 0x10 or 0x5B)) hasMainKey = true;
            vks.Add(vk);
        }

        if (!hasMainKey)
        {
            error = $"Error: '{keys}' has only modifiers; include a main key (e.g. ctrl+l).";
            vks.Clear();
            return false;
        }

        return true;
    }

    public static async Task<ToolResult> ScrollAtAsync(double x, double y, double deltaY, string? region, CancellationToken cancellationToken = default, ScreenshotCrop? crop = null, System.Drawing.Rectangle? storedViewBounds = null, IntPtr observedWindow = default)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || x < 0 || x > 1000 || y < 0 || y > 1000)
        {
            return new ToolResult("Error: x and y must be numbers between 0 and 1000 (normalized screenshot coordinates).",
                Dispatched: false, InputApplied: false);
        }
        if (double.IsNaN(deltaY) || deltaY == 0)
        {
            return new ToolResult("Error: delta_y must be a non-zero number of wheel clicks (positive = down).",
                Dispatched: false, InputApplied: false);
        }

        var steps = (int)Math.Clamp(Math.Round(deltaY), -50, 50);
        if (!BrowserViewGeometry.TryResolveDispatchBounds(storedViewBounds, GetViewBounds(region, crop), observedWindow != IntPtr.Zero, out var bounds, out var boundsError))
        {
            return new ToolResult(boundsError, Dispatched: false, InputApplied: false);
        }
        var (px, py) = MapNormalizedToScreen(x, y, bounds);
        var targetHandle = ResolveActionTargetHandle(WindowTools.FindWindowAtPoint(px, py)?.Handle ?? IntPtr.Zero);

        ScreenFingerprint? baseline = null;
        try { baseline = await Task.Run(() => CaptureScreenFingerprint(region), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { /* settling just falls back to the timed poll */ }

        string result;
        InputLock.Begin();
        try
        {
            var dispatch = await BrowserPointerDispatcher.ScrollAsync(
                RealBrowserUiBackend.Instance, px, py, steps, cancellationToken);
            if (!dispatch.Dispatched)
            {
                return new ToolResult(dispatch.Error,
                    Dispatched: false, InputApplied: false,
                    TargetHwnd: targetHandle != IntPtr.Zero ? targetHandle.ToInt64() : null);
            }

            result = $"Scrolled {(steps > 0 ? "down" : "up")} {Math.Abs(steps)} wheel click(s) at screen ({px},{py}) [normalized {x:0},{y:0}]" +
                     (crop is { } zoom ? $" inside the zoomed view ({DescribeCrop(zoom)})." : ".");
        }
        finally
        {
            InputLock.End();
        }

        return await SettleAndScreenshotAsync(result, region, baseline, cancellationToken,
            semantics: new ToolResult("", InputApplied: true, Dispatched: true), targetHandle: targetHandle,
            pointer: (px, py));
    }

    // Win32 input ----------------------------------------------------------

    private const int InputMouse = 0;
    private const int InputKeyboard = 1;

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseWheel = 0x0800;

    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputData
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInputData
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInputData Mi;
        [FieldOffset(0)] public KeyboardInputData Ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int Type;
        public InputUnion U;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>
    /// Places the cursor at the exact screen pixel and reads it back. A failed placement or
    /// readback mismatch returns Placed=false with the actual error; callers must send no
    /// mouse input in that case (never click at the old cursor position). A readback mismatch
    /// is retried a bounded number of times because a physical mouse move can race the placement.
    /// </summary>
    internal static BrowserCursorPlacement TryPlaceCursorCore(int x, int y)
    {
        const int maxAttempts = 3;
        try
        {
            POINT point = default;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (!SetCursorPos(x, y))
                {
                    var error = Marshal.GetLastWin32Error();
                    return new BrowserCursorPlacement(false, x, y, $"SetCursorPos({x},{y}) failed (Win32 error {error})");
                }
                if (!GetCursorPos(out point))
                {
                    var error = Marshal.GetLastWin32Error();
                    return new BrowserCursorPlacement(false, x, y, $"GetCursorPos failed (Win32 error {error})");
                }
                if (point.X == x && point.Y == y)
                {
                    return new BrowserCursorPlacement(true, point.X, point.Y, null);
                }
                if (attempt < maxAttempts)
                {
                    Thread.Sleep(20);
                }
            }
            return new BrowserCursorPlacement(false, point.X, point.Y,
                $"cursor readback is at ({point.X},{point.Y}) instead of requested ({x},{y})");
        }
        catch (Exception ex)
        {
            return new BrowserCursorPlacement(false, x, y, ex.Message);
        }
    }

    private static (uint Down, uint Up)? MouseButtonFlags(string? button) => (button ?? "").Trim().ToLowerInvariant() switch
    {
        "right" => (MouseRightDown, MouseRightUp),
        "middle" => (MouseMiddleDown, MouseMiddleUp),
        "left" => (MouseLeftDown, MouseLeftUp),
        _ => null
    };

    internal static async Task<bool> SendClickEventsCoreAsync(string button, bool doubleClick, CancellationToken cancellationToken)
    {
        if (MouseButtonFlags(button) is not { } flags) return false;
        var clicks = doubleClick ? 2 : 1;
        for (var i = 0; i < clicks; i++)
        {
            if (!Send(MouseInput(flags.Down), MouseInput(flags.Up))) return false;
            if (i + 1 < clicks) await Task.Delay(120, cancellationToken);
        }
        return true;
    }

    internal static bool SendScrollEventCore(int deltaSteps) =>
        Send(MouseInput(MouseWheel, unchecked((uint)(-deltaSteps * 120))));

    private static INPUT MouseInput(uint flags, uint data = 0) => new()
    {
        Type = InputMouse,
        U = new InputUnion { Mi = new MouseInputData { Dx = 0, Dy = 0, MouseData = data, DwFlags = flags, Time = 0, DwExtraInfo = UIntPtr.Zero } }
    };

    private static INPUT UnicodeKeyInput(char ch, bool keyUp) => new()
    {
        Type = InputKeyboard,
        U = new InputUnion { Ki = new KeyboardInputData { Vk = 0, Scan = ch, Flags = KeyEventFUnicode | (keyUp ? KeyEventFKeyUp : 0), Time = 0, DwExtraInfo = UIntPtr.Zero } }
    };

    private static INPUT VirtualKeyInput(ushort vk, bool keyUp) => new()
    {
        Type = InputKeyboard,
        U = new InputUnion { Ki = new KeyboardInputData { Vk = vk, Scan = 0, Flags = keyUp ? KeyEventFKeyUp : 0, Time = 0, DwExtraInfo = UIntPtr.Zero } }
    };

    private static bool Send(params INPUT[] inputs) =>
        inputs.Length > 0 && SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;

    private static uint SendInputCount(INPUT[] inputs) =>
        inputs.Length == 0 ? 0u : SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while (true)
        {
            index = text.IndexOf(value, index, StringComparison.Ordinal);
            if (index < 0) break;
            count++;
            index += value.Length;
        }

        return count;
    }

    // ---------------------------------------------------------------------

    private static string ResolveFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
    }

    private static string ResolvePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        return Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
    }

    /// <summary>
    /// Resolves <paramref name="path"/> and verifies it is inside one of the configured
    /// read-only folders (including subfolders). Used for LAN network chat PC file tools
    /// so browser clients cannot read anything outside Models, Engines, Resources and
    /// Training. Traversal (".."), environment expansion to another location, similarly
    /// named sibling folders and reparse points/junctions are all rejected.
    /// </summary>
    internal static bool TryResolveRestrictedPath(
        string? path,
        IReadOnlyList<string> allowedRoots,
        out string resolvedPath,
        out string error)
    {
        resolvedPath = "";
        error = "";
        var roots = NormalizeAllowedRoots(allowedRoots);
        if (roots.Count == 0)
        {
            error = "Error: access denied: no folders are configured for network chat read-only access.";
            return false;
        }

        var allowedList = string.Join(", ", roots);
        if (string.IsNullOrWhiteSpace(path))
        {
            error = $"Error: a path is required. Network chat can only read inside: {allowedList}.";
            return false;
        }

        string fullPath;
        try
        {
            var expanded = ResolvePath(path);
            fullPath = Path.GetFullPath(expanded);
            fullPath = Path.TrimEndingDirectorySeparator(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Error: invalid path '{path}': {ex.Message}";
            return false;
        }

        foreach (var root in roots)
        {
            if (!IsPathInsideRoot(fullPath, root)) continue;
            if (PathTraversesReparsePoint(root, fullPath))
            {
                error = $"Error: access denied: '{fullPath}' goes through a symbolic link or junction outside the allowed folders ({allowedList}).";
                return false;
            }

            resolvedPath = fullPath;
            return true;
        }

        error = $"Error: access denied: '{fullPath}' is outside the folders network chat is allowed to read ({allowedList}).";
        return false;
    }

    internal static List<string> NormalizeAllowedRoots(IReadOnlyList<string>? allowedRoots)
    {
        var roots = new List<string>();
        if (allowedRoots is null) return roots;
        foreach (var candidate in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'))));
                if (full.Length > 0 && !roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    roots.Add(full);
                }
            }
            catch
            {
                // Ignore malformed configured folders; other roots still apply.
            }
        }
        return roots;
    }

    private static bool IsPathInsideRoot(string fullPath, string root)
    {
        if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathTraversesReparsePoint(string root, string fullPath)
    {
        if (string.Equals(root, fullPath, StringComparison.OrdinalIgnoreCase)) return false;
        string relative;
        try
        {
            relative = Path.GetRelativePath(root, fullPath);
        }
        catch
        {
            return true;
        }

        if (relative == ".") return false;
        if (relative.StartsWith("..", StringComparison.Ordinal)) return true;

        var current = root;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch
            {
                // The target may not exist yet; there is no reparse point to follow.
                return false;
            }
        }

        return false;
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    private static string NativeFallbackInfo()
    {
        var lines = new List<string>
        {
            $"Operating system: {Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})",
            $"Machine: {Environment.MachineName}",
            $"User: {Environment.UserName}",
            $"Logical processors: {Environment.ProcessorCount}",
            $".NET runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}"
        };

        try
        {
            using var cpuKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = cpuKey?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(name)) lines.Insert(1, $"CPU: {name.Trim()}");
        }
        catch
        {
            // Registry is best effort.
        }

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady) continue;
            lines.Add($"Drive {drive.Name}: {FormatSize(drive.TotalSize)} total, {FormatSize(drive.AvailableFreeSpace)} free ({drive.VolumeLabel})");
        }

        return string.Join("\n", lines);
    }

    private static async Task<string> RunPowerShellAsync(string script, CancellationToken cancellationToken)
    {
        // EncodedCommand avoids all command-line quoting issues with the script's quotes/newlines.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        var outputTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        if (!process.HasExited)
        {
            // WaitForExitAsync with timeout token above throws on timeout; this is just a safety net.
            process.Kill(entireProcessTree: true);
        }

        var output = await outputTask;
        return output.Trim();
    }

    private const string SystemInfoScript = """
        $ErrorActionPreference = 'SilentlyContinue'
        function GB($bytes) { if ($null -eq $bytes) { return '?' }; return [math]::Round($bytes / 1GB, 1) }
        $os = Get-CimInstance Win32_OperatingSystem
        $cs = Get-CimInstance Win32_ComputerSystem
        $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
        $board = Get-CimInstance Win32_BaseBoard | Select-Object -First 1
        $bios = Get-CimInstance Win32_BIOS | Select-Object -First 1
        $gpus = Get-CimInstance Win32_VideoController
        $memModules = Get-CimInstance Win32_PhysicalMemory
        $diskDrives = Get-CimInstance Win32_DiskDrive
        $uptime = (Get-Date) - $os.LastBootUpTime
        "Operating system: $($os.Caption) $($os.Version) (build $($os.BuildNumber)), $($os.OSArchitecture)"
        "Computer: $($cs.Manufacturer) $($cs.Model)"
        "CPU: $($cpu.Name), $($cpu.NumberOfCores) cores, $($cpu.NumberOfLogicalProcessors) threads, max clock $($cpu.MaxClockSpeed) MHz"
        $totalRam = ($memModules | Measure-Object -Property Capacity -Sum).Sum
        if ($null -eq $totalRam -or $totalRam -eq 0) { $totalRam = $cs.TotalPhysicalMemory }
        "RAM: $(GB $totalRam) GB total, $(GB ($os.FreePhysicalMemory * 1KB)) GB free"
        foreach ($m in $memModules) { "  Module: $($m.Manufacturer) $($m.PartNumber), $(GB $m.Capacity) GB @ $($m.ConfiguredClockSpeed) MHz" }
        "Motherboard: $($board.Manufacturer) $($board.Product)"
        "BIOS: $($bios.Manufacturer) $($bios.SMBIOSBIOSVersion) ($($bios.ReleaseDate))"
        foreach ($g in $gpus) { "GPU: $($g.Name), driver $($g.DriverVersion)" }
        $nvsmi = Get-Command nvidia-smi -ErrorAction SilentlyContinue
        if ($nvsmi) {
          $nv = & nvidia-smi --query-gpu=name,memory.total,memory.free,driver_version --format=csv,noheader 2>$null
          foreach ($line in $nv) { "NVIDIA GPU (nvidia-smi): $line" }
        }
        foreach ($d in $diskDrives) { "Disk: $($d.Model), $(GB $d.Size) GB ($($d.MediaType))" }
        foreach ($drive in (Get-PSDrive -PSProvider FileSystem)) {
          if ($null -ne $drive.Free) { "Drive $($drive.Name):\ $(GB ($drive.Used + $drive.Free)) GB total, $(GB $drive.Free) GB free" }
        }
        "Uptime: $($uptime.Days)d $($uptime.Hours)h $($uptime.Minutes)m"
        "User: $env:USERDOMAIN\$env:USERNAME on $env:COMPUTERNAME"
        """;

    // One "Label|Value" line per spec; the GPU row prefers nvidia-smi (real VRAM).
    // Values are kept short and plain for the PC Environment card: total RAM only
    // (no per-module breakdown), no compute capability, comma separators only.
    private const string KeySpecsScript = """
        $ErrorActionPreference = 'SilentlyContinue'
        function GB1($bytes) { if ($null -eq $bytes -or $bytes -eq 0) { return '?' }; return [math]::Round($bytes / 1GB, 1) }
        $os = Get-CimInstance Win32_OperatingSystem
        if ($os) { "OS|$($os.Caption) $($os.OSArchitecture)" }
        $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
        if ($cpu) { "CPU|$(($cpu.Name.Trim() -replace '\s+', ' ')), $($cpu.NumberOfCores) Cores, $($cpu.NumberOfLogicalProcessors) Threads" }
        $nvLines = @()
        $nvsmi = Get-Command nvidia-smi -ErrorAction SilentlyContinue
        if ($nvsmi) { $nvLines = @(& nvidia-smi --query-gpu=name,memory.total --format=csv,noheader,nounits 2>$null) }
        if ($nvLines.Count -gt 0) {
          foreach ($line in $nvLines) {
            $p = $line -split ',' | ForEach-Object { $_.Trim() }
            if ($p.Count -ge 2) {
              $vram = ''
              $mib = 0.0
              if ([double]::TryParse($p[1], [ref]$mib)) { $vram = ", $([math]::Round($mib / 1024)) GB VRAM" }
              "GPU|$($p[0])$vram"
            }
          }
        } else {
          foreach ($g in (Get-CimInstance Win32_VideoController)) {
            $vram = ''
            if ($g.AdapterRAM -and $g.AdapterRAM -lt 4GB) { $vram = ", $(GB1 $g.AdapterRAM) GB VRAM" }
            "GPU|$($g.Name)$vram"
          }
        }
        $mods = @(Get-CimInstance Win32_PhysicalMemory | Where-Object { $_.Capacity -gt 0 })
        $totalRam = ($mods | Measure-Object -Property Capacity -Sum).Sum
        if (-not $totalRam) { $totalRam = (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory }
        $memType = ''
        $firstMod = $mods | Select-Object -First 1
        if ($firstMod) {
          $memType = switch ($firstMod.SMBIOSMemoryType) { 23 { ' DDR4' } 34 { ' DDR5' } 32 { ' LPDDR5' } 33 { ' LPDDR5X' } default { '' } }
        }
        if ($totalRam) { "RAM|$(GB1 $totalRam) GB$memType" }
        """;
}
