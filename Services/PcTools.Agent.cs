using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    private static string? _taskBrowserProcess;
    private static bool _taskTabOwned;
    private static Uri? _taskTabUri;
    private static int _taskTabEpoch;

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
    private readonly record struct TaskPageAttempt(int Id, string Title, string Url, int Count);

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
        ForgetTaskTab();
        ForgetLayoutToggles();
        ResetTaskPageHistory();
    }

    /// <summary>Clears the task's page history (Clear button or a brand-new task session).</summary>
    internal static void ResetTaskPageHistory()
    {
        lock (TaskPageAttemptsLock)
        {
            TaskPageAttempts.Clear();
            _nextTaskPageAttemptId = 1;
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
        _taskBrowserProcess = null;
        _taskTabOwned = false;
        _taskTabUri = null;
        TaskVisitedHosts.Clear();
        TaskTabBaseline.Clear();
        _taskTabBaselineCaptured = false;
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
        if (LayoutToggles.Count > 20)
        {
            LayoutToggles.RemoveRange(0, LayoutToggles.Count - 20);
        }
    }

    /// <summary>Discards recorded layout toggles without replaying them (a new task starts).</summary>
    private static void ForgetLayoutToggles() => LayoutToggles.Clear();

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
    /// address bar) instead of the page. A real task had coordinates left over from an earlier
    /// zoomed screenshot; the zoom had been cleared, so they mapped to the top of the window
    /// and one click opened an unrelated "HP Detect My Device" bookmark, derailing the task.
    /// The page rectangle comes from UI Automation; when it cannot be read the click is allowed
    /// (a legitimate click must not be blocked by an unreadable browser).
    /// </summary>
    internal static async Task<string?> BrowserChromeConflictAtPointAsync(
        int x, int y, CancellationToken cancellationToken = default)
    {
        var window = WindowTools.FindWindowAtPoint(x, y);
        if (window is null || !IsBrowserWindow(window)) return null;

        // Cheap pre-check: browser chrome lives in a narrow band at the top of the window.
        // A point well below that band is page content, so skip the UIA scan entirely.
        if (WindowTools.TryGetWindowRect(window.Handle) is { } rect)
        {
            var chromeBandBottom = rect.Top + Math.Min(rect.Height * 0.3, 360);
            if (y > chromeBandBottom) return null;
        }

        var bounds = await BrowserPageInfo.TryGetPageContentBoundsAsync(
            window.Handle, TimeSpan.FromMilliseconds(1500), cancellationToken);
        if (bounds is null || bounds.Value.IsEmpty) return null;
        if (bounds.Value.Contains(x, y)) return null;

        return "Refused: that point is on the browser's own chrome (tab strip, bookmarks/address bar), " +
               "not on the page. Clicking there changes tabs/bookmarks/settings and derails the task. " +
               "If the coordinates came from an earlier zoomed (crop_*) screenshot, that zoom is no longer active: " +
               "take a fresh screenshot (crop_* for a small target) and pass the same crop_* values with click_at. " +
               "Use open_url or key_press for navigation instead of clicking browser controls.";
    }

    /// <summary>
    /// Reads the task window's active tab and refuses input when it is no longer the task's
    /// page (the user switched tabs in that same window, or the task tab was closed). The
    /// remembered task URI is compared EXACTLY (host+path+query), so another tab of the same
    /// site does not pass.
    /// </summary>
    private static async Task<string?> TaskTabPageConflictAsync(
        IntPtr windowHandle, CancellationToken cancellationToken)
    {
        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero || windowHandle != _taskBrowserHandle)
        {
            return null;
        }

        var address = await BrowserPageInfo.TryGetAddressBarAsync(
            windowHandle, TimeSpan.FromMilliseconds(1500), cancellationToken);

        // Unreadable is unknown, not a mismatch: a busy browser must not make every later
        // click look like a foreign tab. A readable different page is still refused below.
        if (string.IsNullOrWhiteSpace(address)) return null;

        // A block/error page is not a user page: closing it (ctrl+w) or clicking/typing on it
        // is safe, and the task tab underneath is still ours.
        if (LooksLikeBlockedPage(address, WindowTools.TitleByHandle(windowHandle))) return null;

        if (_taskTabUri is not null)
        {
            if (!AddressEquals(address, _taskTabUri))
            {
                // The page may have redirected itself (search URL -> browse/filter URL) or the
                // site changed its canonical path after the address was read. A page on a host
                // this task already loaded is still the task tab; re-adopt it instead of
                // refusing every later click/type (which made the model open extra tabs).
                var pageUri = ParseAddressUri(address);
                if (pageUri is not null && IsTaskPageAddress(pageUri))
                {
                    _taskTabUri = pageUri;
                    NoteVisitedHost(pageUri);
                    return null;
                }

                return "Refused: the task's browser window is now showing a different tab/page, not the task tab. " +
                       "Activate the task tab or create a new one (open_url / key_press 'ctrl+t') before clicking or typing.";
            }
            return null;
        }

        // A freshly created task tab is blank; a real page means the user switched tabs.
        if (!string.IsNullOrWhiteSpace(address) && !LooksLikeNewTabAddress(address))
        {
            return "Refused: the task's browser tab is showing a page this task did not open. " +
                   "Activate the task tab or create a new one (open_url / key_press 'ctrl+t') before clicking or typing.";
        }
        return null;
    }

    /// <summary>
    /// Refreshes the task tab's last-known address after an agent action navigated it (a
    /// bookmark click, a page link, a search). This lets open_url tell the task's tab apart
    /// from a different tab the user switched to in the same window. Only the CURRENT
    /// foreground window is recorded, and only when it is the task tab.
    /// </summary>
    public static async Task NoteTaskTabAddressAsync(
        IntPtr foregroundHandle, CancellationToken cancellationToken = default)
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

        var address = await BrowserPageInfo.TryGetAddressBarAsync(
            foregroundHandle, TimeSpan.FromMilliseconds(1000), cancellationToken);
        if (string.IsNullOrWhiteSpace(address)) return; // blank/unreadable: keep what we know
        if (taskEpoch != _taskTabEpoch) return;          // task ended/cleared meanwhile

        // An ad-block/extension/net-error page is not a navigation of the task page. Keep the
        // previous task URI so closing the popup (ctrl+w) returns ownership to the real tab.
        // Use the ledger's narrow test here too: a legitimate URL containing "blocked" must
        // not be mistaken for a block page.
        var title = WindowTools.TitleByHandle(foregroundHandle);
        var pageUri = ParseAddressUri(address);
        if (pageUri is null || IsBlockedTaskPageAttempt(pageUri, title)) return;

        // If the user switched this window to a page on a site the task never loaded while
        // the click settled, that page is theirs: do not adopt it (the tab guard would then
        // trust it) and do not write it into the model-facing page history.
        if (!IsTaskPageAddress(pageUri)) return;

        // Only a page CHANGE is a new attempt; re-reading the same address after a click that
        // did not navigate must not inflate the history. The whole URI (including a fragment)
        // is the identity: SPA/card navigation can change only the fragment.
        var previousKey = _taskTabUri is null ? "" : TaskPageKey(_taskTabUri);
        var currentKey = TaskPageKey(pageUri);
        var changed = previousKey.Length == 0 ||
                      !string.Equals(previousKey, currentKey, StringComparison.OrdinalIgnoreCase);
        if (changed) RecordTaskPageAttempt(title, pageUri);

        _taskTabUri = pageUri;
        NoteVisitedHost(pageUri);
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
                if (!newWindow)
                {
                    return OpenUrlCore(url);
                }

                // Default browser + new window: resolve the default browser's exe when
                // it is a known one so --new-window actually takes effect.
                var exe = FindBrowserExe(BrowserFromProgId(EnvironmentProbe.DefaultBrowserProgId()));
                if (exe is not null)
                {
                    return LaunchBrowserCore(exe, url, newWindow: true,
                        $"Opened {uri} in a new {BrowserDisplayName(exe)} window (the default browser).");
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

    private static (string Text, int? Pid, string? ProcessHint) LaunchBrowserCore(string exePath, string url, bool newWindow, string successMessage)
    {
        // Firefox uses single-dash switches (-new-window/-new-tab); Chromium browsers use
        // double-dash. A wrong flag would be treated as a URL and open a tab instead.
        var exeName = Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant();
        var newWindowFlag = exeName == "firefox" ? "-new-window " : "--new-window ";
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            Arguments = (newWindow ? newWindowFlag : "") + "\"" + url.Replace("\"", "%22") + "\""
        };

        var process = Process.Start(startInfo);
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

        string? image = null;
        string shotNote;
        try
        {
            var shot = await TakeScreenshotAsync(located.Region);
            image = shot.ImageDataUri;
            shotNote = "A screenshot of that monitor is attached - verify the app/page from it before acting.";
        }
        catch (Exception ex)
        {
            shotNote = $"Taking a screenshot of that monitor failed ({ex.Message}).";
        }

        var intro = isNew
            ? $"Located new window \"{located.Title}\" ({located.ProcessName}) on {located.Monitor}."
            : $"No new window appeared within 4 seconds; located the existing \"{located.Title}\" ({located.ProcessName}) window on {located.Monitor}.";
        var text = $"{launchedText}\n{intro} {activation} {shotNote} Coordinates from that screenshot use region=\"{located.Region}\". This shows only that monitor.";
        return (new ToolResult(text, image), located.Region);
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
        var (settleElapsed, settled, sawChange) = await WaitForPageSettleAsync(
            located.Region, TimeSpan.FromSeconds(6), cancellationToken, unchangedExitAfter: null, baseline: baseline);
        if (!settled)
        {
            // One bounded extra settle poll for a slow first paint. Exactly one retry, and
            // never a navigation retry: the open itself is not repeated (that would leave
            // two tabs loading). Elapsed accumulates so the report stays factual.
            var (extraElapsed, extraSettled, extraSawChange) = await WaitForPageSettleAsync(
                located.Region, TimeSpan.FromSeconds(3), cancellationToken, unchangedExitAfter: null, baseline: baseline);
            settleElapsed += extraElapsed;
            settled = extraSettled;
            // Combine, do not overwrite: evidence from either poll counts as a visible change.
            if (extraSawChange == true || sawChange == true) sawChange = true;
            else if (sawChange is null) sawChange = extraSawChange;
        }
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
            return (new ToolResult(goneText, null), located.Region);
        }

        var address = await BrowserPageInfo.TryGetAddressBarAsync(
            located.Handle, TimeSpan.FromMilliseconds(1500), cancellationToken);
        var match = BrowserPageInfo.AddressMatches(address, requestedUri);
        // The located window's own title, not whatever is foreground now (another app may
        // have taken focus while the page loaded); the foreground title is only a fallback,
        // and only because the window itself was just confirmed to still exist.
        var titleAfter = WindowTools.TitleByHandle(located.Handle);
        if (titleAfter.Length == 0) titleAfter = WindowTools.ForegroundTitle();

        var seconds = settleElapsed.TotalSeconds.ToString("0.#");
        var shownAddress = (address ?? "").Replace("\"", "'");
        var shownTitle = (titleAfter.Length > 0 ? titleAfter : titleAtLocate).Replace("\"", "'");

        // One settle sentence for every branch, so no result claims both that the page
        // settled and that it is still loading. It is built from settled AND the observed
        // screen change, so "already stable" and "could not be observed" never read as a
        // successful load.
        var settleClause = sawChange == false
            ? $"the screen stayed stable after {seconds}s (no visible change)"
            : sawChange is null
                ? $"the screen could not be observed after {seconds}s (check the screenshot)"
                : settled
                    ? $"the screen stopped changing after {seconds}s"
                    : $"the screen was still changing after {seconds}s (it may still be loading - wait before reading results)";

        // A readable address bar that clearly points elsewhere outranks a title change or a
        // settle (a reused window keeps its old title, and a blank/new tab also settles):
        // the report must not present that open as verified.
        var addressOk = match != false;

        // Remember the task tab only for a genuinely new window, or for the window the launch
        // actually changed. A different page, a redirect to a login/consent host, or an
        // unchanged/unreadable window is NOT adopted: it may be the user's own window, so
        // later navigations must not steer into it.
        var taskUri = ParseAddressUri(address) ?? requestedUri;
        var processOk = IsBrowserProcess(located.ProcessName) ||
                        (!string.IsNullOrWhiteSpace(expectedProcess) &&
                         ProcessNameMatches(located.ProcessName, expectedProcess));
        var exact = AddressLooksLikeRequested(address, requestedUri);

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
            // page redirected. An unchanged address means the launch did not add a tab here.
            adoptsTab = !string.Equals(
                (address ?? "").Trim(), snapshotAddressBefore.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        else if (sameBefore && snapshotAddressBefore is null)
        {
            // The before-address was unreadable/blank: only adopt on an exact requested-URL
            // match, so a failed launch cannot adopt the user's existing page.
            adoptsTab = match == true && exact;
        }
        else
        {
            adoptsTab = isNew || (match == true && exact);
        }

        var adoptedTaskTab = rememberAsTaskTab && processOk && adoptsTab;
        if (adoptedTaskTab)
        {
            RememberTaskTab(located, taskUri, taskEpoch);
            await CaptureTaskTabBaselineAsync(located.Handle, cancellationToken);
        }
        else if (reusedTab && addressOk && (taskEpoch < 0 || taskEpoch == _taskTabEpoch))
        {
            _taskTabUri = taskUri;
            NoteVisitedHost(taskUri);
        }

        var verification = match switch
        {
            true => $"The address bar shows \"{shownAddress}\", matching the requested URL, and {settleClause}.",
            false => $"WARNING: the address bar shows \"{shownAddress}\", which does NOT match the requested {requestedUri} - {settleClause}. " +
                     "The page may not have loaded: do not treat this site as open - retry open_url once or check the screenshot.",
            _ => $"The window title is \"{shownTitle}\" and {settleClause} " +
                 "(the address bar could not be read, so confirm from the screenshot that this is the requested site)."
        };

        string? image = null;
        string shotNote;
        try
        {
            var shot = await TakeScreenshotAsync(located.Region);
            image = shot.ImageDataUri;
            shotNote = "A screenshot of that monitor is attached - verify the app/page from it before acting.";
        }
        catch (Exception ex)
        {
            shotNote = $"Taking a screenshot of that monitor failed ({ex.Message}).";
        }

        // Preamble: a reused tab reports the in-place navigation only when the address bar
        // confirmed it; an address bar that points elsewhere must not read as navigated, so
        // that branch says the navigation was only tried. The launch path keeps its locate
        // wording. The address/settle verification sentence is identical for both.
        var preamble = reusedTab
            ? addressOk
                ? $"Navigated the task's {located.ProcessName} tab to {requestedUri} (reused the task tab; no new tab was opened)."
                : $"Tried to navigate the task's {located.ProcessName} tab to {requestedUri} (no new tab was opened)."
            : launchedText;
        var intro = reusedTab
            ? ""
            : rememberAsTaskTab && !adoptedTaskTab
                ? $"Opened {requestedUri} in the running {located.ProcessName} window \"{located.Title}\" on {located.Monitor}, " +
                  "but could not verify this as the task's own tab (the window's address did not change or could not be read). " +
                  "Do not click or type there - call open_url again or key_press 'ctrl+t' to create a dedicated task tab."
                : isNew
                    ? $"Opened the task's tab in new window \"{located.Title}\" ({located.ProcessName}) on {located.Monitor}."
                    : $"Opened the task's tab in the running \"{located.Title}\" ({located.ProcessName}) window on {located.Monitor} (the user's existing tab was not used).";
        var text = $"{preamble}{(intro.Length > 0 ? "\n" + intro : "")} {activation} {verification} {shotNote} Coordinates from that screenshot use region=\"{located.Region}\". This shows only that monitor.";

        // Navigation is judged against the state BEFORE the open: the title changed, or the
        // address bar clearly pointed elsewhere before and now names the requested host (a
        // same-title page still navigated). The launch path has no pre-navigation address, so
        // this is exactly the previous title comparison there.
        var titleBase = reusedTab
            ? (string.IsNullOrWhiteSpace(titleBefore) ? titleAtLocate : titleBefore)
            : titleAtLocate;
        var navigated = (!string.IsNullOrEmpty(titleBase) &&
                         !string.Equals(titleBase, titleAfter, StringComparison.Ordinal)) ||
                        (reusedTab &&
                         BrowserPageInfo.AddressMatches(addressBefore, requestedUri) == false &&
                         match == true);

        // Pages opened/navigated through open_url belong in the same attempted-page ledger
        // as pages reached by clicking a card. Record only a verified adoption/reuse, never
        // an unverified launch that may have landed on the user's existing page.
        string pageHistory = "";
        if ((adoptedTaskTab || (reusedTab && addressOk && (match == true || navigated))) &&
            (taskEpoch < 0 || taskEpoch == _taskTabEpoch))
        {
            RecordTaskPageAttempt(titleAfter, taskUri);
            var historyText = DescribeTaskPageAttempts();
            if (historyText.Length > 0) pageHistory = "\n\n" + historyText;
        }

        return (new ToolResult(
            text + pageHistory, image,
            ScreenChanged: addressOk == false ? false : sawChange,
            Navigated: navigated && addressOk,
            PageTitle: titleAfter,
            Settled: settled), located.Region);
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
        NoteVisitedHost(taskUri);
    }

    /// <summary>Records a host the task has loaded, so later in-site redirects are recognized.</summary>
    private static void NoteVisitedHost(Uri? uri)
    {
        var host = NormalizeVisitedHost(uri?.Host);
        if (host.Length > 0) TaskVisitedHosts.Add(host);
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

        static string Format(TaskPageAttempt attempt)
        {
            var label = attempt.Title.Length > 0 ? attempt.Title : attempt.Url;
            if (label.Length > 52) label = label[..49] + "...";
            if (attempt.Count > 1) label += $" (opened {attempt.Count}x)";
            return $"#{attempt.Id} {label}";
        }

        const string prefix = "Task page history (already opened, oldest first; do not retry a listed page): ";
        var parts = attempts.Select(Format).ToArray();
        var full = prefix + string.Join(" | ", parts);
        if (full.Length <= 420) return full;

        // Preserve the earliest pages and the most recent ones; the stable ids make the gap
        // explicit instead of silently renumbering the entries the model already saw.
        var headCount = Math.Min(6, parts.Length);
        var tailCount = Math.Min(3, Math.Max(0, parts.Length - headCount));
        var selected = parts.Take(headCount)
            .Concat(new[] { "…" })
            .Concat(parts.Skip(Math.Max(headCount, parts.Length - tailCount)))
            .ToArray();
        var bounded = prefix + string.Join(" | ", selected);
        return bounded.Length <= 420 ? bounded : bounded[..417] + "...";
    }

    /// <summary>
    /// Captures the tab strip the first time the task tab is adopted (its own tab plus the
    /// tabs the user already had open). Leftover tabs are the ones that appear AFTER this
    /// snapshot, so a user tab on a site the task later visits is never closed.
    /// </summary>
    private static async Task CaptureTaskTabBaselineAsync(
        IntPtr handle, CancellationToken cancellationToken = default)
    {
        if (_taskTabBaselineCaptured || handle == IntPtr.Zero) return;
        var tabs = await BrowserPageInfo.TryGetTabsAsync(
            handle, TimeSpan.FromSeconds(2), cancellationToken);
        if (tabs is null) return; // unreadable: leave uncaptured and do not clean up later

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
    internal readonly record struct BrowserTypingCheck(bool BlockSubmit, string Note)
    {
        public static readonly BrowserTypingCheck None = new(false, "");
    }

    /// <summary>
    /// Refuses typing that is certain to go to the wrong field: a full URL into the page/site
    /// search box (which can never navigate there), or a plain search query into the browser
    /// address bar (which runs a web search instead of the site's search). Best-effort: when
    /// UIA cannot tell what is focused, the text is allowed unchanged. Call only with plain
    /// text (not shortcut notation) in the task's browser tab.
    /// </summary>
    public static async Task<string?> BrowserTextInputConflictAsync(
        string? text, CancellationToken cancellationToken = default)
    {
        if (IsShortcutNotation(text ?? "")) return null;
        if (!_taskTabOwned || _taskBrowserHandle == IntPtr.Zero) return null;

        var foreground = WindowTools.ForegroundHandle();
        if (foreground != _taskBrowserHandle) return null;

        var focus = await BrowserPageInfo.TryGetFocusAsync(
            foreground, TimeSpan.FromMilliseconds(1500), cancellationToken);
        if (focus is null) return null;

        var isUrl = LooksLikeUrlText(text);
        if (isUrl && focus.Value.Kind is BrowserPageInfo.BrowserFocusKind.PageField or BrowserPageInfo.BrowserFocusKind.Page)
        {
            return "Refused: the focused field is the page/site search box, not the browser address bar. " +
                   "A URL typed there will not navigate (and a site search box will never find an http:// address). " +
                   "Use open_url to load the URL in the task tab instead.";
        }

        if (!isUrl && focus.Value.Kind == BrowserPageInfo.BrowserFocusKind.AddressBar)
        {
            return "Refused: the browser address bar is focused. Text typed there runs a WEB SEARCH, not this site's own " +
                   "search box. Click the site's search field first (take a screenshot to find it) or use open_url with the " +
                   "site's own search URL.";
        }

        return null;
    }

    /// <summary>
    /// Reads the focused field after typing and reports where the text landed. Blocks the
    /// Enter submit when the text went to the address bar (a web search) or the field value
    /// does not contain the typed text (a real log showed "Konosuba" arriving as "uba"), so a
    /// wrong query is not submitted and mistaken for "no results".
    /// </summary>
    internal static async Task<BrowserTypingCheck> CheckBrowserTextAfterTypingAsync(
        string? text, CancellationToken cancellationToken = default)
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

        var focus = await BrowserPageInfo.TryGetFocusAsync(
            foreground, TimeSpan.FromMilliseconds(1500), cancellationToken);
        if (focus is null) return BrowserTypingCheck.None;

        var isUrl = LooksLikeUrlText(wanted);
        if (focus.Value.Kind == BrowserPageInfo.BrowserFocusKind.AddressBar)
        {
            if (!isUrl)
            {
                return new BrowserTypingCheck(true,
                    "The text went into the browser ADDRESS BAR, which runs a web search - not the site's search box. " +
                    "Enter was NOT pressed. Take a screenshot, click the site's own search field, then retype; " +
                    "for a site search URL use open_url instead.");
            }

            return new BrowserTypingCheck(false,
                "Note: the URL is only in the address bar; open_url is the reliable way to load a site. " +
                "Check the address from the screenshot before Enter/changing anything.");
        }

        if (focus.Value.Kind == BrowserPageInfo.BrowserFocusKind.PageField &&
            focus.Value.Value is { Length: > 0 } fieldValue)
        {
            var landed = fieldValue.Contains(wanted, StringComparison.OrdinalIgnoreCase) ||
                         NormalizeFieldText(fieldValue).Contains(
                             NormalizeFieldText(wanted), StringComparison.OrdinalIgnoreCase);
            if (!landed)
            {
                return new BrowserTypingCheck(true,
                    $"WARNING: the focused field shows \"{ShortenField(fieldValue)}\" instead of \"{ShortenField(wanted)}\" - " +
                    "the first characters may have been dropped. Enter was NOT pressed. Select all (ctrl+a) and retype " +
                    "once, or use open_url; do not submit this truncated text.");
            }
        }

        return BrowserTypingCheck.None;
    }

    private static bool LooksLikeUrlText(string? text)
    {
        var value = (text ?? "").TrimStart();
        return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeFieldText(string? value) =>
        string.Join(" ", (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Trim()
            .ToLowerInvariant();

    private static string ShortenField(string? value)
    {
        var text = (value ?? "").Replace("\"", "'").Trim();
        return text.Length <= 80 ? text : text[..77] + "...";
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
            "Activate that window (activate_window) and retry open_url.");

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

        // Pre-navigation state, used by the verification to judge the navigation honestly.
        var titleBefore = WindowTools.TitleByHandle(hwnd);
        var addressBefore = await BrowserPageInfo.TryGetAddressBarAsync(
            hwnd, TimeSpan.FromMilliseconds(1500), cancellationToken);

        // The window may still exist while the user (or a popup) switched to a different tab
        // in it. Never type into a tab that is not the task's: forget it and let the caller
        // open a fresh task tab instead.
        if (_taskTabUri is not null && !AddressEquals(addressBefore, _taskTabUri) &&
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

                // Read the bar back before Enter: a stale value or a search term means Enter
                // would submit something else. An unreadable bar (null) is the documented
                // limitation and still presses Enter.
                var landed = await BrowserPageInfo.TryGetAddressBarAsync(
                    hwnd, TimeSpan.FromMilliseconds(800), cancellationToken);
                if (BrowserPageInfo.AddressMatches(landed, requestedUri) == false)
                {
                    return Done(UnverifiedReuseResult(target, url, activation,
                        $"the URL did not land in the address bar (it shows \"{(landed ?? "").Replace("\"", "'")}\"), so Enter was not pressed"));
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
                $"but it failed ({ex.Message}). No new tab was opened; check a screenshot before retrying."));
        }
    }

    /// <summary>
    /// Honest result for a task-tab navigation that modified the browser but could not be
    /// confirmed: no screen/address evidence is claimed, and the model is told no new tab was
    /// opened.
    /// </summary>
    private static ToolResult UnverifiedReuseResult(
        WindowTools.LocatedWindow target, string url, string activation, string problem)
    {
        return new ToolResult(
            $"{activation}\nTried to navigate the task's {target.ProcessName} tab to {url}, but {problem}. " +
            "No new tab was opened; check the page/a screenshot before retrying (a retry reuses the same tab instead of adding one).");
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
                   "Do not click or type in it - call open_url for the site (it opens a dedicated tab) or key_press 'ctrl+t' again.";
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

    /// <summary>
    /// Whether the readable address bar shows the same host AND path as the requested URL.
    /// Query strings are ignored (tracking/playlist parameters are added by sites), while a
    /// redirect to another host or a different page (login/consent) does not match.
    /// </summary>
    private static bool AddressLooksLikeRequested(string? address, Uri requested)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var text = address.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var actual) || actual.Host.Length == 0) return false;
        var actualPath = actual.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var requestedPath = requested.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return string.Equals(actualPath, requestedPath, StringComparison.OrdinalIgnoreCase);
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
