using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace LocalAiServer.Services;

/// <summary>Thrown by macro argument readers; surfaced as an actionable tool error, never a crash.</summary>
public sealed class MacroArgumentException : Exception
{
    public MacroArgumentException(string message) : base(message) { }
}

public sealed record MacroBookmark(string Folder, string Title, string Url);

public sealed record MacroSearchResult(string Title, string Url, string Snippet);

public sealed record MacroHistoryEntry(
    string Browser, string Title, string Url, DateTimeOffset LastVisitedUtc, long VisitCount);

public sealed record MacroOpenOutcome(ToolResult Result, string? Region);

public sealed record MacroTaskTabInfo(bool IsOpen, string Description)
{
    public static readonly MacroTaskTabInfo None = new(false, "No task browser tab is open.");
}

public sealed record ReminderRecord
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Note { get; init; }
    public DateTimeOffset AtLocal { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public string TaskName { get; init; } = "";
}

public interface IMacroClipboard
{
    string? GetText();
    void SetText(string text);
}

public interface IMacroLauncher
{
    /// <summary>Launches a shell target (URI, folder or executable). Returns "Error..." on failure.</summary>
    string Launch(string target, string? arguments);
}

public interface IMacroScheduler
{
    Task CreateReminderTaskAsync(ReminderRecord reminder, CancellationToken cancellationToken);
    Task DeleteReminderTaskAsync(ReminderRecord reminder, CancellationToken cancellationToken);
}

/// <summary>One deterministic macro in the catalog.</summary>
public sealed record MacroDefinition
{
    public required string Name { get; init; }
    public IReadOnlyList<string> Aliases { get; init; } = Array.Empty<string>();
    public required string Summary { get; init; }
    /// <summary>JSON-like description of the accepted argument object.</summary>
    public required string ArgumentsSchema { get; init; }
    public bool ReadOnly { get; init; }
    public bool Mutating { get; init; }
    /// <summary>Destructive/irreversible macros: confirm every time.</summary>
    public bool AlwaysAsk { get; init; }
    /// <summary>Privacy-sensitive reads (e.g. clipboard_read): confirm every time even though read-only.</summary>
    public bool RequiresConfirmation { get; init; }
    public required Func<MacroContext, JsonElement, CancellationToken, Task<ToolResult>> Handler { get; init; }
    /// <summary>Concise, secret-free description used for the single [app] macro log line.</summary>
    public Func<JsonElement, MacroContext, ToolResult, string>? LogSummary { get; init; }

    public bool NeedsConfirmationEveryTime => AlwaysAsk || RequiresConfirmation;

    public string ConfirmationPolicy =>
        NeedsConfirmationEveryTime ? "always" : Mutating ? "first-action" : "none";
}

/// <summary>Injected capabilities for macro execution; tests supply fakes for every side effect.</summary>
public sealed class MacroContext
{
    public Action<string> Log { get; init; } = _ => { };
    public Func<DateTimeOffset> NowLocal { get; init; } = () => DateTimeOffset.Now;
    public Func<string, CancellationToken, Task<MacroOpenOutcome>> OpenUrlAsync { get; init; } = DefaultOpenUrlAsync;
    public Action<string?, ToolResult>? RememberRegion { get; init; }
    public Func<string> PageHistoryNote { get; init; } = PcTools.DescribeTaskPageAttempts;
    public Func<IReadOnlyList<MacroBookmark>> ListBookmarks { get; init; } = DefaultListBookmarks;
    public Func<IReadOnlyList<MacroHistoryEntry>> ReadHistory { get; init; } = DefaultReadHistory;
    public Func<string, CancellationToken, Task<IReadOnlyList<MacroSearchResult>>> SearchAsync { get; init; } = DefaultSearchAsync;
    public Func<string, CancellationToken, Task<string>> FetchAsync { get; init; } = WebTools.FetchAsync;
    public Func<MacroTaskTabInfo> TaskTab { get; init; } = DefaultTaskTab;
    public IMacroLauncher Launcher { get; init; } = new ShellMacroLauncher();
    public IMacroClipboard Clipboard { get; init; } = new WpfMacroClipboard();
    public IMacroScheduler Scheduler { get; init; } = new WindowsTaskScheduler();
    public string ReminderStorePath { get; init; } = MacroPaths.DefaultRemindersPath;
    public Func<string> NewReminderId { get; init; } = DefaultNewReminderId;
    public string DownloadsFolder { get; init; } = MacroPaths.DefaultDownloadsFolder;
    public string UserProfileFolder { get; init; } = MacroPaths.DefaultUserProfileFolder;

    /// <summary>Screen region of the last macro-opened URL (mirrors ChatController._lastScreenshotRegion when wired).</summary>
    public string? LastRegion { get; private set; }

    internal void RememberOpened(string? region, ToolResult result)
    {
        if (!string.IsNullOrWhiteSpace(region)) LastRegion = region;
        RememberRegion?.Invoke(region, result);
    }

    private static async Task<MacroOpenOutcome> DefaultOpenUrlAsync(string url, CancellationToken cancellationToken)
    {
        var opened = await PcTools.OpenUrlInBrowserAndLocateAsync(url, browser: null, newWindow: false, cancellationToken);
        return new MacroOpenOutcome(opened.Result, opened.Region);
    }

    private static IReadOnlyList<MacroBookmark> DefaultListBookmarks()
    {
        var (items, _) = PcTools.GatherBookmarks();
        return items
            .Select(b => new MacroBookmark(b.Folder ?? "", b.Title ?? "", b.Url ?? ""))
            .ToList();
    }

    private static IReadOnlyList<MacroHistoryEntry> DefaultReadHistory() =>
        BrowserHistoryReader.ReadAll()
            .Select(e => new MacroHistoryEntry(e.Browser, e.Title, e.Url, e.LastVisitedUtc, e.VisitCount))
            .ToList();

    private static async Task<IReadOnlyList<MacroSearchResult>> DefaultSearchAsync(string query, CancellationToken cancellationToken)
    {
        var text = await WebTools.SearchAsync(query, cancellationToken);
        if (text.StartsWith("Error:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(text.Substring("Error:".Length).Trim());
        }

        return MacroSearch.ParseResults(text);
    }

    private static MacroTaskTabInfo DefaultTaskTab()
    {
        if (!PcTools.HasLiveTaskTab()) return MacroTaskTabInfo.None;
        var description = PcTools.DescribeTaskTargetForDiagnostics();
        return new MacroTaskTabInfo(true, string.IsNullOrWhiteSpace(description) ? "Task browser tab is open." : description);
    }

    private static string DefaultNewReminderId() => "r" + Guid.NewGuid().ToString("N")[..10];
}

public static class MacroPaths
{
    public static string DefaultRemindersPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalAiServer", "Reminders", "reminders.json");

    public static string DefaultUserProfileFolder =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string DefaultDownloadsFolder
    {
        get
        {
            var profile = DefaultUserProfileFolder;
            return profile.Length == 0 ? "" : Path.Combine(profile, "Downloads");
        }
    }
}

public sealed class ShellMacroLauncher : IMacroLauncher
{
    public string Launch(string target, string? arguments)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(target)) return "Error: nothing to launch.";
            var info = new ProcessStartInfo(target) { UseShellExecute = true };
            if (!string.IsNullOrEmpty(arguments)) info.Arguments = arguments;
            var process = Process.Start(info);
            return process is null ? "Error: could not launch " + target + "." : "Launched " + target + ".";
        }
        catch (Exception ex)
        {
            return "Error launching " + target + ": " + ex.Message;
        }
    }
}

/// <summary>STA-safe WPF clipboard wrapper (uses a dedicated STA thread when called from a worker).</summary>
public sealed class WpfMacroClipboard : IMacroClipboard
{
    public string? GetText() => RunSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);

    public void SetText(string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        RunSta(() => { Clipboard.SetText(text); return true; });
    }

    private static T RunSta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return action();

        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { error = ex; }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new InvalidOperationException(error.Message, error);
        return result;
    }
}

