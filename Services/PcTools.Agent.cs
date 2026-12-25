using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

/// <summary>
/// Agent additions to <see cref="PcTools"/>: browser-aware URL opening (new window /
/// specific browser) used by video and browsing tasks.
/// </summary>
public static partial class PcTools
{
    // The browser window/tab the CURRENT agent task owns. The first new_window=false
    // open_url of a task opens a NEW tab (a running browser receives the URL as a new tab;
    // a stopped browser starts with a new window) and remembers that window; later calls
    // navigate the same tab in place. It never navigates a tab the user already had open.
    // Later navigations are selected by this remembered handle only (never "the foreground
    // window"); locating the window a launch just opened may use the foreground window, but
    // only a window the launch itself brought forward is adopted. Forgotten when a new task
    // starts (kept for an explicit continue of a paused/failed task) and on Clear.
    private static IntPtr _taskBrowserHandle;
    private static IntPtr _taskTargetHandle;
    private static string? _taskBrowserProcess;
    private static bool _taskTabOwned;
    private static Uri? _taskTabUri;
    private static int _taskTabEpoch;
    private static int[]? _taskTabRuntimeId;
    internal static readonly BrowserViewRegistry Views = new();

    // The exact tab the assistant opened in a previous completed task, remembered by
    // window handle + UIA runtime id + last URL/title. A follow-up like "close the tab"
    // has no current task tab yet, so key_press ctrl+w uses this record to select and
    // close ONLY that tab (verified by identity) instead of the model falling back to
    // PowerShell that closes whole browser windows or every tab. Cleared by Clear or
    // after the tab is closed; replaced when a newer task opens its own tab.
    private static readonly object LastOpenedTabLock = new();
    private static TaskTabReference? _lastOpenedTaskTab;

    internal sealed record TaskTabReference(
        IntPtr WindowHandle, string ProcessName, int[] RuntimeId, Uri? Uri, string Title);

    // Hosts this task actually loaded in its own tab. A page can redirect itself after the
    // address bar was read (a search URL becomes a browse/filter URL, a site sends the
    // canonical URL) or change path in place; such a page is still the task tab, not a tab
    // the user switched to. Input and later open_url calls therefore re-adopt a page on one
    // of these hosts instead of refusing/forgetting the tab and opening a second one.
    private static readonly System.Collections.Generic.HashSet<string> TaskVisitedHosts =
        new(StringComparer.OrdinalIgnoreCase);

    // Tab identities (UIA runtime ids) that existed when the task tab was first adopted.
    // Cleanup only closes tabs NOT in this baseline, so a user tab that was already open on
    // the same site is never mistaken for a leftover tab.
    private static readonly System.Collections.Generic.HashSet<string> TaskTabBaseline =
        new(StringComparer.Ordinal);
    private static bool _taskTabBaselineCaptured;

    // Layout toggles this task made (Firefox bookmarks sidebar / bookmarks toolbar) so they
    // can be replayed at task end, returning the browser to the state it had before the task.
    private static readonly System.Collections.Generic.List<(IntPtr Handle, string Keys)> LayoutToggles = new();

    // Pages this task has opened in its tab (oldest first), keyed by URL. A real task kept
    // losing count of which result card/season it had already tried ("1st", then "2nd", then
    // back to "1st"); this factual list is appended to browser action results so the model
    // can see exactly which pages - and therefore which cards - were already opened.
    private static readonly System.Collections.Generic.List<TaskPageAttempt> TaskPageAttempts = new();
    private static readonly object TaskPageAttemptsLock = new();
    private static int _nextTaskPageAttemptId = 1;
    private const int MaxTaskPageAttempts = 32;
    private const int MaxTaskPageHistoryChars = 560;
    internal readonly record struct TaskPageAttempt(int Id, string Title, string Url, int Count);

    // Ordered candidates for the current task (sites to try, results to open, options to
    // evaluate). The model kept losing track of which candidate it was on and which ones it
    // had already ruled out, so the loop tracks the active candidate plus each candidate's
    // status/note/attempt count. A compact ledger is injected into browser/web tool results
    // (see PrependTaskPageHistory) so it survives context compaction/truncation. Reset when a
    // new task starts or Clear is pressed; kept for an explicit continue of a paused/failed task.
    private static readonly System.Collections.Generic.List<TaskCandidateEntry> TaskCandidates = new();
    private static readonly object TaskCandidateLoopLock = new();
    private static readonly System.Collections.Generic.List<(TaskCandidateEntry[] Entries, int ActiveIndex)> TaskCandidateParents = new();
    private static int _activeTaskCandidateIndex = -1;
    private const int MaxTaskCandidates = 12;
    private const int MaxTaskCandidateLabelChars = 60;
    private const int MaxTaskCandidateHintChars = 120;
    private const int MaxTaskCandidateTargetChars = 200;
    private const int MaxTaskCandidateNoteChars = 80;
    private const int MaxTaskCandidateLedgerChars = 560;

    /// <summary>Status of one item in the task's candidate loop.</summary>
    internal enum TaskCandidateStatus { Pending, Active, Succeeded, Failed, Blocked, Skipped }

    /// <summary>Caller-supplied candidate: a label plus optional hint and target.</summary>
    internal sealed record TaskCandidateItem(string Label, string? Hint = null, string? Target = null);

    /// <summary>Tracked candidate with its current status, note and attempt count.</summary>
    internal readonly record struct TaskCandidateEntry(
        string Label, string? Hint, string? Target, TaskCandidateStatus Status, string Note, int Attempts);

    /// <summary>Replaces the task's candidate list from plain labels; the first becomes active.</summary>
    internal static void SetTaskCandidates(IEnumerable<string>? labels)
    {
        var items = new List<TaskCandidateItem>();
        if (labels is not null)
        {
            foreach (var label in labels)
            {
                var clean = CleanTaskCandidateText(label, MaxTaskCandidateLabelChars);
                if (clean.Length > 0) items.Add(new TaskCandidateItem(clean));
            }
        }
        SetTaskCandidates(items);
    }

    /// <summary>
    /// Replaces the task's candidate list (bounded in size and label/note length). The first
    /// candidate is marked active; blanks and case-insensitive duplicate labels are skipped.
    /// </summary>
    internal static void SetTaskCandidates(IEnumerable<TaskCandidateItem>? candidates)
    {
        var entries = ValidateTaskCandidateItems(candidates);

        lock (TaskCandidateLoopLock)
        {
            TaskCandidateParents.Clear();
            TaskCandidates.Clear();
            TaskCandidates.AddRange(entries);
            _activeTaskCandidateIndex = -1;
            if (TaskCandidates.Count > 0)
            {
                TaskCandidates[0] = TaskCandidates[0] with { Status = TaskCandidateStatus.Active };
                _activeTaskCandidateIndex = 0;
            }
        }
    }

    private static List<TaskCandidateEntry> ValidateTaskCandidateItems(IEnumerable<TaskCandidateItem>? candidates)
    {
        var entries = new List<TaskCandidateEntry>();
        if (candidates is not null)
        {
            foreach (var candidate in candidates)
            {
                if (entries.Count >= MaxTaskCandidates) break;
                var label = CleanTaskCandidateText(candidate.Label, MaxTaskCandidateLabelChars);
                if (label.Length == 0) continue;
                if (entries.Any(e => string.Equals(e.Label, label, StringComparison.OrdinalIgnoreCase))) continue;
                entries.Add(new TaskCandidateEntry(
                    label,
                    NullIfEmpty(CleanTaskCandidateText(candidate.Hint, MaxTaskCandidateHintChars)),
                    NullIfEmpty(CleanTaskCandidateText(candidate.Target, MaxTaskCandidateTargetChars)),
                    TaskCandidateStatus.Pending,
                    "",
                    0));
            }
        }
        return entries;
    }

    /// <summary>
    /// Pushes a nested candidate list on top of the current active list, remembering the
    /// parent entries and active index so the caller can return to them afterwards. Returns
    /// false without mutating state when the current list has no active candidate or the
    /// new labels validate to empty.
    /// </summary>
    internal static bool PushTaskCandidates(IEnumerable<string>? labels)
    {
        var entries = ValidateTaskCandidateItems(labels?.Select(label => new TaskCandidateItem(label ?? "")));
        if (entries.Count == 0) return false;

        lock (TaskCandidateLoopLock)
        {
            if (_activeTaskCandidateIndex < 0 || _activeTaskCandidateIndex >= TaskCandidates.Count) return false;
            var parentLabels = TaskCandidates.Select(e => e.Label).ToList();
            entries = entries
                .Where(e => !parentLabels.Any(label => string.Equals(label, e.Label, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (entries.Count == 0) return false;
            TaskCandidateParents.Add((TaskCandidates.ToArray(), _activeTaskCandidateIndex));
            TaskCandidates.Clear();
            TaskCandidates.AddRange(entries);
            TaskCandidates[0] = TaskCandidates[0] with { Status = TaskCandidateStatus.Active };
            _activeTaskCandidateIndex = 0;
            return true;
        }
    }

    /// <summary>Nesting depth of the candidate loop: 0 when empty, else 1 + pushed parent frames.</summary>
    internal static int TaskCandidateDepth
    {
        get
        {
            lock (TaskCandidateLoopLock)
            {
                if (TaskCandidates.Count == 0) return 0;
                return 1 + TaskCandidateParents.Count;
            }
        }
    }

    /// <summary>Label of the active candidate saved in the nearest parent frame, or null when no parent is stacked.</summary>
    internal static string? GetActiveParentTaskCandidateLabel()
    {
        lock (TaskCandidateLoopLock)
        {
            if (TaskCandidateParents.Count == 0) return null;
            var frame = TaskCandidateParents[^1];
            if (frame.ActiveIndex < 0 || frame.ActiveIndex >= frame.Entries.Length) return null;
            return frame.Entries[frame.ActiveIndex].Label;
        }
    }

    /// <summary>The candidate the task is currently working on, or null when none is active.</summary>
    internal static TaskCandidateItem? GetActiveTaskCandidate()
    {
        lock (TaskCandidateLoopLock)
        {
            if (_activeTaskCandidateIndex < 0 || _activeTaskCandidateIndex >= TaskCandidates.Count) return null;
            var entry = TaskCandidates[_activeTaskCandidateIndex];
            return new TaskCandidateItem(entry.Label, entry.Hint, entry.Target);
        }
    }

    /// <summary>Zero-based index of the active candidate, or -1 when none is active.</summary>
    internal static int ActiveTaskCandidateIndex
    {
        get { lock (TaskCandidateLoopLock) return _activeTaskCandidateIndex; }
    }

    /// <summary>Whether the task has a candidate list (active, pending or finished).</summary>
    internal static bool HasTaskCandidates
    {
        get { lock (TaskCandidateLoopLock) return TaskCandidates.Count > 0; }
    }

    /// <summary>Snapshot of the candidate entries (diagnostics/tests).</summary>
    internal static TaskCandidateEntry[] SnapshotTaskCandidates()
    {
        lock (TaskCandidateLoopLock) return TaskCandidates.ToArray();
    }

    /// <summary>Total attempts recorded across all candidates so far.</summary>
    internal static int GetTaskCandidateTotalAttempts()
    {
        lock (TaskCandidateLoopLock) return TaskCandidates.Sum(e => e.Attempts);
    }

    /// <summary>Progress counters: completed = candidates no longer pending/active.</summary>
    internal static (int Completed, int Total, int Attempts) GetTaskCandidateProgress()
    {
        lock (TaskCandidateLoopLock)
        {
            var total = TaskCandidates.Count;
            var completed = TaskCandidates.Count(e => e.Status is not (TaskCandidateStatus.Pending or TaskCandidateStatus.Active));
            return (completed, total, TaskCandidates.Sum(e => e.Attempts));
        }
    }

    /// <summary>
    /// True when a candidate list exists, nothing is pending or active, and none succeeded
    /// (every candidate failed/blocked/skipped).
    /// </summary>
    internal static bool IsTaskCandidateLoopExhausted
    {
        get
        {
            lock (TaskCandidateLoopLock)
            {
                if (TaskCandidates.Count == 0) return false;
                return TaskCandidates.All(e => e.Status is not (TaskCandidateStatus.Pending or TaskCandidateStatus.Active or TaskCandidateStatus.Succeeded));
            }
        }
    }

    /// <summary>True when any candidate was marked succeeded.</summary>
    internal static bool IsTaskCandidateLoopComplete
    {
        get { lock (TaskCandidateLoopLock) return TaskCandidates.Any(e => e.Status == TaskCandidateStatus.Succeeded); }
    }

    /// <summary>
    /// Marks the active candidate with a terminal status and note, then advances to the next
    /// pending candidate (returned; becomes active). Returns null when the loop is exhausted
    /// or on success (no further candidate is activated).
    /// </summary>
    internal static TaskCandidateItem? MarkActiveTaskCandidate(TaskCandidateStatus status, string? note = null)
    {
        if (status is TaskCandidateStatus.Pending or TaskCandidateStatus.Active)
            throw new ArgumentOutOfRangeException(nameof(status), "A finished candidate needs a terminal status.");

        lock (TaskCandidateLoopLock)
        {
            if (_activeTaskCandidateIndex < 0 || _activeTaskCandidateIndex >= TaskCandidates.Count) return null;
            var active = TaskCandidates[_activeTaskCandidateIndex];
            TaskCandidates[_activeTaskCandidateIndex] = active with
            {
                Status = status,
                Note = CleanTaskCandidateText(note, MaxTaskCandidateNoteChars),
                Attempts = active.Attempts + 1
            };
            if (status == TaskCandidateStatus.Succeeded)
            {
                _activeTaskCandidateIndex = -1;
                return null;
            }

            var next = AdvanceToNextPendingCandidateLocked();
            while (next is null && TaskCandidateParents.Count > 0)
            {
                var finishedCount = TaskCandidates.Count;
                var frame = TaskCandidateParents[^1];
                TaskCandidateParents.RemoveAt(TaskCandidateParents.Count - 1);
                TaskCandidates.Clear();
                TaskCandidates.AddRange(frame.Entries);
                _activeTaskCandidateIndex = frame.ActiveIndex;

                if (_activeTaskCandidateIndex >= 0 && _activeTaskCandidateIndex < TaskCandidates.Count)
                {
                    var parent = TaskCandidates[_activeTaskCandidateIndex];
                    var cleanedNote = CleanTaskCandidateText(note, MaxTaskCandidateNoteChars);
                    var combined = $"all {finishedCount} options tried";
                    if (cleanedNote.Length > 0) combined += "; " + cleanedNote;
                    TaskCandidates[_activeTaskCandidateIndex] = parent with
                    {
                        Status = TaskCandidateStatus.Failed,
                        Note = CleanTaskCandidateText(combined, MaxTaskCandidateNoteChars),
                        Attempts = parent.Attempts + 1
                    };
                }

                next = AdvanceToNextPendingCandidateLocked();
            }
            return next;
        }
    }

    /// <summary>Marks the active candidate succeeded (loop complete); false if none was active.</summary>
    internal static bool MarkActiveTaskCandidateSucceeded(string? note = null)
    {
        lock (TaskCandidateLoopLock)
        {
            if (_activeTaskCandidateIndex < 0 || _activeTaskCandidateIndex >= TaskCandidates.Count) return false;
            var active = TaskCandidates[_activeTaskCandidateIndex];
            TaskCandidates[_activeTaskCandidateIndex] = active with
            {
                Status = TaskCandidateStatus.Succeeded,
                Note = CleanTaskCandidateText(note, MaxTaskCandidateNoteChars),
                Attempts = active.Attempts + 1
            };
            _activeTaskCandidateIndex = -1;
            return true;
        }
    }

    private static TaskCandidateItem? AdvanceToNextPendingCandidateLocked()
    {
        for (var i = 0; i < TaskCandidates.Count; i++)
        {
            if (TaskCandidates[i].Status != TaskCandidateStatus.Pending) continue;
            var next = TaskCandidates[i] with { Status = TaskCandidateStatus.Active };
            TaskCandidates[i] = next;
            _activeTaskCandidateIndex = i;
            return new TaskCandidateItem(next.Label, next.Hint, next.Target);
        }
        _activeTaskCandidateIndex = -1;
        return null;
    }

    /// <summary>Clears the task's candidate loop (new task / Clear).</summary>
    internal static void ResetTaskCandidateLoop()
    {
        lock (TaskCandidateLoopLock)
        {
            TaskCandidateParents.Clear();
            TaskCandidates.Clear();
            _activeTaskCandidateIndex = -1;
        }
    }

    private static string CleanTaskCandidateText(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxChars) return collapsed;
        return maxChars > 3
            ? collapsed[..(maxChars - 3)].TrimEnd() + "..."
            : collapsed[..maxChars];
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static string TaskCandidateStatusText(TaskCandidateStatus status) => status switch
    {
        TaskCandidateStatus.Pending => "pending",
        TaskCandidateStatus.Active => "active",
        TaskCandidateStatus.Succeeded => "succeeded",
        TaskCandidateStatus.Failed => "failed",
        TaskCandidateStatus.Blocked => "blocked",
        TaskCandidateStatus.Skipped => "skipped",
        _ => "pending"
    };

    /// <summary>
    /// A compact, bounded ledger of the task's candidate loop (e.g.
    /// "Candidate #2/5 (active): siteB | #1 siteA failed: no result | #3 siteC pending"),
    /// prepended to browser/web tool results so it survives context compaction. Returns ""
    /// when the task has no candidate list.
    /// </summary>
    internal static string DescribeTaskCandidateLedger()
    {
        TaskCandidateEntry[] entries;
        int activeIndex;
        (TaskCandidateEntry[] Entries, int ActiveIndex)[] parents;
        lock (TaskCandidateLoopLock)
        {
            if (TaskCandidates.Count == 0) return "";
            entries = TaskCandidates.ToArray();
            activeIndex = _activeTaskCandidateIndex;
            parents = TaskCandidateParents.ToArray();
        }
        if (parents.Length == 0) return FormatTaskCandidateLedger(entries, activeIndex);

        var parentLine = FormatTaskCandidateParentContext(parents[^1]);
        var separator = "\n";
        var remaining = MaxTaskCandidateLedgerChars - parentLine.Length - separator.Length;
        if (remaining <= 0)
        {
            return parentLine.Length <= MaxTaskCandidateLedgerChars
                ? parentLine
                : parentLine[..(MaxTaskCandidateLedgerChars - 3)] + "...";
        }
        return parentLine + separator + FormatTaskCandidateLedger(entries, activeIndex, remaining);
    }

    private const int MaxTaskCandidateParentLineChars = 220;

    private static string FormatTaskCandidateParentContext(
        (TaskCandidateEntry[] Entries, int ActiveIndex) frame)
    {
        var entries = frame.Entries;
        var total = entries.Length;
        var activeIndex = frame.ActiveIndex;
        string header;
        if (activeIndex >= 0 && activeIndex < total)
        {
            header = $"#{activeIndex + 1}/{total} (active): {entries[activeIndex].Label}";
        }
        else if (entries.Any(e => e.Status == TaskCandidateStatus.Succeeded))
        {
            header = $"complete ({total}/{total})";
        }
        else
        {
            header = $"exhausted ({total}/{total})";
        }

        const string prefix = "Parent candidates: ";
        var parts = new List<string>();
        for (var i = 0; i < total; i++)
        {
            if (i == activeIndex) continue;
            var entry = entries[i];
            var part = $"#{i + 1} {entry.Label} {TaskCandidateStatusText(entry.Status)}";
            if (entry.Note.Length > 0) part += ": " + entry.Note;
            if (entry.Attempts > 1) part += $" (x{entry.Attempts})";
            parts.Add(part);
        }

        var suffix = parts.Count == 0 ? "" : " | " + string.Join(" | ", parts);
        var full = prefix + header + suffix;
        if (full.Length <= MaxTaskCandidateParentLineChars) return full;

        var kept = new List<string>();
        var budget = MaxTaskCandidateParentLineChars - prefix.Length - header.Length;
        foreach (var part in parts)
        {
            if (budget - part.Length - 3 < 0) break;
            kept.Add(part);
            budget -= part.Length + 3;
        }
        if (kept.Count < parts.Count) kept.Add("…");
        var bounded = prefix + header + (kept.Count == 0 ? "" : " | " + string.Join(" | ", kept));
        return bounded.Length <= MaxTaskCandidateParentLineChars
            ? bounded
            : bounded[..(MaxTaskCandidateParentLineChars - 3)] + "...";
    }

    /// <summary>Formats the candidate ledger bounded to <see cref="MaxTaskCandidateLedgerChars"/>.</summary>
    internal static string FormatTaskCandidateLedger(IReadOnlyList<TaskCandidateEntry> entries, int activeIndex) =>
        FormatTaskCandidateLedger(entries, activeIndex, MaxTaskCandidateLedgerChars);

    /// <summary>Formats the candidate ledger bounded to <paramref name="maxChars"/> characters.</summary>
    internal static string FormatTaskCandidateLedger(
        IReadOnlyList<TaskCandidateEntry> entries, int activeIndex, int maxChars)
    {
        if (entries.Count == 0 || maxChars <= 0) return "";
        var total = entries.Count;
        string header;
        if (activeIndex >= 0 && activeIndex < total)
        {
            header = $"Candidate #{activeIndex + 1}/{total} (active): {entries[activeIndex].Label}";
        }
        else if (entries.Any(e => e.Status == TaskCandidateStatus.Succeeded))
        {
            header = $"Task candidates complete ({total}/{total})";
        }
        else
        {
            header = $"Task candidates exhausted ({total}/{total})";
        }

        const string prefix = "Task candidates (continue from the active/pending candidate; do not retry finished ones): ";
        var parts = new List<string>();
        for (var i = 0; i < total; i++)
        {
            if (i == activeIndex) continue;
            var entry = entries[i];
            var part = $"#{i + 1} {entry.Label} {TaskCandidateStatusText(entry.Status)}";
            if (entry.Note.Length > 0) part += ": " + entry.Note;
            if (entry.Attempts > 1) part += $" (x{entry.Attempts})";
            parts.Add(part);
        }

        var suffix = parts.Count == 0 ? "" : " | " + string.Join(" | ", parts);
        var full = prefix + header + suffix;
        if (full.Length <= maxChars) return full;

        // Keep the header (active candidate) and the earliest entries; drop the middle.
        var kept = new List<string>();
        var budget = maxChars - prefix.Length - header.Length;
        foreach (var part in parts)
        {
            if (budget - part.Length - 3 < 0) break;
            kept.Add(part);
            budget -= part.Length + 3;
        }
        if (kept.Count < parts.Count) kept.Add("…");
        var bounded = prefix + header + (kept.Count == 0 ? "" : " | " + string.Join(" | ", kept));
        if (bounded.Length <= maxChars) return bounded;
        return maxChars > 3
            ? bounded[..(maxChars - 3)] + "..."
            : bounded[..maxChars];
    }

    // Submitted site searches during this task, keyed by normalized host. The model kept
    // looping on the same site (retyping the same query, inventing search/filter URLs);
    // duplicate queries and excessive searches on one host are refused so it either uses
    // the results it has or moves on to the next bookmarked site. Cleared per task/tab.
    private static readonly Dictionary<string, List<string>> TaskSiteSearches =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object TaskSiteSearchesLock = new();
    private static string? _pendingPageFieldQuery;
    private static string? _pendingPageFieldHost;
    private const int MaxTaskSearchesPerSite = 2;

    // URLs this task has actually observed: user-supplied text, list_bookmarks/list_history
    // or web_search results, and real page/URL attempts. web_fetch may retrieve a URL on a
    // task-visited host only when it matches an observed URL, so invented content slugs are
    // refused too (not just guessed search/filter routes). Reset per task/Clear.
    private static readonly HashSet<string> TaskObservedUrls = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object TaskObservedUrlsLock = new();
    private static readonly Regex ObservedUrlRegex = new(
        @"https?://[^\s<>""'\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Known browser window process names (without ".exe", lower case). Chromium/Firefox
    // derivatives are included so the minimized-window protection and the "existing tab"
    // warning still apply when they are the user's browser.
    private static readonly string[] BrowserProcessNames =
    {
        "firefox", "chrome", "msedge", "brave", "opera",
        "vivaldi", "chromium", "waterfox", "librewolf", "arc", "yandex"
    };

    /// <summary>
    /// Starts a new agent task's browser session: a new request gets its own dedicated tab,
    /// while a continuation of a paused/failed task keeps the tab it was already using.
    /// The old tab is not closed here - it may still be playing something the user asked for.
    /// </summary>
    public static void BeginAgentTask(bool continuing)
    {
        if (continuing) return;
        // Before clearing the current task's ownership, keep a precise reference to the
        // tab it opened: a later closed-tab follow-up closes that exact tab, never all tabs.
        RememberCurrentTaskTabAsLastOpened();
        ForgetTaskTab();
        ForgetLayoutToggles();
        ResetTaskPageHistory();
        ResetTaskCandidateLoop();
        ResetTaskSiteSearches();
    }

    /// <summary>Whether an earlier task's opened tab is remembered for a precise close.</summary>
    internal static bool HasLastOpenedTaskTab
    {
        get
        {
            lock (LastOpenedTabLock) return _lastOpenedTaskTab is not null;
        }
    }

    /// <summary>Snapshot of the earlier task's opened tab (diagnostics/tests).</summary>
    internal static TaskTabReference? LastOpenedTaskTab
    {
        get
        {
            lock (LastOpenedTabLock) return _lastOpenedTaskTab;
        }
    }

    /// <summary>Forgets the remembered earlier-task tab (Clear).</summary>
    public static void ForgetLastOpenedTaskTab()
    {
        lock (LastOpenedTabLock) _lastOpenedTaskTab = null;
    }

    /// <summary>
    /// Tests/diagnostics helper: seeds the remembered earlier-task tab without a live
    /// task tab, so the exact-close selection logic can be exercised.
    /// </summary>
    internal static void RememberLastOpenedTaskTabForTests(TaskTabReference? tab)
    {
        lock (LastOpenedTabLock) _lastOpenedTaskTab = tab;
    }

    private static void RememberCurrentTaskTabAsLastOpened()
    {
        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero) return;
        if (_taskTabRuntimeId is null || _taskTabRuntimeId.Length == 0) return;
        var window = WindowTools.FindWindowByHandle(_taskBrowserHandle);
        if (window is null) return;
        var uri = _taskTabUri;
        var title = (window.Title ?? "").Trim();
        if (title.Length == 0) title = uri?.AbsoluteUri ?? "";
        var reference = new TaskTabReference(
            _taskBrowserHandle,
            _taskBrowserProcess ?? window.ProcessName,
            _taskTabRuntimeId.ToArray(),
            uri,
            title);
        lock (LastOpenedTabLock) _lastOpenedTaskTab = reference;
    }

    /// <summary>Clears the task's page history (Clear button or a brand-new task session).</summary>
    internal static void ResetTaskPageHistory()
    {
        lock (TaskPageAttemptsLock)
        {
            TaskPageAttempts.Clear();
            _nextTaskPageAttemptId = 1;
        }
        ResetTaskObservedUrls();
    }

    /// <summary>Clears this task's observed-URL provenance set (new task / Clear).</summary>
    internal static void ResetTaskObservedUrls()
    {
        lock (TaskObservedUrlsLock) TaskObservedUrls.Clear();
    }

    /// <summary>
    /// Records every absolute http(s) URL appearing in task-visible text (user message,
    /// bookmark/history/search results) as observed provenance for web_fetch.
    /// </summary>
    internal static void NoteTaskObservedText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (Match match in ObservedUrlRegex.Matches(text))
        {
            var raw = match.Value.TrimEnd('.', ',', ';', ':', ')', ']', '}', '"', '\'');
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri)) NoteTaskObservedUrl(uri);
        }
    }

