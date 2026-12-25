using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

// ---------------------------------------------------------------------------------
// Browser URL / navigation verification (5.2)
// ---------------------------------------------------------------------------------

/// <summary>
/// Address-bar comparison state: unreadable/unknown is never treated as a match, and a
/// same-site redirect is kept distinct from an exact requested-URL match.
/// </summary>
internal enum BrowserAddressClass
{
    Unknown,
    Exact,
    Redirect,
    WrongPage
}

internal readonly record struct BrowserAddressObservation(
    BrowserAddressClass Class, Uri? ObservedUri, string? RawAddress)
{
    public bool IsExact => Class == BrowserAddressClass.Exact;
    public bool IsRedirect => Class == BrowserAddressClass.Redirect;

    /// <summary>Accepted verification: exact match, or an observed final URI on the same site after a redirect.</summary>
    public bool Verified => Class is BrowserAddressClass.Exact or BrowserAddressClass.Redirect;

    /// <summary>Tri-state exact match: null unknown/unreadable, true exact, false readable non-exact.</summary>
    public bool? Match => Class == BrowserAddressClass.Unknown
        ? null
        : Class == BrowserAddressClass.Exact;

    public string ClassName => Class.ToString();
}

internal static class BrowserUrlVerifier
{
    internal static string NormalizeFullAddress(string? value) =>
        BrowserPageInfo.NormalizeAddressBarText(value);