/// <summary>Pure builders for the PowerShell toast and scheduled-task command lines.</summary>
public static class MacroPowerShell
{
    public static string SanitizeToastText(string? text)
    {
        var raw = (text ?? "").Trim();
        if (raw.Length == 0) return "";
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch is '\r' or '\n' or '\t') builder.Append(' ');
            else if (!char.IsControl(ch)) builder.Append(ch);
        }
        return builder.ToString();
    }

    public static string BuildToastScript(string title, string message)
    {
        var titleXml = SecurityElement.Escape(SanitizeToastText(title)) ?? "";
        var messageXml = SecurityElement.Escape(SanitizeToastText(message)) ?? "";
        // Double apostrophes keep the XML inside a PowerShell single-quoted string safe.
        titleXml = titleXml.Replace("'", "''", StringComparison.Ordinal);
        messageXml = messageXml.Replace("'", "''", StringComparison.Ordinal);

        return
            "[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null\n" +
            "$xml = New-Object Windows.Data.Xml.Dom.XmlDocument\n" +
            "$xml.LoadXml('<toast><visual><binding template=\"ToastText02\">" +
            "<text id=\"1\">" + titleXml + "</text><text id=\"2\">" + messageXml + "</text>" +
            "</binding></visual></toast>')\n" +
            "$toast = [Windows.UI.Notifications.ToastNotification]::new($xml)\n" +
            "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('Local AI Server').Show($toast)\n";
    }

    public static string EncodePowerShell(string script) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    public static string BuildPowerShellArguments(string script) =>
        "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + EncodePowerShell(script);

    public static string BuildToastArguments(string title, string message) =>
        BuildPowerShellArguments(BuildToastScript(title, message));

    public static string DecodePowerShell(string base64) =>
        Encoding.Unicode.GetString(Convert.FromBase64String(base64));
}

/// <summary>Creates/deletes Windows one-time scheduled tasks through schtasks.exe with validated, quoted args.</summary>
public sealed class WindowsTaskScheduler : IMacroScheduler
{
    internal static readonly Regex SafeIdRegex = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);

    internal static string TaskNameFor(string reminderId) => "LocalAiServer_Reminder_" + ValidateId(reminderId);

    internal static string ValidateId(string? reminderId)
    {
        var id = (reminderId ?? "").Trim();
        if (id.Length == 0 || !SafeIdRegex.IsMatch(id))
        {
            throw new MacroArgumentException("Invalid reminder id. Use the id returned by reminder_create/reminder_list.");
        }
        return id;
    }

    internal static string BuildActionCommand(ReminderRecord reminder)
    {
        var message = string.IsNullOrWhiteSpace(reminder.Note)
            ? reminder.Title
            : reminder.Title + " - " + reminder.Note;
        return "powershell.exe " + MacroPowerShell.BuildToastArguments(reminder.Title, message);
    }

    internal static string BuildCreateArguments(string taskName, DateTimeOffset atLocal, string actionCommand)
    {
        ValidateSafeTaskName(taskName);
        ValidateActionCommand(actionCommand);
        var time = atLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
        var date = atLocal.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
        return $"/Create /TN \"{taskName}\" /SC ONCE /ST {time} /SD {date} /TR \"{actionCommand}\" /F";
    }

    internal static string BuildDeleteArguments(string taskName)
    {
        ValidateSafeTaskName(taskName);
        return $"/Delete /TN \"{taskName}\" /F";
    }

    private static void ValidateSafeTaskName(string? taskName)
    {
        var name = (taskName ?? "").Trim();
        if (name.Length == 0 || name.Length > 128 || name.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
        {
            throw new MacroArgumentException("Invalid scheduled task name.");
        }
        foreach (var ch in name)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '\\' or '.'))
            {
                throw new MacroArgumentException("Invalid scheduled task name.");
            }
        }
    }

    private static void ValidateActionCommand(string? actionCommand)
    {
        var command = actionCommand ?? "";
        if (command.Length == 0 || command.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
        {
            throw new MacroArgumentException("Invalid reminder task action.");
        }
    }

    public async Task CreateReminderTaskAsync(ReminderRecord reminder, CancellationToken cancellationToken)
    {
        var taskName = string.IsNullOrWhiteSpace(reminder.TaskName)
            ? TaskNameFor(reminder.Id)
            : ValidateSafeTaskNameValue(reminder.TaskName);
        var arguments = BuildCreateArguments(taskName, reminder.AtLocal, BuildActionCommand(reminder));
        var (exitCode, output) = await RunSchtasksAsync(arguments, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"Could not create the reminder scheduled task (schtasks exit {exitCode}). {FirstLine(output)}".Trim());
        }
    }

    public async Task DeleteReminderTaskAsync(ReminderRecord reminder, CancellationToken cancellationToken)
    {
        var taskName = string.IsNullOrWhiteSpace(reminder.TaskName)
            ? TaskNameFor(reminder.Id)
            : ValidateSafeTaskNameValue(reminder.TaskName);
        var arguments = BuildDeleteArguments(taskName);
        var (exitCode, output) = await RunSchtasksAsync(arguments, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"Could not delete the reminder scheduled task (schtasks exit {exitCode}). {FirstLine(output)}".Trim());
        }
    }

    private static string ValidateSafeTaskNameValue(string taskName)
    {
        ValidateSafeTaskName(taskName);
        return taskName.Trim();
    }

    private static async Task<(int ExitCode, string Output)> RunSchtasksAsync(string arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("schtasks.exe", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("Could not start schtasks.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = ((await stdoutTask) + "\n" + (await stderrTask)).Trim();
        return (process.ExitCode, output);
    }

    private static string FirstLine(string? text)
    {
        var value = (text ?? "").Trim();
        var index = value.IndexOfAny(new[] { '\r', '\n' });
        return index < 0 ? value : value[..index].Trim();
    }
}

/// <summary>JSON reminder store at an injectable path (default %LocalAppData%\LocalAiServer\Reminders\reminders.json).</summary>
internal sealed class ReminderStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    public ReminderStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
    }

    public List<ReminderRecord> Load()
    {
        try
        {
            if (!File.Exists(_path)) return new List<ReminderRecord>();
            var json = File.ReadAllText(_path);
            if (string.IsNullOrWhiteSpace(json)) return new List<ReminderRecord>();
            return JsonSerializer.Deserialize<List<ReminderRecord>>(json, JsonOptions) ?? new List<ReminderRecord>();
        }
        catch (IOException) { return new List<ReminderRecord>(); }
        catch (JsonException) { return new List<ReminderRecord>(); }
        catch (UnauthorizedAccessException) { return new List<ReminderRecord>(); }
    }

    public void Save(IReadOnlyList<ReminderRecord> records)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(records, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }

    public void Add(ReminderRecord reminder)
    {
        var records = Load();
        records.Add(reminder);
        Save(records);
    }

    public ReminderRecord? Find(string? id)
    {
        var key = (id ?? "").Trim();
        if (key.Length == 0) return null;
        return Load().FirstOrDefault(r => string.Equals(r.Id, key, StringComparison.OrdinalIgnoreCase));
    }

    public bool Delete(string? id)
    {
        var key = (id ?? "").Trim();
        if (key.Length == 0) return false;
        var records = Load();
        var removed = records.RemoveAll(r => string.Equals(r.Id, key, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed) Save(records);
        return removed;
    }
}

internal static class MacroUrls
{
    private static readonly Regex TokenRegex = new("[a-z0-9]+", RegexOptions.Compiled);

    public static bool IsHttpUrl(string? url) =>
        Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https";

    public static string? HostOf(string? url) =>
        Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.Host.ToLowerInvariant()
            : null;

    public static bool HostMatchesSite(string host, string site)
    {
        var h = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        var s = (site ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith("http://", StringComparison.Ordinal) || s.StartsWith("https://", StringComparison.Ordinal))
        {
            s = Uri.TryCreate(s, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : s;
        }
        var slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        s = s.TrimStart('.');
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        if (s.Length == 0 || h.Length == 0) return false;

        if (s == "youtube")
        {
            return h.Contains("youtube.com", StringComparison.Ordinal) || h == "youtu.be" || h.EndsWith(".youtu.be", StringComparison.Ordinal);
        }

        if (s.Contains('.'))
        {
            return h == s || h.EndsWith("." + s, StringComparison.Ordinal);
        }

        return h.Contains(s, StringComparison.Ordinal);
    }

    public static bool IsPlaylistUrl(string? url)
    {
        if (!IsHttpUrl(url)) return false;
        var uri = new Uri(url!.Trim());
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (path.Contains("playlist", StringComparison.Ordinal)) return true;

        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var key = (equals >= 0 ? pair[..equals] : pair).ToLowerInvariant();
            var value = equals >= 0 ? pair[(equals + 1)..] : "";
            if ((key == "list" || key == "playlist") && value.Trim().Length > 0) return true;
        }
        return false;
    }