    /// <summary>Records a URL supplied by the user/tools or actually attempted by this task.</summary>
    internal static void NoteTaskObservedUrl(string? url)
    {
        if (Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)) NoteTaskObservedUrl(uri);
    }

    private static void NoteTaskObservedUrl(Uri uri)
    {
        var key = NormalizeObservedUrl(uri);
        if (key.Length == 0) return;
        lock (TaskObservedUrlsLock) TaskObservedUrls.Add(key);
    }

    private static string NormalizeObservedUrl(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https")) return "";
        var host = NormalizeVisitedHost(uri.Host);
        if (host.Length == 0) return "";
        var port = uri.IsDefaultPort ? "" : ":" + uri.Port;
        var path = (uri.AbsolutePath ?? "/").TrimEnd('/');
        if (path.Length == 0) path = "/";
        return uri.Scheme.ToLowerInvariant() + "://" + host + port + path + uri.Query;
    }

    /// <summary>Clears this task's submitted site-search ledger (new task / Clear / tab lost).</summary>
    internal static void ResetTaskSiteSearches()
    {
        lock (TaskSiteSearchesLock)
        {
            TaskSiteSearches.Clear();
            _pendingPageFieldQuery = null;
            _pendingPageFieldHost = null;
        }
    }

    /// <summary>Forgets which browser tab belongs to the task (new task / Clear); never closes it.</summary>
    public static void ForgetTaskTab()
    {
        // Bumping the epoch also invalidates an in-flight open_url/activation whose async
        // verification completes after this call (e.g. Clear pressed mid-request), so it
        // cannot re-adopt the tab that was just forgotten.
        _taskTabEpoch++;
        _taskBrowserHandle = IntPtr.Zero;
        _taskTargetHandle = IntPtr.Zero;
        _taskBrowserProcess = null;
        _taskTabOwned = false;
        _taskTabUri = null;
        _taskTabRuntimeId = null;
        Views.Clear();
        TaskVisitedHosts.Clear();
        TaskTabBaseline.Clear();
        _taskTabBaselineCaptured = false;
        ResetTaskSiteSearches();
    }

    /// <summary>
    /// Records a layout shortcut the task used (bookmarks sidebar/toolbar) so it can be
    /// replayed when the task ends and the pre-task layout is restored. Only browser windows
    /// are recorded, and the list is capped to avoid unbounded growth.
    /// </summary>
    internal static void NoteLayoutToggle(string? keys, IntPtr windowHandle)
    {
        var combo = NormalizeKeyCombo(keys);
        if (combo is not ("ctrl+b" or "ctrl+shift+b")) return;
        if (windowHandle == IntPtr.Zero) return;
        var window = WindowTools.FindWindowByHandle(windowHandle);
        if (window is null || !IsBrowserWindow(window)) return;

        LayoutToggles.Add((windowHandle, combo));
        InvalidateBrowserLayoutCaches();
        if (LayoutToggles.Count > 20)
        {
            LayoutToggles.RemoveRange(0, LayoutToggles.Count - 20);
        }
    }

    /// <summary>Discards recorded layout toggles without replaying them (a new task starts).</summary>
    private static void ForgetLayoutToggles() => LayoutToggles.Clear();

    /// <summary>Invalidates inferred/cached browser page bounds after window/layout changes.</summary>
    internal static void InvalidateBrowserLayoutCaches() => BrowserPageInfo.InvalidatePageContentBoundsCache();

    /// <summary>
    /// Replays the layout shortcuts the task used (bookmarks sidebar/toolbar) in the same
    /// browser windows and then restores the original foreground window. Toggling twice
    /// returns a window to its pre-task state regardless of whether the feature was on or off.
    /// Failures are ignored; this is best-effort cleanup.
    /// </summary>
    public static async Task RestoreTaskLayoutAsync()
    {
        if (LayoutToggles.Count == 0) return;

        var toggles = LayoutToggles.ToArray();
        LayoutToggles.Clear();
        var originalForeground = WindowTools.ForegroundHandle();

        foreach (var (handle, keys) in toggles)
        {
            if (WindowTools.FindWindowByHandle(handle) is null) continue;
            var activation = WindowTools.ActivateWindowByHandle(handle);
            if (activation.StartsWith("Error", StringComparison.Ordinal)) continue;
            await Task.Delay(120);
            KeyPress(keys);
            InvalidateBrowserLayoutCaches();
            await Task.Delay(120);
        }

        // Do not leave the browser focused if some other app was focused before cleanup.
        if (originalForeground != IntPtr.Zero &&
            originalForeground != WindowTools.ForegroundHandle() &&
            WindowTools.FindWindowByHandle(originalForeground) is not null)
        {
            WindowTools.ActivateWindowByHandle(originalForeground);
        }
    }

    /// <summary>
    /// Closes browser tabs the task left behind on sites it visited, keeping the ACTIVE tab
    /// (the final page the user may still be watching) and tabs on unrelated sites (the
    /// user's own). A real browsing task opened one tab per candidate site because an
    /// in-site redirect made the task tab look foreign; those extra tabs stayed behind. This
    /// is best-effort: it only acts when the task tab is live, the window can be focused, and
    /// UIA can identify the tab strip. Returns the number of tabs closed.
    /// </summary>
    public static async Task<int> CloseLeftoverTaskTabsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero) return 0;
        var window = WindowTools.FindWindowByHandle(_taskBrowserHandle);
        if (window is null)
        {
            ForgetTaskTab();
            return 0;
        }
        if (TaskVisitedHosts.Count == 0) return 0;
        // Without the pre-task tab snapshot a tab cannot be proven to be a leftover, so do
        // not close anything (never risk a user tab).
        if (!_taskTabBaselineCaptured) return 0;

        var tabs = await BrowserPageInfo.TryGetTabsAsync(
            window.Handle, TimeSpan.FromSeconds(2), cancellationToken);
        if (tabs is null || tabs.Count < 2) return 0;

        var activeTabs = tabs.Where(t => t.Selected).ToArray();
        if (activeTabs.Length == 0) return 0;
        var active = activeTabs[0];
        var originalForeground = WindowTools.ForegroundHandle();

        var activation = WindowTools.ActivateWindowByHandle(window.Handle);
        if (activation.StartsWith("Error", StringComparison.Ordinal) ||
            activation.Contains("kept focus elsewhere", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        await Task.Delay(180, cancellationToken);
        if (WindowTools.ForegroundHandle() != window.Handle) return 0;

        var closed = 0;
        BrowserPageInfo.BrowserTab? finalTaskTab = null;
        var snapshot = tabs.ToArray();
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tab = snapshot[i];
            if (tab.Selected) continue;

            // Only tabs that appeared AFTER the task tab was adopted can be leftovers; the
            // user's tabs (even on the same site) are in the baseline and stay untouched.
            if (TabIdentity(tab).Length == 0 || IsBaselineTab(tab)) continue;

            if (!await BrowserPageInfo.TrySelectTabAsync(
                    window.Handle, tab, TimeSpan.FromSeconds(2), cancellationToken))
            {
                continue;
            }

            await Task.Delay(220, cancellationToken);
            if (WindowTools.ForegroundHandle() != window.Handle) break;

            // Never press Ctrl+W unless the target tab verifiably became the selected one.
            var afterSelect = await BrowserPageInfo.TryGetTabsAsync(
                window.Handle, TimeSpan.FromSeconds(2), cancellationToken);
            var nowSelected = afterSelect?.FirstOrDefault(t => t.Selected);
            if (nowSelected is null || !SameTab(nowSelected.Value, tab)) continue;

            var address = await BrowserPageInfo.TryGetAddressBarAsync(
                window.Handle, TimeSpan.FromMilliseconds(1200), cancellationToken);

            // The page the task last worked on is the one to keep, even if a popup/ad tab is
            // active; only other tabs on sites the task visited are leftovers.
            if (_taskTabUri is not null && AddressEquals(address, _taskTabUri))
            {
                finalTaskTab = tab;
                continue;
            }

            if (!IsVisitedHost(address)) continue;

            // The address read can take a second: never send Ctrl+W after the browser lost
            // the foreground (it would close a user tab in whatever app is focused now).
            if (WindowTools.ForegroundHandle() != window.Handle) break;

            var key = KeyPress("ctrl+w");
            if (key.StartsWith("Error", StringComparison.Ordinal)) break;
            closed++;
            await Task.Delay(260, cancellationToken);
            if (WindowTools.FindWindowByHandle(window.Handle) is null) return closed;
        }

        // Put the user back on the page the task finished on (the tab that stays open).
        if (WindowTools.ForegroundHandle() == window.Handle)
        {
            await BrowserPageInfo.TrySelectTabAsync(
                window.Handle, finalTaskTab ?? active, TimeSpan.FromSeconds(2), cancellationToken);
        }

        // Do not leave the browser focused when another app was focused before cleanup.
        if (originalForeground != IntPtr.Zero &&
            originalForeground != WindowTools.ForegroundHandle() &&
            WindowTools.FindWindowByHandle(originalForeground) is not null)
        {
            WindowTools.ActivateWindowByHandle(originalForeground);
        }

        return closed;
    }

    /// <summary>True when the key notation is Ctrl+W (close the task's own tab).</summary>
    internal static bool IsTabCloseShortcut(string? keys) => NormalizeKeyCombo(keys) == "ctrl+w";

    /// <summary>
    /// Exact tab lookup by UIA runtime id. Deliberately has no name/index fallback:
    /// closing a remembered tab must match the exact tab the assistant opened, never a
    /// user tab that happens to have a similar title or position.
    /// </summary>
    internal static int FindTabByRuntimeId(
        IReadOnlyList<BrowserPageInfo.BrowserTab> tabs, int[] runtimeId)
    {
        if (runtimeId is null || runtimeId.Length == 0) return -1;
        for (var i = 0; i < tabs.Count; i++)
        {
            var candidate = tabs[i].RuntimeId;
            if (candidate is { Length: > 0 } && candidate.SequenceEqual(runtimeId)) return i;
        }
        return -1;
    }

    private static bool SameRuntimeId(BrowserPageInfo.BrowserTab tab, int[] runtimeId) =>
        runtimeId.Length > 0 && tab.RuntimeId.Length > 0 && tab.RuntimeId.SequenceEqual(runtimeId);

    /// <summary>
    /// Closes ONLY the exact tab the assistant opened in an earlier task (remembered by
    /// window handle + UIA runtime id). Used by key_press ctrl+w when a follow-up request
    /// has no current task tab. The tab is found by exact identity, selected, verified as
    /// selected, then closed with Ctrl+W and verified gone; the previous selected tab is
    /// restored and no other tab/window is touched. Refuses rather than guessing when the
    /// tab strip or identity cannot be verified.
    /// </summary>
    public static async Task<(ToolResult Result, string? Region)> CloseLastOpenedTaskTabAsync(
        CancellationToken cancellationToken = default)
    {
        TaskTabReference? reference;
        lock (LastOpenedTabLock) reference = _lastOpenedTaskTab;
        if (reference is null)
        {
            return (new ToolResult(
                "Refused: there is no remembered tab from an earlier task to close.",
                Dispatched: false), null);
        }

        void ClearIfMatching()
        {
            lock (LastOpenedTabLock)
            {
                if (_lastOpenedTaskTab is { } current &&
                    current.WindowHandle == reference.WindowHandle &&
                    current.RuntimeId.Length == reference.RuntimeId.Length &&
                    current.RuntimeId.SequenceEqual(reference.RuntimeId))
                {
                    _lastOpenedTaskTab = null;
                }
            }
        }

        var window = WindowTools.FindWindowByHandle(reference.WindowHandle);
        if (window is null)
        {
            ClearIfMatching();
            return (new ToolResult(
                "The tab this assistant opened earlier is already closed (its browser window no longer exists). " +
                "No other tab or window was closed.", Dispatched: false), null);
        }
        if (!ProcessNameMatches(window.ProcessName, reference.ProcessName) || !IsBrowserWindow(window))
        {
            return (new ToolResult(
                "Refused: the window that held the tab this assistant opened earlier is no longer a matching browser window. " +
                "No tab was closed; use list_windows to inspect the browser if needed.", Dispatched: false), null);
        }

        var tabs = await BrowserPageInfo.TryGetTabsAsync(
            window.Handle, TimeSpan.FromSeconds(2), cancellationToken);
        if (tabs is null)
        {
            return (new ToolResult(
                "Error: could not read the browser tab strip to identify the tab this assistant opened earlier. " +
                "No tab was closed and no other tab was touched.", Dispatched: false), null);
        }
        if (tabs.Count == 0)
        {
            return (new ToolResult(
                "Error: the browser did not expose its tab strip, so the tab this assistant opened earlier could not be pinpointed. " +
                "No tab was closed.", Dispatched: false), null);
        }

        var targetIndex = FindTabByRuntimeId(tabs, reference.RuntimeId);
        if (targetIndex < 0)
        {
            ClearIfMatching();
            var label = reference.Title.Length > 0 ? reference.Title : reference.Uri?.AbsoluteUri ?? "untitled";
            return (new ToolResult(
                $"The tab this assistant opened earlier (\"{label}\") is already closed; it is not among the window's open tabs. " +
                "No other tab was closed.", Dispatched: false), null);
        }

        var target = tabs[targetIndex];
        var originalSelected = tabs.FirstOrDefault(t => t.Selected);
        var hasOriginalSelected = tabs.Any(t => t.Selected);
        var originalForeground = WindowTools.ForegroundHandle();
        var titleBefore = WindowTools.TitleByHandle(window.Handle);
        var region = window.Region;
        var activation = WindowTools.ActivateWindowByHandle(window.Handle);
        if (activation.StartsWith("Error", StringComparison.Ordinal) ||
            activation.Contains("kept focus elsewhere", StringComparison.OrdinalIgnoreCase))
        {
            return (new ToolResult(
                "Error: could not bring the browser window containing the remembered tab to the foreground, so no key was sent. " +
                "No tab was closed.", Dispatched: false), region);
        }

        await Task.Delay(180, cancellationToken);
        if (WindowTools.ForegroundHandle() != window.Handle)
        {
            return (new ToolResult(
                "Error: the browser window containing the remembered tab lost the foreground before the close could be sent. " +
                "No tab was closed.", Dispatched: false), region);
        }

        if (!target.Selected)
        {
            var selected = await BrowserPageInfo.TrySelectTabAsync(
                window.Handle, target, TimeSpan.FromSeconds(2), cancellationToken);
            if (!selected)
            {
                return (new ToolResult(
                    "Error: could not select the exact tab this assistant opened earlier (by tab identity), so no key was sent. " +
                    "No tab was closed.", Dispatched: false), region);
            }
            await Task.Delay(200, cancellationToken);
        }

        // Verify the selected tab is EXACTLY the remembered tab before sending Ctrl+W.
        var verifiedTabs = await BrowserPageInfo.TryGetTabsAsync(
            window.Handle, TimeSpan.FromSeconds(2), cancellationToken);
        var selectedNow = verifiedTabs?.FirstOrDefault(t => t.Selected);
        if (selectedNow is null || !SameRuntimeId(selectedNow.Value, reference.RuntimeId))
        {
            if (hasOriginalSelected && !SameRuntimeId(originalSelected, reference.RuntimeId))
            {
                await BrowserPageInfo.TrySelectTabAsync(
                    window.Handle, originalSelected, TimeSpan.FromSeconds(2), cancellationToken);
            }
            return (new ToolResult(
                "Error: the selected tab could not be verified as exactly the tab this assistant opened earlier, so no key was sent. " +
                "No tab was closed.", Dispatched: false), region);
        }

        if (WindowTools.ForegroundHandle() != window.Handle)
        {
            return (new ToolResult(
                "Error: the browser window lost the foreground immediately before the close key. No tab was closed.",
                Dispatched: false), region);
        }

        var keyResult = KeyPress("ctrl+w");
        if (keyResult.StartsWith("Error", StringComparison.Ordinal))
        {
            return (new ToolResult(
                $"Error: sending Ctrl+W to the verified remembered tab failed ({keyResult}). No other tab was touched.",
                Dispatched: false), region);
        }

        // Verify the exact tab disappeared (or its window closed) instead of trusting the key.
        var closed = false;
        var windowGone = false;
        for (var attempt = 0; attempt < 8 && !closed && !windowGone; attempt++)
        {
            await Task.Delay(200, cancellationToken);
            if (WindowTools.FindWindowByHandle(window.Handle) is null)
            {
                windowGone = true;
                break;
            }
            var afterTabs = await BrowserPageInfo.TryGetTabsAsync(
                window.Handle, TimeSpan.FromSeconds(2), cancellationToken);
            if (afterTabs is not null && FindTabByRuntimeId(afterTabs, reference.RuntimeId) < 0)
            {
                closed = true;
                if (hasOriginalSelected && !SameRuntimeId(originalSelected, reference.RuntimeId))
                {
                    await BrowserPageInfo.TrySelectTabAsync(
                        window.Handle, originalSelected, TimeSpan.FromSeconds(2), cancellationToken);
                }
            }
        }

        if (!closed && !windowGone)
        {
            return (new ToolResult(
                "Error: Ctrl+W was sent to the exact remembered tab, but the tab is still listed in the browser window. " +
                "No other tab was touched; verify with a screenshot before retrying.",
                Dispatched: true, InputApplied: true), region);
        }

        ClearIfMatching();
        var labelTitle = reference.Title.Length > 0 ? reference.Title : target.Name;
        var labelUrl = reference.Uri is not null ? $" - {reference.Uri}" : "";
        var windowTitle = string.IsNullOrWhiteSpace(titleBefore) ? window.ProcessName : titleBefore;
        var successText = windowGone
            ? $"Closed the exact tab this assistant opened earlier (\"{labelTitle}\"{labelUrl}) in the {window.ProcessName} window \"{windowTitle}\"; that was the last tab in the window, so the window closed too. No other tabs or windows were touched."
            : $"Closed the exact tab this assistant opened earlier (\"{labelTitle}\"{labelUrl}) in the {window.ProcessName} window \"{windowTitle}\". The other tabs and windows were left open and untouched.";

        ToolResult result;
        try
        {
            result = await SettleAndScreenshotAsync(
                successText, region, baseline: null, cancellationToken,
                titleBefore: titleBefore, navigationPossible: false, reportNoChange: false,
                semantics: new ToolResult("", Dispatched: true, InputApplied: true));
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            result = new ToolResult(successText, Dispatched: true, InputApplied: true);
        }

        // Restore the app/window that had focus before the close (e.g. the chat window).
        if (originalForeground != IntPtr.Zero &&
            originalForeground != WindowTools.ForegroundHandle() &&
            WindowTools.FindWindowByHandle(originalForeground) is not null)
        {
            WindowTools.ActivateWindowByHandle(originalForeground);
        }

        return (result, region);
    }

    /// <summary>
    /// Refusal for run_command scripts that try to close browser windows/tabs with
    /// PowerShell/P-Invoke (Stop-Process, taskkill, CloseMainWindow, WM_CLOSE, SendKeys,
    /// UI Automation). Closing the assistant's own tab must go through key_press ctrl+w,
    /// which pinpoints that exact tab; killing a browser process or closing a window can
    /// close every user tab. Non-closing commands that merely mention a browser are allowed.
    /// </summary>
    internal static string? BrowserCloseCommandConflict(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var lower = command.ToLowerInvariant().Replace("`", "");
        var mentionsBrowser = BrowserProcessNames.Any(name => lower.Contains(name));
        if (!mentionsBrowser) return null;

        var destructive =
            lower.Contains("stop-process") ||
            lower.Contains("taskkill") ||
            lower.Contains("closemainwindow") ||
            lower.Contains("destroywindow") ||
            lower.Contains("wm_close") ||
            lower.Contains("postmessage") ||
            lower.Contains("sendmessage") ||
            lower.Contains("sendkeys") ||
            lower.Contains("sendwait") ||
            lower.Contains("keybd_event") ||
            lower.Contains("sendinput") ||
            lower.Contains("ctrl+w") ||
            lower.Contains("^w") ||
            (lower.Contains("automationelement") && (lower.Contains("tabitem") || lower.Contains("invoke"))) ||
            (lower.Contains("enumwindows") && lower.Contains("close"));
        if (!destructive) return null;

        return "Refused: do not close browser windows or tabs with run_command (Stop-Process, taskkill, " +
               "CloseMainWindow, WM_CLOSE, SendKeys or UI Automation). To close the tab the assistant opened, " +
               "call key_press 'ctrl+w' when this request has no task tab: that selects and closes only the exact " +
               "remembered tab by identity, leaving every other tab and window open.";
    }

    private static bool SameTab(BrowserPageInfo.BrowserTab left, BrowserPageInfo.BrowserTab right)
    {
        if (left.RuntimeId.Length > 0 && right.RuntimeId.Length > 0)
        {
            return left.RuntimeId.SequenceEqual(right.RuntimeId);
        }
        return left.Index == right.Index &&
               string.Equals(left.Name, right.Name, StringComparison.Ordinal);
    }

    /// <summary>Whether the task tab is in a different browser window than <paramref name="handle"/>.</summary>
    internal static bool TaskTabIsElsewhere(IntPtr handle)
    {
        return _taskTabOwned && _taskBrowserHandle != IntPtr.Zero && _taskBrowserHandle != handle &&
               WindowTools.FindWindowByHandle(_taskBrowserHandle) is not null;
    }

    /// <summary>Whether <paramref name="handle"/> is the window/tab the current task owns.</summary>
    internal static bool IsTaskTabWindow(IntPtr handle) =>
        _taskTabOwned && _taskBrowserHandle != IntPtr.Zero && _taskBrowserHandle == handle;

    /// <summary>Whether the task currently has a live browser tab.</summary>
    internal static bool HasLiveTaskTab() =>
        _taskTabOwned && _taskBrowserHandle != IntPtr.Zero &&
        WindowTools.FindWindowByHandle(_taskBrowserHandle) is not null;

    /// <summary>Remembers the live window the current task is targeting (e.g. a launched app window).</summary>
    internal static void NoteTaskTargetWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        if (WindowTools.FindWindowByHandle(handle) is null) return;
        _taskTargetHandle = handle;
    }

    /// <summary>
    /// The window the task is working in: its own browser tab window when live, else the
    /// remembered task target window when still live, else the current foreground window.
    /// </summary>
    internal static IntPtr ResolveTaskWindowHandle()
    {
        if (HasLiveTaskTab() && _taskBrowserHandle != IntPtr.Zero) return _taskBrowserHandle;
        if (_taskTargetHandle != IntPtr.Zero && WindowTools.FindWindowByHandle(_taskTargetHandle) is not null)
            return _taskTargetHandle;
        return WindowTools.ForegroundHandle();
    }

    /// <summary>
    /// The browser window/tab an action is observed through: the task's own browser
    /// window when it exists (never an unrelated foreground window), else the explicit
    /// fallback, else the current foreground window.
    /// </summary>
    internal static IntPtr ResolveActionTargetHandle(IntPtr fallback = default)
    {
        if (HasLiveTaskTab() && _taskBrowserHandle != IntPtr.Zero) return _taskBrowserHandle;
        if (fallback != IntPtr.Zero) return fallback;
        return WindowTools.ForegroundHandle();
    }

    private static string? CurrentTaskTabIdentityForViews() =>
        _taskTabRuntimeId is { Length: > 0 } id ? string.Join(".", id) : null;

    /// <summary>Associates a newly captured screenshot/action view with region, crop, window, epoch and selected tab.</summary>
    internal static BrowserViewRecord RegisterScreenshotView(
        string? region, ScreenshotCrop? crop, System.Drawing.Rectangle bounds, string? parentViewId = null,
        bool windowScoped = false, IntPtr windowHandle = default,
        System.Drawing.Rectangle? windowAnchorBounds = null)
    {
        var taskHwnd = _taskTabOwned && _taskBrowserHandle != IntPtr.Zero ? _taskBrowserHandle : IntPtr.Zero;
        var hwnd = windowHandle != IntPtr.Zero ? windowHandle : taskHwnd;
        var tabIdentity = hwnd != IntPtr.Zero && hwnd == _taskBrowserHandle && _taskTabOwned
            ? CurrentTaskTabIdentityForViews()
            : null;
        return Views.Register(region, crop, bounds, hwnd, _taskTabEpoch,
            tabIdentity, parentViewId, windowScoped, windowAnchorBounds);
    }

    /// <summary>
    /// Registers every block view from one screenshot_blocks scan as a single current group:
    /// all block view_ids resolve until the next screenshot/scan/action result replaces the
    /// group or the task epoch/window/tab changes. Returns views in the same order as entries.
    /// </summary>
    internal static IReadOnlyList<BrowserViewRecord> RegisterScreenshotViewGroup(
        IReadOnlyList<BrowserViewGroupEntry> entries)
    {
        var hwnd = _taskTabOwned && _taskBrowserHandle != IntPtr.Zero ? _taskBrowserHandle : IntPtr.Zero;
        var normalized = new List<BrowserViewGroupEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var region = string.IsNullOrWhiteSpace(entry.Region) ? null : entry.Region.Trim();
            var monitor = entry.MonitorBounds ?? GetScreenBounds(region);
            var crop = entry.Crop;
            var bounds = entry.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                bounds = crop?.ToBounds(monitor) ?? monitor;
            }
            if (crop is null && monitor.Width > 0 && monitor.Height > 0)
            {
                crop = ScreenshotCrop.FromBounds(monitor, bounds);
            }
            normalized.Add(new BrowserViewGroupEntry(region, crop, bounds, monitor));
        }
        return Views.RegisterGroup(normalized, hwnd, _taskTabEpoch,
            hwnd != IntPtr.Zero ? CurrentTaskTabIdentityForViews() : null);
    }

    /// <summary>
    /// Required prompt wording for each block manifest entry of a screenshot_blocks scan:
    /// pass this block's view_id, normalized 0-1000 across that block image.
    /// </summary>
    internal static string ScreenshotBlockViewHint(string? viewId)
    {
        var id = string.IsNullOrWhiteSpace(viewId) ? "v?" : viewId.Trim();
        return $"view_id=\"{id}\": pass this block's view_id with click_at/scroll_at/mouse_move aimed from that block; " +
               "coordinates are normalized 0-1000 across that block image.";
    }

    /// <summary>
    /// Whether a stored view still matches current screen geometry. Block-group views
    /// revalidate the monitor bounds captured with them (a block is a tile of that
    /// monitor, not a crop round-trip); single/crop views keep the exact stored-bounds
    /// vs current-bounds comparison.
    /// </summary>
    internal static bool ViewGeometryStillMatches(
        BrowserViewRecord view, System.Drawing.Rectangle currentMonitorBounds,
        System.Drawing.Rectangle currentViewBounds)
    {
        if (view.MonitorBounds is { } monitorBounds)
        {
            return BrowserViewGeometry.BoundsMatch(monitorBounds, currentMonitorBounds);
        }
        return BrowserViewGeometry.BoundsMatch(view.Bounds, currentViewBounds);
    }

    internal static bool WindowGeometryMatches(
        BrowserViewRecord view, System.Drawing.Rectangle? currentWindowRect,
        bool minimized, System.Drawing.Rectangle virtualScreen)
    {
        var anchor = view.WindowAnchorBounds ?? view.Bounds;
        return !minimized && currentWindowRect is { } rect &&
            WindowTools.ClipToVirtualScreen(rect, virtualScreen) == anchor;
    }

    private static bool ViewGeometryStillMatches(BrowserViewRecord view)
    {
        if (view.WindowScoped)
        {
            return WindowGeometryMatches(view, WindowTools.TryGetWindowRect(view.WindowHandle),
                WindowTools.IsWindowMinimized(view.WindowHandle),
                System.Windows.Forms.SystemInformation.VirtualScreen);
        }
        var monitorBounds = GetScreenBounds(view.Region);
        var currentViewBounds = view.Crop?.ToBounds(monitorBounds) ?? monitorBounds;
        return ViewGeometryStillMatches(view, monitorBounds, currentViewBounds);
    }

    /// <summary>
    /// Resolves a parent view_id for a chained zoom, rejecting stale/unknown/epoch/tab
    /// mismatches and geometry changes since the parent was captured.
    /// </summary>
    internal static bool TryResolveZoomParent(string? parentViewId, string? explicitRegion, out BrowserViewRecord parent, out string error)
    {
        var currentHandle = _taskTabOwned ? _taskBrowserHandle : IntPtr.Zero;
        if (!Views.TryResolveForZoom(parentViewId, explicitRegion, _taskTabEpoch, currentHandle,
                CurrentTaskTabIdentityForViews(), out parent, out error))
        {
            return false;
        }
        if (!ViewGeometryStillMatches(parent))
        {
            error = BrowserViewGeometry.GeometryChangedError(parent.ViewId);
            return false;
        }
        return true;
    }

    /// <summary>Resolves a click/scroll normalized point through the current view identity (rejecting stale/ambiguous views).</summary>
    internal static bool TryResolveViewPoint(
        string? viewId, string? explicitRegion, ScreenshotCrop? explicitCrop,
        double x, double y, out int px, out int py, out BrowserViewRecord view,
        out System.Drawing.Rectangle effectiveBounds, out string error)
    {
        effectiveBounds = System.Drawing.Rectangle.Empty;
        var currentHandle = _taskTabOwned ? _taskBrowserHandle : IntPtr.Zero;
        if (!Views.TryMapPoint(viewId, explicitRegion, explicitCrop, _taskTabEpoch, currentHandle,
                CurrentTaskTabIdentityForViews(), x, y, out px, out py, out view, out error))
        {
            return false;
        }
        effectiveBounds = view.Bounds;
        if (view.WindowScoped && view.WindowHandle != IntPtr.Zero)
        {
            // Window-scoped views follow the window: re-map the relative position onto
            // the window's current on-screen rectangle instead of refusing on movement.
            var rect = WindowTools.TryGetWindowRect(view.WindowHandle);
            if (rect is null)
            {
                error = $"Error: the window for view_id \"{view.ViewId}\" was closed since the screenshot; take a fresh screenshot of the window you want.";
                return false;
            }
            if (WindowTools.IsWindowMinimized(view.WindowHandle))
            {
                var target = WindowTools.DescribeTarget(view.WindowHandle);
                var what = target is null ? "the window is minimized" : WindowTools.DescribeTargetForModel(target);
                error = $"Error: the window for view_id \"{view.ViewId}\" is minimized and cannot be clicked until restored: {what}. Call activate_window, then take a fresh window screenshot.";
                return false;
            }
            var currentVisible = WindowTools.ClipToVirtualScreen(rect.Value);
            if (currentVisible.Width <= 0 || currentVisible.Height <= 0)
            {
                error = $"Error: the window for view_id \"{view.ViewId}\" is off-screen or hidden; restore or move it into a monitor and take a fresh window screenshot.";
                return false;
            }
            var anchor = view.WindowAnchorBounds ?? view.Bounds;
            effectiveBounds = BrowserViewGeometry.MapWindowViewBounds(anchor, view.Bounds, currentVisible);
            (px, py) = MapNormalizedToScreen(x, y, effectiveBounds);
            return true;
        }
        // Revalidate the stored screenshot-time bounds against the current geometry
        // (monitor/window layout changes): conflict checks and dispatch must use the same
        // pixels; mismatched geometry is refused with a fresh-screenshot recovery.
        if (!ViewGeometryStillMatches(view))
        {
            error = BrowserViewGeometry.GeometryChangedError(view.ViewId);
            return false;
        }
        return true;
    }

    /// <summary>Target HWND/tab/epoch identity for structured diagnostics (no field contents).</summary>
    internal static string DescribeTaskTargetForDiagnostics()
    {
        var hwnd = _taskBrowserHandle != IntPtr.Zero ? $"0x{_taskBrowserHandle.ToInt64():X}" : "none";
        var tab = _taskTabRuntimeId is { Length: > 0 } id ? string.Join(".", id) : "none";
        return $"target_hwnd={hwnd} task_tab={tab} task_epoch={_taskTabEpoch} task_owned={_taskTabOwned}";
    }

    /// <summary>
    /// Why a click/type/key/scroll must NOT run against the current foreground window, or null
    /// when it is safe. Input is sent to whatever window is foreground, so without this guard
    /// a user who brings their own browser forward mid-task would receive the agent's click or
    /// keystrokes. Browser input is allowed only in the task's own tab; Ctrl+T (creating that
    /// tab) is exempted by the caller.
    /// </summary>
    internal static string? InputTargetConflict(IntPtr foregroundHandle)
    {
        if (foregroundHandle == IntPtr.Zero) return null;
        var foreground = WindowTools.FindWindowByHandle(foregroundHandle);
        if (foreground is null) return null;

        var isBrowser = IsBrowserProcess(foreground.ProcessName) ||
                        (_taskBrowserProcess is not null &&
                         ProcessNameMatches(foreground.ProcessName, _taskBrowserProcess));
        if (!isBrowser) return null;

        const string noTab =
            "Refused: this is a browser window but the task has no browser tab of its own yet. " +
            "Create one first with open_url (it opens a dedicated tab) or key_press 'ctrl+t', then click/type only in that tab. " +
            "The page already open in the user's browser must not be used.";

        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero) return noTab;

        var task = WindowTools.FindWindowByHandle(_taskBrowserHandle);
        if (task is null)
        {
            ForgetTaskTab();
            return noTab;
        }

        if (foregroundHandle == _taskBrowserHandle) return null;
        return $"Refused: the foreground browser window \"{foreground.Title}\" is not the task's tab. " +
               $"The task tab is in \"{task.Title}\". Activate that window (activate_window) before clicking or typing; " +
               "the user's browser window must stay untouched.";
    }

    /// <summary>
    /// Same guard for a click/scroll at screen coordinates: checks the window actually under
    /// the point (so clicking an app while a browser is foreground is not refused). An
    /// untitled/desktop window under the point means no browser is there and is allowed.
    /// </summary>
    internal static string? InputTargetConflictAtPoint(int x, int y)
    {
        var window = WindowTools.FindWindowAtPoint(x, y);
        return window is null ? null : InputTargetConflict(window.Handle);
    }

    /// <summary>
    /// Full guard for keyboard input, evaluated IMMEDIATELY before the keys are sent (after
    /// confirmation): the synchronous window check plus a read of the active tab so a tab the
    /// user switched to inside the task window is not typed into.
    /// </summary>
    internal static async Task<string?> InputTargetConflictAsync(
        IntPtr foregroundHandle, CancellationToken cancellationToken = default)
    {
        var sync = InputTargetConflict(foregroundHandle);
        if (sync is not null) return sync;
        if (foregroundHandle == IntPtr.Zero) return null;
        var window = WindowTools.FindWindowByHandle(foregroundHandle);
        return window is null ? null : await TaskTabPageConflictAsync(window.Handle, cancellationToken);
    }

    /// <summary>Full guard for a click/scroll at screen coordinates, evaluated before sending.</summary>
    internal static async Task<string?> InputTargetConflictAtPointAsync(
        int x, int y, CancellationToken cancellationToken = default)
    {
        var window = WindowTools.FindWindowAtPoint(x, y);
        if (window is null) return null;
        var sync = InputTargetConflict(window.Handle);
        if (sync is not null) return sync;
        return await TaskTabPageConflictAsync(window.Handle, cancellationToken);
    }

    /// <summary>
    /// The window that must own the foreground for a type/key action: the task's own browser
    /// window when a browser task tab is live (so input can never fall into the chat/owner
    /// window after the confirmation dialog closes), otherwise the foreground window captured
    /// before the confirmation dialog opened.
    /// </summary>
    internal static IntPtr ResolveIntendedInputHandle(IntPtr foregroundHandle)
    {
        if (HasLiveTaskTab() && _taskBrowserHandle != IntPtr.Zero) return _taskBrowserHandle;
        if (foregroundHandle != IntPtr.Zero) return foregroundHandle;
        return WindowTools.ForegroundHandle();
    }

    /// <summary>
    /// Called after an action is approved (confirmation dialog closed): reactivates the
    /// intended target window that was captured BEFORE the dialog, verifies it owns the
    /// foreground, and re-runs the browser target/tab conflict guard. Returns a refusal
    /// message (no input may be sent) or null when safe. Focus-field validation is repeated
    /// again immediately before typing by the typing flow.
    /// </summary>
    public static async Task<string?> RestoreAndRevalidateInputTargetAsync(
        IntPtr intendedHandle, CancellationToken cancellationToken = default, bool skipBrowserConflict = false)
    {
        var restoreError = await BrowserTargetRevalidation.RestoreIntendedTargetAsync(
            RealBrowserUiBackend.Instance, intendedHandle, cancellationToken);
        if (restoreError is not null) return restoreError;

        if (intendedHandle != IntPtr.Zero && WindowTools.ForegroundHandle() != intendedHandle)
        {
            WindowTools.ActivateWindowByHandle(intendedHandle);
            await Task.Delay(150, cancellationToken);
            if (WindowTools.ForegroundHandle() != intendedHandle)
            {
                return "Refused: the intended input window \"" + WindowTools.TitleByHandle(intendedHandle) +
                       "\" is not the foreground window after confirmation (foreground is \"" +
                       WindowTools.ForegroundTitle() + "\"). No text or keys were sent. Activate the intended window and retry.";
            }
        }

        var current = WindowTools.ForegroundHandle();
        return skipBrowserConflict ? null : await InputTargetConflictAsync(current, cancellationToken);
    }

    internal static bool TryParseTypingTarget(
        string? target, out BrowserTypingTarget parsed, out string error) =>
        BrowserTypingTargets.TryParse(target, out parsed, out error);

    /// <summary>Target window for a coordinate click/scroll: the window at the point, else the intended input window.</summary>
    internal static IntPtr ResolvePointInputHandle(int x, int y)
    {
        var pointWindow = WindowTools.FindWindowAtPoint(x, y);
        if (pointWindow is not null) return pointWindow.Handle;
        return ResolveIntendedInputHandle(WindowTools.ForegroundHandle());
    }

    internal static IntPtr ResolvePointInputHandle(BrowserViewRecord? view, int x, int y)
    {
        if (view is { } v && v.WindowHandle != IntPtr.Zero &&
            WindowTools.FindWindowByHandle(v.WindowHandle) is not null)
        {
            return v.WindowHandle;
        }
        return ResolvePointInputHandle(x, y);
    }

    /// <summary>Target window for video_fullscreen: the named window, or the intended active/task window.</summary>
    internal static IntPtr ResolveVideoFullscreenTargetHandle(string? window)
    {
        if (!string.IsNullOrWhiteSpace(window))
        {
            return WindowTools.FindWindow(window)?.Handle ?? IntPtr.Zero;
        }
        return ResolveIntendedInputHandle(WindowTools.ForegroundHandle());
    }

    /// <summary>
    /// During a browser task, refuses a click that would land on this app's own window. A real
    /// task's page sat behind the chat window at the aimed point; the click brought the chat
    /// window forward instead of the page, so the model lost its place. The agent must activate
    /// and screenshot the task browser rather than click through another window.
    /// </summary>
    internal static string? OwnWindowConflictAtPoint(int x, int y)
    {
        if (!HasLiveTaskTab()) return null;
        var window = WindowTools.FindWindowAtPoint(x, y);
        if (window is null) return null;
        if (window.Pid != (uint)Environment.ProcessId) return null;

        return "Refused: that point is this Local AI Server chat window, not the task's page " +
               "(the browser is behind it there). The click would only bring the chat window forward and lose the place. " +
               "Activate the task browser window (activate_window), take a fresh screenshot of its monitor, then click inside the page.";
    }

    /// <summary>
    /// Refuses a click that would land on a browser's own chrome (tab strip, bookmarks bar or
    /// address bar) instead of the page. UIA point/ancestor classification permits page
    /// document/content and rejects tab/address/bookmark controls; unknown targets inside the
    /// top chrome band are treated conservatively as chrome (refused). Page content bounds
    /// are used as a fallback and are cached against the window rectangle.
    /// </summary>
    internal static async Task<string?> BrowserChromeConflictAtPointAsync(
        int x, int y, CancellationToken cancellationToken = default)
    {
        var window = WindowTools.FindWindowAtPoint(x, y);
        if (window is null || !IsBrowserWindow(window)) return null;

        var rect = WindowTools.TryGetWindowRect(window.Handle) ?? new System.Drawing.Rectangle(
            0, 0, Math.Max(1, System.Windows.Forms.SystemInformation.VirtualScreen.Width),
            Math.Max(1, System.Windows.Forms.SystemInformation.VirtualScreen.Height));

        // Classify the UIA element/ancestors at the point: Document/page content is
        // permitted, tab/address/bookmark controls are rejected, and an unknown target in
        // the top chrome band is treated conservatively as chrome.
        var pointClass = await BrowserPageInfo.TryClassifyPointAsync(
            window.Handle, x, y, TimeSpan.FromMilliseconds(1200), cancellationToken);
        if (pointClass.Class == BrowserPointClass.Page) return null;
        if (pointClass.Class == BrowserPointClass.Chrome)
        {
            return BrowserChromePolicy.Evaluate(pointClass, null, rect, x, y);
        }

        // Unknown: fall back to the page content bounds (cached against the window rect)
        // and the conservative top-band rule.
        var bounds = await BrowserPageInfo.TryGetPageContentBoundsAsync(
            window.Handle, TimeSpan.FromMilliseconds(1500), cancellationToken);
        return BrowserChromePolicy.Evaluate(pointClass, bounds, rect, x, y);
    }

    /// <summary>
    /// Reads the task window's active tab and refuses input when it is no longer the task's
    /// page (the user switched tabs in that same window, or the task tab was closed). When
    /// the selected tab's UIA runtime id was captured at adoption it is validated first;
    /// otherwise/moreover the address must be readable and match the task page using the
    /// normalized FULL-URI comparison — a same-host different page does not pass.
    /// </summary>
    private static async Task<string?> TaskTabPageConflictAsync(
        IntPtr windowHandle, CancellationToken cancellationToken)
    {
        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero || windowHandle != _taskBrowserHandle)
        {
            return null;
        }

        // Validate the selected tab's UIA runtime id FIRST: switching to a different tab
        // in the task window is refused even when that tab shows the same host/page. Only
        // same-host redirects inside the verified selected tab may update the URI.
        IReadOnlyList<BrowserPageInfo.BrowserTab>? tabs = null;
        if (_taskTabRuntimeId is { Length: > 0 })
        {
            tabs = await BrowserPageInfo.TryGetTabsAsync(
                windowHandle, TimeSpan.FromSeconds(2), cancellationToken);
            var identityError = BrowserTabGuard.SelectedTabError(tabs, _taskTabRuntimeId);
            if (identityError is not null) return identityError;
            return null;
        }

        var address = await BrowserPageInfo.TryGetAddressBarAsync(
            windowHandle, TimeSpan.FromMilliseconds(1500), cancellationToken);
        var title = WindowTools.TitleByHandle(windowHandle);
        var guard = BrowserTabGuard.Validate(
            tabs, _taskTabRuntimeId, address, title, _taskTabUri,
            allowBlockedPage: true, LooksLikeBlockedPage, IsTaskPageAddress);
        return guard.Ok ? null : guard.Error;
    }

    private static async Task<string?> SelectedTabIdentityConflictAsync(
        IntPtr windowHandle, CancellationToken cancellationToken)
    {
        if (_taskTabRuntimeId is not { Length: > 0 }) return null;
        var tabs = await BrowserPageInfo.TryGetTabsAsync(
            windowHandle, TimeSpan.FromSeconds(2), cancellationToken);
        return BrowserTabGuard.SelectedTabError(tabs, _taskTabRuntimeId);
    }

    /// <summary>
    /// Whether <paramref name="windowHandle"/> still shows the task's selected tab (UIA
    /// runtime id captured at adoption). True when there is no recorded identity or the
    /// handle is not the task window; false when the selected tab changed or UIA cannot confirm.
    /// </summary>
    internal static async Task<bool> SelectedTaskTabStillMatchesAsync(
        IntPtr windowHandle, CancellationToken cancellationToken)
    {
        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero ||
            windowHandle != _taskBrowserHandle || _taskTabRuntimeId is not { Length: > 0 })
        {
            return true;
        }
        var tabs = await BrowserPageInfo.TryGetTabsAsync(
            windowHandle, TimeSpan.FromSeconds(2), cancellationToken);
        return BrowserTabGuard.SelectedTabMatches(tabs, _taskTabRuntimeId);
    }

    /// <summary>
    /// Refreshes the task tab's last-known address after an agent action navigated it (a
    /// bookmark click, a page link, a search). This lets open_url tell the task's tab apart
    /// from a different tab the user switched to in the same window. Only the CURRENT
    /// foreground window is recorded, and only when it is the task tab.
    /// </summary>
    public static async Task NoteTaskTabAddressAsync(
        IntPtr foregroundHandle, CancellationToken cancellationToken = default, bool recordPageAttempt = true)
    {
        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero || _taskBrowserHandle != foregroundHandle) return;
        var taskEpoch = _taskTabEpoch;
        var window = WindowTools.FindWindowByHandle(foregroundHandle);
        if (window is null) return;
        if (!IsBrowserProcess(window.ProcessName) &&
            (_taskBrowserProcess is null || !ProcessNameMatches(window.ProcessName, _taskBrowserProcess)))
        {
            return;
        }

        // Do not update the task URI from a different selected tab (even same host): check
        // the selected tab runtime id when known before reading/adopting the address.
        if (_taskTabRuntimeId is { Length: > 0 })
        {
            var taskTabs = await BrowserPageInfo.TryGetTabsAsync(
                foregroundHandle, TimeSpan.FromSeconds(2), cancellationToken);
            if (taskEpoch != _taskTabEpoch) return;
            if (BrowserTabGuard.SelectedTabError(taskTabs, _taskTabRuntimeId) is not null) return;
        }

        var address = await BrowserPageInfo.TryGetAddressBarAsync(
            foregroundHandle, TimeSpan.FromMilliseconds(1000), cancellationToken);
        if (taskEpoch != _taskTabEpoch) return;          // task ended/cleared meanwhile

        var title = WindowTools.TitleByHandle(foregroundHandle);
        // Unknown/unreadable readback never mutates the task URI, and the requested URL is
        // never substituted for an observed one. A blocked/extension page, a page on a host
        // the task never loaded, or an unchanged address cannot update it either. Same-host
        // redirects inside the (selected-tab-verified) task tab can update the observed URI.
        var trustedSelectedTab = _taskTabRuntimeId is { Length: > 0 };
        var update = BrowserTaskAddressPolicy.Apply(
            _taskTabUri, address, title, IsBlockedTaskPageAttempt, IsTaskPageAddress,
            trustSelectedTab: trustedSelectedTab);
        if (!update.AcceptedAsTaskPage || update.UpdatedUri is null) return;

        if (recordPageAttempt && update.ShouldRecordPageAttempt) RecordTaskPageAttempt(title, update.UpdatedUri);
        _taskTabUri = update.UpdatedUri;
        NoteVisitedHost(update.UpdatedUri);
    }

    /// <summary>Whether a window process is one of the known browsers.</summary>
    internal static bool IsBrowserProcess(string? processName)
    {
        foreach (var browser in BrowserProcessNames)
        {
            if (ProcessNameMatches(processName, browser)) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a window looks like a browser: a known browser process, or the process of the
    /// task tab (which covers browsers outside the known list after open_url adopted one).
    /// </summary>
    private static bool IsBrowserWindow(WindowTools.LocatedWindow window) =>
        IsBrowserProcess(window.ProcessName) ||
        (_taskBrowserProcess is not null && ProcessNameMatches(window.ProcessName, _taskBrowserProcess));

    /// <summary>
    /// Reads the user's bookmarks from browser bookmark backups (Firefox bookmarkbackups JSON,
    /// Chrome/Edge Bookmarks JSON) and returns titles + URLs, optionally filtered. Read-only;
    /// using this avoids opening the browser's bookmarks sidebar/toolbar (a layout change) and
    /// the tab churn caused by browsing bookmarks through the UI.
    /// </summary>
    public static string ListBookmarks(string? query, int limit = 100)
    {
        try
        {
            var (results, sources) = GatherBookmarks();

            if (sources.Count == 0)
            {
                return "No bookmark backup file was found. Firefox writes bookmarkbackups/*.json in its profile; " +
                       "Chrome/Edge store Bookmarks under User Data. Open the browser once (it creates the file) or use the " +
                       "browser's own UI - do not change its layout just to read bookmarks.";
            }

            var q = (query ?? "").Trim();
            var matches = results
                .Where(r => q.Length == 0 ||
                            r.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            r.Url.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            r.Folder.Contains(q, StringComparison.OrdinalIgnoreCase))
                .GroupBy(r => r.Url, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(r => r.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Clamp(limit <= 0 ? 100 : limit, 1, 300))
                .ToList();

            if (matches.Count == 0)
            {
                return $"No bookmarks match \"{q}\". Searched {results.Count} bookmarks from {string.Join(", ", sources)}. " +
                       "Try a shorter query (for example 'anime') or call list_bookmarks with no query to see the site bookmarks in each folder.";
            }

            var lines = matches.Select(r =>
                $"{(r.Folder.Length > 0 ? r.Folder + " / " : "")}{r.Title} — {r.Url}");
            return $"Bookmarks ({matches.Count} result(s) from {string.Join(", ", sources)}):\n" +
                   string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return "Error reading bookmarks: " + ex.Message;
        }
    }

    /// <summary>
    /// Structured bookmark gathering for callers (macros) that need raw entries instead of the
    /// formatted list_bookmarks text. Existing ListBookmarks output is unchanged.
    /// </summary>
    internal static (List<(string Folder, string Title, string Url)> Items, List<string> Sources) GatherBookmarks()
    {
        var results = new List<(string Folder, string Title, string Url)>();
        var sources = new List<string>();

        var live = BookmarkReader.ReadFirefoxPlaces();
        if (live.Count > 0)
        {
            results.AddRange(live.Select(b => (b.Folder, b.Title, b.Url)));
            sources.Add("Firefox bookmarks (live)");
        }
        else
        {
            var firefox = FindNewestFirefoxBookmarkBackup();
            if (firefox is not null)
            {
                ReadFirefoxBookmarks(firefox, results);
                sources.Add("Firefox bookmark backup");
            }
        }

        foreach (var chromium in FindChromiumBookmarkFiles())
        {
            ReadChromiumBookmarks(chromium.File, results);
            sources.Add(chromium.Browser + " bookmarks");
        }

        return (results, sources);
    }

    /// <summary>
    /// Lists recent browser history entries (Firefox + Chrome/Edge/Brave/Vivaldi/Chromium),
    /// ranked by recency, visit count and media-site popularity (YouTube highest). Read-only.
    /// Used for "play my playlist" requests to find the user's recent music/video site
    /// instead of assuming a bookmark exists; media_only keeps only known music/video hosts.
    /// </summary>
    public static string ListHistory(string? query, int limit = 30, bool mediaOnly = false)
    {
        try
        {
            var entries = BrowserHistoryReader.ReadAll();
            if (entries.Count == 0)
            {
                return "No browser history could be read (no readable Firefox places.sqlite or Chrome/Edge/Brave/Vivaldi History database found).";
            }

            var q = (query ?? "").Trim();
            var matches = BrowserHistoryReader.Rank(
                entries, q, mediaOnly, DateTimeOffset.UtcNow, Math.Clamp(limit <= 0 ? 30 : limit, 1, 300));
            if (matches.Count == 0)
            {
                if (mediaOnly)
                {
                    return "No video/music streaming site was found in browser history" +
                           (q.Length > 0 ? $" matching \"{q}\"" : "") + ".";
                }
                return $"No browser history entries match \"{q}\". Try a shorter query or call list_history with no query.";
            }

            var lines = matches.Select(entry =>
            {
                var host = BrowserHistoryReader.HostOf(entry.Url) ?? "";
                var label = BrowserHistoryReader.MediaSiteLabel(host);
                var mediaTag = label.Length > 0 ? $"[{label}] " : "";
                var when = entry.LastVisitedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                return $"{mediaTag}{entry.Title} — {entry.Url} — {host} — last visited {when} — {entry.VisitCount} visit(s)";
            });
            var scope = mediaOnly ? "music/video sites" : "sites";
            return $"Browser history ({matches.Count} {scope}, ranked by recency/visits with popular media sites like YouTube weighted highest):\n" +
                   string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return "Error reading browser history: " + ex.Message;
        }
    }

    private static string? FindNewestFirefoxBookmarkBackup()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var profiles = Path.Combine(appData, "Mozilla", "Firefox", "Profiles");
            if (!Directory.Exists(profiles)) return null;

            return Directory.EnumerateDirectories(profiles)
                .SelectMany(profile =>
                {
                    var backups = Path.Combine(profile, "bookmarkbackups");
                    if (!Directory.Exists(backups)) return Enumerable.Empty<string>();
                    return Directory.EnumerateFiles(backups, "*.jsonlz4", SearchOption.TopDirectoryOnly)
                        .Concat(Directory.EnumerateFiles(backups, "*.json", SearchOption.TopDirectoryOnly));
                })
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<(string Browser, string File)> FindChromiumBookmarkFiles()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            (Browser: "Chrome", Path: Path.Combine(local, "Google", "Chrome", "User Data", "Default", "Bookmarks")),
            (Browser: "Edge", Path: Path.Combine(local, "Microsoft", "Edge", "User Data", "Default", "Bookmarks")),
            (Browser: "Brave", Path: Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Bookmarks")),
            (Browser: "Vivaldi", Path: Path.Combine(local, "Vivaldi", "User Data", "Default", "Bookmarks"))
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate.Path)) yield return candidate;
        }
    }

    private static void ReadFirefoxBookmarks(string path, List<(string Folder, string Title, string Url)> results)
    {
        var json = ReadFirefoxBackupJson(path);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("children", out var root))
        {
            WalkFirefoxBookmarks(root, "", results, 0);
        }
    }

    /// <summary>
    /// Reads a Firefox bookmark backup. Current Firefox writes JSONLZ4 (the "mozLz40" magic,
    /// a 4-byte uncompressed size, then an LZ4 block), older ones plain JSON; both are accepted.
    /// </summary>
    private static byte[] ReadFirefoxBackupJson(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12 ||
            bytes[0] != 0x6D || bytes[1] != 0x6F || bytes[2] != 0x7A || bytes[3] != 0x4C ||
            bytes[4] != 0x7A || bytes[5] != 0x34 || bytes[6] != 0x30 || bytes[7] != 0x00)
        {
            return bytes;
        }

        var size = bytes[8] | (bytes[9] << 8) | (bytes[10] << 16) | (bytes[11] << 24);
        if (size <= 0 || size > 64 * 1024 * 1024)
        {
            throw new InvalidDataException("Unsupported Firefox backup size.");
        }

        var output = new byte[size];
        var written = DecompressLz4Block(bytes, 12, bytes.Length - 12, output);
        if (written != output.Length) Array.Resize(ref output, written);
        return output;
    }

    /// <summary>Decodes one raw LZ4 block (the format inside a Firefox JSONLZ4 backup).</summary>
    private static int DecompressLz4Block(byte[] src, int srcOffset, int srcLength, byte[] dst)
    {
        var s = srcOffset;
        var sEnd = srcOffset + srcLength;
        var d = 0;

        while (s < sEnd)
        {
            var token = src[s++];
            var literalLength = token >> 4;
            if (literalLength == 15)
            {
                int b;
                do
                {
                    if (s >= sEnd) throw new InvalidDataException("Truncated LZ4 literal length.");
                    b = src[s++];
                    literalLength += b;
                } while (b == 255);
            }

            if (literalLength > 0)
            {
                if (s + literalLength > sEnd || d + literalLength > dst.Length)
                {
                    throw new InvalidDataException("Truncated LZ4 literal.");
                }
                Array.Copy(src, s, dst, d, literalLength);
                s += literalLength;
                d += literalLength;
            }

            if (s >= sEnd) break;
            if (s + 2 > sEnd) throw new InvalidDataException("Truncated LZ4 offset.");
            var offset = src[s] | (src[s + 1] << 8);
            s += 2;
            if (offset == 0 || offset > d) throw new InvalidDataException("Invalid LZ4 offset.");

            var matchLength = token & 0x0F;
            if (matchLength == 15)
            {
                int b;
                do
                {
                    if (s >= sEnd) throw new InvalidDataException("Truncated LZ4 match length.");
                    b = src[s++];
                    matchLength += b;
                } while (b == 255);
            }
            matchLength += 4;
            if (d + matchLength > dst.Length) throw new InvalidDataException("LZ4 output overflow.");

            var match = d - offset;
            for (var i = 0; i < matchLength; i++) dst[d++] = dst[match++];
        }

        return d;
    }

    private static void WalkFirefoxBookmarks(
        JsonElement children, string folder, List<(string Folder, string Title, string Url)> results, int depth)
    {
        if (depth > 16) return;
        foreach (var node in children.EnumerateArray())
        {
            var type = node.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            var title = node.TryGetProperty("title", out var n) ? n.GetString() ?? "" : "";

            if (type.Contains("container", StringComparison.OrdinalIgnoreCase))
            {
                var next = string.IsNullOrWhiteSpace(title)
                    ? folder
                    : (folder.Length > 0 ? folder + " / " + title : title);
                if (node.TryGetProperty("children", out var kids))
                {
                    WalkFirefoxBookmarks(kids, next, results, depth + 1);
                }
            }
            else if (type.Contains("place", StringComparison.OrdinalIgnoreCase))
            {
                var url = node.TryGetProperty("uri", out var u) ? u.GetString() ?? "" : "";
                if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add((folder, string.IsNullOrWhiteSpace(title) ? url : title, url));
                }
            }
        }
    }

    private static void ReadChromiumBookmarks(string path, List<(string Folder, string Title, string Url)> results)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("roots", out var roots)) return;

        foreach (var root in roots.EnumerateObject())
        {
            var label = root.Name switch
            {
                "bookmark_bar" => "Bookmarks bar",
                "other" => "Other bookmarks",
                "synced" => "Mobile bookmarks",
                _ => root.Name
            };
            WalkChromiumBookmarks(root.Value, label, results, 0);
        }
    }

    private static void WalkChromiumBookmarks(
        JsonElement node, string folder, List<(string Folder, string Title, string Url)> results, int depth)
    {
        if (depth > 16) return;
        if (node.ValueKind != JsonValueKind.Object) return;

        var type = node.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
        var name = node.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        if (type.Equals("url", StringComparison.OrdinalIgnoreCase))
        {
            var url = node.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
            if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                results.Add((folder, string.IsNullOrWhiteSpace(name) ? url : name, url));
            }
            return;
        }

        var next = string.IsNullOrWhiteSpace(name)
            ? folder
            : (folder.Length > 0 ? folder + " / " + name : name);
        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                WalkChromiumBookmarks(child, next, results, depth + 1);
            }
        }
    }


    /// <summary>
    /// Opens a URL in the default browser, or in new_window / a specific browser when
    /// requested (chrome/edge/firefox are resolved through their well-known install
    /// locations and the App Paths registry key, with a default-browser fallback).
    /// </summary>
    public static string OpenUrlInBrowser(string url, string? browser, bool newWindow) =>
        OpenUrlInBrowserCore(url, browser, newWindow).Text;

    /// <summary>Opens a URL and reports pid/process hint so the caller can auto-locate the browser window.</summary>
    private static (string Text, int? Pid, string? ProcessHint) OpenUrlInBrowserCore(string url, string? browser, bool newWindow)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return ("Error: only http/https URLs can be opened.", null, null);
        }

        var wanted = (browser ?? "").Trim().ToLowerInvariant();
        try
        {
            if (wanted.Length == 0 || wanted == "default")
            {
                // Resolve the default browser's exe when it is a known one so the initial
                // task-tab creation uses an EXPLICIT new-tab/new-window flag rather than
                // relying on shell defaults.
                var exe = FindBrowserExe(BrowserFromProgId(EnvironmentProbe.DefaultBrowserProgId()));
                if (exe is not null)
                {
                    return LaunchBrowserCore(exe, url, newWindow,
                        newWindow
                            ? $"Opened {uri} in a new {BrowserDisplayName(exe)} window (the default browser)."
                            : $"Opened {uri} in a new {BrowserDisplayName(exe)} tab (the default browser).");
                }

                if (!newWindow)
                {
                    return OpenUrlCore(url);
                }

                var opened = OpenUrlCore(url);
                return opened.Text.StartsWith("Error", StringComparison.Ordinal)
                    ? opened
                    : (opened.Text + " (Note: a guaranteed new window was not possible for the default browser; the URL was opened in it.)", opened.Pid, opened.ProcessHint);
            }

            var targetExe = FindBrowserExe(wanted);
            if (targetExe is null)
            {
                var fallback = OpenUrlCore(url);
                return fallback.Text.StartsWith("Error", StringComparison.Ordinal)
                    ? fallback
                    : ($"{fallback.Text} (Note: '{browser}' was not found on this PC, so the default browser was used.)", fallback.Pid, fallback.ProcessHint);
            }

            return LaunchBrowserCore(targetExe, url, newWindow,
                newWindow
                    ? $"Opened {uri} in a new {BrowserDisplayName(targetExe)} window."
                    : $"Opened {uri} in {BrowserDisplayName(targetExe)}.");
        }
        catch (Exception ex)
        {
            return ("Error opening URL: " + ex.Message, null, null);
        }
    }

    /// <summary>
    /// Explicit browser launch arguments: known Firefox-family browsers use single-dash
    /// switches (-new-tab/-new-window), Chromium-family browsers use double-dash switches
    /// (--new-tab/--new-window). Unknown executables get the quoted URL only.
    /// </summary>
    internal static string BuildBrowserLaunchArguments(string exePath, string url, bool newWindow)
    {
        var exeName = Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant();
        var quotedUrl = "\"" + url.Replace("\"", "%22") + "\"";
        if (exeName is "firefox" or "waterfox" or "librewolf")
        {
            return (newWindow ? "-new-window " : "-new-tab ") + quotedUrl;
        }
        if (exeName is "chrome" or "msedge" or "brave" or "chromium" or "vivaldi" or "yandex" or "arc" or "opera")
        {
            return (newWindow ? "--new-window " : "--new-tab ") + quotedUrl;
        }
        return quotedUrl;
    }

    private static (string Text, int? Pid, string? ProcessHint) LaunchBrowserCore(string exePath, string url, bool newWindow, string successMessage)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            Arguments = BuildBrowserLaunchArguments(exePath, url, newWindow)
        };

        var beforeLaunch = AgentProcessTracker.SnapshotProcessIds();
        var process = Process.Start(startInfo);
        AgentProcessTracker.TrackStarted(process, beforeLaunch, "open_url");
        if (process is null) return (successMessage, null, Path.GetFileNameWithoutExtension(exePath));
        int? pid = null;
        string idText = "?";
        try
        {
            pid = process.Id;
            idText = pid.Value.ToString();
        }
        catch { /* stub may have exited */ }
        return ($"{successMessage} (pid {idText})", pid, Path.GetFileNameWithoutExtension(exePath));
    }

    /// <summary>Process name (window process) for a browser key like "firefox"/"edge", or null when unknown.</summary>
    private static string? ProcessNameForBrowserKey(string? browserKey) => (browserKey ?? "").Trim().ToLowerInvariant() switch
    {
        "chrome" => "chrome",
        "edge" or "msedge" => "msedge",
        "firefox" => "firefox",
        "brave" => "brave",
        "opera" => "opera",
        "vivaldi" => "vivaldi",
        "chromium" => "chromium",
        "waterfox" => "waterfox",
        "librewolf" => "librewolf",
        "arc" => "arc",
        "yandex" or "yandexbrowser" => "yandex",
        _ => null
    };

    /// <summary>
    /// Opens an application, then polls (up to ~4s) for its new window, activates it and
    /// attaches a screenshot of its monitor - saving the model the list_windows +
    /// activate_window + screenshot rounds (and the wrong-monitor waits they caused).
    /// Falls back to an existing window of the same process (a browser reusing its
    /// window), and otherwise to plain text naming the problem.
    /// </summary>
    public static async Task<(ToolResult Result, string? Region)> OpenApplicationAndLocateAsync(
        string nameOrPath, string? arguments, CancellationToken cancellationToken = default)
    {
        var before = WindowTools.SnapshotHandles();
        var launched = OpenApplicationCore(nameOrPath, arguments);
        if (launched.Text.StartsWith("Error", StringComparison.Ordinal)) return (launched.Text, null);
        return await LocateLaunchedWindowAsync(launched.Text, before, launched.Pid, launched.ProcessHint, cancellationToken);
    }

    /// <summary>Like <see cref="OpenApplicationAndLocateAsync"/> for URLs in a browser.</summary>
    /// <remarks>
    /// A browser task works in a tab it opened itself. The FIRST <c>new_window=false</c>
    /// open_url of a task launches the URL: a browser that is already running receives it in
    /// a NEW TAB of its window, and a stopped browser starts a new window. That window/tab is
    /// remembered as the task tab and every later open_url navigates it in place (retries do
    /// not pile up tabs). The user's existing tab is never navigated or reused. Only when the
    /// task asks for <c>new_window=true</c> is a separate browser window opened.
    /// </remarks>
    public static async Task<(ToolResult Result, string? Region)> OpenUrlInBrowserAndLocateAsync(
        string url, string? browser, bool newWindow, CancellationToken cancellationToken = default)
    {
        var taskEpoch = _taskTabEpoch;
        var requestedUri = Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
                           parsed.Scheme is "http" or "https"
            ? parsed
            : null;

        // Reuse the task's own tab for every URL after the first. Selection is by the
        // remembered handle only, so the agent cannot drift into a tab the user is working in.
        var processName = ResolveReuseProcessName(browser);
        if (!newWindow && requestedUri is not null && processName is not null)
        {
            var taskTab = ResolveTaskTab(processName);
            if (taskTab is not null)
            {
                var reused = await TryNavigateTaskTabAsync(
                    url, requestedUri, taskTab, taskEpoch, cancellationToken);
                if (reused is { } result) return result;
                // The task tab is gone or is no longer showing the task page: a fresh tab
                // is opened below (the user's active tab is never navigated).
            }
        }

        // No task tab yet (or the task asked for a new window): launch the URL. A running
        // browser receives it in a NEW TAB of its window; a stopped browser starts with a
        // new window. Either way this becomes the task tab and the user's tabs are untouched.
        // Re-read the epoch: the reuse attempt above may have forgotten a stale task tab.
        taskEpoch = _taskTabEpoch;
        var launchProcess = processName;
        var browserWasRunning = launchProcess is not null &&
                                WindowTools.FindWindowsByProcess(launchProcess).Count > 0;

        // Capture the window/address that was foreground BEFORE the launch: a running browser
        // opens the URL in a new tab there, which changes that window's address. This lets the
        // verification adopt the window it really used even when the page redirects, while an
        // unchanged user window (the launch did not add a tab there) is not adopted.
        var foregroundBefore = WindowTools.FindWindowByHandle(WindowTools.ForegroundHandle());
        string? foregroundAddressBefore = null;
        if (foregroundBefore is not null &&
            (IsBrowserProcess(foregroundBefore.ProcessName) ||
             (launchProcess is not null && ProcessNameMatches(foregroundBefore.ProcessName, launchProcess))))
        {
            foregroundAddressBefore = await BrowserPageInfo.TryGetAddressBarAsync(
                foregroundBefore.Handle, TimeSpan.FromMilliseconds(1000), cancellationToken);
        }

        // The launch usually reuses the last-used browser window even when it is not foreground
        // (the chat app often is). Capture that window's address too, so a redirecting page in
        // it can still be recognised as the launched tab.
        var knownBrowser = browserWasRunning && launchProcess is not null
            ? WindowTools.FindWindowByProcess(launchProcess)
            : null;
        var knownBrowserAddressBefore = knownBrowser is not null &&
                                       knownBrowser.Handle != (foregroundBefore?.Handle ?? IntPtr.Zero)
            ? await BrowserPageInfo.TryGetAddressBarAsync(
                knownBrowser.Handle, TimeSpan.FromMilliseconds(1000), cancellationToken)
            : null;

        // Snapshot the open windows only now (just before launching) so a window the user opens
        // during the address reads above is not mistaken for the launch's new window.
        var before = WindowTools.SnapshotHandles();
        var launched = OpenUrlInBrowserCore(url, browser, newWindow);
        if (launched.Text.StartsWith("Error", StringComparison.Ordinal)) return (launched.Text, null);
        return await LocateLaunchedWindowAsync(
            launched.Text, before, launched.Pid, launched.ProcessHint, cancellationToken, requestedUri,
            rememberAsTaskTab: true, expectNewWindow: newWindow || !browserWasRunning, taskEpoch: taskEpoch,
            foregroundBeforeHandle: foregroundBefore?.Handle ?? IntPtr.Zero,
            foregroundAddressBefore: foregroundAddressBefore,
            knownBrowserHandle: knownBrowser?.Handle ?? IntPtr.Zero,
            knownBrowserAddressBefore: knownBrowserAddressBefore);
    }

    private static async Task<(ToolResult Result, string? Region)> LocateLaunchedWindowAsync(
        string launchedText, HashSet<IntPtr> before, int? pid, string? processHint, CancellationToken cancellationToken,
        Uri? requestedUri = null, bool rememberAsTaskTab = false, bool expectNewWindow = true, int taskEpoch = -1,
        IntPtr foregroundBeforeHandle = default, string? foregroundAddressBefore = null,
        IntPtr knownBrowserHandle = default, string? knownBrowserAddressBefore = null)
    {
        // A browser already running opens the URL in a new tab, so no new window will appear.
        // Give the launched URL a moment to bring that tab's window forward, and prefer that
        // foreground browser window over an arbitrary second window of the same process.
        var deadline = DateTime.UtcNow.AddSeconds(expectNewWindow ? 4 : 1.2);
        WindowTools.LocatedWindow? located = null;
        var isNew = true;
        while (true)
        {
            located = WindowTools.FindNewWindow(before, pid, processHint);
            if (located is not null) break;

            if (!expectNewWindow && requestedUri is not null && !string.IsNullOrWhiteSpace(processHint))
            {
                var foreground = WindowTools.FindWindowByHandle(WindowTools.ForegroundHandle());
                if (foreground is not null && ProcessNameMatches(foreground.ProcessName, processHint))
                {
                    // A tab added to an existing window is NOT a new window: adoption of this
                    // window still requires the address-bar evidence below.
                    located = foreground;
                    isNew = false;
                    break;
                }
            }

            if (DateTime.UtcNow >= deadline) break;
            await Task.Delay(250, cancellationToken);
        }

        if (located is null)
        {
            // No new window: the app may have reused an existing one (typical for a
            // browser already running and pointed at a URL in the same window).
            located = WindowTools.FindWindowByProcess(processHint);
            isNew = false;
        }

        if (located is null)
        {
            return (new ToolResult(launchedText +
                "\nNote: no new window appeared within 4 seconds and no existing window matched the launched app. " +
                "Use list_windows to find it and its monitor, activate_window it, then screenshot that monitor - do not assume it is on the primary screen."), null);
        }

        var activation = WindowTools.ActivateWindowByHandle(located.Handle);
        if (requestedUri is not null)
        {
            // A URL open is only "done" once the page settled and, when readable, the
            // address bar shows that site (see VerifyOpenedUrlAsync). The launch path opened
            // a new tab in a running browser (or a new window), so the located window's
            // current tab belongs to this task from here on.
            return await VerifyOpenedUrlAsync(
                launchedText, located, activation, isNew, requestedUri, cancellationToken,
                rememberAsTaskTab: rememberAsTaskTab, taskEpoch: taskEpoch,
                expectedProcess: processHint,
                foregroundBeforeHandle: foregroundBeforeHandle,
                foregroundAddressBefore: foregroundAddressBefore,
                knownBrowserHandle: knownBrowserHandle,
                knownBrowserAddressBefore: knownBrowserAddressBefore);
        }

        NoteTaskTargetWindow(located.Handle);
        var winShot = await CaptureWindowViewAsync(null, null, null, cancellationToken, explicitHandle: located.Handle);
        var intro = isNew
            ? $"Located new window \"{located.Title}\" ({located.ProcessName}) on {located.Monitor}."
            : $"No new window appeared within 4 seconds; located the existing \"{located.Title}\" ({located.ProcessName}) window on {located.Monitor}.";
        var targetDesc = WindowTools.DescribeTarget(located.Handle) is { } target
            ? " " + WindowTools.DescribeTargetForModel(target)
            : "";
        var text = $"{launchedText}\n{intro}{targetDesc} {activation} {winShot.Text}";
        var region = string.IsNullOrEmpty(winShot.Region) ? located.Region : winShot.Region;
        return (new ToolResult(text, winShot.ImageDataUri, ViewId: winShot.ViewId), region);
    }

    /// <summary>
    /// Verification for a located <c>open_url</c> window: waits for the page to settle,
    /// reads the browser address bar (best effort, timeout-guarded), then screenshots the
    /// monitor and says plainly whether the loaded page matches the requested URL. A title
    /// change alone is weak evidence (a reused browser window keeps the old title until the
    /// new page loads), so a readable address bar that does not match is reported as a
    /// warning and also clears the screen-change/navigation evidence, making the open count
    /// as unverified for the blind-hop guard (a blank window settles too).
    /// </summary>
    /// <param name="reusedTab">
    /// True for the in-place task-tab path: the navigation evidence is measured against the
    /// pre-navigation window (title/address/<paramref name="baseline"/> captured before the
    /// address bar was touched), and the result says the task's tab was navigated instead of a
    /// new tab/window being opened.
    /// </param>
    private static async Task<(ToolResult Result, string? Region)> VerifyOpenedUrlAsync(
        string launchedText, WindowTools.LocatedWindow located, string activation, bool isNew,
        Uri requestedUri, CancellationToken cancellationToken,
        bool reusedTab = false, string? titleBefore = null, string? addressBefore = null,
        ScreenFingerprint? baseline = null, bool rememberAsTaskTab = false, int taskEpoch = -1,
        string? expectedProcess = null,
        IntPtr foregroundBeforeHandle = default, string? foregroundAddressBefore = null,
        IntPtr knownBrowserHandle = default, string? knownBrowserAddressBefore = null)
    {
        var titleAtLocate = located.Title;
        // A freshly opened window is usually still blank for a moment, so this poll must not
        // exit early on an unchanged screen: only the 6s budget (and the settle itself) end it.
        // The reuse path passes a frame captured BEFORE the navigation as the baseline, so a
        // page load is seen as a change instead of being measured against the already-drawn page.
        var settleWatch = System.Diagnostics.Stopwatch.StartNew();
        var firstPoll = await WaitForPageSettleAsync(
            located.Region, TimeSpan.FromSeconds(6), cancellationToken, unchangedExitAfter: null,
            baseline: baseline, targetHandle: located.Handle, maxExtension: SettleMaxExtension);
        var settleElapsed = firstPoll.Elapsed;
        var settled = firstPoll.SettledEarly;
        bool? sawChange = firstPoll.SawChange;
        var settleLoadState = firstPoll.LoadState;
        var loadingExtensions = firstPoll.LoadingExtensions;
        if (!settled && settleLoadState != BrowserPageInfo.BrowserLoadState.Loading)
        {
            // One bounded extra settle poll for a slow first paint. Exactly one retry, and
            // never a navigation retry: the open itself is not repeated (that would leave
            // two tabs loading). Elapsed accumulates so the report stays factual.
            var extraPoll = await WaitForPageSettleAsync(
                located.Region, TimeSpan.FromSeconds(3), cancellationToken, unchangedExitAfter: null,
                baseline: baseline, targetHandle: located.Handle, maxExtension: SettleMaxExtension);
            settleElapsed += extraPoll.Elapsed;
            settled = extraPoll.SettledEarly;
            settleLoadState = extraPoll.LoadState;
            loadingExtensions += extraPoll.LoadingExtensions;
            // Combine, do not overwrite: evidence from either poll counts as a visible change.
            if (extraPoll.SawChange == true || sawChange == true) sawChange = true;
            else if (sawChange is null) sawChange = extraPoll.SawChange;
        }
        settled = settled && settleLoadState != BrowserPageInfo.BrowserLoadState.Loading;
        settleWatch.Stop();
        var settleMs = settleWatch.ElapsedMilliseconds;
        // A closed window must not read as a navigation: the handle can be reused and the
        // foreground title / screen then belong to another app. Report it as unverified
        // with no title/navigation evidence instead of guessing.
        if (WindowTools.FindWindowByHandle(located.Handle) is null)
        {
            // Only forget the task tab when the closed window IS the task tab; a failed
            // new_window launch must not wipe a different window's live task tab.
            if (rememberAsTaskTab &&
                (_taskBrowserHandle == IntPtr.Zero || _taskBrowserHandle == located.Handle))
            {
                ForgetTaskTab();
            }
            var goneText = reusedTab
                ? $"Tried to navigate the task's {located.ProcessName} tab to {requestedUri}, " +
                  "but the window closed before the navigation could be verified (no navigation is reported; check a screenshot before retrying)."
                : launchedText +
                  $"\nThe located window \"{located.Title}\" ({located.ProcessName}) closed before the page could be verified (no navigation is reported; check a screenshot before retrying).";
            return (new ToolResult(goneText, null, Dispatched: false, NavigationVerified: false), located.Region);
        }

        var selectedTabStillCurrent = !reusedTab ||
                                      await SelectedTaskTabStillMatchesAsync(located.Handle, cancellationToken);
        var address = selectedTabStillCurrent
            ? await BrowserPageInfo.TryGetAddressBarAsync(
                located.Handle, TimeSpan.FromMilliseconds(1500), cancellationToken)
            : null;
        // The located window's own title, never the foreground window's: a foreground switch
        // is not navigation and its title says nothing about this browser window.
        var titleAfter = WindowTools.TitleByHandle(located.Handle);
        var titleBeforeForEval = reusedTab
            ? (string.IsNullOrWhiteSpace(titleBefore) ? titleAtLocate : titleBefore)
            : titleAtLocate;
        var navigationOutcome = BrowserNavigationEvaluator.Evaluate(
            addressBefore, address, requestedUri, titleBeforeForEval, titleAfter, sawChange);
        var addressObservation = navigationOutcome.Address;
        var addressClass = addressObservation.Class;
        var addressVerified = addressObservation.Verified;
        var exactRequested = navigationOutcome.ExactRequested;
        var redirectAccepted = navigationOutcome.RedirectAccepted;
        var observedFinalUri = navigationOutcome.ObservedFinalUri;

        var seconds = settleElapsed.TotalSeconds.ToString("0.#");
        var shownAddress = (address ?? "").Replace("\"", "'");
        var shownTitle = (titleAfter.Length > 0 ? titleAfter : titleAtLocate).Replace("\"", "'");

        // One settle sentence for every branch, so no result claims both that the page
        // settled and that it is still loading. It is built from settled AND the observed
        // screen change, so "already stable" and "could not be observed" never read as a
        // successful load.
        var extensionClause = loadingExtensions > 0
            ? $" (the wait checked about once per second and was extended by {loadingExtensions} second(s) while the browser still reported loading)"
            : "";
        var settleClause = settleLoadState == BrowserPageInfo.BrowserLoadState.Loading
            ? $"the browser tab still reports loading after {seconds}s{extensionClause} (wait before reading results)"
            : sawChange == false
                ? $"the screen stayed stable after {seconds}s (no visible change){extensionClause}"
                : sawChange is null
                    ? $"the screen could not be observed after {seconds}s (check the screenshot){extensionClause}"
                    : settled
                        ? $"the screen stopped changing after {seconds}s{extensionClause}"
                        : $"the screen was still changing after {seconds}s{extensionClause} (it may still be loading - wait before reading results)";

        // Unknown/unreadable address is never optimistic, and the requested URL is never
        // substituted for an unreadable observed URI. Redirects are only accepted from the
        // actual observed final URI and are described as redirects, not exact matches.
        var processOk = IsBrowserProcess(located.ProcessName) ||
                        (!string.IsNullOrWhiteSpace(expectedProcess) &&
                         ProcessNameMatches(located.ProcessName, expectedProcess));
        var taskUri = observedFinalUri; // null when unreadable; never requestedUri

        // Did the launch visibly change one of the windows we snapshotted before it ran?
        IntPtr sameBeforeHandle = IntPtr.Zero;
        string? snapshotAddressBefore = null;
        if (foregroundBeforeHandle != IntPtr.Zero && foregroundBeforeHandle == located.Handle)
        {
            sameBeforeHandle = foregroundBeforeHandle;
            snapshotAddressBefore = foregroundAddressBefore;
        }
        else if (knownBrowserHandle != IntPtr.Zero && knownBrowserHandle == located.Handle)
        {
            sameBeforeHandle = knownBrowserHandle;
            snapshotAddressBefore = knownBrowserAddressBefore;
        }
        var sameBefore = sameBeforeHandle != IntPtr.Zero;

        bool adoptsTab;
        if (sameBefore && !string.IsNullOrWhiteSpace(snapshotAddressBefore))
        {
            // The launch changed this window's address (new tab/page): adopt it even when the
            // page redirected. An unreadable/unchanged address means the launch did not add
            // a tab here (never adopt on unknown readback).
            adoptsTab = addressVerified && observedFinalUri is not null &&
                        !string.Equals(
                            (address ?? "").Trim(), snapshotAddressBefore.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        else if (sameBefore && snapshotAddressBefore is null)
        {
            // The before-address was unreadable/blank: only adopt on an exact requested-URL
            // match, so a failed launch cannot adopt the user's existing page.
            adoptsTab = exactRequested;
        }
        else
        {
            adoptsTab = isNew || exactRequested;
        }

        var adoptedTaskTab = rememberAsTaskTab && processOk && adoptsTab;
        if (adoptedTaskTab)
        {
            RememberTaskTab(located, taskUri, taskEpoch);
            await CaptureTaskTabBaselineAsync(located.Handle, cancellationToken);
        }
        else if (reusedTab && observedFinalUri is not null && addressVerified &&
                 (taskEpoch < 0 || taskEpoch == _taskTabEpoch))
        {
            // Update only from the actual observed final URI within this verified task tab;
            // an unknown readback never mutates the remembered task URI.
            _taskTabUri = taskUri;
            if (taskUri is not null) NoteVisitedHost(taskUri);
        }

        var verification = addressClass switch
        {
            BrowserAddressClass.Exact =>
                $"The address bar shows \"{shownAddress}\", exactly matching the requested URL, and {settleClause}.",
            BrowserAddressClass.Redirect =>
                $"The address bar shows the actual final URL \"{shownAddress}\", reached by redirect from the requested {requestedUri} " +
                $"(a redirect, NOT an exact requested-URL match), and {settleClause}.",
            BrowserAddressClass.WrongPage =>
                $"WARNING: the address bar shows \"{shownAddress}\", which does NOT match the requested {requestedUri} - {settleClause}.",
            _ => $"The window title is \"{shownTitle}\" and {settleClause} " +
                 "(the address bar could not be read, so the loaded URL is unknown - confirm from the screenshot; " +
                 "do not treat this site as verified)."
        };

        NoteTaskTargetWindow(located.Handle);
        var mediaWatch = System.Diagnostics.Stopwatch.StartNew();
        var winShot = await CaptureWindowViewAsync(null, null, null, cancellationToken, explicitHandle: located.Handle);
        mediaWatch.Stop();
        var image = winShot.ImageDataUri;
        var viewId = winShot.ViewId;
        VisionLog?.Invoke($"[app] open_url settle settle_ms={settleMs}, media_ms={mediaWatch.ElapsedMilliseconds}");

        // Preamble: a reused tab reports the in-place navigation only when the address bar
        // confirmed it (exact or observed redirect); a wrong/unknown address says the
        // navigation was only tried. The launch path keeps its locate wording.
        var preamble = reusedTab
            ? addressVerified
                ? $"Navigated the task's {located.ProcessName} tab to {requestedUri} (reused the task tab; no new tab was opened)."
                : $"Tried to navigate the task's {located.ProcessName} tab to {requestedUri} (no new tab was opened)."
            : launchedText;
        var intro = reusedTab
            ? ""
            : rememberAsTaskTab && !adoptedTaskTab
                ? $"Opened {requestedUri} in the running {located.ProcessName} window \"{located.Title}\" on {located.Monitor}, " +
                  "but could not verify this as the task's own tab (the window's address did not change or could not be read). " +
                  "Do not click or type there. Create a dedicated task tab with key_press 'ctrl+t' in that browser window " +
                  "(or confirm the address bar now shows the requested URL); do not blindly repeat open_url, which opens another tab."
                : isNew
                    ? $"Opened the task's tab in new window \"{located.Title}\" ({located.ProcessName}) on {located.Monitor}."
                    : $"Opened the task's tab in the running \"{located.Title}\" ({located.ProcessName}) window on {located.Monitor} (the user's existing tab was not used).";
        var text = $"{preamble}{(intro.Length > 0 ? "\n" + intro : "")} {activation} {verification} {winShot.Text}";

        // Navigation is verified from readable before/after FULL URIs in this tab (a
        // same-host path/query change counts even when the title is unchanged). Title or
        // pixel changes alone are hints only, never proof of navigation.
        var navigatedHint = navigationOutcome.TitleChangedHint;
        bool? navigationVerified = reusedTab
            ? navigationOutcome.NavigationVerified
            : (observedFinalUri is not null && addressVerified ? true : null);

        // Pages opened/navigated through open_url belong in the same attempted-page ledger
        // as pages reached by clicking a card. Record only a verified observed URI, never
        // an unreadable/unknown readback or the requested URL substituted for it. The
        // caller prepends the ledger to the returned text so it also survives truncation.
        if (taskUri is not null &&
            (adoptedTaskTab || (reusedTab && addressVerified)) &&
            (taskEpoch < 0 || taskEpoch == _taskTabEpoch))
        {
            RecordTaskPageAttempt(titleAfter, taskUri);
        }

        return (new ToolResult(
            text, image,
            ScreenChanged: sawChange,
            Navigated: navigatedHint,
            PageTitle: titleAfter,
            Settled: settled,
            AddressMatch: addressObservation.Match,
            AddressClass: addressObservation.ClassName,
            ViewId: viewId,
            NavigationVerified: navigationVerified,
            Dispatched: true,
            TargetHwnd: located.Handle.ToInt64()),
            winShot.Region);
    }

    /// <summary>Process (window process name) to reuse for new_window=false, or null when the browser is unknown.</summary>
    private static string? ResolveReuseProcessName(string? browser)
    {
        var key = (browser ?? "").Trim();
        if (key.Length == 0 || key.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            // The task's existing tab wins over whatever the OS currently says is the
            // default browser: switching open_url calls between Chrome and Edge mid-task
            // must not abandon the tab (and its state) the task already has.
            if (_taskTabOwned && _taskBrowserHandle != IntPtr.Zero &&
                WindowTools.FindWindowByHandle(_taskBrowserHandle) is { } taskTab)
            {
                return taskTab.ProcessName;
            }

            key = BrowserFromProgId(EnvironmentProbe.DefaultBrowserProgId());
            // An unrecognized default browser still has a task tab once one was opened: use
            // its process so later calls navigate that tab instead of launching new tabs.
            return ProcessNameForBrowserKey(key) ?? _taskBrowserProcess;
        }
        return ProcessNameForBrowserKey(key);
    }

    /// <summary>Case-insensitive process-name comparison that tolerates a trailing ".exe".</summary>
    private static bool ProcessNameMatches(string? actual, string? expected)
    {
        static string Normalize(string? name)
        {
            var trimmed = (name ?? "").Trim();
            if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^4];
            return trimmed.ToLowerInvariant();
        }

        var a = Normalize(actual);
        return a.Length > 0 && a == Normalize(expected);
    }

    /// <summary>The task's own browser window when it still exists and matches the process, else null.</summary>
    private static WindowTools.LocatedWindow? ResolveTaskTab(string processName)
    {
        if (_taskBrowserHandle == IntPtr.Zero || !_taskTabOwned) return null;
        var window = WindowTools.FindWindowByHandle(_taskBrowserHandle);
        if (window is null || !ProcessNameMatches(window.ProcessName, processName))
        {
            // The task tab was closed (or the browser restarted): a later open_url must
            // create a fresh tab instead of steering into some other window.
            ForgetTaskTab();
            return null;
        }
        return window;
    }

    /// <summary>Marks <paramref name="located"/> as the tab/window this task owns.</summary>
    private static void RememberTaskTab(WindowTools.LocatedWindow located, Uri? taskUri = null, int taskEpoch = -1)
    {
        // A Clear/new task bumps the epoch; an in-flight verification that finishes after it
        // must not re-adopt the tab that was just forgotten.
        if (taskEpoch >= 0 && taskEpoch != _taskTabEpoch) return;
        _taskBrowserHandle = located.Handle;
        _taskBrowserProcess = located.ProcessName;
        _taskTabOwned = true;
        _taskTabUri = taskUri;
        _taskTabRuntimeId = null;
        Views.Clear();
        NoteVisitedHost(taskUri);
    }

    /// <summary>Records a host the task has loaded, so later in-site redirects are recognized.</summary>
    private static void NoteVisitedHost(Uri? uri)
    {
        var host = NormalizeVisitedHost(uri?.Host);
        if (host.Length > 0) TaskVisitedHosts.Add(host);
        if (uri is not null) NoteTaskObservedUrl(uri);
    }

    /// <summary>Stable identity for a task page, including any fragment (SPA navigation).</summary>
    private static string TaskPageKey(Uri uri) => uri.AbsoluteUri.TrimEnd('/');

    /// <summary>
    /// Records a page the task's tab has loaded. Called after browser actions that read the
    /// task tab's address (clicks, typing/navigation and verified open_url calls), so the
    /// history lists the pages (result cards, season pages, sites) the task already opened,
    /// oldest first, with a stable id and a repeat count.
    /// </summary>
    private static void RecordTaskPageAttempt(string? title, Uri? uri)
    {
        if (uri is null) return;
        var url = TaskPageKey(uri);
        if (url.Length == 0) return;

        var pageTitle = StripBrowserTitleSuffix((title ?? "").Trim());
        if (IsBlockedTaskPageAttempt(uri, pageTitle)) return; // a block/error page is not an attempt

        lock (TaskPageAttemptsLock)
        {
            for (var i = 0; i < TaskPageAttempts.Count; i++)
            {
                if (!string.Equals(TaskPageAttempts[i].Url, url, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var existing = TaskPageAttempts[i];
                TaskPageAttempts[i] = existing with
                {
                    Count = existing.Count + 1,
                    Title = pageTitle.Length > 0 ? pageTitle : existing.Title
                };
                return;
            }

            // Keep the earliest distinct pages: deleting them would make the model retry the
            // very first card it already tried. Once the bounded ledger is full, newest pages
            // are simply not added (stable ids never shift).
            if (TaskPageAttempts.Count >= MaxTaskPageAttempts) return;
            TaskPageAttempts.Add(new TaskPageAttempt(_nextTaskPageAttemptId++, pageTitle, url, 1));
        }
    }

    /// <summary>
    /// Narrow block-page test for the ledger: unlike the input guards, a legitimate URL is
    /// not excluded merely because it contains the word "blocked".
    /// </summary>
    private static bool IsBlockedTaskPageAttempt(Uri uri, string title)
    {
        if (!uri.IsAbsoluteUri ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (string.Equals(uri.Host, "about", StringComparison.OrdinalIgnoreCase)) return true;

        var t = title.ToLowerInvariant();
        return t.Contains("page blocked", StringComparison.Ordinal) ||
               t.Contains("access denied", StringComparison.Ordinal) ||
               t.Contains("just a moment", StringComparison.Ordinal) ||
               t.Contains("attention required", StringComparison.Ordinal) ||
               t.Contains("privacy error", StringComparison.Ordinal) ||
               t.Contains("can't be reached", StringComparison.Ordinal) ||
               t.Contains("cant be reached", StringComparison.Ordinal) ||
               t.Contains("problem loading page", StringComparison.Ordinal) ||
               t.Contains("server not found", StringComparison.Ordinal);
    }

    /// <summary>Drops a browser's own window-title suffix (varies per browser).</summary>
    private static string StripBrowserTitleSuffix(string title)
    {
        if (title.EndsWith(" Private Browsing", StringComparison.OrdinalIgnoreCase))
        {
            title = title[..^" Private Browsing".Length].TrimEnd();
        }

        var suffixes = new[]
        {
            "— Mozilla Firefox", "- Mozilla Firefox",
            "— Google Chrome", "- Google Chrome",
            "— Microsoft Edge", "- Microsoft Edge",
            "— Chromium", "- Chromium",
            "— Brave", "- Brave", "— Opera", "- Opera", "— Vivaldi", "- Vivaldi",
            "— Waterfox", "- Waterfox", "— LibreWolf", "- LibreWolf",
            "— Arc", "- Arc", "— Yandex", "- Yandex"
        };
        foreach (var suffix in suffixes)
        {
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return title[..^suffix.Length].TrimEnd(' ', '—', '-', '|');
            }
        }
        return title;
    }

    /// <summary>
    /// A compact, factual list of the pages this task has opened (title or URL, oldest first,
    /// with stable ids and "opened Nx" for repeats), appended to browser action results.
    /// Returns "" when the task has not opened anything yet. The text is hard-capped so it
    /// survives tool-result truncation without flooding the model's context.
    /// </summary>
    internal static string DescribeTaskPageAttempts()
    {
        TaskPageAttempt[] attempts;
        lock (TaskPageAttemptsLock)
        {
            if (TaskPageAttempts.Count == 0) return "";
            attempts = TaskPageAttempts.ToArray();
        }

        return FormatTaskPageAttempts(attempts);
    }

    /// <summary>
    /// Formats the task's tried-page/candidate ledger. Entries keep their stable #ordinal
    /// (the order the task tried them) and a repeated page is explicitly marked as already
    /// tried so the model returns with browser_back and picks the next untried candidate
    /// instead of clicking the same one again.
    /// </summary>
    internal static string FormatTaskPageAttempts(IReadOnlyList<TaskPageAttempt> attempts)
    {
        if (attempts.Count == 0) return "";

        static string Format(TaskPageAttempt attempt)
        {
            var label = attempt.Title.Length > 0 ? attempt.Title : attempt.Url;
            if (label.Length > 52) label = label[..49] + "...";
            if (attempt.Count > 1) label += $" (opened {attempt.Count}x - ALREADY TRIED, do not reopen)";
            return $"#{attempt.Id} {label}";
        }

        const string prefix =
            "Task page history (oldest first; #numbers are the order you tried pages; do not retry listed pages): ";
        var parts = attempts.Select(Format).ToArray();
        var full = prefix + string.Join(" | ", parts);
        if (full.Length <= MaxTaskPageHistoryChars) return full;

        // Preserve the earliest pages and the most recent ones; the stable ids make the gap
        // explicit instead of silently renumbering the entries the model already saw.
        var headCount = Math.Min(6, parts.Length);
        var tailCount = Math.Min(3, Math.Max(0, parts.Length - headCount));
        var selected = parts.Take(headCount)
            .Concat(new[] { "…" })
            .Concat(parts.Skip(Math.Max(headCount, parts.Length - tailCount)))
            .ToArray();
        var bounded = prefix + string.Join(" | ", selected);
        return bounded.Length <= MaxTaskPageHistoryChars
            ? bounded
            : bounded[..(MaxTaskPageHistoryChars - 3)] + "...";
    }

    /// <summary>
    /// Prepends the task's page/candidate history to a browser action result. Placed first
    /// so it survives tool-result truncation on long rounds.
    /// </summary>
    internal static string PrependTaskPageHistory(string text)
    {
        var ledger = DescribeTaskCandidateLedger();
        var history = DescribeTaskPageAttempts();
        if (ledger.Length == 0 && history.Length == 0) return text;
        var prefix = ledger.Length == 0 ? history
            : history.Length == 0 ? ledger
            : ledger + "\n" + history;
        return prefix + "\n\n" + text;
    }

    /// <summary>
    /// Idempotent wrapper around <see cref="PrependTaskPageHistory"/>: leaves text that
    /// already carries either task ledger unchanged so a result decorated by the browser
    /// path (ChatController.WithStatusAndPageHistory) is not decorated twice.
    /// </summary>
    internal static string PrependTaskPageHistoryIfMissing(string text)
    {
        if (text.Contains("Task candidates (", StringComparison.Ordinal) ||
            text.Contains("Task page history (", StringComparison.Ordinal))
            return text;
        return PrependTaskPageHistory(text);
    }

    /// <summary>
    /// Captures the tab strip the first time the task tab is adopted (its own tab plus the
    /// tabs the user already had open). Leftover tabs are the ones that appear AFTER this
    /// snapshot, so a user tab on a site the task later visits is never closed.
    /// </summary>
    private static async Task CaptureTaskTabBaselineAsync(
        IntPtr handle, CancellationToken cancellationToken = default)
    {
        if (handle == IntPtr.Zero) return;
        var tabs = await BrowserPageInfo.TryGetTabsAsync(
            handle, TimeSpan.FromSeconds(2), cancellationToken);
        if (tabs is null) return; // unreadable: leave uncaptured and do not clean up later

        // Store the selected tab's UIA runtime id at adoption; input/address validation
        // compares against it so a different selected tab (even same host) is refused.
        var selected = tabs.FirstOrDefault(t => t.Selected);
        if (selected.RuntimeId is { Length: > 0 })
        {
            _taskTabRuntimeId = selected.RuntimeId;
        }

        if (_taskTabBaselineCaptured) return;
        foreach (var tab in tabs)
        {
            var key = TabIdentity(tab);
            if (key.Length > 0) TaskTabBaseline.Add(key);
        }
        _taskTabBaselineCaptured = true;
    }

    private static string TabIdentity(BrowserPageInfo.BrowserTab tab) =>
        tab.RuntimeId.Length == 0 ? "" : string.Join(",", tab.RuntimeId);

    private static bool IsBaselineTab(BrowserPageInfo.BrowserTab tab)
    {
        var key = TabIdentity(tab);
        return key.Length > 0 && TaskTabBaseline.Contains(key);
    }

    /// <summary>Whether a readable address belongs to a site this task already loaded.</summary>
    private static bool IsVisitedHost(string? address) =>
        IsVisitedHost(ParseAddressUri(address));

    private static bool IsVisitedHost(Uri? uri)
    {
        var host = NormalizeVisitedHost(uri?.Host);
        return host.Length > 0 && TaskVisitedHosts.Contains(host);
    }

    /// <summary>
    /// Whether <paramref name="uri"/> is a page this task can still own: its host is one the
    /// task loaded, or it is the same site as the remembered task page (including a
    /// www./subdomain variant). Used to follow in-site redirects without treating a page the
    /// user switched to on another site as the task tab.
    /// </summary>
    private static bool IsTaskPageAddress(Uri uri)
    {
        if (IsVisitedHost(uri)) return true;
        if (_taskTabUri is null) return false;

        var taskHost = NormalizeVisitedHost(_taskTabUri.Host);
        var pageHost = NormalizeVisitedHost(uri.Host);
        if (taskHost.Length == 0 || pageHost.Length == 0) return false;
        return string.Equals(pageHost, taskHost, StringComparison.OrdinalIgnoreCase) ||
               pageHost.EndsWith("." + taskHost, StringComparison.OrdinalIgnoreCase) ||
               taskHost.EndsWith("." + pageHost, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeVisitedHost(string? host)
    {
        var value = (host ?? "").Trim().ToLowerInvariant();
        while (value.StartsWith("www.", StringComparison.Ordinal) ||
               value.StartsWith("m.", StringComparison.Ordinal) ||
               value.StartsWith("ww2.", StringComparison.Ordinal) ||
               value.StartsWith("mobile.", StringComparison.Ordinal))
        {
            value = value[(value.IndexOf('.') + 1)..];
        }
        return value;
    }

    /// <summary>Result of checking where freshly typed browser text landed.</summary>
    internal readonly record struct BrowserTypingCheck(
        bool BlockSubmit, string Note,
        BrowserPageInfo.BrowserFocusKind FocusKind = BrowserPageInfo.BrowserFocusKind.Unknown,
        string? FieldValue = null,
        bool ReadbackExact = false,
        bool FieldReadable = false)
    {
        public static readonly BrowserTypingCheck None = new(false, "");
    }

    /// <summary>
    /// Refuses a repeated/duplicate site search on the same host: the task may search a
    /// site once per query (and at most a small number of clicks on the search button per
    /// site) so the model inspects existing results/items or moves on to the next site.
    /// </summary>
    internal static string? TaskSiteSearchConflict(string? query)
    {
        var q = NormalizeSearchQuery(query);
        if (q.Length == 0) return null;
        var host = CurrentTaskSiteHost();
        if (host.Length == 0) return null;
        lock (TaskSiteSearchesLock)
        {
            if (!TaskSiteSearches.TryGetValue(host, out var queries) || queries.Count == 0) return null;
            if (queries.Any(existing => string.Equals(existing, q, StringComparison.OrdinalIgnoreCase)))
            {
                return $"Refused: already searched \"{q}\" on {host} in this task. The results from that search are already available on {host}: " +
                       "return to the results page (browser_back if needed) and click the matching result, or open the item's known page URL. " +
                       "Do not type the query into the search box or address bar again.";
            }
            if (queries.Count >= MaxTaskSearchesPerSite)
            {
                return $"Refused: already ran {queries.Count} searches on {host} in this task. Stop searching this site: " +
                       "use the results already on screen, or mark the step blocked and tell the user what is blocking you.";
            }
        }
        return null;
    }

    /// <summary>Records a page-field query before submit so a following Enter can record it.</summary>
    internal static void NotePageFieldTyped(string? query)
    {
        var q = NormalizeSearchQuery(query);
        var host = CurrentTaskSiteHost();
        lock (TaskSiteSearchesLock)
        {
            _pendingPageFieldQuery = q.Length == 0 ? null : q;
            _pendingPageFieldHost = q.Length == 0 || host.Length == 0 ? null : host;
        }
    }

    /// <summary>Records a submitted site search (submitted type_text or Enter after page-field typing).</summary>
    internal static void NoteTaskSiteSearch(string? query, string? hostOverride = null)
    {
        var q = NormalizeSearchQuery(query);
        if (q.Length == 0) return;
        var host = string.IsNullOrWhiteSpace(hostOverride) ? CurrentTaskSiteHost() : NormalizeVisitedHost(hostOverride);
        if (host.Length == 0) return;
        lock (TaskSiteSearchesLock)
        {
            if (!TaskSiteSearches.TryGetValue(host, out var queries))
            {
                queries = new List<string>();
                TaskSiteSearches[host] = queries;
            }
            if (!queries.Contains(q, StringComparer.OrdinalIgnoreCase)) queries.Add(q);
            _pendingPageFieldQuery = null;
            _pendingPageFieldHost = null;
        }
    }

    /// <summary>Records the pending page-field query as submitted when Enter is pressed.</summary>
    internal static void NotePendingPageFieldSubmitted()
    {
        lock (TaskSiteSearchesLock)
        {
            var q = _pendingPageFieldQuery;
            var host = _pendingPageFieldHost;
            _pendingPageFieldQuery = null;
            _pendingPageFieldHost = null;
            if (string.IsNullOrEmpty(q) || string.IsNullOrEmpty(host)) return;
            if (!TaskSiteSearches.TryGetValue(host, out var queries))
            {
                queries = new List<string>();
                TaskSiteSearches[host] = queries;
            }
            if (!queries.Contains(q, StringComparer.OrdinalIgnoreCase)) queries.Add(q);
        }
    }

    private static string NormalizeSearchQuery(string? query) =>
        string.Join(" ", (query ?? "").Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

    private static string CurrentTaskSiteHost() => NormalizeVisitedHost(_taskTabUri?.Host);

    /// <summary>
    /// Refuses a guessed/invented search or filter URL (for example /search?keyword=... or
    /// /filter?keyword=... on the current/visited site). The model tried these after a real
    /// site search; searches must use the site's visible search box instead.
    /// </summary>
    internal static string? GuessedSearchUrlConflict(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;
        if (!HasLiveTaskTab() && !IsVisitedHost(uri)) return null;
        if (!LooksLikeSearchOrFilterRoute(uri)) return null;
        var host = NormalizeVisitedHost(uri.Host);
        return $"Refused: do not open or invent a search/filter URL \"{uri.AbsoluteUri}\" on {host}. Searches must use the site's visible search box (type_text target=\"page_field\") - never the address bar, and never guessed /search?keyword=... or /filter?keyword=... routes.";
    }

    internal static bool LooksLikeSearchOrFilterRoute(Uri uri)
    {
        var path = (uri.AbsolutePath ?? "").ToLowerInvariant();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var token in segment.Split(new[] { '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token is "search" or "searching" or "filter" or "filters" or "find" or "results" or
                    "result" or "query" or "browse" or "explore" or "discover" or "topics" or "tags" or
                    "genre" or "genres" or "categories" or "category")
                {
                    return true;
                }
            }
        }

        var query = uri.Query;
        if (query.Length <= 1) return false;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = part.Split('=', 2)[0].Trim().ToLowerInvariant();
            if (key is "keyword" or "keywords" or "key" or "q" or "query" or "search" or "search_query" or
                "searchq" or "searchterm" or "search_term" or "s" or "find" or "term" or "terms" or
                "filter" or "filters" or "facet" or "facets" or "category" or "categories" or
                "tag" or "tags" or "genre" or "genres" or "sort" or "order" or "orderby")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Strict provenance follow-up for a task: web_fetch on a host this task already visited
    /// is allowed only for URLs actually observed in this task (user text, bookmarks/history,
    /// web_search results, or real page attempts). Refuses invented content slugs/routes;
    /// unaffected when there is no live task tab (network chat) or on unvisited hosts.
    /// </summary>
    internal static string? ObservedTaskUrlConflict(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;
        if (!HasLiveTaskTab()) return null;
        var host = NormalizeVisitedHost(uri.Host);
        if (host.Length == 0 || !TaskVisitedHosts.Contains(host)) return null;
        var key = NormalizeObservedUrl(uri);
        if (key.Length == 0) return null;
        lock (TaskObservedUrlsLock)
        {
            if (TaskObservedUrls.Contains(key)) return null;
        }
        return $"Refused: do not guess or invent the page URL \"{uri.AbsoluteUri}\" on {host}. " +
               "use the site's search box or a visible result link instead (or a URL supplied by the user or returned by web_search, list_bookmarks or list_history).";
    }

    /// <summary>
    /// Pre-typing guard for browser text: target="page_field" requires a readable focused
    /// PageField before typing (AddressBar/Page/Unknown/unreadable is refused with recovery
    /// guidance); address-bar typing is refused while a live task tab exists (searches must
    /// use the site's visible search box); target="any" preserves the backward-compatible
    /// URL/address-bar conflict checks. Never fails open for page_field.
    /// </summary>
    public static async Task<string?> BrowserTextInputConflictAsync(
        string? text, CancellationToken cancellationToken = default) =>
        await BrowserTextInputConflictAsync(text, BrowserTypingTarget.Any, cancellationToken);

    /// <summary>
    /// If the task browser tab is foreground and no readable page field is currently
    /// focused, try UI Automation's visible search/query field inside the page (never
    /// browser chrome/address bar). Returns true only when it actually changed focus to
    /// a readable PageField; otherwise the caller's strict refusal stands.
    /// </summary>
    private static async Task<bool> TryAutoFocusPageFieldAsync(
        IntPtr hwnd, CancellationToken cancellationToken)
    {
        if (!HasLiveTaskTab() || _taskBrowserHandle == IntPtr.Zero || hwnd != _taskBrowserHandle) return false;
        if (WindowTools.ForegroundHandle() != hwnd) return false;
        var focus = await BrowserPageInfo.TryGetFocusAsync(
            hwnd, TimeSpan.FromMilliseconds(1000), cancellationToken);
        if (focus is { Kind: BrowserPageInfo.BrowserFocusKind.PageField } && focus.Value.Value is not null)
        {
            return false;
        }
        return await BrowserPageInfo.TryFocusLikelyPageFieldAsync(hwnd, cancellationToken);
    }

    public static async Task<string?> BrowserTextInputConflictAsync(
        string? text, BrowserTypingTarget target, CancellationToken cancellationToken = default)
    {
        if (IsShortcutNotation(text ?? "")) return null;

        if (target == BrowserTypingTarget.AddressBar)
        {
            var host = CurrentTaskSiteHost();
            return "Refused: never use the browser address bar for searches or navigation during a browser task" +
                   (host.Length > 0 ? $" on {host}" : "") +
                   ". Use the site's visible search box with type_text target=\"page_field\" or open_url with a known URL; never invent search/filter URLs or type queries into the address bar.";
        }

        if (target == BrowserTypingTarget.Any)
        {
            if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero) return null;
            if (WindowTools.ForegroundHandle() != _taskBrowserHandle) return null;
            await TryAutoFocusPageFieldAsync(_taskBrowserHandle, cancellationToken);
            var anyValidation = await BrowserTypingFlow.ValidateBeforeTypingAsync(
                RealBrowserUiBackend.Instance, _taskBrowserHandle, text ?? "", target, cancellationToken);
            return anyValidation.Allowed ? null : anyValidation.Error;
        }

        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero)
        {
            return "Refused: this browser task has no dedicated task tab, so site-search/page-field typing is not allowed " +
                   "in the user's browser tab. Create the task tab with open_url or key_press 'ctrl+t' first.";
        }

        // Pre-confirmation check only when the task browser is actually foreground; when
        // the chat/confirmation dialog owns focus, the post-confirmation restoration and
        // the validation immediately before typing enforce the same rule.
        if (WindowTools.ForegroundHandle() != _taskBrowserHandle) return null;

        await TryAutoFocusPageFieldAsync(_taskBrowserHandle, cancellationToken);
        var validation = await BrowserTypingFlow.ValidateBeforeTypingAsync(
            RealBrowserUiBackend.Instance, _taskBrowserHandle, text ?? "", target, cancellationToken);
        return validation.Allowed ? null : validation.Error;
    }

    /// <summary>
    /// Reads the focused field after typing and reports where the text landed. Blocks the
    /// Enter submit for address-bar focus, wrong focus, empty/unreadable field state, or
    /// text that does not match the typed query EXACTLY (truncated or stale-plus-new text).
    /// </summary>
    internal static async Task<BrowserTypingCheck> CheckBrowserTextAfterTypingAsync(
        string? text, CancellationToken cancellationToken = default) =>
        await CheckBrowserTextAfterTypingAsync(text, BrowserTypingTarget.Any, cancellationToken);

    internal static async Task<BrowserTypingCheck> CheckBrowserTextAfterTypingAsync(
        string? text, BrowserTypingTarget target, CancellationToken cancellationToken = default)
    {
        if (IsShortcutNotation(text ?? "")) return BrowserTypingCheck.None;

        var foreground = WindowTools.ForegroundHandle();
        if (foreground == IntPtr.Zero) return BrowserTypingCheck.None;
        var window = WindowTools.FindWindowByHandle(foreground);
        if (window is null || !IsBrowserWindow(window)) return BrowserTypingCheck.None;

        var wanted = (text ?? "").Trim();
        if (wanted.Length == 0) return BrowserTypingCheck.None;

        // Give a JS-heavy search box a moment to process the injected keys before reading it.
        await Task.Delay(150, cancellationToken);

        var hwnd = target == BrowserTypingTarget.Any
            ? foreground
            : (_taskBrowserHandle != IntPtr.Zero ? _taskBrowserHandle : foreground);
        var validation = await BrowserTypingFlow.CheckBeforeEnterAsync(
            RealBrowserUiBackend.Instance, hwnd, wanted, target, cancellationToken);
        return new BrowserTypingCheck(
            !validation.Allowed, validation.Allowed ? "" : validation.Error,
            validation.FocusKind, validation.FieldValue, validation.ExactReadback, validation.FieldReadable);
    }

    /// <summary>
    /// Navigates the TASK's browser tab to <paramref name="url"/>: address bar via UI
    /// Automation (SetValue), a Ctrl+L/keyboard fallback when the element is missing,
    /// read-only or the write failed, then Enter - and returns the verification result with
    /// the window region. Returns null only when nothing was modified (the task window
    /// vanished, or activation/focus failed before any keystroke or UIA write), so the caller
    /// may still open a fresh tab. After any modification it ALWAYS returns a result: a shell
    /// launch would open another tab.
    /// </summary>
    private static async Task<(ToolResult Result, string? Region)?> TryNavigateTaskTabAsync(
        string url, Uri requestedUri, WindowTools.LocatedWindow target, int taskEpoch,
        CancellationToken cancellationToken)
    {
        var hwnd = target.Handle;

        // Pairs a result with the window region (the nullable return type distinguishes
        // "nothing modified, launch allowed" from "navigation attempted, never launch again").
        (ToolResult Result, string? Region) Done(ToolResult result) => (result, target.Region);

        ToolResult CannotFocus(string problem) => new(
            $"The task's browser tab is in the \"{target.Title}\" ({target.ProcessName}) window, but {problem}. " +
            "No new tab was opened and the user's active tab was not touched. " +
            "Activate that window (activate_window) and retry open_url.",
            Dispatched: false, NavigationVerified: false);

        // Focus the task browser first. Nothing is modified yet.
        var activation = WindowTools.ActivateWindowByHandle(hwnd);
        if (activation.StartsWith("Error", StringComparison.Ordinal) ||
            activation.Contains("kept focus elsewhere", StringComparison.OrdinalIgnoreCase))
        {
            return Done(CannotFocus("it could not be brought to the foreground"));
        }

        await Task.Delay(150, cancellationToken);
        if (WindowTools.ForegroundHandle() != hwnd)
        {
            return Done(CannotFocus("it lost the foreground before the address bar could be used"));
        }

        // The selected tab must still be the task's own tab (UIA runtime id captured at
        // adoption): do not navigate/re-adopt a different selected tab, even on a visited host.
        var selectedTabError = await SelectedTabIdentityConflictAsync(hwnd, cancellationToken);
        if (selectedTabError is not null)
        {
            return Done(new ToolResult(selectedTabError, Dispatched: false));
        }

        // Pre-navigation state, used by the verification to judge the navigation honestly.
        var titleBefore = WindowTools.TitleByHandle(hwnd);
        var addressBefore = await BrowserPageInfo.TryGetAddressBarAsync(
            hwnd, TimeSpan.FromMilliseconds(1500), cancellationToken);

        // The window may still exist while the user (or a popup) switched to a different tab
        // in it. Never type into a tab that is not the task's: forget it and let the caller
        // open a fresh task tab instead.
        // An unreadable/blank address readback is unknown, not proof of a different tab:
        // keep the remembered task URI and proceed (selected-tab identity was validated).
        if (_taskTabUri is not null && !string.IsNullOrWhiteSpace(addressBefore) &&
            !AddressEquals(addressBefore, _taskTabUri) &&
            !LooksLikeBlockedPage(addressBefore, titleBefore))
        {
            // An in-site redirect (search/filter page) is still the task tab; only a page on
            // a host this task never loaded means the user switched tabs.
            var pageUri = ParseAddressUri(addressBefore);
            if (pageUri is null || !IsTaskPageAddress(pageUri))
            {
                ForgetTaskTab();
                return null;
            }

            _taskTabUri = pageUri;
            NoteVisitedHost(pageUri);
        }

        // A task tab that was freshly created is blank. If the window now shows a real page
        // and no task URL was recorded for it, the user switched tabs - do not adopt it,
        // unless it is a host this task already loaded (an in-site redirect just landed).
        // A block page is ignored: open_url may navigate the task tab away from it.
        if (_taskTabUri is null && !string.IsNullOrWhiteSpace(addressBefore) &&
            !LooksLikeNewTabAddress(addressBefore) && !LooksLikeBlockedPage(addressBefore, titleBefore))
        {
            var pageUri = ParseAddressUri(addressBefore);
            if (pageUri is null || !IsVisitedHost(pageUri))
            {
                ForgetTaskTab();
                return null;
            }

            _taskTabUri = pageUri;
            NoteVisitedHost(pageUri);
        }

        ScreenFingerprint? baseline = null;
        try
        {
            baseline = await Task.Run(() => CaptureScreenFingerprint(target.Region), cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* verification falls back to a fresh baseline */ }

        var modified = false;
        try
        {
            // One bounded UIA write. NotFound/ReadOnly -> keyboard fallback. Failed must not
            // press Enter blind (its write may have half-succeeded or not happened at all), so
            // it takes the same Ctrl+L -> type -> read-back -> Enter path and counts as a
            // modification: no shell launch may add another tab.
            var write = await BrowserPageInfo.TrySetAddressBarAsync(
                hwnd, url, TimeSpan.FromMilliseconds(2000), cancellationToken);

            if (write is not BrowserPageInfo.AddressBarWriteResult.Set)
            {
                if (write == BrowserPageInfo.AddressBarWriteResult.Failed) modified = true;

                var focused = KeyPress("ctrl+l");
                if (focused.StartsWith("Error", StringComparison.Ordinal))
                {
                    if (modified)
                    {
                        return Done(UnverifiedReuseResult(target, url, activation,
                            "the address-bar shortcut (Ctrl+L) could not be sent"));
                    }

                    // No keystroke was actually sent: nothing changed, but the task tab is
                    // still the right place, so report it instead of opening a duplicate tab.
                    return Done(CannotFocus("the browser address-bar shortcut (Ctrl+L) could not be sent"));
                }

                modified = true;
                await Task.Delay(150, cancellationToken);
                // Never type into whatever has focus if the browser lost the foreground.
                if (WindowTools.ForegroundHandle() != hwnd)
                {
                    return Done(UnverifiedReuseResult(target, url, activation,
                        "the browser lost focus before the URL could be typed"));
                }

                var typed = TypeText(url);
                if (typed.StartsWith("Error", StringComparison.Ordinal))
                {
                    return Done(UnverifiedReuseResult(target, url, activation,
                        "typing the URL into the address bar failed"));
                }

                await Task.Delay(100, cancellationToken);
                // Recapture now that the typed URL (and any autocomplete dropdown) is on screen,
                // so the settle poll measures the page load rather than the typing.
                try
                {
                    baseline = await Task.Run(() => CaptureScreenFingerprint(target.Region), cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* keep the earlier baseline */ }

                // Read the bar back before Enter: a stale same-host path/query or a search
                // term means Enter would submit something else. The readback must match the
                // requested FULL normalized URI exactly; an unreadable bar never gets Enter.
                var landed = await BrowserPageInfo.TryGetAddressBarAsync(
                    hwnd, TimeSpan.FromMilliseconds(800), cancellationToken);
                var readback = BrowserUrlVerifier.Observe(landed, requestedUri);
                if (!readback.IsExact)
                {
                    var reason = readback.Class == BrowserAddressClass.Unknown
                        ? "the address bar could not be read back, so Enter was not pressed"
                        : $"the address bar shows \"{(landed ?? "").Replace("\"", "'")}\" instead of the exact requested URL {requestedUri}, so Enter was not pressed";
                    return Done(UnverifiedReuseResult(target, url, activation, reason));
                }
            }
            else
            {
                // Set: the bar now holds the requested URL. From here on a shell launch would
                // open an extra tab, so never fall through.
                modified = true;

                // The baseline was captured BEFORE the UIA write, and the address-bar repaint
                // alone can make the settle poll read a "change" that is not a page load.
                // Recapture it now (after the write/focus, before Enter) so the navigation is
                // measured against the page as it actually stands.
                await Task.Delay(100, cancellationToken);
                try
                {
                    baseline = await Task.Run(() => CaptureScreenFingerprint(target.Region), cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* keep the earlier baseline */ }
            }

            // Revalidate the selected task tab immediately before Enter: do not submit in a
            // different tab the user may have switched to meanwhile.
            var preEnterTabError = await SelectedTabIdentityConflictAsync(hwnd, cancellationToken);
            if (preEnterTabError is not null)
            {
                return Done(UnverifiedReuseResult(target, url, activation,
                    "the selected browser tab changed before Enter, so Enter was not pressed"));
            }

            // Final readback immediately before Enter (also covers the UIA Set path): the
            // normalized FULL URI must read back exactly; unknown/unreadable is not
            // optimistic and never gets Enter pressed.
            var preEnterReadback = await BrowserPageInfo.TryGetAddressBarAsync(
                hwnd, TimeSpan.FromMilliseconds(800), cancellationToken);
            var preEnterObservation = BrowserUrlVerifier.Observe(preEnterReadback, requestedUri);
            if (!preEnterObservation.IsExact)
            {
                var reason = preEnterObservation.Class == BrowserAddressClass.Unknown
                    ? "the address bar could not be read back immediately before Enter, so Enter was not pressed"
                    : $"the address bar showed \"{(preEnterReadback ?? "").Replace("\"", "'")}\" instead of the exact requested URL {requestedUri} immediately before Enter, so Enter was not pressed";
                return Done(UnverifiedReuseResult(target, url, activation, reason));
            }

            // Enter is its own input-lock burst (never held across the UIA call above), and it
            // must go to the browser - not to whatever took the foreground meanwhile.
            if (WindowTools.ForegroundHandle() != hwnd)
            {
                return Done(UnverifiedReuseResult(target, url, activation,
                    "the browser was no longer in the foreground when Enter had to be pressed (the URL is in its address bar but not submitted)"));
            }

            var enter = KeyPress("enter");
            modified = true;
            if (enter.StartsWith("Error", StringComparison.Ordinal))
            {
                return Done(UnverifiedReuseResult(target, url, activation,
                    "pressing Enter to load the URL failed"));
            }

            var verified = await VerifyOpenedUrlAsync(
                "", target, activation, isNew: false, requestedUri, cancellationToken,
                reusedTab: true, titleBefore: titleBefore, addressBefore: addressBefore, baseline: baseline,
                taskEpoch: taskEpoch);
            return verified;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Done(new ToolResult(
                $"{activation}\nTried to navigate the task's {target.ProcessName} tab to {url}, " +
                $"but it failed ({ex.Message}). No new tab was opened; check a screenshot before retrying.",
                Dispatched: false, NavigationVerified: false));
        }
    }

    /// <summary>
    /// Honest result for a task-tab navigation that could not be confirmed: no
    /// screen/address evidence is claimed, no new tab was opened, and the unverified result
    /// is not counted as a dispatched attempt in duplicate/retry budgets.
    /// </summary>
    private static ToolResult UnverifiedReuseResult(
        WindowTools.LocatedWindow target, string url, string activation, string problem)
    {
        return new ToolResult(
            $"{activation}\nTried to navigate the task's {target.ProcessName} tab to {url}, but {problem}. " +
            "No new tab was opened; check the page/a screenshot before retrying (a retry reuses the same tab instead of adding one).",
            Dispatched: false, NavigationVerified: false);
    }

    /// <summary>
    /// Records a browser tab the task just created or closed with the keyboard, so a later
    /// open_url navigates the task's tab instead of launching yet another one. Ctrl+T is
    /// verified against the tab state captured before the key press (the window is the one
    /// that was focused then), so a swallowed Ctrl+T never claims the user's tab; it also
    /// never abandons a live task tab in another window. Ctrl+W drops ownership when the
    /// visible tab is no longer the exact task URI (a closed task tab falls back to the
    /// user's tab) or the window closed. Other keys are ignored.
    /// </summary>
    /// <param name="foregroundBefore">Foreground window handle captured BEFORE the key press.</param>
    /// <param name="before">Tab title/address captured BEFORE the key press (null for other keys).</param>
    /// <param name="pressResultText">The key-press result, so a send failure is not trusted.</param>
    public static async Task NoteKeyPressedAsync(
        string? keys, IntPtr foregroundBefore, BrowserTabSnapshot? before,
        string? pressResultText, CancellationToken cancellationToken = default)
    {
        var taskEpoch = _taskTabEpoch;
        var combo = NormalizeKeyCombo(keys);

        if (combo == "ctrl+t")
        {
            if (pressResultText?.StartsWith("Error", StringComparison.Ordinal) == true) return;
            var window = WindowTools.FindWindowByHandle(foregroundBefore);
            if (window is null || !IsBrowserWindow(window)) return;

            // Never abandon a live task tab in another window just because Ctrl+T was pressed
            // in a different (user) browser window.
            if (_taskTabOwned && _taskBrowserHandle != IntPtr.Zero &&
                window.Handle != _taskBrowserHandle &&
                WindowTools.FindWindowByHandle(_taskBrowserHandle) is not null)
            {
                return;
            }

            await Task.Delay(500, cancellationToken);
            var after = await SnapshotBrowserTabAsync(window.Handle, cancellationToken);
            if (after is null) return;
            if (!NewTabWasCreated(before?.Address, before?.Title, after.Value.Address, after.Value.Title)) return;

            RememberTaskTab(window, taskUri: null, taskEpoch);
            await CaptureTaskTabBaselineAsync(window.Handle, cancellationToken);
            return;
        }

        if (combo == "ctrl+w")
        {
            if (pressResultText?.StartsWith("Error", StringComparison.Ordinal) == true) return;
            if (_taskBrowserHandle == IntPtr.Zero) return;

            var window = WindowTools.FindWindowByHandle(_taskBrowserHandle);
            if (window is null)
            {
                ForgetTaskTab();
                return;
            }

            // If the task tab itself was closed, the browser falls back to another tab (often
            // the user's). Compare the visible address EXACTLY with the task URI; a different
            // page - even on the same site - means ownership must be dropped. Closing a popup
            // may also land on a different page and costs an extra tab, never the user's tab.
            var address = await BrowserPageInfo.TryGetAddressBarAsync(
                window.Handle, TimeSpan.FromMilliseconds(1000), cancellationToken);
            if (_taskTabUri is not null)
            {
                if (!AddressEquals(address, _taskTabUri)) ForgetTaskTab();
            }
            else if (!string.IsNullOrWhiteSpace(address) && !LooksLikeNewTabAddress(address))
            {
                ForgetTaskTab();
            }
        }
    }

    /// <summary>A browser tab's title and address at one instant, for Ctrl+T verification.</summary>
    public readonly record struct BrowserTabSnapshot(string Title, string? Address);

    /// <summary>Captures the tab title/address of a browser window (null for non-browser windows).</summary>
    public static async Task<BrowserTabSnapshot?> SnapshotBrowserTabAsync(
        IntPtr handle, CancellationToken cancellationToken = default)
    {
        var window = WindowTools.FindWindowByHandle(handle);
        if (window is null || !IsBrowserWindow(window)) return null;
        var title = WindowTools.TitleByHandle(handle);
        var address = await BrowserPageInfo.TryGetAddressBarAsync(
            handle, TimeSpan.FromMilliseconds(1200), cancellationToken);
        return new BrowserTabSnapshot(title, address);
    }

    /// <summary>True when the key notation is Ctrl+T (a task-tab creation).</summary>
    internal static bool IsTabCreateShortcut(string? keys) => NormalizeKeyCombo(keys) == "ctrl+t";

    /// <summary>
    /// True for browser layout shortcuts (bookmarks/history sidebar or bookmarks toolbar).
    /// These are refused: reading bookmarks goes through list_bookmarks, and a task must not
    /// leave the user's browser layout changed.
    /// </summary>
    internal static bool IsLayoutShortcut(string? keys)
    {
        var combo = NormalizeKeyCombo(keys);
        return combo is "ctrl+b" or "ctrl+shift+b" or "ctrl+h";
    }

    private static string NormalizeKeyCombo(string? keys) =>
        (keys ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("control", "ctrl");

    /// <summary>
    /// Called after the agent activates a browser window: makes sure the task works in its own
    /// tab, never in a page the user already had open. When <paramref name="createTab"/> is
    /// true (the window was minimized, so the user was not working in it) a dedicated tab is
    /// created with Ctrl+T and marked as the task tab. Otherwise this only returns guidance,
    /// leaving the user's tab untouched. Returns a note to append to the activation result,
    /// or null when the activated window already is the task tab.
    /// </summary>
    public static async Task<string?> PrepareBrowserWindowForTaskAsync(
        WindowTools.LocatedWindow window, bool createTab, CancellationToken cancellationToken = default)
    {
        var taskEpoch = _taskTabEpoch;
        if (!IsBrowserWindow(window)) return null;

        var current = WindowTools.FindWindowByHandle(window.Handle);
        if (current is null) return null;

        if (_taskTabOwned && _taskBrowserHandle == current.Handle) return null;

        if (_taskTabOwned && _taskBrowserHandle != IntPtr.Zero &&
            WindowTools.FindWindowByHandle(_taskBrowserHandle) is { } taskTab)
        {
            return $"\nNote: this is NOT the task's browser tab. The task tab is in the {taskTab.ProcessName} window " +
                   $"\"{taskTab.Title}\" - work there (list_windows) and leave \"{current.Title}\" alone.";
        }

        if (!createTab)
        {
            return $"\nNote: this browser window already had a tab open, so it is NOT the task's tab. " +
                   "Do not click, type or navigate in that page. Start a dedicated task tab first: " +
                   "call key_press 'ctrl+t' in this window (or open_url for the site), then work only in that tab.";
        }

        // Nothing of the user's has been touched yet. Ctrl+T only adds a tab; if it cannot be
        // confirmed, the result below tells the model to open the URL instead of guessing.
        var focus = WindowTools.ForegroundHandle();
        if (focus != current.Handle)
        {
            return $"\nNote: the browser could not be focused, so no task tab was created. " +
                   $"Do not act in \"{current.Title}\" - call open_url for the site instead.";
        }

        var titleBefore = WindowTools.TitleByHandle(current.Handle);
        var addressBefore = await BrowserPageInfo.TryGetAddressBarAsync(
            current.Handle, TimeSpan.FromMilliseconds(1500), cancellationToken);

        // The UIA read above can take a second; make sure the browser still owns the
        // foreground so Ctrl+T cannot land in another app.
        if (WindowTools.ForegroundHandle() != current.Handle)
        {
            return $"\nNote: the browser lost focus before a task tab could be created. " +
                   $"Do not act in \"{current.Title}\" - call open_url for the site instead.";
        }

        var pressed = KeyPress("ctrl+t");
        if (pressed.StartsWith("Error", StringComparison.Ordinal))
        {
            return "\nNote: Ctrl+T could not be sent, so no task tab was created. " +
                   "Do not act in the existing tab - call open_url for the site instead.";
        }

        await Task.Delay(500, cancellationToken);
        var addressAfter = await BrowserPageInfo.TryGetAddressBarAsync(
            current.Handle, TimeSpan.FromMilliseconds(1500), cancellationToken);
        var titleAfter = WindowTools.TitleByHandle(current.Handle);

        if (!NewTabWasCreated(addressBefore, titleBefore, addressAfter, titleAfter))
        {
            return "\nWARNING: could not confirm that a new tab opened, and the page that was already open was not changed. " +
                   "Do not act in the existing tab; use open_url or key_press 'ctrl+t' again.";
        }

        RememberTaskTab(current, taskUri: null, taskEpoch);
        await CaptureTaskTabBaselineAsync(current.Handle, cancellationToken);
        return $"\nOpened a dedicated new tab for this task in the {current.ProcessName} window " +
               $"({current.Monitor}); work only in this tab. The tab that was already open was left untouched.";
    }

    /// <summary>
    /// Whether a Ctrl+T actually moved the window onto a new tab: the address bar is now blank
    /// / a new-tab page while it showed a real page before, or the title changed to a new-tab
    /// title. Two blank/new-tab states count only when the title also changed (some evidence
    /// Ctrl+T took effect); no evidence means the caller must not assume a new tab exists.
    /// </summary>
    private static bool NewTabWasCreated(
        string? addressBefore, string? titleBefore, string? addressAfter, string? titleAfter)
    {
        var afterBlank = LooksLikeNewTabAddress(addressAfter);
        var beforeBlank = LooksLikeNewTabAddress(addressBefore);
        var resolvedAfterTitle = titleAfter ?? "";

        if (afterBlank && !beforeBlank) return true;

        if (!string.Equals(titleBefore, resolvedAfterTitle, StringComparison.OrdinalIgnoreCase) &&
            (resolvedAfterTitle.Contains("new tab", StringComparison.OrdinalIgnoreCase) ||
             resolvedAfterTitle.Contains("start page", StringComparison.OrdinalIgnoreCase) ||
             resolvedAfterTitle.Contains("new homepage", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return beforeBlank && afterBlank && !string.Equals(titleBefore, titleAfter, StringComparison.Ordinal);
    }

    /// <summary>A blank / browser new-tab / home address (or an unreadable empty bar).</summary>
    private static bool LooksLikeNewTabAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return true;
        var value = address.Trim().ToLowerInvariant();
        return value.StartsWith("about:newtab", StringComparison.Ordinal) ||
               value.StartsWith("about:blank", StringComparison.Ordinal) ||
               value.StartsWith("about:home", StringComparison.Ordinal) ||
               value.StartsWith("chrome://newtab", StringComparison.Ordinal) ||
               value.StartsWith("edge://newtab", StringComparison.Ordinal);
    }

    /// <summary>
    /// Exact address comparison (host + path + query, trailing slash and fragment ignored).
    /// Used for task-tab identity: a same-host but different page (a second YouTube tab, for
    /// example) must NOT count as the task's tab.
    /// </summary>
    private static bool AddressEquals(string? address, Uri expected)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var text = address.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var actual) || actual.Host.Length == 0) return false;
        var actualKey = actual.GetLeftPart(UriPartial.Query).TrimEnd('/');
        var expectedKey = expected.GetLeftPart(UriPartial.Query).TrimEnd('/');
        return string.Equals(actualKey, expectedKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A block page, extension interstitial or network error is not a task page.</summary>
    private static bool LooksLikeBlockedPage(string? address, string? title)
    {
        var a = (address ?? "").Trim().ToLowerInvariant();
        if (a.Length > 0 &&
            (a.StartsWith("moz-extension://", StringComparison.Ordinal) ||
             a.StartsWith("chrome-extension://", StringComparison.Ordinal) ||
             a.StartsWith("edge-extension://", StringComparison.Ordinal) ||
             a.StartsWith("about:blocked", StringComparison.Ordinal) ||
             a.StartsWith("about:neterror", StringComparison.Ordinal) ||
             a.Contains("blocked", StringComparison.Ordinal)))
        {
            return true;
        }

        var t = (title ?? "").ToLowerInvariant();
        return t.Contains("page blocked", StringComparison.Ordinal) ||
               t.Contains("access denied", StringComparison.Ordinal) ||
               t.Contains("just a moment", StringComparison.Ordinal) ||
               t.Contains("attention required", StringComparison.Ordinal) ||
               t.Contains("privacy error", StringComparison.Ordinal) ||
               t.Contains("can't be reached", StringComparison.Ordinal) ||
               t.Contains("problem loading page", StringComparison.Ordinal) ||
               t.Contains("server not found", StringComparison.Ordinal);
    }

    /// <summary>Parses a readable address-bar value into a URI (null for a bare search term).</summary>
    private static Uri? ParseAddressUri(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var text = address.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri : null;
    }

    private static string BrowserDisplayName(string exePath)
    {
        var name = Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant();
        return name switch
        {
            "chrome" => "Google Chrome",
            "msedge" => "Microsoft Edge",
            "firefox" => "Mozilla Firefox",
            "brave" => "Brave",
            "opera" => "Opera",
            _ => exePath
        };
    }

    private static string BrowserFromProgId(string progId)
    {
        var p = (progId ?? "").ToLowerInvariant();
        return p.Contains("chrome") ? "chrome"
            : p.Contains("edge") || p.Contains("msedge") ? "edge"
            : p.Contains("firefox") ? "firefox"
            : p.Contains("brave") ? "brave"
            : p.Contains("opera") ? "opera"
            : p.Contains("vivaldi") ? "vivaldi"
            : p.Contains("librewolf") ? "librewolf"
            : p.Contains("waterfox") ? "waterfox"
            : p.Contains("chromium") ? "chromium"
            : p.Contains("arc") ? "arc"
            : p.Contains("yandex") ? "yandex"
            : "";
    }

    /// <summary>Finds a browser executable by key (chrome/edge/firefox/brave/opera), or null.</summary>
    public static string? FindBrowserExe(string browserKey)
    {
        var key = (browserKey ?? "").Trim().ToLowerInvariant();
        var candidates = new List<string>();

        void Add(params string[] paths)
        {
            foreach (var path in paths)
            {
                if (!string.IsNullOrWhiteSpace(path)) candidates.Add(path);
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        switch (key)
        {
            case "chrome":
            case "googlechrome":
            case "google chrome":
                Add(
                    Path.Combine(localAppData, @"Google\Chrome\Application\chrome.exe"),
                    Path.Combine(programFiles, @"Google\Chrome\Application\chrome.exe"),
                    Path.Combine(programFilesX86, @"Google\Chrome\Application\chrome.exe"));
                break;
            case "edge":
            case "msedge":
            case "microsoftedge":
            case "microsoft edge":
                Add(
                    Path.Combine(programFilesX86, @"Microsoft\Edge\Application\msedge.exe"),
                    Path.Combine(programFiles, @"Microsoft\Edge\Application\msedge.exe"),
                    Path.Combine(localAppData, @"Microsoft\Edge\Application\msedge.exe"));
                break;
            case "firefox":
            case "mozilla":
                Add(
                    Path.Combine(programFiles, @"Mozilla Firefox\firefox.exe"),
                    Path.Combine(programFilesX86, @"Mozilla Firefox\firefox.exe"),
                    Path.Combine(localAppData, @"Mozilla Firefox\firefox.exe"));
                break;
            case "brave":
                Add(
                    Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                    Path.Combine(programFiles, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                    Path.Combine(programFilesX86, @"BraveSoftware\Brave-Browser\Application\brave.exe"));
                break;
            case "opera":
                Add(Path.Combine(localAppData, @"Programs\Opera\opera.exe"));
                break;
            default:
                return null;
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* keep looking */ }
        }

        // App Paths registry fallback (handles per-user / custom installs).
        var exeName = key switch
        {
            "chrome" or "googlechrome" or "google chrome" => "chrome.exe",
            "edge" or "msedge" or "microsoftedge" or "microsoft edge" => "msedge.exe",
            "firefox" or "mozilla" => "firefox.exe",
            "brave" => "brave.exe",
            "opera" => "opera.exe",
            _ => ""
        };
        if (exeName.Length == 0) return null;

        foreach (var root in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
        {
            try
            {
                using var keyHandle = root.OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                var pathValue = keyHandle?.GetValue("") as string;
                if (!string.IsNullOrWhiteSpace(pathValue) && File.Exists(pathValue.Trim().Trim('"')))
                {
                    return pathValue.Trim().Trim('"');
                }
            }
            catch { /* keep looking */ }
        }

        return null;
    }
}