    /// <summary>Parses a readable http/https address (null for blank, search terms and about:/extension pages).</summary>
    internal static Uri? ParseObservedUri(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var text = address.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            uri.Host.Length > 0 &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri;
        }
        return null;
    }

    /// <summary>
    /// Classifies an observed address-bar value against the requested URL using the same
    /// normalized full-URI comparison as <see cref="BrowserPageInfo.WriteAddressBar"/>.
    /// </summary>
    internal static BrowserAddressObservation Observe(string? address, Uri requested)
    {
        if (string.IsNullOrWhiteSpace(address)) return new(BrowserAddressClass.Unknown, null, address);
        var observed = ParseObservedUri(address);
        if (observed is null) return new(BrowserAddressClass.Unknown, null, address);

        if (BrowserPageInfo.AddressBarValueMatches(address, requested.AbsoluteUri))
        {
            return new(BrowserAddressClass.Exact, observed, address);
        }

        // A redirect is only accepted from the actual observed final URI when the FULL
        // path/query/fragment still matches the requested page (allowing only a scheme or
        // www/mobile/subdomain host-prefix redirect). A different same-host page/query is
        // WrongPage, not a verified redirect.
        if (BrowserPageInfo.AddressMatches(address, requested) == true &&
            string.Equals(PathQueryFragment(observed), PathQueryFragment(requested), StringComparison.OrdinalIgnoreCase))
        {
            return new(BrowserAddressClass.Redirect, observed, address);
        }

        return new(BrowserAddressClass.WrongPage, observed, address);
    }

    private static string PathQueryFragment(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        return path + uri.Query + uri.Fragment;
    }

    /// <summary>Before-Enter readback requires the normalized FULL URI to match exactly.</summary>
    internal static bool ReadbackMatchesRequested(string? readback, Uri requested) =>
        Observe(readback, requested).IsExact;

    /// <summary>True only when both full URIs are readable and differ (path/query/fragment change).</summary>
    internal static bool FullUriChanged(string? before, string? after)
    {
        var beforeUri = ParseObservedUri(before);
        var afterUri = ParseObservedUri(after);
        if (beforeUri is null || afterUri is null) return false;
        return !string.Equals(
            NormalizeFullAddress(before), NormalizeFullAddress(after), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Navigation evidence from readable before/after full URIs (null = unreadable, not proven).</summary>
    internal static bool? NavigationFromAddresses(string? before, string? after)
    {
        var beforeUri = ParseObservedUri(before);
        var afterUri = ParseObservedUri(after);
        if (beforeUri is null || afterUri is null) return null;
        return !string.Equals(
            NormalizeFullAddress(before), NormalizeFullAddress(after), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Evaluates an open/navigation result from the target tab's full URIs, keeping requested
/// exactness, observed redirect, wrong page and unknown address separate. Title and pixel
/// changes are hints only and can never verify navigation.
/// </summary>
internal readonly record struct BrowserNavigationOutcome(
    bool NavigationVerified,
    BrowserAddressObservation Address,
    Uri? ObservedFinalUri,
    bool ExactRequested,
    bool RedirectAccepted,
    bool TitleChangedHint,
    bool? ScreenChangedHint)
{
    public BrowserAddressClass AddressClass => Address.Class;
    public bool? AddressMatch => Address.Match;
}

internal static class BrowserNavigationEvaluator
{
    internal static BrowserNavigationOutcome Evaluate(
        string? addressBefore, string? addressAfter, Uri requested,
        string? titleBefore, string? titleAfter, bool? screenChanged = null)
    {
        var after = BrowserUrlVerifier.Observe(addressAfter, requested);
        var titleChanged = !string.IsNullOrWhiteSpace(titleBefore) &&
                           !string.IsNullOrWhiteSpace(titleAfter) &&
                           !string.Equals(titleBefore, titleAfter, StringComparison.Ordinal);
        var navigationVerified = BrowserUrlVerifier.NavigationFromAddresses(addressBefore, addressAfter) == true;
        return new BrowserNavigationOutcome(
            NavigationVerified: navigationVerified,
            Address: after,
            ObservedFinalUri: after.ObservedUri,
            ExactRequested: after.IsExact,
            RedirectAccepted: after.IsRedirect,
            TitleChangedHint: titleChanged,
            ScreenChangedHint: screenChanged);
    }
}

/// <summary>Result of applying one observed task-tab address to the remembered task URI.</summary>
internal readonly record struct TaskAddressUpdate(
    Uri? UpdatedUri,
    bool AddressReadable,
    bool UriChanged,
    bool ShouldRecordPageAttempt,
    bool AcceptedAsTaskPage)
{
    public bool Mutated => UpdatedUri is not null && UriChanged;
}

/// <summary>
/// Task-tab address update policy: an unreadable/unknown address can never mutate the
/// remembered task URI (and the requested URL is never substituted for it). Only an
/// actually observed page belonging to this task's site can update it.
/// </summary>
internal static class BrowserTaskAddressPolicy
{
    internal static string TaskPageKey(Uri uri) => uri.AbsoluteUri.TrimEnd('/');

    internal static TaskAddressUpdate Apply(
        Uri? currentTaskUri, string? address, string? title,
        Func<Uri, string, bool> isBlockedPage,
        Func<Uri, bool> isTaskPageAddress,
        bool trustSelectedTab = false)
    {
        var observed = BrowserUrlVerifier.ParseObservedUri(address);
        if (observed is null)
        {
            // Unknown/unreadable readback: keep the last verified task URI untouched.
            return new TaskAddressUpdate(currentTaskUri, AddressReadable: false, UriChanged: false,
                ShouldRecordPageAttempt: false, AcceptedAsTaskPage: false);
        }

        if (isBlockedPage(observed, title ?? ""))
        {
            return new TaskAddressUpdate(currentTaskUri, true, false, false, false);
        }

        if (!trustSelectedTab && !isTaskPageAddress(observed))
        {
            return new TaskAddressUpdate(currentTaskUri, true, false, false, false);
        }

        var changed = currentTaskUri is null ||
                      !string.Equals(TaskPageKey(currentTaskUri), TaskPageKey(observed), StringComparison.OrdinalIgnoreCase);
        return new TaskAddressUpdate(observed, true, changed, changed, true);
    }
}

// ---------------------------------------------------------------------------------
// Typing intent, field verification and confirmation target restoration (5.3)
// ---------------------------------------------------------------------------------

public enum BrowserTypingTarget
{
    Any,
    PageField,
    AddressBar
}

internal static class BrowserTypingTargets
{
    internal static bool TryParse(string? value, out BrowserTypingTarget target, out string error)
    {
        target = BrowserTypingTarget.Any;
        error = "";
        var text = (value ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0 || text == "any") return true;
        if (text == "page_field")
        {
            target = BrowserTypingTarget.PageField;
            return true;
        }
        if (text == "address_bar")
        {
            target = BrowserTypingTarget.AddressBar;
            return true;
        }
        error = $"Error: unknown type_text target \"{value}\". Use \"any\", \"page_field\" or \"address_bar\".";
        return false;
    }
}

internal sealed record BrowserFieldWriteResult(
    bool CanSet, bool ReadOnly, bool Applied, string? Readback, string? Error);

internal sealed record BrowserTextInputResult(
    bool Dispatched, int InsertedEvents, int TotalEvents, string? Error);

internal sealed record BrowserKeyInputResult(
    bool Dispatched, int InsertedEvents, int TotalEvents, string? Error);

internal sealed record BrowserCursorPlacement(bool Placed, int X, int Y, string? Error);

internal enum BrowserPointClass
{
    Unknown,
    Page,
    Chrome
}

internal readonly record struct BrowserPointClassification(BrowserPointClass Class, string Reason);

/// <summary>UI Automation / window / input abstraction so the browser safety logic can be unit-tested without desktop input.</summary>
internal interface IBrowserUiBackend
{
    Task<IntPtr> GetForegroundAsync(CancellationToken cancellationToken);
    Task<bool> ActivateWindowAsync(IntPtr hwnd, CancellationToken cancellationToken);
    Task<string> GetTitleAsync(IntPtr hwnd, CancellationToken cancellationToken);
    Task<string?> GetAddressBarAsync(IntPtr hwnd, CancellationToken cancellationToken);
    Task<BrowserPageInfo.BrowserFocus?> GetFocusAsync(IntPtr hwnd, CancellationToken cancellationToken);
    Task<BrowserFieldWriteResult> TrySetFocusedValueAsync(IntPtr hwnd, string value, CancellationToken cancellationToken);
    Task<BrowserTextInputResult> TypeTextAsync(string text, CancellationToken cancellationToken);
    Task<BrowserKeyInputResult> PressKeyAsync(string keys, CancellationToken cancellationToken);
    Task<IReadOnlyList<BrowserPageInfo.BrowserTab>?> GetTabsAsync(IntPtr hwnd, CancellationToken cancellationToken);
    Task<BrowserPointClassification> ClassifyPointAsync(IntPtr hwnd, int x, int y, CancellationToken cancellationToken);
    Task<BrowserPageInfo.PageContentBounds?> GetPageContentBoundsAsync(IntPtr hwnd, CancellationToken cancellationToken);
    Task<BrowserCursorPlacement> PlaceCursorAsync(int x, int y, CancellationToken cancellationToken);
    Task<bool> SendClickAsync(string button, bool doubleClick, CancellationToken cancellationToken);
    Task<bool> SendScrollAsync(int deltaSteps, CancellationToken cancellationToken);
}

/// <summary>Frame/baseline provider (fakeable for typing-only change tests).</summary>
internal interface IFrameProvider
{
    Task<object?> CaptureBaselineAsync(string? region, CancellationToken cancellationToken);
}

internal readonly record struct BrowserTypingValidation(
    bool Allowed, string Error, BrowserPageInfo.BrowserFocusKind FocusKind,
    string? FieldValue, bool FieldReadable,
    bool ExactReadback = false);

internal sealed record BrowserTypingResult(
    bool Refused,
    string Message,
    BrowserPageInfo.BrowserFocusKind FocusKind,
    bool InputApplied,
    bool InputPartial,
    int InsertedEvents,
    int TotalEvents,
    bool SubmitAttempted,
    bool SubmitBlocked,
    bool PostTypeBaselineCaptured,
    object? PostTypeBaseline,
    string? RecoveryHint)
{
    public bool Dispatched => !Refused && (InputApplied || InputPartial || InsertedEvents > 0);
}

internal static class BrowserFieldText
{
    internal static bool MatchesExactly(string? actual, string? wanted)
    {
        // Compare the actual stored field value with the intended text untrimmed: the
        // readback is exact, not a trimmed/whitespace-normalized comparison.
        if (actual is null || wanted is null) return false;
        return string.Equals(actual, wanted, StringComparison.Ordinal);
    }

    internal static bool LooksLikeUrl(string? text)
    {
        var value = (text ?? "").TrimStart();
        return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
    }

    internal static string Shorten(string? value)
    {
        var text = (value ?? "").Replace("\"", "'").Trim();
        return text.Length <= 80 ? text : text[..77] + "...";
    }
}

internal static class BrowserTypingFlow
{
    internal const int ChunkSize = 32;

    private static bool IsReadableField(BrowserPageInfo.BrowserFocus? focus) =>
        focus is { Kind: BrowserPageInfo.BrowserFocusKind.PageField or BrowserPageInfo.BrowserFocusKind.AddressBar } &&
        focus.Value.Value is not null;

    internal static async Task<BrowserTypingValidation> ValidateBeforeTypingAsync(
        IBrowserUiBackend backend, IntPtr hwnd, string text, BrowserTypingTarget target,
        CancellationToken cancellationToken = default)
    {
        if (hwnd != IntPtr.Zero)
        {
            var foreground = await backend.GetForegroundAsync(cancellationToken);
            if (foreground != hwnd)
            {
                return new BrowserTypingValidation(false,
                    "Refused: the intended input window is not the foreground window (focus moved to another window, e.g. the chat/confirmation dialog); " +
                    "no text was typed. Reactivate the task browser window, take a fresh screenshot, click the intended field, and retry.",
                    BrowserPageInfo.BrowserFocusKind.Unknown, null, false);
            }
        }

        var focus = await backend.GetFocusAsync(hwnd, cancellationToken);
        var kind = focus?.Kind ?? BrowserPageInfo.BrowserFocusKind.Unknown;
        var value = focus?.Value;
        var readable = value is not null;
        var isUrl = BrowserFieldText.LooksLikeUrl(text);

        if (target == BrowserTypingTarget.PageField)
        {
            if (focus is null)
            {
                return new BrowserTypingValidation(false,
                    "Refused: could not read the focused UI Automation element, so the site search field focus is unverified. " +
                    "No text was typed and no query was submitted. Take a fresh screenshot, click the site's visible search field, and retry with target=\"page_field\".",
                    BrowserPageInfo.BrowserFocusKind.Unknown, null, false);
            }
            if (kind != BrowserPageInfo.BrowserFocusKind.PageField)
            {
                return new BrowserTypingValidation(false,
                    $"Refused: a site search needs a readable focused PageField before typing, but the focused element is {kind}. " +
                    "No text was typed and no query was submitted. Do not use the browser address bar as a fallback: take a fresh screenshot, " +
                    "click the site's visible search field, and retry with target=\"page_field\".",
                    kind, value, readable);
            }
            if (value is null)
            {
                return new BrowserTypingValidation(false,
                    "Refused: the focused page field's value could not be read, so exact input cannot be verified. " +
                    "No text was typed and no query was submitted. Take a fresh screenshot and focus the site's search field again.",
                    kind, null, false);
            }
            if (isUrl)
            {
                return new BrowserTypingValidation(false,
                    "Refused: the focused element is a page/site search field, not the browser address bar. " +
                    "A URL typed there will not navigate - use open_url to load the URL in the task tab instead.",
                    kind, value, readable);
            }
            return new BrowserTypingValidation(true, "", kind, value, true);
        }

        if (target == BrowserTypingTarget.AddressBar)
        {
            if (focus is null || kind != BrowserPageInfo.BrowserFocusKind.AddressBar)
            {
                return new BrowserTypingValidation(false,
                    "Refused: target=\"address_bar\" requires the browser address bar to be focused and readable before typing, " +
                    $"but the current focus is {kind}. No text was typed. Use key_press 'ctrl+l' to focus the address bar (or open_url for a URL).",
                    kind, value, readable);
            }
            if (value is null)
            {
                return new BrowserTypingValidation(false,
                    "Refused: the browser address bar's value could not be read, so exact input cannot be verified. No text was typed.",
                    kind, null, false);
            }
            return new BrowserTypingValidation(true, "", kind, value, true);
        }

        // target = any in a browser context is fail-safe: only a readable focused PageField
        // is accepted. Unknown/unreadable focus, page/document focus, and the address bar
        // are refused (only explicit target="address_bar" may touch the address bar).
        if (focus is null || kind == BrowserPageInfo.BrowserFocusKind.Unknown)
        {
            return new BrowserTypingValidation(false,
                "Refused: the focused browser field could not be identified/read via UI Automation, so typing and Enter " +
                "would be blind. No text was typed and no query was submitted. Take a fresh screenshot, click the visible field, " +
                "and use target=\"page_field\" (or target=\"address_bar\" only for a deliberate browser web search/URL).",
                BrowserPageInfo.BrowserFocusKind.Unknown, value, readable);
        }
        if (kind == BrowserPageInfo.BrowserFocusKind.AddressBar)
        {
            return new BrowserTypingValidation(false,
                "Refused: the browser address bar is focused, and target=\"any\" does not type into the address bar. " +
                "No text was typed. For a deliberate browser web search/URL use target=\"address_bar\" after key_press 'ctrl+l'; " +
                "for a site search click the site's visible search field and use target=\"page_field\".",
                kind, value, readable);
        }
        if (kind == BrowserPageInfo.BrowserFocusKind.Page)
        {
            return new BrowserTypingValidation(false,
                "Refused: the focused element is the page/document (no readable editable field), so text would not land in a verified field. " +
                "No text was typed. Take a fresh screenshot and click the site's visible search field.",
                kind, value, readable);
        }
        if (value is null)
        {
            return new BrowserTypingValidation(false,
                "Refused: the focused page field's value could not be read, so exact input cannot be verified. " +
                "No text was typed and no query was submitted. Take a fresh screenshot and focus the field again.",
                kind, null, false);
        }
        if (isUrl)
        {
            return new BrowserTypingValidation(false,
                "Refused: the focused field is the page/site search box, not the browser address bar. " +
                "A URL typed there will not navigate - use open_url to load the URL in the task tab instead.",
                kind, value, readable);
        }
        return new BrowserTypingValidation(true, "", kind, value, true);
    }

    internal static async Task<BrowserTypingValidation> CheckBeforeEnterAsync(
        IBrowserUiBackend backend, IntPtr hwnd, string text, BrowserTypingTarget target,
        CancellationToken cancellationToken = default)
    {
        if (hwnd != IntPtr.Zero)
        {
            var foreground = await backend.GetForegroundAsync(cancellationToken);
            if (foreground != hwnd)
            {
                return new BrowserTypingValidation(false,
                    "Enter was NOT pressed: the intended input window lost the foreground before Enter (keys would go to another window such as the chat/owner window). " +
                    "Reactivate the task browser, verify the field, and submit once.",
                    BrowserPageInfo.BrowserFocusKind.Unknown, null, false);
            }
        }

        var focus = await backend.GetFocusAsync(hwnd, cancellationToken);
        var kind = focus?.Kind ?? BrowserPageInfo.BrowserFocusKind.Unknown;
        var value = focus?.Value;
        var readable = value is not null;
        var wanted = text ?? "";
        var exact = BrowserFieldText.MatchesExactly(value, wanted);

        if (target is BrowserTypingTarget.PageField or BrowserTypingTarget.Any)
        {
            if (focus is null || kind != BrowserPageInfo.BrowserFocusKind.PageField)
            {
                return new BrowserTypingValidation(false,
                    $"Enter was NOT pressed: a readable PageField is required immediately before Enter, but the focus is {kind}. " +
                    "The site search was not submitted. Take a fresh screenshot, click the site's visible search field, retype the exact query, and submit once.",
                    kind, value, readable);
            }
            if (!readable || (value ?? "").Length == 0)
            {
                return new BrowserTypingValidation(false,
                    "Enter was NOT pressed: the focused page field is empty or unreadable immediately before Enter. " +
                    "The site search was not submitted. Retype the exact query into the site's visible search field once, then submit.",
                    kind, value, false);
            }
            if (!exact)
            {
                return new BrowserTypingValidation(false,
                    $"Enter was NOT pressed: the focused field shows \"{BrowserFieldText.Shorten(value)}\" instead of the exact query " +
                    $"\"{BrowserFieldText.Shorten(wanted)}\" (truncated or stale-plus-new text). The site search was not submitted. " +
                    "Select all (ctrl+a) and retype once, or recover from the actual field state.",
                    kind, value, true);
            }
            return new BrowserTypingValidation(true, "", kind, value, true, true);
        }

        if (target == BrowserTypingTarget.AddressBar)
        {
            if (focus is null || kind != BrowserPageInfo.BrowserFocusKind.AddressBar)
            {
                return new BrowserTypingValidation(false,
                    $"Enter was NOT pressed: target=\"address_bar\" requires the address bar to stay focused before Enter, but the focus is {kind}.",
                    kind, value, readable);
            }
            if (!readable || !exact)
            {
                return new BrowserTypingValidation(false,
                    $"Enter was NOT pressed: the address bar shows \"{BrowserFieldText.Shorten(value)}\" instead of the exact typed text " +
                    $"\"{BrowserFieldText.Shorten(wanted)}\".",
                    kind, value, readable);
            }
            return new BrowserTypingValidation(true, "", kind, value, true, true);
        }

        // Unreachable: PageField and Any share the strict readable-PageField branch above.
        return new BrowserTypingValidation(false,
            "Enter was NOT pressed: the focused field is not a readable page field.",
            kind, value, readable);
    }

    private readonly record struct ChunkTypeOutcome(
        bool Partial, bool Failed, int InsertedEvents, int TotalEvents, string? Error);

    private static async Task<ChunkTypeOutcome> SelectAllAndTypeChunksAsync(
        IBrowserUiBackend backend, string text, CancellationToken cancellationToken)
    {
        var select = await backend.PressKeyAsync("ctrl+a", cancellationToken);
        if (!select.Dispatched || select.InsertedEvents < select.TotalEvents)
        {
            return new ChunkTypeOutcome(false, true, select.InsertedEvents, select.TotalEvents,
                $"could not select the existing field text with Ctrl+A (SendInput inserted {select.InsertedEvents} of {select.TotalEvents} key events)");
        }

        var total = 0;
        var inserted = 0;
        foreach (var chunk in Chunk(text, ChunkSize))
        {
            var result = await backend.TypeTextAsync(chunk, cancellationToken);
            total += result.TotalEvents;
            inserted += result.InsertedEvents;
            if (!result.Dispatched || result.InsertedEvents < result.TotalEvents)
            {
                var partial = inserted > 0 && inserted < total;
                return new ChunkTypeOutcome(partial, !partial, inserted, total,
                    result.Error ?? $"SendInput inserted {result.InsertedEvents} of {result.TotalEvents} key events for the chunk");
            }
        }
        return new ChunkTypeOutcome(false, false, inserted, total, null);
    }

    private static IEnumerable<string> Chunk(string text, int size)
    {
        if (text.Length == 0) yield break;
        for (var i = 0; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }

    private static async Task<BrowserPageInfo.BrowserFocus?> ReadFocusSafeAsync(
        IBrowserUiBackend backend, IntPtr hwnd, CancellationToken cancellationToken)
    {
        try { return await backend.GetFocusAsync(hwnd, cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static bool ExactReadbackMatches(BrowserPageInfo.BrowserFocus? focus, string text, BrowserTypingTarget target)
    {
        if (focus is null) return false;
        if (target == BrowserTypingTarget.AddressBar)
        {
            return focus.Value.Kind == BrowserPageInfo.BrowserFocusKind.AddressBar &&
                   BrowserFieldText.MatchesExactly(focus.Value.Value, text);
        }
        // PageField and browser Any both require an exact readable PageField value.
        return focus.Value.Kind == BrowserPageInfo.BrowserFocusKind.PageField &&
               BrowserFieldText.MatchesExactly(focus.Value.Value, text);
    }

    internal static async Task<BrowserTypingResult> TypeAndMaybeSubmitAsync(
        IBrowserUiBackend backend, IFrameProvider frames, IntPtr hwnd, string text, string? region,
        BrowserTypingTarget target, bool submit, CancellationToken cancellationToken = default)
    {
        var wanted = text ?? "";
        var validation = await ValidateBeforeTypingAsync(backend, hwnd, text ?? "", target, cancellationToken);
        if (!validation.Allowed)
        {
            return new BrowserTypingResult(true, validation.Error, validation.FocusKind,
                InputApplied: false, InputPartial: false, 0, 0,
                SubmitAttempted: false, SubmitBlocked: false, PostTypeBaselineCaptured: false,
                PostTypeBaseline: null,
                RecoveryHint: "No text was typed. Take a fresh screenshot and focus the intended field before retrying.");
        }

        var focusKind = validation.FocusKind;
        var actualField = validation.FieldValue;
        // All browser typing targets are verified strictly (Any is fail-safe browser typing).
        const bool strict = true;
        var inputApplied = false;
        var inserted = 0;
        var total = 0;
        var message = "";

        // Prefer UI Automation ValuePattern.SetValue plus exact readback when available.
        if (strict)
        {
            var set = await backend.TrySetFocusedValueAsync(hwnd, wanted, cancellationToken);
            if (set.ReadOnly)
            {
                return new BrowserTypingResult(true,
                    "Refused: the focused field is read-only, so no text was typed and no query was submitted.",
                    focusKind, false, false, 0, 0, false, false, false, null,
                    "Take a fresh screenshot and use an editable search field or open_url.");
            }
            if (set.CanSet)
            {
                actualField = set.Readback ?? actualField;
                if (set.Applied && BrowserFieldText.MatchesExactly(set.Readback, wanted))
                {
                    inputApplied = true;
                    message = "Set the focused field via UI Automation ValuePattern.SetValue and verified exact readback.";
                }
            }
        }

        // Keyboard fallback (or non-verifiable non-browser target): select existing content,
        // type in bounded chunks, verify exact field equality, one bounded correction attempt.
        if (!inputApplied)
        {
            var first = await SelectAllAndTypeChunksAsync(backend, wanted, cancellationToken);
            inserted += first.InsertedEvents;
            total += first.TotalEvents;
            if (first.Partial)
            {
                var observedFocus = await ReadFocusSafeAsync(backend, hwnd, cancellationToken);
                focusKind = observedFocus?.Kind ?? focusKind;
                actualField = observedFocus?.Value ?? actualField;
                var partialMessage =
                    $"PARTIAL input: SendInput inserted only {inserted} of {total} key events; the text is NOT verified as complete/atomic. " +
                    $"The field currently shows \"{BrowserFieldText.Shorten(actualField)}\". Enter was NOT pressed.";
                return new BrowserTypingResult(false, partialMessage, focusKind,
                    InputApplied: false, InputPartial: true, inserted, total,
                    SubmitAttempted: false, SubmitBlocked: submit, PostTypeBaselineCaptured: false, PostTypeBaseline: null,
                    RecoveryHint: "Do not blindly retry typing (that would duplicate text). Inspect/clear the field once, or recover from the actual field state.");
            }
            if (first.Failed)
            {
                return new BrowserTypingResult(false,
                    $"Typing failed: {first.Error ?? "SendInput inserted no text"}. Enter was NOT pressed.",
                    focusKind, false, false, inserted, total, false, submit, false, null,
                    "Take a fresh screenshot; do not blindly retry typing without checking the field state.");
            }

            var after = await ReadFocusSafeAsync(backend, hwnd, cancellationToken);
            focusKind = after?.Kind ?? focusKind;
            actualField = after?.Value ?? actualField;
            var exact = ExactReadbackMatches(after, wanted, target);
            if (!exact)
            {
                // One bounded correction attempt: select all, retype once, verify exact equality.
                var correction = await SelectAllAndTypeChunksAsync(backend, wanted, cancellationToken);
                inserted += correction.InsertedEvents;
                total += correction.TotalEvents;
                if (correction.Partial)
                {
                    var observedFocus = await ReadFocusSafeAsync(backend, hwnd, cancellationToken);
                    focusKind = observedFocus?.Kind ?? focusKind;
                    actualField = observedFocus?.Value ?? actualField;
                    return new BrowserTypingResult(false,
                        $"PARTIAL input during the single bounded correction attempt: SendInput inserted only {inserted} of {total} key events. " +
                        $"The field currently shows \"{BrowserFieldText.Shorten(actualField)}\". Enter was NOT pressed.",
                        focusKind, InputApplied: false, InputPartial: true, inserted, total,
                        SubmitAttempted: false, SubmitBlocked: submit, PostTypeBaselineCaptured: false, PostTypeBaseline: null,
                        RecoveryHint: "Do not retry typing blindly (it would duplicate text). Recover from the actual field state with a fresh screenshot.");
                }
                if (correction.Failed)
                {
                    return new BrowserTypingResult(false,
                        $"Typing correction failed: {correction.Error ?? "SendInput inserted no text"}. Enter was NOT pressed.",
                        focusKind, false, false, inserted, total, false, submit, false, null,
                        "Take a fresh screenshot and check the actual field state before any retry.");
                }

                after = await ReadFocusSafeAsync(backend, hwnd, cancellationToken);
                focusKind = after?.Kind ?? focusKind;
                actualField = after?.Value ?? actualField;
                exact = ExactReadbackMatches(after, wanted, target);
                if (!exact)
                {
                    return new BrowserTypingResult(false,
                        $"The field shows \"{BrowserFieldText.Shorten(actualField)}\" instead of the exact query " +
                        $"\"{BrowserFieldText.Shorten(wanted)}\" after one bounded correction attempt; Enter was NOT pressed.",
                        focusKind, InputApplied: false, InputPartial: false, inserted, total,
                        SubmitAttempted: false, SubmitBlocked: submit, PostTypeBaselineCaptured: false, PostTypeBaseline: null,
                        RecoveryHint: "Stop retyping: take a fresh screenshot, and either select-all/replace once deliberately or report the focus/input failure.");
                }
                message = "Typed in bounded chunks; corrected the field once and verified exact field equality.";
                inputApplied = true;
            }
            else if (exact)
            {
                inputApplied = true;
                message = "Typed in bounded chunks and verified exact field equality.";
            }
        }

        if (!inputApplied)
        {
            return new BrowserTypingResult(false,
                $"Input was not verified in the intended field (field shows \"{BrowserFieldText.Shorten(actualField)}\"); Enter was NOT pressed.",
                focusKind, false, false, inserted, total, false, submit, false, null,
                "Take a fresh screenshot and recover from the actual field state; do not assume the query was typed.");
        }

        if (!submit)
        {
            var exactNote = message.Length > 0 ? message : "Typed text.";
            return new BrowserTypingResult(false, exactNote, focusKind,
                InputApplied: true, InputPartial: false, inserted, total,
                SubmitAttempted: false, SubmitBlocked: false, PostTypeBaselineCaptured: false, PostTypeBaseline: null,
                RecoveryHint: null);
        }

        // Capture a NEW post-type / pre-Enter baseline after successful field readback:
        // pixel changes from typing alone must never verify the submit.
        object? postTypeBaseline = null;
        var baselineCaptured = false;
        try
        {
            postTypeBaseline = await frames.CaptureBaselineAsync(region, cancellationToken);
            baselineCaptured = true;
        }
        catch (OperationCanceledException) { throw; }
        catch { /* settle falls back to a fresh post-type baseline */ }

        // Require a readable, exact field immediately before Enter.
        var beforeEnter = await CheckBeforeEnterAsync(backend, hwnd, wanted, target, cancellationToken);
        if (!beforeEnter.Allowed)
        {
            var actual = BrowserFieldText.Shorten(beforeEnter.FieldValue);
            return new BrowserTypingResult(false,
                $"{message} {beforeEnter.Error} (actual field state: \"{actual}\").".Trim(),
                beforeEnter.FocusKind, InputApplied: true, InputPartial: false, inserted, total,
                SubmitAttempted: false, SubmitBlocked: true, PostTypeBaselineCaptured: baselineCaptured,
                PostTypeBaseline: postTypeBaseline,
                RecoveryHint: "Recover from the actual field state: select all and replace the query once, then submit once; never submit truncated/stale text.");
        }

        var enter = await backend.PressKeyAsync("enter", cancellationToken);
        if (!enter.Dispatched || enter.InsertedEvents == 0)
        {
            return new BrowserTypingResult(false,
                $"{message} Enter could NOT be sent (SendInput inserted {enter.InsertedEvents} of {enter.TotalEvents} key events), so the query was NOT submitted.",
                focusKind, InputApplied: true, InputPartial: false, inserted, total,
                SubmitAttempted: false, SubmitBlocked: true, PostTypeBaselineCaptured: baselineCaptured,
                PostTypeBaseline: postTypeBaseline,
                RecoveryHint: "Check the page/field state and submit once when the target window is foreground.");
        }
        if (enter.InsertedEvents < enter.TotalEvents)
        {
            return new BrowserTypingResult(false,
                $"{message} PARTIAL Enter input: SendInput inserted {enter.InsertedEvents} of {enter.TotalEvents} key events; " +
                "the submit is not verified as a clean success and was not retried.",
                focusKind, InputApplied: true, InputPartial: false, inserted, total,
                SubmitAttempted: true, SubmitBlocked: true, PostTypeBaselineCaptured: baselineCaptured,
                PostTypeBaseline: postTypeBaseline,
                RecoveryHint: "Do not retry blindly; take a fresh screenshot and check whether the query was submitted.");
        }

        return new BrowserTypingResult(false,
            $"{message} Pressed Enter once to submit the verified field. Changed=false is only a hint - verify the address/URL or results page before concluding success or no results.",
            focusKind, InputApplied: true, InputPartial: false, inserted, total,
            SubmitAttempted: true, SubmitBlocked: false, PostTypeBaselineCaptured: baselineCaptured,
            PostTypeBaseline: postTypeBaseline, RecoveryHint: null);
    }
}

internal enum AddressBarFallbackOutcome
{
    Ready,
    NotExact,
    KeysFailed
}

/// <summary>
/// Select-all + type into the focused address bar, read the bar back and allow one
/// bounded retype before Enter is ever pressed. A partial/stale bar value is never
/// submitted blindly.
/// </summary>
internal static class BrowserAddressBarFallback
{
    internal static async Task<(AddressBarFallbackOutcome Outcome, string Message)> TypeUrlAndVerifyAsync(
        IBrowserUiBackend backend, IntPtr hwnd, Uri requestedUri, string url, CancellationToken cancellationToken)
    {
        var selectAll = await backend.PressKeyAsync("ctrl+a", cancellationToken);
        if (!selectAll.Dispatched || selectAll.InsertedEvents < selectAll.TotalEvents)
        {
            return (AddressBarFallbackOutcome.KeysFailed,
                "select-all (Ctrl+A) in the address bar could not be sent");
        }

        var typed = await backend.TypeTextAsync(url, cancellationToken);
        if (!typed.Dispatched || typed.InsertedEvents < typed.TotalEvents || typed.TotalEvents == 0)
        {
            return (AddressBarFallbackOutcome.KeysFailed,
                "typing the URL into the address bar failed");
        }

        var shown = await backend.GetAddressBarAsync(hwnd, cancellationToken);
        if (BrowserUrlVerifier.Observe(shown, requestedUri).IsExact)
        {
            return (AddressBarFallbackOutcome.Ready, "");
        }

        // One bounded repair: select all again and retype once.
        selectAll = await backend.PressKeyAsync("ctrl+a", cancellationToken);
        if (!selectAll.Dispatched || selectAll.InsertedEvents < selectAll.TotalEvents)
        {
            return (AddressBarFallbackOutcome.KeysFailed,
                "select-all (Ctrl+A) in the address bar could not be sent");
        }

        typed = await backend.TypeTextAsync(url, cancellationToken);
        if (!typed.Dispatched || typed.InsertedEvents < typed.TotalEvents || typed.TotalEvents == 0)
        {
            return (AddressBarFallbackOutcome.KeysFailed,
                "typing the URL into the address bar failed");
        }

        shown = await backend.GetAddressBarAsync(hwnd, cancellationToken);
        if (BrowserUrlVerifier.Observe(shown, requestedUri).IsExact)
        {
            return (AddressBarFallbackOutcome.Ready, "");
        }

        return (AddressBarFallbackOutcome.NotExact,
            $"the address bar showed \"{Shorten(shown, 120)}\" instead of the exact requested URL {requestedUri} even after select-all and retyping");
    }

    private static string Shorten(string? value, int max)
    {
        var text = (value ?? "").Replace("\"", "'").Trim();
        return text.Length <= max ? text : text[..(max - 3)] + "...";
    }
}

/// <summary>
/// Captures/reactivates the intended browser target after a confirmation dialog and
/// revalidates that the target window owns the foreground before any input is sent, so
/// typing/keys can never go to the chat/owner window.
/// </summary>
internal static class BrowserTargetRevalidation
{
    internal static async Task<string?> RestoreIntendedTargetAsync(
        IBrowserUiBackend backend, IntPtr intendedHandle, CancellationToken cancellationToken = default)
    {
        if (intendedHandle == IntPtr.Zero) return null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var foreground = await backend.GetForegroundAsync(cancellationToken);
            if (foreground == intendedHandle) return null;

            await backend.ActivateWindowAsync(intendedHandle, cancellationToken);
            await Task.Delay(120, cancellationToken);

            foreground = await backend.GetForegroundAsync(cancellationToken);
            if (foreground == intendedHandle) return null;
        }

        var intendedTitle = await TitleOrUnknownAsync(backend, intendedHandle, cancellationToken);
        var actualForeground = await backend.GetForegroundAsync(cancellationToken);
        var actualTitle = await TitleOrUnknownAsync(backend, actualForeground, cancellationToken);
        return $"Refused: the intended input window \"{intendedTitle}\" could not be restored to the foreground after confirmation " +
               $"(foreground is \"{actualTitle}\" / unknown). No text or keys were sent. " +
               "Activate the task window (activate_window) and retry.";
    }

    private static async Task<string> TitleOrUnknownAsync(
        IBrowserUiBackend backend, IntPtr handle, CancellationToken cancellationToken)
    {
        if (handle == IntPtr.Zero) return "unknown";
        try
        {
            var title = await backend.GetTitleAsync(handle, cancellationToken);
            return string.IsNullOrWhiteSpace(title) ? "unknown" : title;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return "unknown";
        }
    }
}

/// <summary>Production adapter over the existing UI Automation / Win32 input helpers.</summary>
internal sealed class RealBrowserUiBackend : IBrowserUiBackend
{
    internal static readonly RealBrowserUiBackend Instance = new();

    public Task<IntPtr> GetForegroundAsync(CancellationToken cancellationToken) =>
        Task.FromResult(WindowTools.ForegroundHandle());

    public async Task<bool> ActivateWindowAsync(IntPtr hwnd, CancellationToken cancellationToken)
    {
        if (hwnd == IntPtr.Zero) return false;
        var activation = WindowTools.ActivateWindowByHandle(hwnd);
        if (activation.StartsWith("Error", StringComparison.Ordinal) ||
            activation.Contains("kept focus elsewhere", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        try { await Task.Delay(120, cancellationToken); }
        catch (OperationCanceledException) { throw; }
        return true;
    }

    public Task<string> GetTitleAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
        Task.FromResult(hwnd == IntPtr.Zero ? "" : WindowTools.TitleByHandle(hwnd));

    public Task<string?> GetAddressBarAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
        BrowserPageInfo.TryGetAddressBarAsync(hwnd, TimeSpan.FromMilliseconds(1200), cancellationToken);

    public Task<BrowserPageInfo.BrowserFocus?> GetFocusAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
        BrowserPageInfo.TryGetFocusAsync(hwnd, TimeSpan.FromMilliseconds(1500), cancellationToken);

    public Task<BrowserFieldWriteResult> TrySetFocusedValueAsync(IntPtr hwnd, string value, CancellationToken cancellationToken) =>
        BrowserPageInfo.TrySetFocusedValueAsync(hwnd, value, TimeSpan.FromMilliseconds(2000), cancellationToken);

    public Task<BrowserTextInputResult> TypeTextAsync(string text, CancellationToken cancellationToken) =>
        Task.Run(() => PcTools.TypeTextDetailed(text), cancellationToken);

    public Task<BrowserKeyInputResult> PressKeyAsync(string keys, CancellationToken cancellationToken) =>
        Task.Run(() => PcTools.KeyPressDetailed(keys), cancellationToken);

    public Task<IReadOnlyList<BrowserPageInfo.BrowserTab>?> GetTabsAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
        BrowserPageInfo.TryGetTabsAsync(hwnd, TimeSpan.FromSeconds(2), cancellationToken);

    public Task<BrowserPointClassification> ClassifyPointAsync(IntPtr hwnd, int x, int y, CancellationToken cancellationToken) =>
        BrowserPageInfo.TryClassifyPointAsync(hwnd, x, y, TimeSpan.FromMilliseconds(1200), cancellationToken);

    public Task<BrowserPageInfo.PageContentBounds?> GetPageContentBoundsAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
        BrowserPageInfo.TryGetPageContentBoundsAsync(hwnd, TimeSpan.FromMilliseconds(1500), cancellationToken);

    public Task<BrowserCursorPlacement> PlaceCursorAsync(int x, int y, CancellationToken cancellationToken) =>
        Task.Run(() => PcTools.TryPlaceCursorCore(x, y), cancellationToken);

    public Task<bool> SendClickAsync(string button, bool doubleClick, CancellationToken cancellationToken) =>
        PcTools.SendClickEventsCoreAsync(button, doubleClick, cancellationToken);

    public Task<bool> SendScrollAsync(int deltaSteps, CancellationToken cancellationToken) =>
        Task.FromResult(PcTools.SendScrollEventCore(deltaSteps));
}

/// <summary>Production frame-baseline provider backed by the existing screen fingerprint.</summary>
internal sealed class ScreenBaselineFrameProvider : IFrameProvider
{
    internal static readonly ScreenBaselineFrameProvider Instance = new();
    private readonly IntPtr windowHandle;

    internal ScreenBaselineFrameProvider(IntPtr windowHandle = default) => this.windowHandle = windowHandle;

    public Task<object?> CaptureBaselineAsync(string? region, CancellationToken cancellationToken) =>
        Task.Run<object?>(() => windowHandle != IntPtr.Zero
            ? PcTools.CaptureWindowFingerprint(windowHandle)
            : PcTools.CaptureScreenBaselineFrame(region), cancellationToken);
}

// ---------------------------------------------------------------------------------
// View identity for screenshots/action images and click/scroll coordinates (5.4)
// ---------------------------------------------------------------------------------

internal readonly record struct BrowserViewRecord(
    string ViewId,
    string Region,
    PcTools.ScreenshotCrop? Crop,
    Rectangle Bounds,
    IntPtr WindowHandle,
    int TaskEpoch,
    string? TabIdentity,
    int Sequence)
{
    /// <summary>Parent view_id when this view is a chained zoom, else null.</summary>
    public string? ParentViewId { get; init; }

    /// <summary>
    /// Monitor bounds at capture time when this view is one block of a screenshot_blocks
    /// group, else null. Group views revalidate geometry against these monitor bounds
    /// (a block is a tiled sub-rectangle, not a crop round-trip).
    /// </summary>
    public Rectangle? MonitorBounds { get; init; }

    /// <summary>True when this view targets a full window rather than a task tab.</summary>
    public bool WindowScoped { get; init; }

    /// <summary>
    /// Full/clipped window rect at capture time for a window-scoped view; Bounds may be a
    /// cropped child rect of that window.
    /// </summary>
    public Rectangle? WindowAnchorBounds { get; init; }
}

/// <summary>One block view to register in a multi-view screenshot_blocks group.</summary>
internal readonly record struct BrowserViewGroupEntry(
    string? Region,
    PcTools.ScreenshotCrop? Crop,
    Rectangle Bounds,
    Rectangle? MonitorBounds = null);

/// <summary>
/// Tracks the current screenshot/action view. Every screenshot/action image returns a
/// view_id bound to its region, crop, physical bounds, target window, task epoch and
/// selected-tab identity. Clicks/scrolling must consume the current view_id: missing,
/// older/unknown, epoch/window/tab-mismatched or conflicting crop/region values are
/// rejected instead of silently reusing the latest mutable crop.
/// </summary>
internal sealed class BrowserViewRegistry
{
    private readonly object _gate = new();
    private BrowserViewRecord? _current;
    private List<BrowserViewRecord>? _group;
    private int _nextView = 1;

    internal static string NormalizeRegion(string? region) =>
        string.IsNullOrWhiteSpace(region) ? "primary" : region.Trim();

    internal BrowserViewRecord Register(
        string? region, PcTools.ScreenshotCrop? crop, Rectangle bounds,
        IntPtr windowHandle, int taskEpoch, string? tabIdentity, string? parentViewId = null,
        bool windowScoped = false, Rectangle? windowAnchorBounds = null)
    {
        lock (_gate)
        {
            var record = new BrowserViewRecord(
                "v" + _nextView++, NormalizeRegion(region), crop, bounds,
                windowHandle, taskEpoch, tabIdentity, _nextView - 1)
            {
                ParentViewId = parentViewId,
                WindowScoped = windowScoped,
                WindowAnchorBounds = windowAnchorBounds
            };
            _current = record;
            _group = null;
            return record;
        }
    }

    /// <summary>
    /// Registers every block view of one screenshot_blocks scan as a simultaneous current
    /// group. All block view_ids resolve until a single screenshot/action result registers
    /// one new view (clearing the group), a new scan replaces the group, the registry is
    /// cleared, or epoch/window/tab identity no longer matches.
    /// </summary>
    internal IReadOnlyList<BrowserViewRecord> RegisterGroup(
        IReadOnlyList<BrowserViewGroupEntry> entries,
        IntPtr windowHandle, int taskEpoch, string? tabIdentity)
    {
        lock (_gate)
        {
            var records = new List<BrowserViewRecord>(entries.Count);
            foreach (var entry in entries)
            {
                var record = new BrowserViewRecord(
                    "v" + _nextView++, NormalizeRegion(entry.Region), entry.Crop, entry.Bounds,
                    windowHandle, taskEpoch, tabIdentity, _nextView - 1)
                {
                    MonitorBounds = entry.MonitorBounds
                };
                records.Add(record);
            }
            _current = null;
            _group = records.Count > 0 ? records : null;
            return records;
        }
    }

    private bool TryFindActiveLocked(string id, out BrowserViewRecord record)
    {
        if (_group is { Count: > 0 } group)
        {
            foreach (var candidate in group)
            {
                if (string.Equals(candidate.ViewId, id, StringComparison.OrdinalIgnoreCase))
                {
                    record = candidate;
                    return true;
                }
            }
            record = default;
            return false;
        }
        if (_current is { } current && string.Equals(current.ViewId, id, StringComparison.OrdinalIgnoreCase))
        {
            record = current;
            return true;
        }
        record = default;
        return false;
    }

    private bool ResolveLocked(
        string? viewId, string? explicitRegion, PcTools.ScreenshotCrop? explicitCrop, bool checkExplicitCrop,
        int currentTaskEpoch, IntPtr currentTaskHandle, string? currentTabIdentity, bool forZoom,
        out BrowserViewRecord record, out string error)
    {
        record = default;
        error = "";
        var hasViews = _group is { Count: > 0 } || _current is not null;
        if (!hasViews)
        {
            error = "Error: no screenshot/action view is available yet. Take a fresh screenshot and pass its view_id.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(viewId))
        {
            error = forZoom
                ? "Error: a chained zoom requires the view_id returned with the screenshot/action image you are zooming from. Take a fresh screenshot and pass its view_id."
                : "Error: this action requires the view_id returned with the screenshot/action image you are aiming from " +
                  "(coordinates are ambiguous without it). Take a fresh screenshot and pass its view_id.";
            return false;
        }
        var id = viewId.Trim();
        if (!TryFindActiveLocked(id, out var current))
        {
            var recovery = forZoom
                ? "take a fresh screenshot before zooming."
                : "take a fresh screenshot (or use the latest action result's view) before clicking/scrolling.";
            const string rejected = "An older crop/view is rejected instead of silently reusing the latest mutable crop; ";
            if (_group is { Count: > 0 } activeGroup)
            {
                var ids = string.Join(", ", activeGroup.Select(v => $"\"{v.ViewId}\""));
                error = $"Error: view_id \"{id}\" is stale or unknown (the current view_ids are {ids}). " + rejected + recovery;
            }
            else if (_current is { } latest)
            {
                error = $"Error: view_id \"{id}\" is stale or unknown (the current view_id is \"{latest.ViewId}\"). " + rejected + recovery;
            }
            else
            {
                error = "Error: no screenshot/action view is available yet. Take a fresh screenshot and pass its view_id.";
            }
            return false;
        }
        if (current.TaskEpoch != currentTaskEpoch)
        {
            error = forZoom
                ? "Error: that view belongs to an earlier task; take a fresh screenshot before zooming."
                : "Error: that view belongs to an earlier task; take a fresh screenshot before clicking/scrolling.";
            return false;
        }
        if (!current.WindowScoped &&
            current.WindowHandle != IntPtr.Zero && currentTaskHandle != IntPtr.Zero &&
            current.WindowHandle != currentTaskHandle)
        {
            error = "Error: that view belongs to a different browser window/task tab; take a fresh screenshot of the intended page.";
            return false;
        }
        if (!string.IsNullOrEmpty(current.TabIdentity) &&
            !string.Equals(current.TabIdentity, currentTabIdentity ?? "", StringComparison.Ordinal))
        {
            error = forZoom
                ? "Error: the selected task tab changed since that screenshot; take a fresh screenshot before zooming."
                : "Error: the selected task tab changed since that screenshot; take a fresh screenshot before clicking/scrolling.";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(explicitRegion) &&
            !string.Equals(NormalizeRegion(explicitRegion), current.Region, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Error: region \"{explicitRegion}\" does not match view_id \"{current.ViewId}\" (the view is on {current.Region}); coordinates are ambiguous. Omit region or take a fresh screenshot.";
            return false;
        }
        if (checkExplicitCrop && explicitCrop is { } crop &&
            (current.Crop is not { } viewCrop || !CropEquals(crop, viewCrop)))
        {
            error = $"Error: crop_* values do not match view_id \"{current.ViewId}\"; coordinates are ambiguous. Omit crop_* (the view already carries its crop) or take a fresh screenshot.";
            return false;
        }
        record = current;
        return true;
    }

    /// <summary>
    /// Resolves a current (single or block-group) view as the parent for a chained zoom:
    /// stale/unknown, epoch/window/tab-mismatched or region-conflicting views are rejected.
    /// </summary>
    internal bool TryResolveForZoom(
        string? viewId, string? explicitRegion,
        int currentTaskEpoch, IntPtr currentTaskHandle, string? currentTabIdentity,
        out BrowserViewRecord record, out string error)
    {
        lock (_gate)
        {
            return ResolveLocked(viewId, explicitRegion, null, checkExplicitCrop: false,
                currentTaskEpoch, currentTaskHandle, currentTabIdentity, forZoom: true,
                out record, out error);
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _current = null;
            _group = null;
        }
    }

    internal BrowserViewRecord? Current
    {
        get { lock (_gate) return _current; }
    }

    internal IReadOnlyList<BrowserViewRecord>? CurrentGroup
    {
        get { lock (_gate) return _group; }
    }

    private static bool CropEquals(PcTools.ScreenshotCrop left, PcTools.ScreenshotCrop right) =>
        Math.Abs(left.X - right.X) < 0.01 && Math.Abs(left.Y - right.Y) < 0.01 &&
        Math.Abs(left.Width - right.Width) < 0.01 && Math.Abs(left.Height - right.Height) < 0.01;

    internal bool TryResolve(
        string? viewId, string? explicitRegion, PcTools.ScreenshotCrop? explicitCrop,
        int currentTaskEpoch, IntPtr currentTaskHandle, string? currentTabIdentity,
        out BrowserViewRecord record, out string error)
    {
        lock (_gate)
        {
            return ResolveLocked(viewId, explicitRegion, explicitCrop, checkExplicitCrop: true,
                currentTaskEpoch, currentTaskHandle, currentTabIdentity, forZoom: false,
                out record, out error);
        }
    }

    internal bool TryMapPoint(
        string? viewId, string? explicitRegion, PcTools.ScreenshotCrop? explicitCrop,
        int currentTaskEpoch, IntPtr currentTaskHandle, string? currentTabIdentity,
        double x, double y, out int px, out int py, out BrowserViewRecord record, out string error)
    {
        px = 0;
        py = 0;
        if (!TryResolve(viewId, explicitRegion, explicitCrop, currentTaskEpoch, currentTaskHandle,
                currentTabIdentity, out record, out error))
        {
            return false;
        }
        (px, py) = PcTools.MapNormalizedToScreen(x, y, record.Bounds);
        return true;
    }
}

/// <summary>
/// Dispatches click/scroll only after the cursor was positioned AND read back at the
/// requested pixel. A failed placement sends no mouse input and returns the actual error.
/// </summary>
internal static class BrowserPointerDispatcher
{
    internal static async Task<(bool Dispatched, string Error)> MoveAsync(
        IBrowserUiBackend backend, int px, int py,
        CancellationToken cancellationToken = default)
    {
        var placement = await backend.PlaceCursorAsync(px, py, cancellationToken);
        if (!placement.Placed)
        {
            var why = string.IsNullOrWhiteSpace(placement.Error) ? "cursor readback did not match" : placement.Error;
            return (false, $"Error: could not move the cursor to screen ({px},{py}): {why}. No mouse input was sent.");
        }
        return (true, "");
    }

    internal static async Task<(bool Dispatched, string Error)> ClickAsync(
        IBrowserUiBackend backend, int px, int py, string button, bool doubleClick,
        CancellationToken cancellationToken = default)
    {
        var placement = await backend.PlaceCursorAsync(px, py, cancellationToken);
        if (!placement.Placed)
        {
            var why = string.IsNullOrWhiteSpace(placement.Error) ? "cursor readback did not match" : placement.Error;
            return (false, $"Error: could not place the cursor at screen ({px},{py}): {why}. No click was sent at the old cursor position.");
        }
        var sent = await backend.SendClickAsync(button, doubleClick, cancellationToken);
        return sent
            ? (true, "")
            : (false, "Error: the click could not be sent (SendInput failed).");
    }

    internal static async Task<(bool Dispatched, string Error)> ScrollAsync(
        IBrowserUiBackend backend, int px, int py, int deltaSteps,
        CancellationToken cancellationToken = default)
    {
        var placement = await backend.PlaceCursorAsync(px, py, cancellationToken);
        if (!placement.Placed)
        {
            var why = string.IsNullOrWhiteSpace(placement.Error) ? "cursor readback did not match" : placement.Error;
            return (false, $"Error: could not place the cursor at screen ({px},{py}): {why}. No scroll input was sent at the old cursor position.");
        }
        var sent = await backend.SendScrollAsync(deltaSteps, cancellationToken);
        return sent
            ? (true, "")
            : (false, "Error: scrolling failed (SendInput).");
    }
}

/// <summary>
/// Browser chrome decision combining UIA point/ancestor classification with the page
/// content bounds and the conservative top chrome band rule for unknown targets.
/// </summary>
internal static class BrowserChromePolicy
{
    internal static bool InTopChromeBand(int windowTop, int windowHeight, int y)
    {
        if (windowHeight <= 0) return false;
        var bandBottom = windowTop + Math.Min(windowHeight * 0.3, 260);
        return y >= windowTop && y <= bandBottom;
    }

    internal static string? Evaluate(
        BrowserPointClassification? point, BrowserPageInfo.PageContentBounds? bounds,
        Rectangle windowRect, int x, int y)
    {
        const string suffix =
            " Take a fresh screenshot (crop_* for a small target), use that view_id, and aim at page content. " +
            "Use open_url or key_press for navigation instead of clicking browser controls.";
        if (point is { Class: BrowserPointClass.Chrome } chrome)
        {
            var reason = string.IsNullOrWhiteSpace(chrome.Reason) ? "browser control" : chrome.Reason;
            return $"Refused: that point is on a browser control ({reason}), not page content. Clicking it changes tabs/bookmarks/settings." + suffix;
        }
        if (point is { Class: BrowserPointClass.Page }) return null;
        if (bounds is { } b && !b.IsEmpty && !b.Contains(x, y))
        {
            return "Refused: that point is outside the page content area (browser chrome: tab strip, bookmarks/address bar)." + suffix;
        }
        if (InTopChromeBand(windowRect.Top, windowRect.Height, y))
        {
            return "Refused: the target at that point could not be classified as page content and it lies in the top browser chrome band; " +
                   "treating an unknown target there conservatively as browser chrome." + suffix;
        }
        return null;
    }
}

/// <summary>Result of validating the selected task tab and its observed address.</summary>
internal readonly record struct BrowserTabGuardResult(
    bool Ok, string? Error, bool SelectedTabVerified, bool RedirectedInsideTab, Uri? UpdatedUri);

/// <summary>
/// Validates the selected task tab by its UIA runtime id at adoption and checks the
/// observed address against the task page. A different selected tab is refused even when
/// it shows the same host; same-host redirects may update the URI only inside the
/// verified selected tab.
/// </summary>
internal static class BrowserTabGuard
{
    private static bool SameRuntimeId(int[]? left, int[]? right) =>
        left is { Length: > 0 } && right is { Length: > 0 } && left.SequenceEqual(right);

    internal static bool SelectedTabMatches(
        IReadOnlyList<BrowserPageInfo.BrowserTab>? tabs, int[]? expectedRuntimeId)
    {
        if (expectedRuntimeId is not { Length: > 0 }) return true;
        if (tabs is null || tabs.Count == 0) return false;
        var selected = tabs.FirstOrDefault(t => t.Selected);
        return selected.RuntimeId is { Length: > 0 } && SameRuntimeId(selected.RuntimeId, expectedRuntimeId);
    }

    internal static string? SelectedTabError(
        IReadOnlyList<BrowserPageInfo.BrowserTab>? tabs, int[]? expectedRuntimeId)
    {
        if (expectedRuntimeId is not { Length: > 0 }) return null;
        if (tabs is null || tabs.Count == 0)
        {
            return "Refused: could not verify that the task's selected browser tab is still active (UI Automation tab strip unavailable). " +
                   "No input was sent. Activate the task tab or take a fresh screenshot before acting.";
        }
        var selected = tabs.FirstOrDefault(t => t.Selected);
        if (selected.RuntimeId is not { Length: > 0 } || !SameRuntimeId(selected.RuntimeId, expectedRuntimeId))
        {
            return "Refused: a different browser tab is now selected in the task window (even if it shows the same host/page). " +
                   "No input was sent. Return to the task's own tab or create a new task tab with open_url / key_press 'ctrl+t'.";
        }
        return null;
    }

    private static bool TaskIdentityMatches(string? address, Uri expected)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        // Same normalized FULL-URI comparison used by the address bar/URL verification.
        return BrowserPageInfo.AddressBarValueMatches(address, expected.AbsoluteUri);
    }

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

    internal static BrowserTabGuardResult Validate(
        IReadOnlyList<BrowserPageInfo.BrowserTab>? tabs, int[]? expectedRuntimeId,
        string? address, string? title, Uri? taskUri, bool allowBlockedPage,
        Func<string, string, bool> isBlockedPage, Func<Uri, bool> isTaskPageAddress)
    {
        _ = isTaskPageAddress;
        var selectedError = SelectedTabError(tabs, expectedRuntimeId);
        if (selectedError is not null)
        {
            return new BrowserTabGuardResult(false, selectedError, false, false, null);
        }
        // A verified selected tab is authoritative: the task's own tab is active, so input is
        // allowed regardless of the address bar (including unreadable addresses or navigations).
        if (expectedRuntimeId is { Length: > 0 })
        {
            return new BrowserTabGuardResult(true, null, true, false, null);
        }
        var selectedVerified = expectedRuntimeId is { Length: > 0 };

        // Unknown/unreadable address never authorizes input: require a readable address.
        if (string.IsNullOrWhiteSpace(address))
        {
            return new BrowserTabGuardResult(false,
                "Refused: the task tab's address could not be read to verify it is still the task page. No input was sent. " +
                "Take a fresh screenshot or reactivate/verify the task tab before acting.",
                selectedVerified, false, null);
        }

        if (allowBlockedPage && isBlockedPage(address, title ?? ""))
        {
            return new BrowserTabGuardResult(true, null, selectedVerified, false, null);
        }

        if (taskUri is not null)
        {
            if (TaskIdentityMatches(address, taskUri))
            {
                return new BrowserTabGuardResult(true, null, selectedVerified, false, null);
            }
            // Input requires the FULL normalized URI to match the task page; a different
            // same-host path/query is not accepted as a host-only redirect for input.
            return new BrowserTabGuardResult(false,
                "Refused: the task's browser window is showing a different page/tab (full URL does not match the task page), not the task page. " +
                "No input was sent. Activate the task tab or create a new one (open_url / key_press 'ctrl+t') before acting.",
                selectedVerified, false, null);
        }

        if (!LooksLikeNewTabAddress(address))
        {
            return new BrowserTabGuardResult(false,
                "Refused: the task's browser tab is showing a page this task did not open. " +
                "No input was sent. Activate the task tab or create a new one (open_url / key_press 'ctrl+t') before acting.",
                selectedVerified, false, null);
        }
        return new BrowserTabGuardResult(true, null, selectedVerified, false, null);
    }

    internal static async Task<BrowserTabGuardResult> ValidateAsync(
        IBrowserUiBackend backend, IntPtr hwnd, int[]? expectedRuntimeId,
        string? address, string? title, Uri? taskUri, bool allowBlockedPage,
        Func<string, string, bool> isBlockedPage, Func<Uri, bool> isTaskPageAddress,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<BrowserPageInfo.BrowserTab>? tabs = null;
        if (expectedRuntimeId is { Length: > 0 })
        {
            tabs = await backend.GetTabsAsync(hwnd, cancellationToken);
        }
        return Validate(tabs, expectedRuntimeId, address, title, taskUri, allowBlockedPage,
            isBlockedPage, isTaskPageAddress);
    }
}

/// <summary>Revalidates stored screenshot-time view bounds against dispatch-time geometry.</summary>
internal static class BrowserViewGeometry
{
    internal static bool BoundsMatch(Rectangle stored, Rectangle current) => stored == current;

    internal static Rectangle MapWindowViewBounds(Rectangle anchor, Rectangle viewBounds, Rectangle currentWindow)
    {
        if (currentWindow == anchor || anchor.Width <= 0 || anchor.Height <= 0)
            return viewBounds;

        var sx = currentWindow.Width / (double)anchor.Width;
        var sy = currentWindow.Height / (double)anchor.Height;
        var left = currentWindow.Left + (int)Math.Round((viewBounds.Left - anchor.Left) * sx);
        var top = currentWindow.Top + (int)Math.Round((viewBounds.Top - anchor.Top) * sy);
        var width = Math.Max(1, (int)Math.Round(viewBounds.Width * sx));
        var height = Math.Max(1, (int)Math.Round(viewBounds.Height * sy));

        left = Math.Min(Math.Max(left, currentWindow.Left), currentWindow.Right - 1);
        top = Math.Min(Math.Max(top, currentWindow.Top), currentWindow.Bottom - 1);
        width = Math.Min(width, currentWindow.Right - left);
        height = Math.Min(height, currentWindow.Bottom - top);

        return new Rectangle(left, top, width, height);
    }

    internal static bool TryResolveDispatchBounds(Rectangle? storedViewBounds, Rectangle regionBounds, bool windowScoped, out Rectangle bounds, out string error)
    {
        if (storedViewBounds is null)
        {
            bounds = regionBounds;
            error = "";
            return true;
        }
        if (windowScoped)
        {
            bounds = storedViewBounds.Value;
            error = "";
            return true;
        }
        if (BoundsMatch(storedViewBounds.Value, regionBounds))
        {
            bounds = storedViewBounds.Value;
            error = "";
            return true;
        }
        bounds = regionBounds;
        error = GeometryChangedError(null);
        return false;
    }

    internal static string GeometryChangedError(string? viewId)
    {
        var label = string.IsNullOrWhiteSpace(viewId) ? "the captured view" : $"view_id \"{viewId}\"";
        return $"Error: the screen/view geometry changed since {label} was captured (monitor/window layout changed); " +
               "the click/scroll was refused rather than dispatching against different pixels. Take a fresh screenshot and use its new view_id.";
    }
}