    public static bool IsLikelyAdUrl(string? url)
    {
        var host = HostOf(url);
        if (host is null) return true;
        if (host.Contains("duckduckgo.com", StringComparison.Ordinal) &&
            (url ?? "").Contains("/y.js", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return host.Contains("googleadservices", StringComparison.Ordinal) ||
               host.Contains("doubleclick.net", StringComparison.Ordinal);
    }

    public static string Normalize(string? text) =>
        Regex.Replace((text ?? "").Trim().ToLowerInvariant(), "\\s+", " ");

    public static List<string> Tokens(string? text) =>
        TokenRegex.Matches((text ?? "").ToLowerInvariant()).Select(m => m.Value).Distinct().ToList();

    internal static string OneLine(string? text)
    {
        var collapsed = Regex.Replace(text ?? "", "\\s+", " ").Trim();
        return collapsed;
    }
}

internal sealed record RankedBookmark(MacroBookmark Bookmark, int Score);
internal sealed record RankedHistory(MacroHistoryEntry Visit, int Score);
internal sealed record RankedPlaylist(string Title, string Url, string Source, int Score, DateTimeOffset LastVisitedUtc = default);

internal static class MacroRank
{
    private static readonly HashSet<string> PlaylistFillerTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "play", "playing", "open", "please", "my", "me", "our", "the", "a", "an", "on",
        "from", "of", "in", "to", "for", "and", "with", "playlist", "playlists", "list", "youtube", "yt"
    };

    /// <summary>
    /// Distinctive tokens of a playlist request: "anime playlist" -> ["anime"], while a
    /// site-wide request such as "play my youtube playlist" leaves none (rank by recency).
    /// </summary>
    public static List<string> PlaylistCoreTokens(string? name, string? site)
    {
        var skip = new HashSet<string>(PlaylistFillerTokens, StringComparer.OrdinalIgnoreCase);
        foreach (var token in MacroUrls.Tokens(site)) skip.Add(token);
        return MacroUrls.Tokens(name).Where(token => !skip.Contains(token)).ToList();
    }

    public static int ScorePlaylist(
        string? title, string? url, string? folder, IReadOnlyList<string> coreTokens,
        string? fullQuery, string? site, bool includeFolder)
    {
        var t = MacroUrls.Normalize(title);
        var u = MacroUrls.Normalize(url);
        var q = MacroUrls.Normalize(fullQuery);
        var titleKey = StripSiteSuffix(t, site);
        if (q.Length > 0)
        {
            if (titleKey == q) return 100;
            if (titleKey.StartsWith(q, StringComparison.Ordinal)) return 90;
            if (t.Contains(q, StringComparison.Ordinal)) return 78;
        }
        if (coreTokens.Count == 0) return 25; // site-wide request: caller ranks by recency

        var core = string.Join(" ", coreTokens);
        if (titleKey == core) return 95;
        if (titleKey.StartsWith(core, StringComparison.Ordinal)) return 85;
        var matched = coreTokens.Count(token => titleKey.Contains(token, StringComparison.Ordinal));
        if (matched == coreTokens.Count) return 70;
        if (matched > 0) return 55;
        if (u.Contains(core, StringComparison.Ordinal)) return 30;
        if (includeFolder && !string.IsNullOrWhiteSpace(folder))
        {
            var f = MacroUrls.Normalize(folder);
            if (coreTokens.All(token => f.Contains(token, StringComparison.Ordinal))) return 28;
        }
        return 0;
    }

    /// <summary>Removes trailing site boilerplate ("Anime - YouTube" -> "anime") before title comparison.</summary>
    private static string StripSiteSuffix(string normalizedTitle, string? site)
    {
        var siteTokens = new HashSet<string>(MacroUrls.Tokens(site), StringComparer.OrdinalIgnoreCase);
        if (siteTokens.Contains("youtube") || siteTokens.Contains("youtu"))
        {
            siteTokens.Add("youtube");
            siteTokens.Add("yt");
        }
        var title = normalizedTitle.Trim();
        var changed = true;
        while (changed)
        {
            changed = false;
            var trimmed = Regex.Replace(title, @"[\s\-–—|:/,.]+$", "").TrimEnd();
            if (!string.Equals(trimmed, title, StringComparison.Ordinal))
            {
                title = trimmed;
                changed = true;
            }
            foreach (var token in siteTokens)
            {
                if (title.Length > token.Length && title.EndsWith(" " + token, StringComparison.Ordinal))
                {
                    title = title[..^(token.Length + 1)];
                    changed = true;
                }
            }
        }
        return title;
    }

    public static int ScoreText(string? title, string? url, string? folder, string query, bool includeFolder)
    {
        var q = MacroUrls.Normalize(query);
        if (q.Length == 0) return 30;
        var tokens = MacroUrls.Tokens(query);
        var t = MacroUrls.Normalize(title);
        var u = MacroUrls.Normalize(url);

        if (t == q) return 100;
        if (t.StartsWith(q, StringComparison.Ordinal)) return 80;
        if (t.Contains(q, StringComparison.Ordinal)) return 70;
        if (tokens.Count > 0 && tokens.All(tok => t.Contains(tok, StringComparison.Ordinal))) return 55;
        if (tokens.Count > 0 && tokens.Any(tok => t.Contains(tok, StringComparison.Ordinal))) return 45;
        if (u.Contains(q, StringComparison.Ordinal)) return 30;
        if (tokens.Count > 0 && tokens.Any(tok => u.Contains(tok, StringComparison.Ordinal))) return 28;
        if (includeFolder && !string.IsNullOrWhiteSpace(folder))
        {
            var f = MacroUrls.Normalize(folder);
            if (f.Contains(q, StringComparison.Ordinal)) return 22;
            if (tokens.Count > 0 && tokens.Any(tok => f.Contains(tok, StringComparison.Ordinal))) return 20;
        }
        return 0;
    }

    public static List<RankedBookmark> RankBookmarks(IEnumerable<MacroBookmark> bookmarks, string query)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ranked = new List<RankedBookmark>();
        foreach (var bookmark in bookmarks)
        {
            var url = (bookmark.Url ?? "").Trim();
            if (!MacroUrls.IsHttpUrl(url)) continue;
            if (!seen.Add(url)) continue;
            var title = string.IsNullOrWhiteSpace(bookmark.Title) ? url : bookmark.Title!.Trim();
            var folder = (bookmark.Folder ?? "").Trim();
            var normalized = new MacroBookmark(folder, title, url);
            var score = ScoreText(title, url, folder, query, includeFolder: true);
            if (score > 0) ranked.Add(new RankedBookmark(normalized, score));
        }

        return ranked
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Bookmark.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Bookmark.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<RankedHistory> RankHistory(IEnumerable<MacroHistoryEntry> entries, string query)
    {
        var ranked = new List<RankedHistory>();
        foreach (var entry in entries)
        {
            var url = (entry.Url ?? "").Trim();
            if (!MacroUrls.IsHttpUrl(url)) continue;
            var title = string.IsNullOrWhiteSpace(entry.Title) ? url : entry.Title!.Trim();
            var score = ScoreText(title, url, null, query, includeFolder: false);
            if (score > 0) ranked.Add(new RankedHistory(entry with { Url = url, Title = title }, score));
        }

        return ranked
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.Visit.LastVisitedUtc)
            .ThenByDescending(r => r.Visit.VisitCount)
            .ToList();
    }

    public static T? PickUnambiguous<T>(IReadOnlyList<(T Item, int Score)> ranked) where T : class
    {
        if (ranked.Count == 0) return null;
        var top = ranked[0];
        if (top.Score < 20) return null;
        if (ranked.Count == 1) return top.Item;
        if (top.Score >= 40 && top.Score > ranked[1].Score) return top.Item;
        return null;
    }
}

internal static class MacroSearch
{
    private static readonly Regex NumberedRegex = new(@"^\s*(\d+)\.\s+(.*)$", RegexOptions.Compiled);

    public static List<MacroSearchResult> ParseResults(string? text)
    {
        var results = new List<MacroSearchResult>();
        if (string.IsNullOrWhiteSpace(text)) return results;
        var lines = text!.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var match = NumberedRegex.Match(lines[i]);
            if (!match.Success) continue;
            var title = match.Groups[2].Value.Trim();

            var j = i + 1;
            while (j < lines.Length && string.IsNullOrWhiteSpace(lines[j])) j++;
            if (j >= lines.Length) break;
            var url = lines[j].Trim();
            if (!MacroUrls.IsHttpUrl(url)) continue;

            var snippetParts = new List<string>();
            var k = j + 1;
            while (k < lines.Length && !string.IsNullOrWhiteSpace(lines[k]) && !NumberedRegex.IsMatch(lines[k]))
            {
                snippetParts.Add(lines[k].Trim());
                k++;
            }

            results.Add(new MacroSearchResult(title, url, MacroUrls.OneLine(string.Join(" ", snippetParts))));
            i = k - 1;
        }

        return results;
    }
}

