using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace LocalAiServer.Services;

/// <summary>
/// Best-effort UI Automation read of a browser's address bar, used to verify that an
/// <c>open_url</c> actually loaded the requested site: the window title alone is weak
/// evidence (a reused browser window keeps the previous page's title while the new page
/// loads). UI Automation can block on a busy or hung browser, so every read runs behind
/// a timeout and never throws into the agent.
/// </summary>
internal static class BrowserPageInfo
{
    // AutomationIds the major browsers use for their address bar, most specific first.
    private static readonly string[] AddressBarAutomationIds =
    {
        "urlbar-input", // Firefox
        "omnibox",      // Chrome / Edge
        "addressEditBox",
        "address-bar"
    };

    /// <summary>
    /// The address bar text of the browser window <paramref name="hwnd"/>, or null when it
    /// could not be read (unknown element ids, UIA blocked/hung, no permission). Honors
    /// <paramref name="timeout"/> so a hung browser cannot stall the agent loop, and checks
    /// <paramref name="cancellationToken"/> between UIA calls; never throws.
    /// </summary>
    internal static async Task<string?> TryGetAddressBarAsync(
        IntPtr hwnd, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero) return null;
        try
        {
            return await Task.Run(() => ReadAddressBar(hwnd, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            // Timeout (UIA hung), element not found, no UIA client, cancelled: unreadable, not fatal.
            return null;
        }
    }

    private static string? ReadAddressBar(IntPtr hwnd, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return null;

            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return null;

            var element = FindAddressBarElement(root, hwnd, cancellationToken);
            if (element is null) return null;

            if (cancellationToken.IsCancellationRequested) return null;
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) && pattern is ValuePattern value)
            {
                var text = (value.Current.Value ?? "").Trim();
                if (text.Length > 0) return text;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    // Chrome/Edge/Firefox expose their address bar near the top of the browser chrome.
    // Walking only that shallow, non-Document part of the tree is fast even when the open
    // page has a huge website UIA tree (YouTube etc.), where a single FindAll(Descendants)
    // over ids could block and time out -> address "Unknown".
    private const int MaxAddressBarNodes = 1200;
    private const int MaxAddressBarDepth = 16;

    /// <summary>
    /// The address-bar element of the browser window, returned even when its value is empty
    /// (a new tab's address bar holds no text). Walks the browser chrome breadth-first,
    /// skipping page Document subtrees (which can be enormous and are not browser chrome),
    /// matches the known browser AutomationIds first, then falls back to a wide Edit/ComboBox
    /// in the window's top chrome band that supports ValuePattern. Honors cancellation between
    /// UIA calls; the caller's timeout still bounds the whole read.
    /// </summary>
    private static AutomationElement? FindAddressBarElement(
        AutomationElement root, IntPtr hwnd, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return null;

        AutomationElement? fallback = null;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        while (queue.Count > 0 && visited < MaxAddressBarNodes)
        {
            if (cancellationToken.IsCancellationRequested) return null;
            var (current, depth) = queue.Dequeue();
            visited++;

            ControlType? controlType = null;
            try { controlType = current.Current.ControlType; }
            catch { continue; }

            // Page content lives under a Document element. Never descend into it: it is
            // large, changes constantly and any edit field there is a site field, not the
            // address bar.
            if (controlType == ControlType.Document) continue;

            string automationId = "";
            try { automationId = current.Current.AutomationId ?? ""; }
            catch { /* keep looking */ }

            var idMatches = AddressBarAutomationIds.Any(id =>
                string.Equals(id, automationId, StringComparison.OrdinalIgnoreCase)) ||
                automationId.Contains("urlbar", StringComparison.OrdinalIgnoreCase) ||
                automationId.Contains("omnibox", StringComparison.OrdinalIgnoreCase);
            var canBeBar = idMatches ||
                           controlType == ControlType.Edit || controlType == ControlType.ComboBox;
            var hasValue = canBeBar && HasValuePattern(current);

            if (hasValue && idMatches) return current;
            if (fallback is null && hasValue &&
                IsLikelyAddressBarCandidate(current, controlType, hwnd, cancellationToken))
            {
                fallback = current;
            }

            if (depth >= MaxAddressBarDepth) continue;
            AutomationElement? child;
            try { child = TreeWalker.ControlViewWalker.GetFirstChild(current); }
            catch { child = null; }
            while (child is not null)
            {
                if (cancellationToken.IsCancellationRequested) return null;
                queue.Enqueue((child, depth + 1));
                try { child = TreeWalker.ControlViewWalker.GetNextSibling(child); }
                catch { child = null; }
            }
        }

        return fallback;
    }

    private static bool HasValuePattern(AutomationElement element)
    {
        try
        {
            return element.TryGetCurrentPattern(ValuePattern.Pattern, out var raw) && raw is ValuePattern;
        }
        catch
        {
            return false; // unavailable on this element
        }
    }

    /// <summary>
    /// Fallback recognition for a browser whose address bar uses an unknown AutomationId:
    /// an Edit/ComboBox in the top chrome band, not inside page content, spanning a
    /// meaningful part of the window width (the omnibox/urlbar, not a bookmark or toolbar
    /// button). Page Document descendants are skipped before this is called.
    /// </summary>
    private static bool IsLikelyAddressBarCandidate(
        AutomationElement element, ControlType? controlType, IntPtr hwnd,
        CancellationToken cancellationToken)
    {
        if (controlType != ControlType.Edit && controlType != ControlType.ComboBox)
        {
            return false;
        }

        var windowRect = WindowTools.TryGetWindowRect(hwnd);
        if (windowRect is null || windowRect.Value.Width <= 0 || windowRect.Value.Height <= 0)
        {
            return false;
        }
        System.Windows.Rect rect;
        try { rect = element.Current.BoundingRectangle; }
        catch { return false; }
        if (rect.IsEmpty || rect.Width < Math.Max(120, windowRect.Value.Width * 0.22) ||
            rect.Height < 12)
        {
            return false;
        }

        var window = windowRect.Value;
        var topBand = Math.Min(200, Math.Max(80, window.Height * 0.22));
        if (rect.Top < window.Top - 6 || rect.Top > window.Top + topBand) return false;
        if (rect.Left < window.Left - 6 || rect.Right > window.Right + 6) return false;
        if (cancellationToken.IsCancellationRequested) return false;

        // The bar must not be inside a page Document subtree (a site search field low in
        // the top band is still page content). We already skip Documents while walking,
        // but keep the check defensive for callers that pass a candidate directly.
        try
        {
            AutomationElement? parent = TreeWalker.ControlViewWalker.GetParent(element);
            for (var depth = 0; parent is not null && depth < 24; depth++)
            {
                if (cancellationToken.IsCancellationRequested) return false;
                if (parent.Current.ControlType == ControlType.Document) return false;
                if (parent.Current.NativeWindowHandle == hwnd.ToInt32()) break;
                parent = TreeWalker.ControlViewWalker.GetParent(parent);
            }
        }
        catch { /* fall through: the caller already skipped Documents */ }

        return true;
    }

    /// <summary>Outcome of writing a URL into a browser's address bar.</summary>
    internal enum AddressBarWriteResult
    {
        /// <summary>The value was set and reads back as the requested URL.</summary>
        Set,
        /// <summary>No address-bar element was found (unknown ids, UIA blocked, no permission).</summary>
        NotFound,
        /// <summary>The address bar exists but is read-only (kiosk/locked-down browser).</summary>
        ReadOnly,
        /// <summary>The element was found but the write failed or did not read back as the URL.</summary>
        Failed
    }

    /// <summary>
    /// Writes <paramref name="url"/> into the address bar of browser window <paramref name="hwnd"/>
    /// via UI Automation (SetFocus + ValuePattern.SetValue) so the EXISTING tab navigates
    /// instead of a shell launch opening another tab. The readback decides the result: Set
    /// only when the value, normalized (case-insensitive, scheme/trailing slash stripped),
    /// equals the requested URL; a stale same-host value is Failed.
    /// Every UIA call stays behind Task.Run + <paramref name="timeout"/> and this never
    /// throws; the caller falls back to the keyboard when the element is missing/read-only
    /// and when the write failed.
    /// </summary>
    internal static async Task<AddressBarWriteResult> TrySetAddressBarAsync(
        IntPtr hwnd, string url, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(url)) return AddressBarWriteResult.Failed;
        try
        {
            return await Task.Run(() => WriteAddressBar(hwnd, url, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            // Timeout (UIA hung), no UIA client, cancelled, element vanished: the write did
            // not complete - report it as failed, never throw into the agent.
            return AddressBarWriteResult.Failed;
        }
    }

    private static AddressBarWriteResult WriteAddressBar(
        IntPtr hwnd, string url, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return AddressBarWriteResult.Failed;

            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return AddressBarWriteResult.NotFound;

            var element = FindAddressBarElement(root, hwnd, cancellationToken);
            if (element is null) return AddressBarWriteResult.NotFound;

            if (cancellationToken.IsCancellationRequested) return AddressBarWriteResult.Failed;
            if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) || pattern is not ValuePattern value)
            {
                return AddressBarWriteResult.NotFound;
            }

            if (cancellationToken.IsCancellationRequested) return AddressBarWriteResult.Failed;
            bool readOnly;
            try { readOnly = value.Current.IsReadOnly; }
            catch { return AddressBarWriteResult.Failed; }
            if (readOnly) return AddressBarWriteResult.ReadOnly;

            if (cancellationToken.IsCancellationRequested) return AddressBarWriteResult.Failed;
            // Focus before writing so the value is committed in the browser's own UI thread;
            // a focus failure is tolerated (SetValue below is what decides).
            try { element.SetFocus(); } catch { /* keep going: SetValue may still work */ }

            if (cancellationToken.IsCancellationRequested) return AddressBarWriteResult.Failed;
            try { value.SetValue(url); }
            catch { return AddressBarWriteResult.Failed; }

            if (cancellationToken.IsCancellationRequested) return AddressBarWriteResult.Failed;
            string read;
            try { read = (value.Current.Value ?? "").Trim(); }
            catch { return AddressBarWriteResult.Failed; }

            return AddressBarValueLooksLikeUrl(read, url)
                ? AddressBarWriteResult.Set
                : AddressBarWriteResult.Failed;
        }
        catch
        {
            return AddressBarWriteResult.Failed;
        }
    }

    /// <summary>
    /// Whether <paramref name="value"/> is the requested <paramref name="url"/> after
    /// normalization (case-insensitive, scheme and one trailing slash stripped). A value that
    /// merely contains the requested host is NOT a match: a stale same-host URL (the previous
    /// page of the same site) must read as <see cref="AddressBarWriteResult.Failed"/> so the
    /// caller retries through the keyboard instead of pressing Enter on an unverified bar.
    /// </summary>
    internal static bool AddressBarValueLooksLikeUrl(string? value, string url)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return string.Equals(
            NormalizeAddressBarText(value),
            NormalizeAddressBarText(url),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Shared full-URI comparison (scheme and one trailing slash stripped) used by the
    /// address-bar writer/readback and by URL verification throughout the agent.</summary>
    internal static bool AddressBarValueMatches(string? value, string url) =>
        AddressBarValueLooksLikeUrl(value, url);

    /// <summary>
    /// Address-bar value without its scheme and one trailing slash, trimmed and lowercased,
    /// so "https://example.com/" and "example.com" compare equal.
    /// </summary>
    internal static string NormalizeAddressBarText(string? text)
    {
        var value = (text ?? "").Trim();
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) value = value[(scheme + 3)..];
        if (value.EndsWith("/", StringComparison.Ordinal)) value = value[..^1];
        return value.ToLowerInvariant();
    }

    /// <summary>
    /// Whether <paramref name="address"/> is the same site as <paramref name="expected"/>:
    /// null when the address is blank/unreadable or names no usable host (unknown), true
    /// when the hosts are equal (after stripping "www."/"m."/"ww2."/"mobile.") or one is a
    /// subdomain of the other (a redirect from a subdomain to its parent, or a site's
    /// music./video. host), false when it clearly points elsewhere. Only hosts are compared -
    /// a query or path that happens to carry the site name is not evidence that the
    /// requested site loaded.
    /// </summary>
    internal static bool? AddressMatches(string? address, Uri expected)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;

        var expectedHost = NormalizeHost(expected.Host);
        // A very short expected host would match far too much by suffix ("co.uk", a typo).
        if (expectedHost.Length < 4) return null;

        var text = address.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            // A bare search term ("cat videos", "weather") or a single word is not a host to
            // compare: an address bar can hold a query being typed, which says nothing about
            // the page, so this is unknown (null), not a mismatch.
            var firstSegment = text;
            var slash = firstSegment.IndexOf('/');
            if (slash >= 0) firstSegment = firstSegment[..slash];
            if (text.IndexOfAny(new[] { ' ', '\t', '\r', '\n' }) >= 0 || !firstSegment.Contains('.'))
            {
                return null;
            }

            text = "https://" + text;
        }

        // Not parseable as a URL (a search term, "about:newtab", ...): no host to compare.
        if (!Uri.TryCreate(text, UriKind.Absolute, out var actual)) return null;

        var actualHost = NormalizeHost(actual.Host);
        if (actualHost.Length == 0) return null;
        if (string.Equals(actualHost, expectedHost, StringComparison.OrdinalIgnoreCase)) return true;

        // A subdomain (music.youtube.com for youtube.com) is still the requested site, and a
        // redirect from a subdomain to its parent (m. -> apex) still landed on the site; a
        // different page of the site is not evidence of it (no query/path matching).
        return actualHost.EndsWith("." + expectedHost, StringComparison.OrdinalIgnoreCase) ||
               expectedHost.EndsWith("." + actualHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Lowercase host with any leading mobile/web prefix ("www.", "m.", "ww2.",
    /// "mobile.") stripped in a loop, so variants like "www.m.example.com" and
    /// "m.example.com" compare equal.
    /// </summary>
    private static string NormalizeHost(string? host)
    {
        var value = (host ?? "").Trim().ToLowerInvariant();
        string[] prefixes = { "www.", "m.", "ww2.", "mobile." };
        var stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (var prefix in prefixes)
            {
                if (value.Length > prefix.Length &&
                    value.StartsWith(prefix, StringComparison.Ordinal))
                {
                    value = value[prefix.Length..];
                    stripped = true;
                    break;
                }
            }
        }
        return value;
    }

    // ---------------------------------------------------------------------------------
    // Focus / tab helpers for agent typing and task-tab cleanup.
    // ---------------------------------------------------------------------------------

    /// <summary>Where keyboard text will land inside a browser window.</summary>
    internal enum BrowserFocusKind
    {
        /// <summary>Could not tell (UIA unavailable, an unusual control, another window).</summary>
        Unknown,
        /// <summary>The browser's own address bar (typing a query there runs a web search).</summary>
        AddressBar,
        /// <summary>An editable field in the page, typically the site's search box.</summary>
        PageField,
        /// <summary>The page/document itself (no editable field focused).</summary>
        Page
    }

    /// <summary>The focused element's kind and, for an editable element, its current value.</summary>
    internal readonly record struct BrowserFocus(BrowserFocusKind Kind, string? Value);

    /// <summary>
    /// Best-effort UIA read of what currently has keyboard focus in browser window
    /// <paramref name="hwnd"/>. Used before/after agent typing so a URL is not typed into a
    /// site's search box and a site query is not typed into the address bar (a web search),
    /// and so a field that dropped the first characters ("Konosuba" -> "uba") is caught
    /// before Enter is pressed. Never throws; bounded by <paramref name="timeout"/>.
    /// </summary>
    internal static async Task<BrowserFocus?> TryGetFocusAsync(
        IntPtr hwnd, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero) return null;
        try
        {
            return await Task.Run(() => ReadFocus(hwnd, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Scores how likely a visible editable control is the page's search/query field.
    /// Search/query names/ids score highest, followed by controls near the top of the
    /// window with a usable width. Returns -1 for unusable rectangles.
    /// </summary>
    internal static int ScoreSearchFieldCandidate(
        string? name, string? automationId, string? helpText,
        int windowTop, int windowHeight, System.Windows.Rect bounds)
    {
        if (bounds.IsEmpty || bounds.Width < 40 || bounds.Height < 16) return -1;
        var label = ((name ?? "") + " " + (automationId ?? "") + " " + (helpText ?? "")).ToLowerInvariant();
        var score = 0;
        if (label.Contains("search", StringComparison.Ordinal) ||
            label.Contains("query", StringComparison.Ordinal) ||
            label.Contains("keyword", StringComparison.Ordinal) ||
            label.Contains("filter", StringComparison.Ordinal) ||
            label.Contains("find", StringComparison.Ordinal))
        {
            score += 100;
        }
        var relativeTop = bounds.Top - windowTop;
        if (relativeTop < Math.Min(windowHeight * 0.35, 360)) score += 35;
        if (relativeTop < Math.Min(windowHeight * 0.20, 220)) score += 10;
        if (bounds.Width >= 120) score += 15;
        return score;
    }

    /// <summary>
    /// Best-effort focus of the page's visible search field via UI Automation when the
    /// model asked to type into a site field but no readable page field is focused yet
    /// (e.g. a click slightly missed on tighter browser chrome). Only edits inside a
    /// page Document are considered; browser address-bar/toolbar controls are excluded,
    /// and focus is reported successful only when the focused element re-reads as a
    /// readable PageField. Never throws; bounded by timeout.
    /// </summary>
    internal static async Task<bool> TryFocusLikelyPageFieldAsync(
        IntPtr hwnd, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            return await Task.Run(() => FocusLikelyPageField(hwnd, cancellationToken))
                .WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool FocusLikelyPageField(IntPtr hwnd, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return false;
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return false;

            var windowRect = root.Current.BoundingRectangle;
            if (windowRect.IsEmpty || windowRect.Width <= 0 || windowRect.Height <= 0) return false;

            var condition = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
            AutomationElementCollection elements;
            try { elements = root.FindAll(TreeScope.Descendants, condition); }
            catch { return false; }

            AutomationElement? best = null;
            var bestScore = -1;
            var bestTop = double.MaxValue;
            var scanned = 0;
            foreach (AutomationElement element in elements)
            {
                if (cancellationToken.IsCancellationRequested) return false;
                if (++scanned > 300) break;
                try
                {
                    if (element.Current.IsOffscreen) continue;
                    if (element.Current.IsPassword) continue;
                    var controlType = element.Current.ControlType;
                    if (controlType != ControlType.Edit && controlType != ControlType.ComboBox) continue;
                    var rect = element.Current.BoundingRectangle;
                    if (!HasPageDocumentAncestor(element, cancellationToken)) continue;
                    if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var raw) || raw is not ValuePattern valuePattern) continue;
                    if (valuePattern.Current.IsReadOnly) continue;

                    var score = ScoreSearchFieldCandidate(
                        element.Current.Name, element.Current.AutomationId, element.Current.HelpText,
                        (int)Math.Round(windowRect.Top), (int)Math.Round(windowRect.Height), rect);
                    if (score < 45) continue;
                    if (score > bestScore || (score == bestScore && rect.Top < bestTop))
                    {
                        best = element;
                        bestScore = score;
                        bestTop = rect.Top;
                    }
                }
                catch
                {
                    // Skip stale/unreadable elements and keep looking.
                }
            }

            if (best is null) return false;
            cancellationToken.ThrowIfCancellationRequested();
            try { best.SetFocus(); }
            catch { return false; }
            Thread.Sleep(80);
            cancellationToken.ThrowIfCancellationRequested();
            var focused = ReadFocus(hwnd, cancellationToken);
            return focused is { Kind: BrowserFocusKind.PageField } && focused.Value.Value is not null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasPageDocumentAncestor(AutomationElement element, CancellationToken cancellationToken)
    {
        AutomationElement? current = element;
        for (var depth = 0; current is not null && depth < 30; depth++)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            try
            {
                if (current.Current.ControlType == ControlType.Document) return true;
            }
            catch { return false; }
            try { current = TreeWalker.ControlViewWalker.GetParent(current); }
            catch { return false; }
        }
        return false;
    }

    /// <summary>
    /// Prefers UI Automation ValuePattern.SetValue on the currently focused field, followed
    /// by exact readback. Returns CanSet=false when no editable ValuePattern is available
    /// (the caller then uses the bounded keyboard fallback); ReadOnly=true refuses input.
    /// </summary>
    internal static async Task<BrowserFieldWriteResult> TrySetFocusedValueAsync(
        IntPtr hwnd, string value, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero)
        {
            return new BrowserFieldWriteResult(false, false, false, null, "no target window");
        }
        try
        {
            return await Task.Run(() => SetFocusedValue(hwnd, value, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancellation must stop typing, never fall through to the keyboard fallback.
            throw;
        }
        catch
        {
            return new BrowserFieldWriteResult(false, false, false, null, "UI Automation unavailable or timed out");
        }
    }

    private static BrowserFieldWriteResult SetFocusedValue(
        IntPtr hwnd, string value, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            AutomationElement? focused;
            try { focused = AutomationElement.FocusedElement; }
            catch { return new BrowserFieldWriteResult(false, false, false, null, "focused element unavailable"); }
            if (focused is null || !BelongsToWindow(focused, hwnd, cancellationToken))
            {
                return new BrowserFieldWriteResult(false, false, false, null, "focused element is not in the target window");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!focused.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) ||
                pattern is not ValuePattern valuePattern)
            {
                return new BrowserFieldWriteResult(false, false, false, null, "no ValuePattern on focused element");
            }

            bool readOnly;
            try { readOnly = valuePattern.Current.IsReadOnly; }
            catch { return new BrowserFieldWriteResult(false, false, false, null, "read-only state unavailable"); }
            if (readOnly)
            {
                return new BrowserFieldWriteResult(true, true, false, null, "focused field is read-only");
            }

            cancellationToken.ThrowIfCancellationRequested();
            try { valuePattern.SetValue(value); }
            catch (Exception ex)
            {
                return new BrowserFieldWriteResult(true, false, false, null, ex.Message);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string readback;
            try { readback = valuePattern.Current.Value ?? ""; }
            catch { return new BrowserFieldWriteResult(true, false, false, null, "readback failed"); }
            var applied = string.Equals(readback, value, StringComparison.Ordinal);
            return new BrowserFieldWriteResult(true, false, applied, readback, applied ? null : "readback did not match exactly");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BrowserFieldWriteResult(false, false, false, null, ex.Message);
        }
    }

    private static BrowserFocus? ReadFocus(IntPtr hwnd, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return null;
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return null;

            if (cancellationToken.IsCancellationRequested) return null;
            AutomationElement? focused;
            try { focused = AutomationElement.FocusedElement; }
            catch { return null; }
            if (focused is null || !BelongsToWindow(focused, hwnd, cancellationToken)) return null;

            var kind = BrowserFocusKind.Unknown;
            AutomationElement? current = focused;
            for (var depth = 0; current is not null && depth < 24; depth++)
            {
                if (cancellationToken.IsCancellationRequested) return null;

                string automationId;
                try { automationId = current.Current.AutomationId ?? ""; }
                catch { automationId = ""; }
                if (AddressBarAutomationIds.Any(id =>
                        string.Equals(id, automationId, StringComparison.OrdinalIgnoreCase)))
                {
                    kind = BrowserFocusKind.AddressBar;
                    break;
                }

                if (depth == 0)
                {
                    try
                    {
                        var controlType = current.Current.ControlType;
                        if (controlType == ControlType.Edit || controlType == ControlType.ComboBox)
                        {
                            kind = BrowserFocusKind.PageField;
                        }
                        else if (controlType == ControlType.Document)
                        {
                            kind = BrowserFocusKind.Page;
                        }
                    }
                    catch { /* keep Unknown */ }
                }

                try { current = TreeWalker.ControlViewWalker.GetParent(current); }
                catch { break; }
            }

            if (kind == BrowserFocusKind.Unknown) return null;

            string? value = null;
            try
            {
                if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) &&
                    pattern is ValuePattern valuePattern)
                {
                    value = valuePattern.Current.Value ?? "";
                }
            }
            catch { /* focus kind is still useful without its value */ }

            return new BrowserFocus(kind, value);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="element"/> sits inside the top-level window <paramref name="hwnd"/>.</summary>
    private static bool BelongsToWindow(
        AutomationElement element, IntPtr hwnd, CancellationToken cancellationToken)
    {
        var target = hwnd.ToInt32();
        AutomationElement? current = element;
        for (var depth = 0; current is not null && depth < 32; depth++)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            try
            {
                if (current.Current.NativeWindowHandle == target) return true;
            }
            catch { return false; }

            try { current = TreeWalker.ControlViewWalker.GetParent(current); }
            catch { return false; }
        }
        return false;
    }

    /// <summary>
    /// The screen rectangle of a browser window's page content (below the tab strip, address
    /// bar and bookmarks toolbar). Clicking outside it hits browser chrome.
    /// </summary>
    internal readonly record struct PageContentBounds(int Left, int Top, int Right, int Bottom)
    {
        public bool IsEmpty => Right <= Left || Bottom <= Top;

        public bool Contains(int x, int y) =>
            !IsEmpty && x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    /// <summary>
    /// Best-effort UIA read of where the page content of browser window <paramref name="hwnd"/>
    /// starts and ends, used with point/ancestor classification to refuse clicks on the
    /// browser's own chrome (tab strip, bookmarks toolbar, address bar). Null means UIA
    /// could not read the bounds: the chrome policy then treats unknown targets in the top
    /// chrome band conservatively as chrome (refused), not as automatically allowed. Honors
    /// <paramref name="timeout"/> so a hung browser cannot stall the agent; never throws
    /// (except cancellation). Results are cached briefly against the window rectangle so the
    /// pre- and post-confirmation checks of one click share a scan unless the window moved.
    /// </summary>
    internal static async Task<PageContentBounds?> TryGetPageContentBoundsAsync(
        IntPtr hwnd, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero) return null;
        var currentWindowRect = WindowTools.TryGetWindowRect(hwnd);

        lock (PageBoundsCacheLock)
        {
            if (_pageBoundsHwnd == hwnd &&
                _pageBoundsWindowRect == currentWindowRect &&
                _pageBoundsCached is { } cached &&
                DateTime.UtcNow - _pageBoundsAtUtc <= PageBoundsCacheTtl)
            {
                return cached;
            }
        }

        try
        {
            var bounds = await Task.Run(() => ReadPageContentBounds(hwnd, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
            if (bounds is { } found)
            {
                lock (PageBoundsCacheLock)
                {
                    _pageBoundsHwnd = hwnd;
                    _pageBoundsWindowRect = currentWindowRect;
                    _pageBoundsAtUtc = DateTime.UtcNow;
                    _pageBoundsCached = found;
                }
            }
            return bounds;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Invalidates cached/inferred page bounds after a window move/resize/state or layout change.</summary>
    internal static void InvalidatePageContentBoundsCache()
    {
        lock (PageBoundsCacheLock)
        {
            _pageBoundsCached = null;
            _pageBoundsHwnd = IntPtr.Zero;
            _pageBoundsWindowRect = null;
            _pageBoundsAtUtc = DateTime.MinValue;
        }
    }

    /// <summary>
    /// Classifies the UI Automation element at screen point (x,y) inside browser window
    /// hwnd: Page for a Document/page content, Chrome for tab strip/address bar/bookmark
    /// controls, Unknown when UIA cannot tell. Never throws; bounded by timeout.
    /// </summary>
    internal static async Task<BrowserPointClassification> TryClassifyPointAsync(
        IntPtr hwnd, int x, int y, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero)
        {
            return new BrowserPointClassification(BrowserPointClass.Unknown, "no target window");
        }
        try
        {
            return await Task.Run(() => ClassifyPoint(hwnd, x, y, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new BrowserPointClassification(BrowserPointClass.Unknown, "cancelled");
        }
        catch
        {
            return new BrowserPointClassification(BrowserPointClass.Unknown, "UI Automation unavailable");
        }
    }

    private static BrowserPointClassification ClassifyPoint(
        IntPtr hwnd, int x, int y, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new BrowserPointClassification(BrowserPointClass.Unknown, "cancelled");
            }
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null)
            {
                return new BrowserPointClassification(BrowserPointClass.Unknown, "window unavailable");
            }
            AutomationElement? element;
            try { element = AutomationElement.FromPoint(new System.Windows.Point(x, y)); }
            catch { element = null; }
            if (element is null || !BelongsToWindow(element, hwnd, cancellationToken))
            {
                return new BrowserPointClassification(BrowserPointClass.Unknown, "point element not in target window");
            }

            AutomationElement? current = element;
            string? editInChrome = null;
            for (var depth = 0; current is not null && depth < 24; depth++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return new BrowserPointClassification(BrowserPointClass.Unknown, "cancelled");
                }

                ControlType controlType;
                try { controlType = current.Current.ControlType; }
                catch { controlType = null!; }
                string automationId;
                string name;
                try { automationId = current.Current.AutomationId ?? ""; }
                catch { automationId = ""; }
                try { name = current.Current.Name ?? ""; }
                catch { name = ""; }

                if (controlType == ControlType.Document)
                {
                    return new BrowserPointClassification(BrowserPointClass.Page, "page document/content");
                }
                if (AddressBarAutomationIds.Any(id =>
                        string.Equals(id, automationId, StringComparison.OrdinalIgnoreCase)) ||
                    automationId.Contains("urlbar", StringComparison.OrdinalIgnoreCase) ||
                    automationId.Contains("omnibox", StringComparison.OrdinalIgnoreCase))
                {
                    return new BrowserPointClassification(BrowserPointClass.Chrome, "address bar");
                }
                if (controlType == ControlType.TabItem)
                {
                    return new BrowserPointClassification(BrowserPointClass.Chrome, "tab strip");
                }
                var lowerName = name.ToLowerInvariant();
                var lowerId = automationId.ToLowerInvariant();
                if (lowerId.Contains("bookmark", StringComparison.Ordinal) ||
                    lowerName.Contains("bookmark", StringComparison.Ordinal) ||
                    lowerId is "tabstoolbar" or "nav-bar" or "toolbarbuttons" or "urlbar" ||
                    lowerName is "back" or "forward" or "reload" or "home" or "bookmarks toolbar" or "bookmarks")
                {
                    return new BrowserPointClassification(BrowserPointClass.Chrome, "browser toolbar/bookmark control");
                }
                if (controlType == ControlType.ToolBar && ToolbarLooksLikeChrome(current))
                {
                    return new BrowserPointClassification(BrowserPointClass.Chrome, "browser toolbar");
                }
                if (controlType == ControlType.Edit || controlType == ControlType.ComboBox)
                {
                    editInChrome ??= "edit control";
                }

                try { current = TreeWalker.ControlViewWalker.GetParent(current); }
                catch { break; }
            }

            // An Edit without a page Document ancestor is only treated as page content by
            // the conservative top-band rule in the policy; leave it Unknown here.
            if (editInChrome is not null)
            {
                return new BrowserPointClassification(BrowserPointClass.Unknown,
                    "edit control without a page Document ancestor");
            }
            return new BrowserPointClassification(BrowserPointClass.Unknown, "no page document/chrome marker");
        }
        catch
        {
            return new BrowserPointClassification(BrowserPointClass.Unknown, "classification failed");
        }
    }

    private static readonly object PageBoundsCacheLock = new();
    private static readonly TimeSpan PageBoundsCacheTtl = TimeSpan.FromMilliseconds(700);
    private static IntPtr _pageBoundsHwnd;
    private static System.Drawing.Rectangle? _pageBoundsWindowRect;
    private static DateTime _pageBoundsAtUtc;
    private static PageContentBounds? _pageBoundsCached;

    private static PageContentBounds? ReadPageContentBounds(
        IntPtr hwnd, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return null;
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return null;

            var window = root.Current.BoundingRectangle;
            if (window.IsEmpty || window.Width <= 1 || window.Height <= 1) return null;
            var windowRight = window.Left + window.Width;
            var windowBottom = window.Top + window.Height;

            // Firefox names the pane that holds the page; its rect is exactly the content
            // area (below the tab strip, nav bar and bookmarks toolbar).
            if (cancellationToken.IsCancellationRequested) return null;
            var panel = root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "tabbrowser-tabpanels"));
            if (panel is not null)
            {
                System.Windows.Rect panelRect;
                try { panelRect = panel.Current.BoundingRectangle; }
                catch { panelRect = System.Windows.Rect.Empty; }

                if (!panelRect.IsEmpty && panelRect.Width > 1 && panelRect.Height > 1)
                {
                    var left = (int)Math.Round(Math.Max(panelRect.Left, window.Left));
                    var top = (int)Math.Round(Math.Max(panelRect.Top, window.Top));
                    var right = (int)Math.Round(Math.Min(panelRect.Left + panelRect.Width, windowRight));
                    var bottom = (int)Math.Round(Math.Min(panelRect.Top + panelRect.Height, windowBottom));
                    var bounds = new PageContentBounds(left, top, right, bottom);
                    if (!bounds.IsEmpty) return bounds;
                }
            }

            // Other browsers (Chrome/Edge/Brave): the page begins below the address bar and
            // the bookmarks toolbar (if shown). Browser chrome always lives in a narrow band
            // at the very top of the window; a toolbar deeper in the page is page content.
            var chromeBandBottom = window.Top + Math.Min(window.Height * 0.3, 260);
            var topBound = window.Top;
            System.Windows.Rect addressBarRect = System.Windows.Rect.Empty;
            if (cancellationToken.IsCancellationRequested) return null;
            var addressBar = FindAddressBarElement(root, hwnd, cancellationToken);
            if (addressBar is not null)
            {
                try { addressBarRect = addressBar.Current.BoundingRectangle; }
                catch { addressBarRect = System.Windows.Rect.Empty; }

                // A page form can carry the same automation id (in Chromium an element's
                // automation id is its HTML id), so only a field in the chrome band counts.
                if (addressBarRect.IsEmpty ||
                    addressBarRect.Top > chromeBandBottom ||
                    addressBarRect.Top < window.Top ||
                    addressBarRect.Height > 120)
                {
                    addressBarRect = System.Windows.Rect.Empty;
                }
                else
                {
                    topBound = Math.Max(topBound, addressBarRect.Top + addressBarRect.Height);
                }
            }

            if (cancellationToken.IsCancellationRequested) return null;
            var toolbars = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar));
            foreach (AutomationElement toolbar in toolbars)
            {
                if (cancellationToken.IsCancellationRequested) return null;
                System.Windows.Rect rect;
                try { rect = toolbar.Current.BoundingRectangle; }
                catch { continue; }
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;

                // Chrome rows span (nearly) the whole window and sit in the top band.
                if (rect.Width < window.Width * 0.6) continue;
                if (rect.Top < window.Top || rect.Top > chromeBandBottom) continue;

                // Only rows above the address bar (tab strip) or a known bookmarks/nav
                // toolbar count as chrome. A full-width ARIA toolbar inside the page does
                // not, so the page header/search/filter above it stays clickable.
                var isAboveAddressBar = !addressBarRect.IsEmpty && rect.Top <= addressBarRect.Top;
                var chromeName = ToolbarLooksLikeChrome(toolbar);
                if (!isAboveAddressBar && !chromeName) continue;

                topBound = Math.Max(topBound, rect.Top + rect.Height);
            }

            var pageTop = (int)Math.Round(Math.Min(topBound, chromeBandBottom));
            pageTop = (int)Math.Round(Math.Min(pageTop, windowBottom));
            var pageLeft = (int)Math.Round(window.Left);
            var pageRight = (int)Math.Round(windowRight);
            var pageBottom = (int)Math.Round(windowBottom);
            var page = new PageContentBounds(pageLeft, pageTop, pageRight, pageBottom);
            return page.IsEmpty ? null : page;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Whether a toolbar is a known browser-chrome row (bookmarks/navigation).</summary>
    private static bool ToolbarLooksLikeChrome(AutomationElement toolbar)
    {
        try
        {
            var id = (toolbar.Current.AutomationId ?? "").ToLowerInvariant();
            var name = (toolbar.Current.Name ?? "").ToLowerInvariant();
            return id is "personaltoolbar" or "placestoolbar" or "bookmarksbar" or
                       "bookmarks-bar" or "nav-bar" or "tabstoolbar"
                || id.Contains("bookmark", StringComparison.Ordinal)
                || name.Contains("bookmark", StringComparison.Ordinal)
                || name.Contains("bookmarks bar", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>A browser tab found through UIA: its title, UIA runtime id, selection state and strip position.</summary>
    internal readonly record struct BrowserTab(
        string Name, int[] RuntimeId, bool Selected, int Index, double Left);

    /// <summary>Best-effort browser page load state for wait readiness checks.</summary>
    internal enum BrowserLoadState
    {
        /// <summary>The browser chrome did not expose a recognizable stop/reload state.</summary>
        Unknown,
        /// <summary>A visible stop/cancel-loading control or busy tab was found.</summary>
        Loading,
        /// <summary>A visible reload control was found (the page is not loading).</summary>
        Loaded
    }

    /// <summary>
    /// Best-effort UIA read of whether the browser window <paramref name="hwnd"/> is still
    /// loading its page. Firefox/Chrome/Edge swap the reload toolbar button for a stop
    /// button while loading; tab items may also expose a busy/loading ItemStatus. Never
    /// throws; bounded by <paramref name="timeout"/>; Unknown when no reliable signal exists
    /// (the wait loop then falls back to screen stability).
    /// </summary>
    internal static async Task<BrowserLoadState> TryGetLoadStateAsync(
        IntPtr hwnd, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero) return BrowserLoadState.Unknown;
        try
        {
            return await Task.Run(() => ReadLoadState(hwnd, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            return BrowserLoadState.Unknown;
        }
    }

    private static BrowserLoadState ReadLoadState(IntPtr hwnd, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return BrowserLoadState.Unknown;
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return BrowserLoadState.Unknown;

            System.Windows.Rect windowRect;
            try { windowRect = root.Current.BoundingRectangle; }
            catch { return BrowserLoadState.Unknown; }
            if (windowRect.IsEmpty || windowRect.Width <= 0 || windowRect.Height <= 0)
            {
                return BrowserLoadState.Unknown;
            }

            var chromeBandBottom = windowRect.Top + Math.Min(100, windowRect.Height * 0.20);
            var foundReload = false;

            AutomationElementCollection toolbars;
            try
            {
                toolbars = root.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar));
            }
            catch { return BrowserLoadState.Unknown; }

            foreach (AutomationElement toolbar in toolbars)
            {
                if (cancellationToken.IsCancellationRequested) return BrowserLoadState.Unknown;
                System.Windows.Rect toolbarRect;
                try { toolbarRect = toolbar.Current.BoundingRectangle; }
                catch { continue; }
                if (toolbarRect.IsEmpty || toolbarRect.Width <= 0 || toolbarRect.Height <= 0) continue;
                if (toolbarRect.Top < windowRect.Top - 2 || toolbarRect.Top > chromeBandBottom) continue;
                // Browser navigation toolbars are short rows (about 36-48 px); a taller
                // region in the top band is page content (a site header), never chrome.
                if (toolbarRect.Height > 64) continue;
                // Page toolbars (site headers/navigation) are narrower/lower; browser chrome
                // rows span most of the window in the very top band.
                if (toolbarRect.Width < windowRect.Width * 0.5) continue;

                AutomationElementCollection buttons;
                try
                {
                    buttons = toolbar.FindAll(
                        TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                }
                catch { continue; }

                var scanned = 0;
                foreach (AutomationElement button in buttons)
                {
                    if (cancellationToken.IsCancellationRequested) return BrowserLoadState.Unknown;
                    if (++scanned > 80) break;

                    bool offscreen;
                    try { offscreen = button.Current.IsOffscreen; }
                    catch { continue; }
                    if (offscreen) continue;

                    System.Windows.Rect rect;
                    try { rect = button.Current.BoundingRectangle; }
                    catch { continue; }
                    if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;
                    if (rect.Top < windowRect.Top - 2 || rect.Top > chromeBandBottom) continue;

                    string name, id, help;
                    try { name = button.Current.Name ?? ""; } catch { name = ""; }
                    try { id = button.Current.AutomationId ?? ""; } catch { id = ""; }
                    try { help = button.Current.HelpText ?? ""; } catch { help = ""; }
                    var lowerName = name.Trim().ToLowerInvariant();
                    var lowerId = id.Trim().ToLowerInvariant();
                    var combined = $"{lowerName} {lowerId} {help.ToLowerInvariant()}";

                    // Require an explicit stop-loading signal: a bare "Stop" button can
                    // be in a page header toolbar, so only the well-known browser stop
                    // button ids/names (or "stop loading"/"cancel loading" text) count.
                    if (lowerId is "stop-button" or "stop" || lowerId.Contains("stop-loading") ||
                        lowerName is "stop loading" || lowerName == "stop loading this page" ||
                        combined.Contains("stop loading") ||
                        combined.Contains("cancel loading"))
                    {
                        return BrowserLoadState.Loading;
                    }
                    if (lowerId is "reload-button" or "reload" ||
                        lowerName is "reload" or "reload this page" or "reload page" ||
                        lowerId.Contains("reload"))
                    {
                        foundReload = true;
                    }
                }
            }

            // Some browsers expose a busy/loading state on the tab item instead.
            AutomationElementCollection tabs;
            try
            {
                tabs = root.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            }
            catch { tabs = null!; }
            if (tabs is not null)
            {
                foreach (AutomationElement tab in tabs)
                {
                    if (cancellationToken.IsCancellationRequested) return BrowserLoadState.Unknown;
                    System.Windows.Rect rect;
                    try { rect = tab.Current.BoundingRectangle; }
                    catch { continue; }
                    if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;
                    if (rect.Top < windowRect.Top - 2 || rect.Top > windowRect.Top + 96) continue;

                    string status;
                    try { status = (tab.Current.ItemStatus ?? "").ToLowerInvariant(); }
                    catch { status = ""; }
                    if (status.Contains("load") || status.Contains("busy"))
                    {
                        return BrowserLoadState.Loading;
                    }
                }
            }

            return foundReload ? BrowserLoadState.Loaded : BrowserLoadState.Unknown;
        }
        catch
        {
            return BrowserLoadState.Unknown;
        }
    }

    /// <summary>
    /// Best-effort UIA enumeration of the browser tab strip of <paramref name="hwnd"/>, in
    /// left-to-right order. Only tab items in the browser chrome (top ~100 px of the window)
    /// are returned, so a tab widget inside the page is ignored. Null when UIA could not read
    /// the window; an empty list when the browser exposes no tab items (fullscreen, unknown
    /// browser).
    /// </summary>
    internal static async Task<IReadOnlyList<BrowserTab>?> TryGetTabsAsync(
        IntPtr hwnd, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero) return null;
        try
        {
            return await Task.Run(() => ReadTabs(hwnd, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<BrowserTab>? ReadTabs(IntPtr hwnd, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return null;
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return null;

            var windowRect = root.Current.BoundingRectangle;
            if (windowRect.IsEmpty || windowRect.Height <= 0) return null;

            var items = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            var found = new List<BrowserTab>();
            foreach (AutomationElement item in items)
            {
                if (cancellationToken.IsCancellationRequested) return null;

                System.Windows.Rect rect;
                try { rect = item.Current.BoundingRectangle; }
                catch { continue; }
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;

                // Browser tabs live in the chrome at the very top of the window. Anything
                // lower is a tab control inside the page and must never be closed as a tab.
                var topOffset = rect.Top - windowRect.Top;
                if (topOffset < 0 || topOffset > 100) continue;

                var selected = false;
                try
                {
                    if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) &&
                        pattern is SelectionItemPattern selection)
                    {
                        selected = selection.Current.IsSelected;
                    }
                }
                catch { /* selection state is optional */ }

                string name;
                try { name = item.Current.Name ?? ""; }
                catch { name = ""; }

                int[] runtimeId;
                try { runtimeId = item.GetRuntimeId() ?? Array.Empty<int>(); }
                catch { runtimeId = Array.Empty<int>(); }

                found.Add(new BrowserTab(name, runtimeId, selected, 0, rect.Left));
            }

            if (found.Count == 0) return found;
            return found
                .OrderBy(t => t.Left)
                .Select((t, index) => t with { Index = index })
                .ToList();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Selects the browser tab described by <paramref name="tab"/> through UIA. The caller
    /// must verify the selection (see <see cref="TryGetTabsAsync"/>) before sending Ctrl+W:
    /// a select that did not take effect would close the active tab instead.
    /// </summary>
    internal static async Task<bool> TrySelectTabAsync(
        IntPtr hwnd, BrowserTab tab, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            return await Task.Run(() => SelectTab(hwnd, tab, cancellationToken))
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private static bool SelectTab(IntPtr hwnd, BrowserTab tab, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return false;
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return false;

            var items = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            var candidates = new List<AutomationElement>();
            foreach (AutomationElement item in items)
            {
                if (cancellationToken.IsCancellationRequested) return false;
                try
                {
                    var rect = item.Current.BoundingRectangle;
                    var windowRect = root.Current.BoundingRectangle;
                    var topOffset = rect.Top - windowRect.Top;
                    if (!rect.IsEmpty && rect.Width > 0 && rect.Height > 0 &&
                        topOffset >= 0 && topOffset <= 100)
                    {
                        candidates.Add(item);
                    }
                }
                catch { /* skip a vanished tab */ }
            }

            if (candidates.Count == 0) return false;
            candidates = candidates.OrderBy(e =>
            {
                try { return e.Current.BoundingRectangle.Left; }
                catch { return double.MaxValue; }
            }).ToList();

            AutomationElement? target = null;
            if (tab.RuntimeId.Length > 0)
            {
                target = candidates.FirstOrDefault(e =>
                {
                    try { return e.GetRuntimeId().SequenceEqual(tab.RuntimeId); }
                    catch { return false; }
                });
            }

            if (target is null && tab.Name.Length > 0)
            {
                var nameMatches = candidates
                    .Where(e => string.Equals(SafeName(e), tab.Name, StringComparison.Ordinal))
                    .ToList();
                if (nameMatches.Count == 1) target = nameMatches[0];
            }

            if (target is null && tab.Index >= 0 && tab.Index < candidates.Count)
            {
                target = candidates[tab.Index];
            }

            if (target is null) return false;
            if (cancellationToken.IsCancellationRequested) return false;
            if (!target.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) ||
                pattern is not SelectionItemPattern selection)
            {
                return false;
            }

            selection.Select();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SafeName(AutomationElement element)
    {
        try { return element.Current.Name ?? ""; }
        catch { return ""; }
    }
}