internal static class MacroArgs
{
    public static bool Has(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty(name, out var value) &&
        value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    public static string? GetString(JsonElement args, string name)
    {
        if (!Has(args, name)) return null;
        var value = args.GetProperty(name);
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new MacroArgumentException($"Argument '{name}' must be a string.");
        }
        return value.GetString();
    }

    public static string RequireString(JsonElement args, string name)
    {
        var value = GetString(args, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MacroArgumentException($"Argument '{name}' is required.");
        }
        return value.Trim();
    }

    public static bool GetBool(JsonElement args, string name, bool defaultValue)
    {
        if (!Has(args, name)) return defaultValue;
        var value = args.GetProperty(name);
        if (value.ValueKind == JsonValueKind.True) return true;
        if (value.ValueKind == JsonValueKind.False) return false;
        if (value.ValueKind == JsonValueKind.String && bool.TryParse((value.GetString() ?? "").Trim(), out var parsed))
        {
            return parsed;
        }
        throw new MacroArgumentException($"Argument '{name}' must be true or false.");
    }

    public static int? GetNullableInt(JsonElement args, string name)
    {
        if (!Has(args, name)) return null;
        var value = args.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out var number)) return number;
            if (value.TryGetDouble(out var real) && real == Math.Floor(real) && real >= int.MinValue && real <= int.MaxValue)
            {
                return (int)real;
            }
            throw new MacroArgumentException($"Argument '{name}' must be an integer.");
        }
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse((value.GetString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        throw new MacroArgumentException($"Argument '{name}' must be an integer.");
    }

    public static int GetInt(JsonElement args, string name, int defaultValue) =>
        GetNullableInt(args, name) ?? defaultValue;
}

internal static class BuiltInMacros
{
    public static IReadOnlyList<MacroDefinition> All() => new[]
    {
        new MacroDefinition
        {
            Name = "open_bookmark",
            Summary = "Find a bookmark by title/folder/URL and open the single best match in the task browser.",
            ArgumentsSchema = "{query: string, open?: bool = true}",
            Mutating = true,
            Handler = OpenBookmarkAsync
        },
        new MacroDefinition
        {
            Name = "open_history",
            Summary = "Find a recent browser history entry and open the single best match in the task browser.",
            ArgumentsSchema = "{query: string, media_only?: bool = false, open?: bool = true}",
            Mutating = true,
            Handler = OpenHistoryAsync
        },
        new MacroDefinition
        {
            Name = "list_bookmark_sites",
            Summary = "List the user's bookmarked web sites (one per host, grouped by bookmark folder) as candidate-ready lines. Read-only; nothing is opened.",
            ArgumentsSchema = "{folder?: string, query?: string, limit?: int = 20}",
            ReadOnly = true,
            Handler = ListBookmarkSitesAsync,
            LogSummary = (_, _, result) => result.Text.StartsWith("Error", StringComparison.Ordinal) ? "error" : "listed"
        },
        new MacroDefinition
        {
            Name = "play_playlist",
            Aliases = new[] { "play_youtube_playlist" },
            Summary = "Resolve a playlist URL from an explicit URL, bookmarks, or history and open it in the task browser.",
            ArgumentsSchema = "{name: string, site?: string = \"youtube\", url?: string}",
            Mutating = true,
            Handler = PlayPlaylistAsync
        },
        new MacroDefinition
        {
            Name = "search_and_open",
            Summary = "Run a web search and open the top logical result (optionally restricted to a site) in the task browser.",
            ArgumentsSchema = "{query: string, site?: string}",
            Mutating = true,
            Handler = SearchAndOpenAsync
        },
        new MacroDefinition
        {
            Name = "news_brief",
            Summary = "Search the web and return compact excerpts with source URLs for the top results (no browser).",
            ArgumentsSchema = "{topic: string, count?: int = 3}",
            ReadOnly = true,
            Handler = NewsBriefAsync
        },
        new MacroDefinition
        {
            Name = "open_settings_page",
            Summary = "Open a safe Windows Settings page by name via ms-settings URI.",
            ArgumentsSchema = "{page: string}",
            Mutating = true,
            Handler = OpenSettingsPage,
            LogSummary = (_, _, result) => result.Text.StartsWith("Error", StringComparison.Ordinal) ? "error" : "opened"
        },
        new MacroDefinition
        {
            Name = "reminder_create",
            Summary = "Create a one-time reminder record and Windows scheduled task for a future local time.",
            ArgumentsSchema = "{title: string, at?: string (ISO local datetime), in_minutes?: int, note?: string}",
            Mutating = true,
            Handler = ReminderCreateAsync,
            LogSummary = ReminderCreateSummary
        },
        new MacroDefinition
        {
            Name = "reminder_list",
            Summary = "List pending reminders sorted by time.",
            ArgumentsSchema = "{}",
            ReadOnly = true,
            Handler = ReminderList,
            LogSummary = ReminderListSummary
        },
        new MacroDefinition
        {
            Name = "reminder_delete",
            Summary = "Delete a reminder record and its scheduled task (destructive; confirms every time).",
            ArgumentsSchema = "{id: string}",
            Mutating = true,
            AlwaysAsk = true,
            Handler = ReminderDeleteAsync,
            LogSummary = ReminderDeleteSummary
        },
        new MacroDefinition
        {
            Name = "clipboard_copy",
            Summary = "Copy text to the Windows clipboard.",
            ArgumentsSchema = "{text: string}",
            Mutating = true,
            Handler = ClipboardCopy,
            LogSummary = ClipboardCopySummary
        },
        new MacroDefinition
        {
            Name = "clipboard_read",
            Summary = "Read clipboard text (privacy-sensitive; confirms every time).",
            ArgumentsSchema = "{}",
            ReadOnly = true,
            RequiresConfirmation = true,
            Handler = ClipboardRead,
            LogSummary = ClipboardReadSummary
        },
        new MacroDefinition
        {
            Name = "notification_show",
            Summary = "Show a Windows toast notification with a title and message.",
            ArgumentsSchema = "{title: string, message: string}",
            ReadOnly = true,
            Handler = NotificationShow,
            LogSummary = (_, _, result) => result.Text.StartsWith("Error", StringComparison.Ordinal) ? "error" : "shown"
        },
        new MacroDefinition
        {
            Name = "lock_workstation",
            Summary = "Lock the Windows workstation (destructive/disruptive; confirms every time).",
            ArgumentsSchema = "{}",
            Mutating = true,
            AlwaysAsk = true,
            Handler = LockWorkstation,
            LogSummary = (_, _, result) => result.Text.StartsWith("Error", StringComparison.Ordinal) ? "error" : "requested"
        },
        new MacroDefinition
        {
            Name = "open_recycle_bin",
            Summary = "Open the Recycle Bin folder.",
            ArgumentsSchema = "{}",
            Mutating = true,
            Handler = OpenRecycleBin,
            LogSummary = (_, _, result) => result.Text.StartsWith("Error", StringComparison.Ordinal) ? "error" : "opened"
        },
        new MacroDefinition
        {
            Name = "open_downloads_folder",
            Summary = "Open the user's Downloads folder.",
            ArgumentsSchema = "{}",
            Mutating = true,
            Handler = OpenDownloadsFolder,
            LogSummary = (_, _, result) => result.Text.StartsWith("Error", StringComparison.Ordinal) ? "error" : "opened"
        },
        new MacroDefinition
        {
            Name = "open_user_folder",
            Summary = "Open the user's profile folder.",
            ArgumentsSchema = "{}",
            Mutating = true,
            Handler = OpenUserFolder,
            LogSummary = (_, _, result) => result.Text.StartsWith("Error", StringComparison.Ordinal) ? "error" : "opened"
        }
    };

    private static readonly Dictionary<string, string> SettingsPages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["display"] = "ms-settings:display",
        ["sound"] = "ms-settings:sound",
        ["bluetooth"] = "ms-settings:bluetooth",
        ["network"] = "ms-settings:network",
        ["notifications"] = "ms-settings:notifications",
        ["apps"] = "ms-settings:appsfeatures",
        ["about"] = "ms-settings:about",
        ["windows_update"] = "ms-settings:windowsupdate",
        ["privacy"] = "ms-settings:privacy",
        ["time_language"] = "ms-settings:time-language"
    };

    internal static IReadOnlyDictionary<string, string> SettingsPageMap => SettingsPages;

    private static async Task<ToolResult> OpenBookmarkAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var query = MacroArgs.RequireString(args, "query");
        var open = MacroArgs.GetBool(args, "open", true);
        var ranked = MacroRank.RankBookmarks(context.ListBookmarks(), query);
        if (ranked.Count == 0)
        {
            return new ToolResult($"No bookmarks match \"{query}\". Call list_bookmarks with no query to see available bookmarks.");
        }

        if (!open)
        {
            return new ToolResult(FormatBookmarkCandidates(ranked, query, "Bookmark matches", "open=false; nothing was opened."));
        }

        var pick = MacroRank.PickUnambiguous(ranked.Select(r => (r.Bookmark, r.Score)).ToList());
        if (pick is null)
        {
            return new ToolResult(FormatBookmarkCandidates(ranked, query,
                "Ambiguous bookmark matches",
                "Not opened because several bookmarks match. Use a more specific query or open the URL with open_url."));
        }

        if (!MacroUrls.IsHttpUrl(pick.Url))
        {
            return new ToolResult("Error: the matching bookmark does not point to an http/https URL.");
        }

        return await OpenInTaskBrowserAsync(context,
            pick.Url,
            $"Opening bookmark \"{pick.Title}\" ({pick.Url}) in the task browser.",
            noteUnverifiedAddress: false,
            cancellationToken);
    }

    private static async Task<ToolResult> OpenHistoryAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var query = (MacroArgs.GetString(args, "query") ?? "").Trim();
        var mediaOnly = MacroArgs.GetBool(args, "media_only", false);
        var open = MacroArgs.GetBool(args, "open", true);

        var entries = context.ReadHistory();
        var nowUtc = context.NowLocal().ToUniversalTime();
        var visits = entries.Select(e => new BrowserHistoryVisit(e.Browser, e.Title, e.Url, e.LastVisitedUtc, e.VisitCount));
        var rankedByHistory = BrowserHistoryReader.Rank(visits, query, mediaOnly, nowUtc, 100);
        var ranked = MacroRank.RankHistory(
            rankedByHistory.Select(e => new MacroHistoryEntry(e.Browser, e.Title, e.Url, e.LastVisitedUtc, e.VisitCount)),
            query);
        if (ranked.Count == 0)
        {
            var scope = mediaOnly ? " video/music site history" : " history";
            return new ToolResult($"No browser{scope} entries match \"{query}\"." +
                                  (mediaOnly ? " Try media_only=false or call list_history." : " Try a shorter query or call list_history."));
        }

        if (!open)
        {
            return new ToolResult(FormatHistoryCandidates(ranked, query, "History matches", "open=false; nothing was opened."));
        }

        var pick = MacroRank.PickUnambiguous(ranked.Select(r => (r.Visit, r.Score)).ToList());
        if (pick is null)
        {
            return new ToolResult(FormatHistoryCandidates(ranked, query,
                "Ambiguous history matches",
                "Not opened because several history entries match. Use a more specific query or open the URL with open_url."));
        }

        if (!MacroUrls.IsHttpUrl(pick.Url))
        {
            return new ToolResult("Error: the matching history entry is not an http/https URL.");
        }

        return await OpenInTaskBrowserAsync(context,
            pick.Url.Trim(),
            $"Opening history entry \"{pick.Title}\" ({pick.Url.Trim()}) in the task browser.",
            noteUnverifiedAddress: false,
            cancellationToken);
    }

    private static Task<ToolResult> ListBookmarkSitesAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var folder = (MacroArgs.GetString(args, "folder") ?? "").Trim();
        var query = (MacroArgs.GetString(args, "query") ?? "").Trim();
        var limit = Math.Clamp(MacroArgs.GetInt(args, "limit", 20), 1, 50);
        var all = context.ListBookmarks();
        if (all.Count == 0)
        {
            return Task.FromResult(new ToolResult(
                "No bookmarks were found on this PC. Call list_bookmarks to check bookmark sources."));
        }

        var entries = new List<(MacroBookmark Bookmark, string Host)>();
        foreach (var b in all)
        {
            if (!MacroUrls.IsHttpUrl(b.Url)) continue;
            if (folder.Length > 0 && !b.Folder.Contains(folder, StringComparison.OrdinalIgnoreCase)) continue;
            string host;
            try
            {
                host = new Uri(b.Url).Host.ToLowerInvariant();
            }
            catch (UriFormatException)
            {
                continue;
            }
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host.Substring(4);
            if (host.Length == 0) continue;
            if (query.Length > 0 &&
                !b.Title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !b.Url.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !b.Folder.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !host.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            entries.Add((b, host));
        }

        var sites = entries
            .GroupBy(e => e.Host, StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderBy(e => e.Bookmark.Folder.Length == 0 ? 1 : 0)
                .ThenBy(e => e.Bookmark.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Bookmark.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Bookmark.Url, StringComparer.OrdinalIgnoreCase)
                .First().Bookmark)
            .OrderBy(b => b.Folder, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();

        if (sites.Count == 0)
        {
            return Task.FromResult(new ToolResult(
                "No bookmark sites match the current folder/query filter. Call list_bookmark_sites with no arguments to list all bookmarked sites."));
        }

        var folders = sites
            .Select(b => b.Folder.Trim())
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var folderText = folders.Count > 0 ? string.Join(", ", folders) : "-";
        var builder = new StringBuilder();
        builder.AppendLine($"Bookmark sites ({sites.Count} site(s), folders: {folderText})");
        for (var i = 0; i < sites.Count; i++)
        {
            var site = sites[i];
            builder.AppendLine($"{i + 1}. {site.Title} — {site.Url} — folder: {(site.Folder.Length > 0 ? site.Folder : "-")}");
        }
        builder.AppendLine("Next: pass these site labels/URLs to set_candidates, open the active candidate with open_url, search inside the site's own search box (type_text target=\"page_field\"), verify the result from a screenshot, then call candidate_result(status='success'|'failed', note=...).");
        return Task.FromResult(new ToolResult(builder.ToString().TrimEnd()));
    }

    private static async Task<ToolResult> PlayPlaylistAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var name = MacroArgs.RequireString(args, "name");
        var site = (MacroArgs.GetString(args, "site") ?? "youtube").Trim();
        if (site.Length == 0) site = "youtube";
        var explicitUrl = MacroArgs.GetString(args, "url");

        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            var url = explicitUrl.Trim();
            if (!MacroUrls.IsHttpUrl(url))
            {
                return new ToolResult("Error: playlist URL must be an absolute http or https URL.");
            }
            if (!MacroUrls.IsPlaylistUrl(url))
            {
                return new ToolResult("Error: that URL is not a playlist link (expected a list=... query or /playlist path).");
            }
            return await OpenPlaylistAsync(context, url, name, cancellationToken);
        }

        var candidates = new Dictionary<string, RankedPlaylist>(StringComparer.OrdinalIgnoreCase);
        var coreTokens = MacroRank.PlaylistCoreTokens(name, site);

        foreach (var bookmark in context.ListBookmarks())
        {
            var url = (bookmark.Url ?? "").Trim();
            if (!MacroUrls.IsHttpUrl(url) || !MacroUrls.IsPlaylistUrl(url)) continue;
            var host = MacroUrls.HostOf(url);
            if (host is null || !MacroUrls.HostMatchesSite(host, site)) continue;
            var score = MacroRank.ScorePlaylist(bookmark.Title, url, bookmark.Folder, coreTokens, name, site, includeFolder: true);
            if (score <= 0) continue;
            var title = string.IsNullOrWhiteSpace(bookmark.Title) ? url : bookmark.Title.Trim();
            AddPlaylistCandidate(candidates, title, url, "bookmarks", score);
        }

        var dedupHistory = new Dictionary<string, (string Title, string Url, DateTimeOffset Last, long Visits)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in context.ReadHistory())
        {
            var url = (entry.Url ?? "").Trim();
            if (!MacroUrls.IsHttpUrl(url) || !MacroUrls.IsPlaylistUrl(url)) continue;
            var host = MacroUrls.HostOf(url);
            if (host is null || !MacroUrls.HostMatchesSite(host, site)) continue;
            var title = string.IsNullOrWhiteSpace(entry.Title) ? url : entry.Title.Trim();
            if (dedupHistory.TryGetValue(url, out var existing))
            {
                dedupHistory[url] = (
                    existing.Title.Length >= title.Length ? existing.Title : title,
                    url,
                    existing.Last >= entry.LastVisitedUtc ? existing.Last : entry.LastVisitedUtc,
                    existing.Visits + entry.VisitCount);
            }
            else
            {
                dedupHistory[url] = (title, url, entry.LastVisitedUtc, entry.VisitCount);
            }
        }

        foreach (var entry in dedupHistory.Values)
        {
            var score = MacroRank.ScorePlaylist(entry.Title, entry.Url, null, coreTokens, name, site, includeFolder: false);
            if (score <= 0) continue;
            AddPlaylistCandidate(candidates, entry.Title, entry.Url, "history", score, entry.Last);
        }

        if (candidates.Count == 0)
        {
            return new ToolResult($"No playlist URL matching \"{name}\" on site \"{site}\" was found in bookmarks or history. " +
                                  "Pass a playlist url (http/https) or call list_bookmarks/list_history.");
        }

        // A request that names no distinctive playlist (e.g. "play my YouTube playlist")
        // picks the most recently visited playlist when one is strictly newer than the rest.
        if (coreTokens.Count == 0)
        {
            var byRecency = candidates.Values
                .OrderByDescending(c => c.LastVisitedUtc)
                .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (byRecency.Count == 1 || byRecency[0].LastVisitedUtc > byRecency[1].LastVisitedUtc)
            {
                return await OpenPlaylistAsync(context, byRecency[0].Url, name, cancellationToken);
            }
            return new ToolResult(FormatAmbiguousPlaylists(byRecency, name, site));
        }

        var ordered = candidates.Values
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pick = MacroRank.PickUnambiguous(ordered.Select(c => (c, c.Score)).ToList());
        if (pick is null)
        {
            return new ToolResult(FormatAmbiguousPlaylists(ordered, name, site));
        }

        return await OpenPlaylistAsync(context, pick.Url, name, cancellationToken);
    }

    private static string FormatAmbiguousPlaylists(IReadOnlyList<RankedPlaylist> ordered, string name, string site)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Ambiguous playlist matches for \"{name}\" (site \"{site}\", {ordered.Count} candidate(s), not opened):");
        var index = 1;
        foreach (var candidate in ordered.Take(8))
        {
            builder.AppendLine($"{index++}. [{candidate.Score}] {candidate.Title} - {candidate.Url} ({candidate.Source})");
        }
        builder.Append("Use a more specific name or pass the playlist url argument.");
        return builder.ToString();
    }

    private static void AddPlaylistCandidate(
        Dictionary<string, RankedPlaylist> candidates, string title, string url, string source, int score,
        DateTimeOffset lastVisitedUtc = default)
    {
        if (candidates.TryGetValue(url, out var existing))
        {
            var mergedSource = existing.Source.Contains(source, StringComparison.OrdinalIgnoreCase)
                ? existing.Source
                : existing.Source + "+" + source;
            var latest = existing.LastVisitedUtc >= lastVisitedUtc ? existing.LastVisitedUtc : lastVisitedUtc;
            if (score > existing.Score)
            {
                candidates[url] = new RankedPlaylist(title, url, mergedSource, score, latest);
            }
            else
            {
                candidates[url] = existing with { Source = mergedSource, LastVisitedUtc = latest };
            }
            return;
        }
        candidates[url] = new RankedPlaylist(title, url, source, score, lastVisitedUtc);
    }

    private static async Task<ToolResult> OpenPlaylistAsync(MacroContext context, string url, string name, CancellationToken cancellationToken)
    {
        var lead = $"Opening playlist \"{name}\" in the task browser: {url}";
        var opened = await OpenInTaskBrowserAsync(context, url, lead, noteUnverifiedAddress: true, cancellationToken);
        if (opened.Text.StartsWith("Error", StringComparison.Ordinal) ||
            opened.Text.Contains("\nError:", StringComparison.Ordinal))
        {
            return opened;
        }

        return opened with
        {
            Text = opened.Text +
                   "\nThe playlist page is open in the task browser, but playback has not started. If the user asked to play the playlist, " +
                   "continue now: click the first video thumbnail or the Play control in that tab (using the view_id from the screenshot), " +
                   "wait for playback to start, verify the video is playing (for example with wait and a fresh screenshot), and only then say it is playing. Do not stop after opening the page."
        };
    }

    private static async Task<ToolResult> SearchAndOpenAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var query = MacroArgs.RequireString(args, "query");
        var site = (MacroArgs.GetString(args, "site") ?? "").Trim();

        var results = await context.SearchAsync(query, cancellationToken);
        var logical = results
            .Where(r => MacroUrls.IsHttpUrl(r.Url) && !MacroUrls.IsLikelyAdUrl(r.Url))
            .ToList();
        if (site.Length > 0)
        {
            logical = logical
                .Where(r => MacroUrls.HostMatchesSite(MacroUrls.HostOf(r.Url) ?? "", site))
                .ToList();
        }

        if (logical.Count == 0)
        {
            return new ToolResult(site.Length > 0
                ? $"No http/https search results for \"{query}\" matched site \"{site}\"."
                : $"No http/https search results found for \"{query}\".");
        }

        var chosen = logical[0];
        var selected = logical.Take(5).ToList();
        var candidateLines = new StringBuilder();
        for (var i = 0; i < selected.Count; i++)
        {
            var marker = i == 0 ? " (chosen)" : "";
            candidateLines.AppendLine($"{i + 1}. {selected[i].Title} - {selected[i].Url}{marker}");
        }

        var lead = $"Search for \"{query}\"{(site.Length > 0 ? $" on {site}" : "")}; chosen URL: {chosen.Url}\n" +
                   $"Top candidates (up to 5):\n{candidateLines.ToString().TrimEnd()}";
        return await OpenInTaskBrowserAsync(context, chosen.Url, lead, noteUnverifiedAddress: false, cancellationToken);
    }

    private static async Task<ToolResult> NewsBriefAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var topic = MacroArgs.RequireString(args, "topic");
        var count = Math.Clamp(MacroArgs.GetInt(args, "count", 3), 1, 5);

        var results = await context.SearchAsync(topic, cancellationToken);
        var logical = results
            .Where(r => MacroUrls.IsHttpUrl(r.Url) && !MacroUrls.IsLikelyAdUrl(r.Url))
            .Take(count)
            .ToList();
        if (logical.Count == 0)
        {
            return new ToolResult($"No http/https search results found for \"{topic}\"; no news brief could be built.");
        }

        var builder = new StringBuilder();
        builder.AppendLine($"News brief for \"{topic}\" ({logical.Count} source(s)):");
        for (var i = 0; i < logical.Count; i++)
        {
            var item = logical[i];
            string fetched;
            try
            {
                fetched = await context.FetchAsync(item.Url, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                fetched = "Error: " + ex.Message;
            }

            var excerpt = BuildExcerpt(fetched, item.Snippet, 420);
            builder.AppendLine($"{i + 1}. {item.Title} - {item.Url}");
            builder.AppendLine("   " + excerpt);
        }

        return new ToolResult(builder.ToString().TrimEnd());
    }

    internal static string BuildExcerpt(string? fetched, string? snippet, int maxChars)
    {
        var text = (fetched ?? "").Trim();
        if (text.StartsWith("Error:", StringComparison.Ordinal))
        {
            var reason = MacroUrls.OneLine(text);
            if (reason.Length > 160) reason = reason[..157] + "...";
            return "Fetch unavailable (" + reason + ")";
        }
        if (text.StartsWith("Content of ", StringComparison.Ordinal))
        {
            var newline = text.IndexOf('\n');
            if (newline >= 0) text = text[(newline + 1)..].Trim();
        }
        text = MacroUrls.OneLine(text);
        if (text.Length == 0) text = MacroUrls.OneLine(snippet);
        if (text.Length == 0) return "(no excerpt available)";
        if (text.Length > maxChars) text = text[..(maxChars - 1)].TrimEnd() + "…";
        return text;
    }

    private static Task<ToolResult> OpenSettingsPage(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var raw = MacroArgs.RequireString(args, "page").ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        if (!SettingsPages.TryGetValue(raw, out var uri))
        {
            return Task.FromResult(new ToolResult(
                $"Error: unknown settings page \"{raw}\". Valid pages: {string.Join(", ", SettingsPages.Keys)}."));
        }

        var launched = context.Launcher.Launch(uri, null);
        if (launched.StartsWith("Error", StringComparison.Ordinal)) return Task.FromResult(new ToolResult(launched));
        return Task.FromResult(new ToolResult($"Opened Windows Settings page \"{raw}\" ({uri}). {launched}".Trim()));
    }

    private static async Task<ToolResult> ReminderCreateAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var title = MacroArgs.RequireString(args, "title");
        if (title.Length > 200) title = title[..200].TrimEnd();
        var note = MacroArgs.GetString(args, "note")?.Trim();
        if (!string.IsNullOrEmpty(note) && note.Length > 1000) note = note[..1000];

        var hasAt = MacroArgs.Has(args, "at");
        var hasInMinutes = MacroArgs.Has(args, "in_minutes");
        if (hasAt == hasInMinutes)
        {
            throw new MacroArgumentException("Provide exactly one of 'at' (ISO local datetime) or 'in_minutes'.");
        }

        var nowLocal = context.NowLocal();
        DateTimeOffset atLocal;
        if (hasAt)
        {
            var atText = MacroArgs.GetString(args, "at");
            if (string.IsNullOrWhiteSpace(atText))
            {
                throw new MacroArgumentException("Argument 'at' must be a non-empty ISO local datetime.");
            }
            var trimmed = atText.Trim();
            if (!DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out atLocal) &&
                !DateTimeOffset.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out atLocal))
            {
                throw new MacroArgumentException("Argument 'at' must be an ISO local datetime such as 2026-12-24T15:30.");
            }
            atLocal = atLocal.ToLocalTime();
        }
        else
        {
            var minutes = MacroArgs.GetNullableInt(args, "in_minutes")
                ?? throw new MacroArgumentException("Argument 'in_minutes' must be an integer.");
            if (minutes <= 0) throw new MacroArgumentException("Argument 'in_minutes' must be greater than 0.");
            if (minutes > 525600) throw new MacroArgumentException("Argument 'in_minutes' must be at most 525600 (one year).");
            atLocal = nowLocal.AddMinutes(minutes);
        }

        if (atLocal <= nowLocal)
        {
            throw new MacroArgumentException("The reminder time must be in the future.");
        }

        var id = (context.NewReminderId() ?? "").Trim();
        id = WindowsTaskScheduler.ValidateId(id);
        var record = new ReminderRecord
        {
            Id = id,
            Title = title,
            Note = string.IsNullOrEmpty(note) ? null : note,
            AtLocal = atLocal,
            CreatedUtc = nowLocal.ToUniversalTime(),
            TaskName = WindowsTaskScheduler.TaskNameFor(id)
        };

        await context.Scheduler.CreateReminderTaskAsync(record, cancellationToken);
        new ReminderStore(context.ReminderStorePath).Add(record);

        var localText = atLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var text = $"Reminder {id} created for {localText} (local time). Title: {title}";
        if (record.Note is not null) text += $". Note: {record.Note}";
        return new ToolResult(text);
    }

    private static Task<ToolResult> ReminderList(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var nowLocal = context.NowLocal();
        var pending = new ReminderStore(context.ReminderStorePath).Load()
            .Where(r => r.AtLocal > nowLocal)
            .OrderBy(r => r.AtLocal)
            .ToList();
        if (pending.Count == 0) return Task.FromResult(new ToolResult("No pending reminders."));

        var builder = new StringBuilder();
        builder.AppendLine($"Pending reminders ({pending.Count}):");
        foreach (var reminder in pending)
        {
            var line = $"- {reminder.Id} | {reminder.AtLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} | {reminder.Title}";
            if (!string.IsNullOrWhiteSpace(reminder.Note)) line += $" | note: {reminder.Note}";
            builder.AppendLine(line);
        }
        return Task.FromResult(new ToolResult(builder.ToString().TrimEnd()));
    }

    private static async Task<ToolResult> ReminderDeleteAsync(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var id = WindowsTaskScheduler.ValidateId(MacroArgs.RequireString(args, "id"));
        var store = new ReminderStore(context.ReminderStorePath);
        var record = store.Find(id);
        if (record is null)
        {
            return new ToolResult($"No reminder found with id \"{id}\".");
        }

        string? cleanupNote = null;
        try
        {
            await context.Scheduler.DeleteReminderTaskAsync(record, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            cleanupNote = " Scheduled task cleanup reported: " + MacroUrls.OneLine(ex.Message);
        }

        store.Delete(id);
        return new ToolResult($"Reminder {record.Id} deleted." + cleanupNote);
    }

    private static Task<ToolResult> ClipboardCopy(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var text = MacroArgs.GetString(args, "text");
        if (text is null) throw new MacroArgumentException("Argument 'text' is required.");
        if (text.Length == 0) throw new MacroArgumentException("Argument 'text' must not be empty.");
        context.Clipboard.SetText(text);
        return Task.FromResult(new ToolResult($"Copied {text.Length} character(s) to the clipboard."));
    }

    private static Task<ToolResult> ClipboardRead(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var text = context.Clipboard.GetText();
        if (string.IsNullOrEmpty(text))
        {
            return Task.FromResult(new ToolResult("Clipboard is empty or contains no text."));
        }
        return Task.FromResult(new ToolResult($"Clipboard text ({text.Length} char(s)):\n{text}"));
    }

    private static Task<ToolResult> NotificationShow(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var title = MacroArgs.RequireString(args, "title");
        var message = MacroArgs.RequireString(args, "message");
        if (title.Length > 200) title = title[..200];
        if (message.Length > 1000) message = message[..1000];

        var script = MacroPowerShell.BuildToastScript(title, message);
        var launched = context.Launcher.Launch("powershell.exe", MacroPowerShell.BuildPowerShellArguments(script));
        if (launched.StartsWith("Error", StringComparison.Ordinal)) return Task.FromResult(new ToolResult(launched));
        return Task.FromResult(new ToolResult($"Notification shown: \"{title}\"."));
    }

    private static Task<ToolResult> LockWorkstation(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var launched = context.Launcher.Launch("rundll32.exe", "user32.dll,LockWorkStation");
        if (launched.StartsWith("Error", StringComparison.Ordinal)) return Task.FromResult(new ToolResult(launched));
        return Task.FromResult(new ToolResult("Workstation lock requested."));
    }

    private static Task<ToolResult> OpenRecycleBin(MacroContext context, JsonElement args, CancellationToken cancellationToken)
    {
        var launched = context.Launcher.Launch("explorer.exe", "shell:RecycleBinFolder");
        if (launched.StartsWith("Error", StringComparison.Ordinal)) return Task.FromResult(new ToolResult(launched));
        return Task.FromResult(new ToolResult("Opened the Recycle Bin."));
    }

    private static Task<ToolResult> OpenDownloadsFolder(MacroContext context, JsonElement args, CancellationToken cancellationToken) =>
        OpenFolder(context, context.DownloadsFolder, "Downloads");

    private static Task<ToolResult> OpenUserFolder(MacroContext context, JsonElement args, CancellationToken cancellationToken) =>
        OpenFolder(context, context.UserProfileFolder, "user profile");

    private static Task<ToolResult> OpenFolder(MacroContext context, string folder, string label)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return Task.FromResult(new ToolResult($"Error: could not resolve the {label} folder."));
        }
        var launched = context.Launcher.Launch(folder, null);
        if (launched.StartsWith("Error", StringComparison.Ordinal)) return Task.FromResult(new ToolResult(launched));
        return Task.FromResult(new ToolResult($"Opened the {label} folder: {folder}"));
    }

    private static async Task<ToolResult> OpenInTaskBrowserAsync(
        MacroContext context, string url, string lead, bool noteUnverifiedAddress, CancellationToken cancellationToken)
    {
        if (!MacroUrls.IsHttpUrl(url))
        {
            return new ToolResult("Error: macros only open absolute http/https URLs.");
        }

        var outcome = await context.OpenUrlAsync(url, cancellationToken);
        context.RememberOpened(outcome.Region, outcome.Result);

        var text = lead + "\n" + outcome.Result.Text;
        if (noteUnverifiedAddress && outcome.Result.AddressMatch == false)
        {
            text += "\nNote: the browser address bar did not confirm the opened page matches the playlist URL; verify the page before assuming the playlist is playing.";
        }

        string history;
        try { history = context.PageHistoryNote() ?? ""; }
        catch { history = ""; }
        if (history.Length > 0) text = history + "\n\n" + text;

        return outcome.Result with { Text = text };
    }

    private static string FormatBookmarkCandidates(IReadOnlyList<RankedBookmark> ranked, string query, string heading, string note)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"{heading} for \"{query}\" ({ranked.Count} candidate(s)):");
        var index = 1;
        foreach (var candidate in ranked.Take(8))
        {
            var folder = candidate.Bookmark.Folder.Length > 0 ? $" (folder: {candidate.Bookmark.Folder})" : "";
            builder.AppendLine($"{index++}. [{candidate.Score}] {candidate.Bookmark.Title} - {candidate.Bookmark.Url}{folder}");
        }
        builder.Append(note);
        return builder.ToString();
    }

    private static string FormatHistoryCandidates(IReadOnlyList<RankedHistory> ranked, string query, string heading, string note)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"{heading} for \"{query}\" ({ranked.Count} candidate(s)):");
        var index = 1;
        foreach (var candidate in ranked.Take(8))
        {
            var host = MacroUrls.HostOf(candidate.Visit.Url) ?? "";
            var when = candidate.Visit.LastVisitedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            builder.AppendLine($"{index++}. [{candidate.Score}] {candidate.Visit.Title} - {candidate.Visit.Url} ({host}, last visited {when})");
        }
        builder.Append(note);
        return builder.ToString();
    }

    private static string ReminderCreateSummary(JsonElement args, MacroContext context, ToolResult result)
    {
        var match = Regex.Match(result.Text, @"^Reminder ([A-Za-z0-9_-]+) created for ([^\(]+)\(");
        return match.Success ? $"created {match.Groups[1].Value} for {match.Groups[2].Value.Trim()}" : "created";
    }

    private static string ReminderListSummary(JsonElement args, MacroContext context, ToolResult result)
    {
        var match = Regex.Match(result.Text, @"^Pending reminders \((\d+)\)");
        return match.Success ? $"listed {match.Groups[1].Value} pending" : "0 pending";
    }

    private static string ReminderDeleteSummary(JsonElement args, MacroContext context, ToolResult result)
    {
        if (result.Text.StartsWith("Error", StringComparison.Ordinal)) return "error";
        var id = MacroArgs.GetString(args, "id") ?? "";
        return "deleted " + (id.Length <= 64 ? id : "");
    }

    private static string ClipboardCopySummary(JsonElement args, MacroContext context, ToolResult result)
    {
        if (result.Text.StartsWith("Error", StringComparison.Ordinal)) return "error";
        var length = MacroArgs.GetString(args, "text")?.Length ?? 0;
        return $"copied {length} chars";
    }

    private static string ClipboardReadSummary(JsonElement args, MacroContext context, ToolResult result)
    {
        var match = Regex.Match(result.Text, @"^Clipboard text \((\d+) char\(s\)\):");
        if (match.Success) return $"read {match.Groups[1].Value} chars";
        return "empty";
    }
}

/// <summary>Registry of macros: validated snake_case names/aliases, lookup, and bounded catalog text.</summary>
public sealed class MacroRegistry
{
    private static readonly Regex NameRegex = new("^[a-z][a-z0-9_]*$", RegexOptions.Compiled);
    private readonly Dictionary<string, MacroDefinition> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MacroDefinition> _all = new();

    public IReadOnlyList<MacroDefinition> All => _all;

    public void Register(MacroDefinition definition)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        ValidateName(definition.Name, "name");
        if (string.IsNullOrWhiteSpace(definition.Summary)) throw new ArgumentException("Macro summary is required: " + definition.Name);
        if (string.IsNullOrWhiteSpace(definition.ArgumentsSchema)) throw new ArgumentException("Macro arguments schema is required: " + definition.Name);
        if (definition.ReadOnly == definition.Mutating)
        {
            throw new ArgumentException("Macro must be either ReadOnly or Mutating: " + definition.Name);
        }
        if (definition.AlwaysAsk && !definition.Mutating)
        {
            throw new ArgumentException("Only mutating macros can be AlwaysAsk: " + definition.Name);
        }
        if (_byName.ContainsKey(definition.Name))
        {
            throw new ArgumentException("Duplicate macro name: " + definition.Name);
        }

        foreach (var alias in definition.Aliases ?? Array.Empty<string>())
        {
            ValidateName(alias, "alias");
            if (string.Equals(alias, definition.Name, StringComparison.OrdinalIgnoreCase) || _byName.ContainsKey(alias))
            {
                throw new ArgumentException("Duplicate macro alias: " + alias);
            }
        }

        foreach (var alias in definition.Aliases ?? Array.Empty<string>())
        {
            _byName[alias] = definition;
        }
        _byName[definition.Name] = definition;
        _all.Add(definition);
    }

    private static void ValidateName(string? name, string kind)
    {
        if (string.IsNullOrWhiteSpace(name) || !NameRegex.IsMatch(name))
        {
            throw new ArgumentException($"Macro {kind} must be snake_case ([a-z][a-z0-9_]*): {name}");
        }
    }

    public bool TryGet(string? name, out MacroDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            definition = null!;
            return false;
        }
        return _byName.TryGetValue(name.Trim(), out definition!);
    }

    public string DescribeCatalog()
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Macros ({_all.Count}):");
        foreach (var macro in _all)
        {
            var aliases = macro.Aliases.Count > 0 ? $" [aliases: {string.Join(", ", macro.Aliases)}]" : "";
            var policy = macro.NeedsConfirmationEveryTime ? "confirm: always" : macro.Mutating ? "confirm: first-action" : "confirm: none";
            builder.AppendLine($"- {macro.Name} {macro.ArgumentsSchema.Replace('\n', ' ')} - {macro.Summary} ({policy}; {(macro.ReadOnly ? "read-only" : "mutating")}){aliases}");
        }
        return builder.ToString().TrimEnd();
    }
}

/// <summary>Static entry point for the built-in macro catalog used by run_macro/list_macros.</summary>
public static class ToolMacros
{
    private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement.Clone();
    private static readonly MacroRegistry DefaultRegistry = CreateRegistry();

    public static MacroRegistry Registry => DefaultRegistry;
    public static IReadOnlyList<MacroDefinition> All => DefaultRegistry.All;

    public static bool TryGet(string? name, out MacroDefinition macro) => DefaultRegistry.TryGet(name, out macro);

    public static string CatalogText() => DefaultRegistry.DescribeCatalog();

    private static MacroRegistry CreateRegistry()
    {
        var registry = new MacroRegistry();
        foreach (var macro in BuiltInMacros.All()) registry.Register(macro);
        return registry;
    }

    public static string UnknownMacroMessage(string? name) =>
        $"Error: unknown macro \"{(name ?? "").Trim()}\". Call list_macros to see available macros.";

    public static bool TryParseArguments(string? json, out JsonElement args, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            args = EmptyArgs;
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                args = EmptyArgs;
                error = "arguments must be a JSON object, for example {\"query\":\"anime\"}.";
                return false;
            }
            args = document.RootElement.Clone();
            return true;
        }
        catch (JsonException ex)
        {
            args = EmptyArgs;
            error = $"arguments were not valid JSON ({ex.Message}). Pass a JSON object, for example {{\"query\":\"anime\"}}.";
            return false;
        }
    }

    public static async Task<ToolResult> ExecuteJsonAsync(
        string name, string? argumentsJson, MacroContext context, CancellationToken cancellationToken = default)
    {
        if (!DefaultRegistry.TryGet(name, out var definition))
        {
            return new ToolResult(UnknownMacroMessage(name));
        }

        if (!TryParseArguments(argumentsJson, out var args, out var error))
        {
            context.Log($"[app] macro {definition.Name}: error (invalid arguments)");
            return new ToolResult($"Error: run_macro arguments for \"{definition.Name}\" were invalid: {error} Call list_macros for argument hints.");
        }

        return await ExecuteResolvedAsync(definition, args, context, cancellationToken);
    }

    public static async Task<ToolResult> ExecuteAsync(
        string name, JsonElement args, MacroContext context, CancellationToken cancellationToken = default)
    {
        if (!DefaultRegistry.TryGet(name, out var definition))
        {
            return new ToolResult(UnknownMacroMessage(name));
        }

        if (args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            args = EmptyArgs;
        }
        if (args.ValueKind != JsonValueKind.Object)
        {
            context.Log($"[app] macro {definition.Name}: error (invalid arguments)");
            return new ToolResult($"Error: arguments for macro \"{definition.Name}\" must be a JSON object.");
        }

        return await ExecuteResolvedAsync(definition, args, context, cancellationToken);
    }

    private static async Task<ToolResult> ExecuteResolvedAsync(
        MacroDefinition definition, JsonElement args, MacroContext context, CancellationToken cancellationToken)
    {
        try
        {
            var result = await definition.Handler(context, args, cancellationToken);
            var summary = definition.LogSummary is not null
                ? definition.LogSummary(args, context, result)
                : DefaultLogSummary(result);
            context.Log($"[app] macro {definition.Name}: {CleanLogText(summary)}");
            return result;
        }
        catch (MacroArgumentException ex)
        {
            context.Log($"[app] macro {definition.Name}: error ({CleanLogText(ex.Message)})");
            return new ToolResult("Error: " + ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            context.Log($"[app] macro {definition.Name}: failed ({CleanLogText(ex.Message)})");
            return new ToolResult($"Error: macro {definition.Name} failed: {ex.Message}");
        }
    }

    private static string DefaultLogSummary(ToolResult result)
    {
        var text = MacroUrls.OneLine(result.Text);
        if (text.Length > 140) text = text[..137] + "...";
        return text.StartsWith("Error", StringComparison.Ordinal) ? "error: " + text : text;
    }

    private static string CleanLogText(string? text)
    {
        var line = MacroUrls.OneLine(text);
        if (line.Length == 0) return "ok";
        return line.Length > 160 ? line[..157] + "..." : line;
    }
}
