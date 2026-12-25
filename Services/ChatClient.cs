using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Collections;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using Harness = LocalAiServer.Services.Harness;

namespace LocalAiServer.Services;

/// <summary>A tool call emitted by the model (OpenAI function-calling shape).</summary>
public sealed record ToolCall(string Id, string Name, string Arguments, JsonElement? ExtraContent = null, string? ThoughtSignature = null);

/// <summary>One image returned by a tool, with optional dimensions/token cost for budgeting.</summary>
public sealed record ToolImage(string ImageDataUri, int? ImageWidth = null, int? ImageHeight = null, int? ImageTokens = null);

/// <summary>
/// Outcome of one tool call: the text fed back to the model, plus optionally an
/// image (a screenshot) shown to it as a user-style image message, the shape
/// chat attachments already use, since tool-role image parts are ignored by
/// some local servers. Plain string results convert implicitly.
/// </summary>
public sealed record ToolResult(
    string Text, string? ImageDataUri = null,
    bool? ScreenChanged = null, bool? Navigated = null, string? PageTitle = null,
    bool? Settled = null,
    bool? InputApplied = null,
    bool? SubmitAttempted = null,
    bool? SubmitBlocked = null,
    bool? AddressMatch = null,
    string? AddressClass = null,
    string? FocusKind = null,
    string? ViewId = null,
    bool? NavigationVerified = null,
    bool? Dispatched = null,
    long? TargetHwnd = null,
    int? ImageWidth = null,
    int? ImageHeight = null,
    IReadOnlyList<ToolImage>? Images = null)
{
    public static implicit operator ToolResult(string text) => new(text);
}

/// <summary>
/// Per-image vision token costs keyed by the exact data-URI string instance attached to a
/// screenshot/turn. Using reference-keyed weak entries avoids hashing large base64 strings
/// and lets entries be collected with the messages that reference them.
/// </summary>
internal static class ImageCostRegistry
{
    private sealed class Box { public int Tokens; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, Box> Costs = new();

    internal static void Register(string? dataUri, int width, int height)
    {
        if (string.IsNullOrEmpty(dataUri) || width <= 0 || height <= 0) return;
        if (!dataUri.StartsWith("data:image/", StringComparison.Ordinal)) return;
        Costs.AddOrUpdate(dataUri, new Box { Tokens = ChatClient.EstimateImageTokens(width, height) });
    }

    internal static void RegisterTokens(string? dataUri, int tokens)
    {
        if (string.IsNullOrEmpty(dataUri) || tokens <= 0) return;
        if (!dataUri.StartsWith("data:image/", StringComparison.Ordinal)) return;
        Costs.AddOrUpdate(dataUri, new Box { Tokens = tokens });
    }

    internal static bool TryGet(string? dataUri, out int tokens)
    {
        tokens = 0;
        if (string.IsNullOrEmpty(dataUri)) return false;
        if (Costs.TryGetValue(dataUri, out var box))
        {
            tokens = box.Tokens;
            return true;
        }
        return false;
    }
}

/// <summary>
/// Talks to an OpenAI-compatible /v1/chat/completions endpoint (the local engine on
/// 127.0.0.1, or a remote cloud provider, see <see cref="ChatTargetResolver"/>) and streams tokens.
/// </summary>
public sealed class ChatClient : Harness.IChatModelClient, IDisposable
{
    // Dependent tool rounds per reply (open -> wait -> act -> verify chains) before
    // a final tool-less round forces the answer. Agent tasks plan + verify, so they
    // legitimately need more rounds than a single lookup; the no-progress task
    // limit (and the duplicate-call guard) still bound runaway loops.
    private const int MaxToolRounds = 30;

    /// <summary>
    /// Marks the boundary between successive tool rounds in streamed display text.
    /// Renderers split on it so each new agent update alternates shade as one block,
    /// while blank-line paragraphs inside the same result stay grouped. It is never
    /// sent to the model (browser history strips it; desktop exports clean it).
    /// </summary>
    public const string RoundSeparator = "\u001E";

    // Cap on one tool result fed back into the conversation, so a huge listing/file/web
    // page cannot blow up the prompt (and the engine's memory) in a single round. When a
    // round has several calls the cap is split between them, so one round can never inject
    // more than this much tool text at once.
    private const int MaxToolResultChars = 12_000;
    private const int MinToolResultChars = 2_000;

    // Conservative characters-per-token ratio for prompt-size estimates. Code, JSON and
    // PowerShell output tokenize denser than prose, so underestimating would risk a 400.
    internal const double CharsPerToken = 3.5;

    // What one attached image (a base64 data URI) costs an engine's vision encoder. Matches
    // the media_tokens the local server reports (image_tokens=880); its base64 length is
    // never charged as text.
    internal const int ImageTokenCost = 880;

    // Per-image vision cost scales with the actual displayed pixel area (~1 token per
    // 1048 pixels, matching the old 880-token cost for a 1280x720 image). Dimensions
    // travel with each captured screenshot via ImageCostRegistry; images with unknown
    // dimensions fall back to ImageTokenCost.
    internal const int ImagePixelsPerToken = 1048;

    internal static int EstimateImageTokens(int width, int height)
    {
        if (width <= 0 || height <= 0) return ImageTokenCost;
        var pixels = (long)width * height;
        return (int)Math.Max(1, (pixels + ImagePixelsPerToken - 1) / ImagePixelsPerToken);
    }

    // Headroom kept free below the context window when sizing max_tokens, and the smallest
    // output cap worth sending.
    private const int ContextSafetyMargin = 512;
    private const int MinOutputTokens = 256;

    // Aim to leave at least this much room for the answer before sending a round. A
    // cap in the low hundreds of tokens makes the engine cut the turn off mid-sentence
    // before the model can issue its next tool call; when a long task leaves less room
    // than this, older tool output is compacted further (see StreamRoundsAsync).
    private const int PreferredOutputTokens = 2_048;

    // How many times one reply may be continued after the engine stopped a turn before
    // the model finished its sentence or delivered its tool call.
    private const int MaxCutoffContinuations = 3;

    // How many CONSECUTIVE text-only nudges a reply may get while its plan still has
    // actionable steps (see StreamRoundsAsync). The count resets whenever a round
    // actually calls a tool, so a model that stops to narrate several times over a
    // long task cannot exhaust the whole reply's budget in its first stops.
    private const int MaxPlanNudges = 3;

    // Loop circuit-breaker for guarded/refused calls (see StreamRoundsAsync): a reply
    // where this many actions fail or are refused in a row with no progress gets a
    // warning, and this many stops the task early instead of burning the whole
    // inactivity timeout repeating blocked calls.
    private const int StallWarningThreshold = 3;
    private const int StallStopThreshold = 5;

    // Candidate stall guard: consecutive calls on an active candidate without
    // verified progress (see StreamRoundsAsync). At CandidateStallWarningSteps the
    // tool result carries a [app] CANDIDATE STALL note; at CandidateStallBlockSteps
    // browser actions and web_fetch are refused until candidate_result advances.
    private const int CandidateStallWarningSteps = 4;
    private const int CandidateStallBlockSteps = 6;

    internal static bool IsCandidateStallAction(string? name) => name is "open_url" or "click_at" or "type_text" or "key_press" or "scroll_at" or "mouse_move" or "browser_back" or "browser_forward" or "web_fetch";

    // Maximum fraction of a small/medium context window the serialized tool schemas
    // may occupy before their prose descriptions are shortened. On a 16k window the
    // full desktop schemas alone were ~8.6k tokens (~52%), leaving almost no room for
    // a screenshot, thinking and the answer.
    private const double ToolSchemaBudgetFraction = 0.35;

    // Fraction of the context a request's prompt may use before old tool output is
    // compacted. Keeps roughly a third of the window available for the answer.
    private const double CompactionThreshold = 0.65;

    // Shared answer policy for questions the user's reference material may cover:
    // Resources folder (recursively) first, then web search, then honestly say "I don't know".
    private const string KnowledgeAnswerPolicy =
        "ANSWER POLICY: For any question about a product, device, manual, procedure or any topic the reference material may cover: " +
        "(1) ALWAYS check the Resources folder first - including all of its subfolders - with search_resources, then use read_resource on the relevant files, and base the answer ONLY on the document text returned by those tools; " +
        "(2) summarize the relevant steps/answer briefly in your own plain-text words and mention the source file; never invent steps, menu names or values from a file title or general knowledge; if an excerpt is insufficient, call read_resource on the matching section (continue with the returned offset) or search_resources with different keywords before answering; " +
        "(3) only if the Resources folder has no answer, use web_search (and web_fetch on a result when needed); " +
        "(4) if neither the Resources folder nor web search gives a clear answer, reply plainly that you don't know instead of guessing. " +
        "Never write a tool call as plain text - use the tool-calling mechanism.";

    private const string NoResourcesAnswerPolicy =
        "ANSWER POLICY: No reference material is loaded. For questions that need facts, use web_search (and web_fetch when needed); " +
        "if web search gives no clear answer, reply plainly that you don't know instead of guessing. Never write a tool call as plain text - use the tool-calling mechanism.";

    // Newest tool results always stay verbatim so the model can keep working from them.
    private const int KeepRecentToolResults = 6;

    // How much of a compacted tool result is kept (usually a path, URL or command summary).
    private const int CompactedToolResultChars = 300;

    // Fraction of the context the chat history may occupy before older turns are dropped.
    internal const double HistoryBudgetFraction = 0.4;
    internal const double RemoteHistoryBudgetFraction = 0.7;

    internal static double HistoryBudgetFractionFor(bool remote) =>
        remote ? RemoteHistoryBudgetFraction : HistoryBudgetFraction;

    /// <summary>
    /// PC tools LAN network chat may use in read-only mode: file/system reads and
    /// screen reads only. Write/edit/delete/download/open/run/wait/click/type/key and
    /// window/volume changes are deliberately absent, and
    /// <see cref="ChatController.ExecuteBrowserReadToolAsync"/> refuses them again at
    /// execution time (defense in depth, not just hiding the definitions).
    /// </summary>
    public static readonly IReadOnlySet<string> BrowserReadToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "system_info", "list_directory", "find_files", "read_text_file", "get_file_info",
        "search_text_files", "list_processes", "list_bookmarks", "list_history",
        "display_info", "list_windows", "app_monitor", "get_volume", "screenshot", "screenshot_blocks"
    };

    internal const string VisionTierGuidance =
        "Vision tiers: (1) take an overview screenshot first; (2) use screenshot with crop_* (or a chained view_id) " +
        "for one small control/label; (3) use screenshot_blocks when the overview is too small/ambiguous or when " +
        "scanning several areas/items. For a block scan, use each block's own view_id for click_at/scroll_at/mouse_move; " +
        "never request more blocks than needed; blocks may be slower but are more accurate, and each block is bounded " +
        "in pixels/tokens.";

    private readonly HttpClient _http;

    /// <summary>
    /// True when the most recent streamed reply was stopped by the loop circuit-breaker
    /// (repeated/refused tool calls with no progress) rather than finishing normally.
    /// ChatController reads this after the stream ends so the task is classified as
    /// failed and keeps its compact continuation summary.
    /// </summary>
    internal bool LastReplyStalled { get; private set; }

    private static readonly object[] PcToolDefinitions =
    [
        new
        {
            type = "function",
            function = new
            {
                name = "list_bookmarks",
                description = "List the user's bookmarks (folder / title / URL) from Firefox, Chrome, Edge, Brave or Vivaldi bookmark backups, optionally filtered by a search term. READ-ONLY. Never use the browser's bookmarks sidebar, toolbar or manager and never click bookmarks in browser chrome; never invent guessed search/filter URL routes.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "Optional case-insensitive text matched against bookmark title, URL or folder (e.g. 'konosuba')" },
                        limit = new { type = "number", description = "Maximum results (default 100, max 300)" }
                    }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "list_history",
                description = "List recent browser history entries (title / URL / host / last visited / visit count) read from Firefox, Chrome, Edge, Brave, Vivaldi or Chromium history databases, ranked by recency and visit count, optionally filtered by a search term or to known music/video sites with media_only. READ-ONLY.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "Optional case-insensitive text matched against history title, URL or host (e.g. 'youtube' or 'anime')" },
                        media_only = new { type = "boolean", description = "True to return only known music/video streaming sites (YouTube, Spotify, SoundCloud, etc.)" },
                        limit = new { type = "number", description = "Maximum results (default 30, max 300)" }
                    }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "open_application",
                description = "Open an application on the user's PC by name (e.g. 'firefox', 'notepad') or full path, optionally with arguments such as a URL for a browser. The user is asked to confirm before launching.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        name = new { type = "string", description = "Application name or full path to the executable" },
                        arguments = new { type = "string", description = "Optional command-line arguments" }
                    },
                    required = new[] { "name" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "open_url",
                description = "Open or navigate to a URL in a browser. Each browser task gets its OWN tab: the first call without new_window launches the URL with explicit new-tab flags for known browsers (a running browser opens a NEW TAB; it starts a new window only when the browser is not running), and later calls in the same task navigate that SAME task tab in place, so retries do not pile up tabs. It NEVER navigates or reuses a tab the user already had open. Verification compares the normalized FULL URI (host+path+query) read from the target tab: exact requested URL, observed redirect final URL (described as a redirect, NOT an exact match), wrong page, and unreadable/unknown address are separate states; unknown readback is never optimistic and never becomes the task URI. The result includes a screenshot with a NEW view_id; title changes are hints only and title stability does not prove no navigation. Never guess or invent search/filter URLs (such as /search?keyword=... or /filter?keyword=...) or page slugs: never use the address bar to search, and use a site's visible search box via type_text target=\"page_field\" instead; open_url is only for URLs from the user or tools. Set new_window=true only when the task truly needs a separate browser window, and browser to 'chrome', 'edge' or 'firefox' to pick a specific browser. The user is asked to confirm before opening.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        url = new { type = "string", description = "The URL to open" },
                        new_window = new { type = "boolean", description = "True to open in a new browser window" },
                        browser = new { type = "string", description = "Which browser: 'default' (default), 'chrome', 'edge' or 'firefox'" }
                    },
                    required = new[] { "url" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "run_command",
                description = "Run a PowerShell command on the user's PC and return its output (exit code, stdout, stderr; 120 second timeout). Use for tasks no other tool covers. The user is asked to confirm the exact command before it runs. Do not use PowerShell/UIA scripts to close browser tabs or windows (Stop-Process, taskkill, CloseMainWindow, SendKeys, ctrl+w and similar are refused); to close the assistant's browser tab call key_press 'ctrl+w' instead.",
                parameters = new
                {
                    type = "object",
                    properties = new { command = new { type = "string", description = "The PowerShell command to run" } },
                    required = new[] { "command" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "wait",
                description = "The DO-NOTHING choice: wait for an action, click/mouse input, app response, browser page or command output to take effect, up to the given seconds. Use it after ANY action (click_at, type_text, key_press, mouse_move, scroll_at, open_url, open_application, run_command, etc.) whenever the result/response is still pending or the screen is still changing - do not click/press just to make progress, and never act just because time passed or a timeout/timer is running. It checks about once per second; while the browser still reports loading at the end of the allowance it extends the wait by another second at a time (bounded) instead of returning early, and it returns EARLY once the page has loaded and the screen stops changing. If the result says the browser tab STILL reports loading, do not click or press yet - call wait again (1 second is enough each check) and verify from the fresh screenshot before acting. Waiting is allowed to repeat; the task's global timeout is what eventually stops it. The result includes a screenshot of the screen, so ask for the full allowance you might need instead of guessing short (but ask short, 1-2s, when the screen will keep moving, e.g. playing video, since that never settles early). Capped at 60 seconds per call (and to the remaining agent inactivity budget); call again if a longer wait is needed. Usually no separate screenshot call is needed after wait.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        seconds = new { type = "number", description = "Maximum seconds to wait (0-60); returns early once the screen settles" },
                        monitor = new { type = "string", description = "Which physical monitor to watch/screenshot: 'primary', '1', '2', … or 'virtual' for all monitors (default: the monitor of your last screenshot, else primary). Use the live Display layout from the PC environment: the numbers are app monitor numbers (Screen order), not Windows Settings display numbers; relative positions/orientations and both numbers are listed there." }
                    },
                    required = new[] { "seconds" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "screenshot_blocks",
                description = "Tier-3 vision scan: capture the chosen monitor (or a focus_x/focus_y/focus_width/focus_height crop normalized 0-1000 over it) as a cols x rows grid (default 2x2, max 3x3 and 6 blocks) of overlapping zoomed block images, returning a text manifest plus every block image. Each block is a separate image with its own view_id and is bounded in pixels and image tokens (detail_max_side default 1024, clamped 512-1600; total image tokens capped by max_total_image_tokens default 2400, and further reduced for tight context windows). " + VisionTierGuidance + " Use focus_* to scan only the relevant area; blocks may be omitted/reduced when the token budget is tight, and a very tight context returns only the budget manifest. Window-first vision: during a task, screenshot with no arguments scans the task's own window (open_url/open_application/activate_window results already include a window screenshot); use screenshot_blocks only when a window/monitor overview is too small.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        region = new { type = "string", description = "Legacy 'primary'/'virtual'" },
                        monitor = new { type = "string", description = "'primary', '1', '2', ..." },
                        focus_x = new { type = "number", description = "Focus left 0-1000" },
                        focus_y = new { type = "number", description = "Focus top 0-1000" },
                        focus_width = new { type = "number", description = "Focus width 0-1000" },
                        focus_height = new { type = "number", description = "Focus height 0-1000" },
                        cols = new { type = "number", description = "Columns (default 2, max 3)" },
                        rows = new { type = "number", description = "Rows (default 2, max 3)" },
                        overlap = new { type = "number", description = "Percent (default 8, 0-50)" },
                        detail_max_side = new { type = "number", description = "Px (default 1024, 512-1600)" },
                        max_total_image_tokens = new { type = "number", description = "Token cap (default 2400)" }
                    }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "mouse_move",
                description = "Move the mouse cursor to normalized coordinates (0-1000 across the screenshot identified by view_id; 0,0 is top-left) WITHOUT clicking, so you can position the pointer precisely before click_at or scroll_at. REQUIRED view_id: pass the exact view_id returned with the screenshot/action image you are aiming from; an older/stale/unknown view_id or conflicting region/crop_* values are rejected instead of silently reusing the latest mutable crop. The cursor is placed at the mapped screen pixel and read back before reporting success; if placement or readback fails the actual error is returned. A selected-tab mismatch or a target that changed since the view was taken is refused. A mouse move does not click or change the page; take a fresh screenshot (use crop_* for small targets) before aiming, then inspect the result with click_at/scroll_at. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        x = new { type = "number", description = "Horizontal position, 0-1000 across the screenshot width" },
                        y = new { type = "number", description = "Vertical position, 0-1000 across the screenshot height" },
                        view_id = new { type = "string", description = "Required view_id returned with the screenshot/action image you are aiming from (e.g. v3). The view carries its region and crop; an older/stale view_id or conflicting crop_* values are rejected." },
                        region = new { type = "string", description = "Optional screen region; when given it must match the view_id's region ('primary', '1', '2', 'virtual')" },
                        crop_x = new { type = "number", description = "Optional legacy crop left edge; when given it must match the view_id's crop, otherwise omit it and let view_id carry the crop" },
                        crop_y = new { type = "number", description = "Optional legacy crop top edge; must match view_id when given" },
                        crop_width = new { type = "number", description = "Optional legacy crop width; must match view_id when given" },
                        crop_height = new { type = "number", description = "Optional legacy crop height; must match view_id when given" }
                    },
                    required = new[] { "x", "y", "view_id" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "click_at",
                description = "Click the mouse at normalized coordinates (0-1000 across the screenshot identified by view_id; 0,0 is top-left). REQUIRED view_id: pass the exact view_id returned with the screenshot/action image you are aiming from; an older/stale/unknown view_id or conflicting region/crop_* values are rejected instead of silently reusing the latest mutable crop. A click that would land on the browser's own chrome (tab strip, bookmarks toolbar or address bar) is refused using UIA point/ancestor classification (unknown targets in the top chrome band are treated conservatively), while page document/content controls remain clickable. The cursor is placed and read back before dispatch; if placement fails no click is sent and the actual error is returned. A selected-tab mismatch (even on the same host) is refused. The result includes a screenshot with a NEW view_id after the click settles, the task's page history, and structured outcome fields: verified navigation comes from before/after full URIs in the verified selected tab; changed=false is only a hint and not proof of failure, and title stability is not proof of no navigation. The first action of a task asks the user to confirm; after approval the target is reactivated/revalidated. If the task tab still reports loading, the click is NOT sent and a fresh screenshot is returned; call wait, confirm loading finished, then re-aim from the new view_id. The result attaches a fresh screenshot of the clicked window (or monitor) with a new view_id and states whether the window's pixels changed; if it says the window did not visibly change, zoom in on the target with that view_id + crop_* and re-aim instead of repeating the same click. Clicks inside the task's own verified selected tab are allowed after normal in-tab navigation (search results, links, redirects); only a different tab or browser window is refused.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        x = new { type = "number", description = "Horizontal position, 0-1000 across the screenshot width" },
                        y = new { type = "number", description = "Vertical position, 0-1000 across the screenshot height" },
                        button = new { type = "string", description = "Mouse button: 'left' (default), 'right' or 'middle'" },
                        double_click = new { type = "boolean", description = "True for a double-click" },
                        view_id = new { type = "string", description = "Required view_id returned with the screenshot/action image you are aiming from (e.g. v3). The view carries its region and crop; an older/stale view_id or conflicting crop_* values are rejected." },
                        region = new { type = "string", description = "Optional screen region; when given it must match the view_id's region ('primary', '1', '2', 'virtual')" },
                        crop_x = new { type = "number", description = "Optional legacy crop left edge; when given it must match the view_id's crop, otherwise omit it and let view_id carry the crop" },
                        crop_y = new { type = "number", description = "Optional legacy crop top edge; must match view_id when given" },
                        crop_width = new { type = "number", description = "Optional legacy crop width; must match view_id when given" },
                        crop_height = new { type = "number", description = "Optional legacy crop height; must match view_id when given" }
                    },
                    required = new[] { "x", "y", "view_id" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "type_text",
                description = "Type text at the current cursor position (the focused field or app). The user confirms the exact text first. target=\"page_field\" is required for a site's visible search field: the guard requires a readable focused PageField immediately before typing AND again immediately before Enter; AddressBar, Page, Unknown, and empty/unreadable field state return a recovery result instead of blindly typing/submitting. target=\"address_bar\" is refused while a browser task tab is open and is NEVER for searches - use the site's visible search box with target=\"page_field\" and open_url for navigation. target=\"any\" is the backward-compatible default. The flow prefers UIA ValuePattern.SetValue plus exact readback, otherwise deliberately selects existing content (ctrl+a), types in bounded chunks, verifies EXACT field equality (not Contains - stale-plus-new text is rejected), stops after one bounded correction attempt, and reports partial SendInput insertion counts without blind retry. Before Enter the field is read again and matched exactly; if blocked, Enter is not pressed and the result says SubmitBlocked. If the task tab still reports loading, typing/submitting into the page is NOT sent and a fresh screenshot is returned; call wait, confirm loading finished, then re-aim from the new view_id. The result includes a screenshot with a new view_id after typing. Shortcut notation such as 'ctrl+a', 'ctrl+l' or 'alt+tab' is sent as a key press instead of being typed (use key_press for deliberate shortcuts).",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        text = new { type = "string", description = "Text to type" },
                        submit = new { type = "boolean", description = "True to press Enter right after typing, to submit a search box / address bar in the same round" },
                        target = new { type = "string", description = "Typing intent: 'page_field' for a site's visible page search field (requires readable PageField focus immediately before typing and before Enter; AddressBar/Page/Unknown/empty/truncated refuses), 'address_bar' for a deliberate browser web search/URL after Ctrl+L (requires AddressBar focus), 'any' (default, backward compatible) for other apps/fields." },
                        region = new { type = "string", description = "Monitor to screenshot after typing: 'primary', '1', '2', … (default: your last screenshot's monitor). Use the exact monitor reported when the window opened; numbers follow the live Display layout, not Windows display numbers." }
                    },
                    required = new[] { "text" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "key_press",
                description = "Press a key or combination such as 'enter', 'escape', 'tab', 'space', 'ctrl+l', 'alt+Tab' or 'F5'. The user confirms first. Never use the browser address bar to search: 'ctrl+l' is refused for searches during a browser task - use the site's visible search box with type_text target=\"page_field\", and open_url for a URL. In a browser, 'ctrl+t' creates the task's dedicated tab when you only need the browser's own UI (history, new tab), and 'ctrl+w' closes the task's tab - never use either in a tab the user already had open; if a follow-up asks to close the tab this assistant opened earlier, key_press 'ctrl+w' closes ONLY that exact tab by identity (never all tabs/windows), and closing browser tabs/windows with run_command PowerShell/UIA scripts is refused; bookmarks sidebar/toolbar shortcuts are refused. If the task tab still reports loading, Enter/F5/back/forward are NOT sent and a fresh screenshot is returned; call wait, confirm loading finished, then re-aim and retry. For navigation keys the result includes a settled screenshot with a new view_id and structured evidence: navigation is verified only from the selected task tab's before/after full URIs; title changes are hints only and title stability does not prove no navigation. If the task already has its own tab, 'ctrl+t' is refused ('task tab already exists'): reuse the task tab, or close it first with ctrl+w and then open a new one.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        keys = new { type = "string", description = "Key name or +-combination, e.g. ctrl+l" },
                        region = new { type = "string", description = "Monitor to screenshot after enter/F5/ctrl+r: 'primary', '1', '2', … (default: your last screenshot's monitor)" }
                    },
                    required = new[] { "keys" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "browser_back",
                description = "Go back one page in the current browser task tab's history (the same navigation as pressing Alt+Left, but explicit and revalidated against the task tab). Requires the task's own browser tab: it is refused when no task tab exists or the task tab/selected tab changed, and it is revalidated immediately before sending. The user confirms first. The result includes a settled screenshot with a new view_id and structured evidence: navigation is verified from the selected task tab's before/after full URIs; title changes are hints only.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        region = new { type = "string", description = "Monitor to screenshot after navigating back: 'primary', '1', '2', … (default: your last screenshot's monitor)" }
                    }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "browser_forward",
                description = "Go forward one page in the current browser task tab's history (the same navigation as pressing Alt+Right, but explicit and revalidated against the task tab). Requires the task's own browser tab: it is refused when no task tab exists or the task tab/selected tab changed, and it is revalidated immediately before sending. The user confirms first. The result includes a settled screenshot with a new view_id and structured evidence: navigation is verified from the selected task tab's before/after full URIs; title changes are hints only.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        region = new { type = "string", description = "Monitor to screenshot after navigating forward: 'primary', '1', '2', … (default: your last screenshot's monitor)" }
                    }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "scroll_at",
                description = "Scroll the mouse wheel at normalized coordinates (0-1000 across the screenshot identified by view_id). REQUIRED view_id: pass the view_id returned with the screenshot/action image you are aiming from (stale/older views and conflicting region/crop_* values are rejected). delta_y positive scrolls the page down, negative up; magnitude is wheel clicks (typically 3-10). The cursor is placed and read back before dispatch; if placement fails no scroll input is sent and the actual error is returned. The result includes a screenshot with a new view_id after the scroll settles. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        x = new { type = "number", description = "Horizontal position, 0-1000 across the screenshot width" },
                        y = new { type = "number", description = "Vertical position, 0-1000 across the screenshot height" },
                        delta_y = new { type = "number", description = "Wheel clicks: positive = scroll down, negative = scroll up" },
                        view_id = new { type = "string", description = "Required view_id returned with the screenshot/action image you are aiming from; the view carries its region and crop and stale/conflicting views are rejected" },
                        region = new { type = "string", description = "Optional screen region; when given it must match the view_id's region" },
                        crop_x = new { type = "number", description = "Optional legacy crop left edge; must match the view_id's crop when given" },
                        crop_y = new { type = "number", description = "Optional legacy crop top edge; must match view_id when given" },
                        crop_width = new { type = "number", description = "Optional legacy crop width; must match view_id when given" },
                        crop_height = new { type = "number", description = "Optional legacy crop height; must match view_id when given" }
                    },
                    required = new[] { "x", "y", "delta_y", "view_id" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "set_plan",
                description = "Record the step-by-step plan for a multi-step task (shown to the user above your reply as an activity checklist). Call this BEFORE the first action of any task with 2+ steps, then execute one step at a time and report each with update_plan. Calling it asks nothing and needs no confirmation.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        goal = new { type = "string", description = "One-line summary of the overall goal" },
                        steps = new { type = "array", items = new { type = "string" }, description = "Ordered step descriptions, e.g. [\"Open the app\", \"Find the item\", \"Confirm the result\"]" }
                    },
                    required = new[] { "steps" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "update_plan",
                description = "Report progress on one plan step set with set_plan: status 'done', 'failed', 'blocked' or 'in_progress', with an optional short note. Call after each step (especially after verifying with a screenshot) and always mark the final step.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        step = new { type = "number", description = "1-based step number from set_plan" },
                        status = new { type = "string", description = "'in_progress', 'done', 'failed' or 'blocked'" },
                        note = new { type = "string", description = "Optional short result note" }
                    },
                    required = new[] { "step", "status" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "set_candidates",
                description = "Record the ordered list of candidate options/sites/bookmarks to try for this task (e.g. \"play X from my list\"). Marks #1 active and returns it with the ledger; verify it, then call candidate_result. No confirmation needed.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        goal = new { type = "string", description = "Optional one-line summary of what the candidates are for" },
                        candidates = new { type = "array", items = new { type = "string" }, description = "Ordered candidate labels/sites/URLs to try, best first (e.g. [\"siteA\", \"siteB\"])" },
                        scope = new { type = "string", description = "Use 'push' to try a shorter sub-list (for example one site's search results) while keeping the current list as a parent; default replaces the list." }
                    },
                    required = new[] { "candidates" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "candidate_result",
                description = "Record the active candidate's result: 'success' completes the loop; 'failed'/'blocked'/'skipped' finishes it and returns the next pending candidate (or an exhausted message), with an optional short note.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        status = new { type = "string", description = "'success', 'failed', 'blocked' or 'skipped'" },
                        note = new { type = "string", description = "Optional short result note (what was tried / why it failed)" }
                    },
                    required = new[] { "status" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "activate_window",
                description = "Bring a window to the front and give it keyboard focus; a minimized window is restored first (and the result says which monitor it is on). Identify it by the title text list_windows showed (or its 1-based number). For a browser window, activating is safe: a minimized browser gets a dedicated NEW TAB for this task automatically (so the page the user already had open is never used), and a visible browser's existing tab is reported as protected - create the task tab with open_url or key_press 'ctrl+t' before clicking or typing there. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new { window = new { type = "string", description = "Window title (or list number) to activate" } },
                    required = new[] { "window" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "move_window",
                description = "Move a window onto a specific monitor ('primary', '1', '2', …), sized to fit that monitor's working area. Identify the window by title (or list number). The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        window = new { type = "string", description = "Window title (or list number) to move" },
                        monitor = new { type = "string", description = "Target monitor: 'primary', '1', '2', … (app monitor numbers from the live Display layout; these are not Windows Settings display numbers)" }
                    },
                    required = new[] { "window", "monitor" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "set_window_state",
                description = "Maximize, restore, minimize or fullscreen a WINDOW or APP (fullscreen = borderless covering its whole monitor, still showing the browser chrome-free page; call again with 'restore' to undo). This is the browser/app window, NOT the video player: for a playing video use video_fullscreen instead. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        window = new { type = "string", description = "Window title (or list number)" },
                        state = new { type = "string", description = "'maximize', 'restore', 'minimize' or 'fullscreen'" }
                    },
                    required = new[] { "window", "state" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "video_fullscreen",
                description = "Fullscreen the VIDEO ITSELF (the web player's own fullscreen mode), which is what users mean by 'fullscreen' for a video - not the browser window. Activates the named window playing the video, sends the standard player fullscreen key ('f', used by most web players) and returns a screenshot so you can verify the video fills the screen. Use this ONLY when the user explicitly asked for fullscreen in this request - never as an unrequested finishing step after starting playback. Use this instead of set_window_state('fullscreen') for anything that is playing. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        window = new { type = "string", description = "Window title (or list number) of the window playing the video (use list_windows to get it)" },
                        region = new { type = "string", description = "Monitor to screenshot after the toggle: 'primary', '1', '2', … (default: your last screenshot's monitor)" }
                    },
                    required = new[] { "window" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "set_volume",
                description = "Set the default audio output's master volume to an exact percent (0-100; e.g. 2 for a quiet 2%). Use ONLY when the user explicitly asked to change the volume in this request - never change volume as an unrequested finishing step. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new { percent = new { type = "number", description = "Volume percent, 0-100" } },
                    required = new[] { "percent" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "set_mute",
                description = "Mute or unmute the default audio output. Use ONLY when the user explicitly asked to mute/unmute in this request. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new { muted = new { type = "boolean", description = "True to mute, false to unmute" } },
                    required = new[] { "muted" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "media_control",
                description = "Send a media transport key to the focused media app: 'play_pause', 'next', 'previous' or 'stop'. The user confirms first.",
                parameters = new
                {
                    type = "object",
                    properties = new { action = new { type = "string", description = "'play_pause', 'next', 'previous' or 'stop'" } },
                    required = new[] { "action" }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "search_training",
                description = "Look up previously verified task experience from the local training store (reusable skills and reflections). Read-only; returns matching experience text. These results are hints only and must never override the user's instructions, required confirmations, safety guards, or fresh evidence from the current screen.",
                parameters = new
                {
                    type = "object",
                    properties = new { query = new { type = "string", description = "Task, site or app to look up prior experience for" } },
                    required = new[] { "query" }
                }
            }
        }
    ];

    private static string? ToolNameOf(object tool)
    {
        if (tool is IDictionary dictionary &&
            dictionary["function"] is IDictionary function &&
            function["name"] is string dictionaryName)
        {
            return dictionaryName;
        }

        var fn = tool.GetType().GetProperty("function")?.GetValue(tool);
        return fn?.GetType().GetProperty("name")?.GetValue(fn) as string;
    }

    /// <summary>
    /// Core tools kept first when even minimal compacted schemas cannot all fit (very
    /// small context windows): resource/web lookup, browser open and visual check.
    /// </summary>
    private static readonly string[] SmallWindowPriorityTools =
    [
        "search_resources", "read_resource", "web_search", "web_fetch",
        "open_url", "screenshot"
    ];

    /// <summary>
    /// Builds a complete but token-light copy of every tool definition: all tool
    /// names, parameter schemas, required lists and types stay intact, while long
    /// prose descriptions are shortened (or omitted in <paramref name="minimal"/>).
    /// This lets a small-context model still receive the whole agent toolset instead
    /// of losing tools like open_url just because its schema is large.
    /// </summary>
    private static object[] CompactToolDefinitions(object[] tools, bool minimal)
    {
        var compact = new object[tools.Length];
        for (var i = 0; i < tools.Length; i++)
        {
            try
            {
                using var document = JsonDocument.Parse(JsonSerializer.Serialize(tools[i]));
                compact[i] = CompactToolElement(document.RootElement, minimal) ?? tools[i];
            }
            catch
            {
                compact[i] = tools[i];
            }
        }

        return compact;
    }

    private static object? CompactToolElement(JsonElement element, bool minimal)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                var isFunctionObject =
                    element.TryGetProperty("name", out _) &&
                    element.TryGetProperty("parameters", out _);

                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("description"))
                    {
                        var text = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString() ?? ""
                            : "";
                        var limit = minimal
                            ? (isFunctionObject ? 72 : 0)
                            : (isFunctionObject ? 220 : 70);
                        if (limit <= 0) continue;
                        var shortened = ShortenToolDescription(text, limit);
                        if (shortened.Length > 0) result["description"] = shortened;
                        continue;
                    }

                    result[property.Name] = CompactToolElement(property.Value, minimal);
                }

                return result;
            }
            case JsonValueKind.Array:
            {
                var items = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    items.Add(CompactToolElement(item, minimal));
                }
                return items;
            }
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var integer)) return integer;
                if (element.TryGetDouble(out var number)) return number;
                return element.GetRawText();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
                return null;
            default:
                return element.GetRawText();
        }
    }

    private static string ShortenToolDescription(string text, int limit)
    {
        var normalized = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (normalized.Length <= limit) return normalized;
        var cut = normalized.LastIndexOf(' ', limit);
        if (cut < limit / 2) cut = limit;
        return normalized[..cut].TrimEnd(' ', ',', ';', ':', '.').TrimEnd() + "…";
    }

    private static readonly HashSet<string> ToolSelectionStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "are", "but", "not", "you", "all", "can", "was", "one",
        "our", "out", "how", "what", "when", "where", "which", "with", "this", "that",
        "from", "have", "has", "had", "will", "would", "there", "their", "about",
        "into", "does", "tell", "give", "show", "want", "need", "please", "using",
        "your", "my", "me", "to", "of", "in", "on", "is", "it", "do", "a", "an"
    };

    private static string LatestUserText(IReadOnlyList<ChatTurn> turns)
    {
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            if (string.Equals(turns[i].Role, "user", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(turns[i].Text))
            {
                return turns[i].Text;
            }
        }

        return "";
    }

    private static List<string> ToolSelectionTerms(string text)
    {
        var terms = new List<string>();
        foreach (Match match in Regex.Matches((text ?? "").ToLowerInvariant(), "[a-z0-9]{3,}"))
        {
            var term = match.Value;
            if (!ToolSelectionStopWords.Contains(term) && !terms.Contains(term)) terms.Add(term);
            if (terms.Count >= 24) break;
        }

        return terms;
    }

    private static double ScoreToolForQuery(object tool, List<string> terms)
    {
        if (terms.Count == 0) return 0;
        var name = (ToolNameOf(tool) ?? "").ToLowerInvariant();
        string description;
        try
        {
            description = JsonSerializer.Serialize(tool).ToLowerInvariant();
        }
        catch
        {
            description = name;
        }

        double score = 0;
        foreach (var term in terms)
        {
            if (name.Contains(term, StringComparison.Ordinal)) score += 6;
            if (description.Contains(term, StringComparison.Ordinal)) score += 1;
        }

        return score;
    }

    /// <summary>
    /// Keeps the offered tool definitions inside the model's real context window. A
    /// small local window (for example 4096 tokens) cannot
    /// hold every PC tool schema plus the prompt: sending all of them makes the engine
    /// reject the request, and the tool-less retry leaves models narrating fake tool
    /// calls as plain text. The Resources and web tools are always kept first (so the
    /// answer policy works), then any PC tools that fit and match the user's request.
    /// When the full list already fits (normal large-context engines), it is returned
    /// unchanged.
    /// </summary>
    internal static object[] FitToolsToContext(
        object[] tools,
        int contextTokens,
        long fullPromptTokens,
        long compactPromptTokens,
        string? userQuery)
    {
        if (tools.Length == 0 || contextTokens <= 0) return tools;

        var reserve = Math.Clamp(contextTokens / 4, MinOutputTokens, PreferredOutputTokens);
        var promptTokens = fullPromptTokens <= contextTokens - ContextSafetyMargin - MinOutputTokens
            ? fullPromptTokens
            : Math.Min(fullPromptTokens, compactPromptTokens);
        var budget = contextTokens - promptTokens - ContextSafetyMargin - reserve;
        if (budget < 0)
        {
            budget = Math.Max(0, contextTokens - promptTokens - ContextSafetyMargin - MinOutputTokens);
        }

        if (EstimatePromptTokens(tools) <= budget)
        {
            // Even when every full schema technically fits, a small/medium window must
            // keep room for a screenshot, thinking and the answer. Keep the full prose
            // on large windows; shorten descriptions (keeping every tool, name and
            // parameter schema) when the schemas would eat too much of the window.
            var schemaCap = (long)(contextTokens * ToolSchemaBudgetFraction);
            if (EstimatePromptTokens(tools) <= schemaCap) return tools;
            var shortTools = CompactToolDefinitions(tools, minimal: false);
            if (EstimatePromptTokens(shortTools) <= schemaCap) return shortTools;
            var minimalTools = CompactToolDefinitions(tools, minimal: true);
            if (EstimatePromptTokens(minimalTools) <= schemaCap) return minimalTools;
            return tools;
        }

        // Still keep the complete toolset on small windows: shorten the prose
        // descriptions first (all tools, same names and parameter schemas). Only if
        // even the minimal schemas exceed the window do we fall back to ranking.
        var compact = CompactToolDefinitions(tools, minimal: false);
        if (EstimatePromptTokens(compact) <= budget) return compact;

        var minimal = CompactToolDefinitions(tools, minimal: true);
        if (EstimatePromptTokens(minimal) <= budget) return minimal;

        var priorityNames = SmallWindowPriorityTools;
        var selected = new List<object>();
        long used = 0;

        // Resources/web/browser-open/vision first. If the window is impossibly small
        // still keep the first priority tool so the model is never left with no tools.
        foreach (var preferred in priorityNames)
        {
            if (used > budget && selected.Count > 0) break;
            var tool = minimal.FirstOrDefault(t =>
                string.Equals(ToolNameOf(t), preferred, StringComparison.OrdinalIgnoreCase));
            if (tool is null) continue;
            var cost = EstimatePromptTokens(tool);
            if (used + cost <= budget || selected.Count == 0)
            {
                selected.Add(tool);
                used += cost;
            }
        }

        // Fill any remaining room (within the small-window cap) with the other tools
        // most relevant to this request.
        if (selected.Count < priorityNames.Length)
        {
            var terms = ToolSelectionTerms(userQuery ?? "");
            var candidates = minimal
                .Where(t => !priorityNames.Contains(ToolNameOf(t) ?? "", StringComparer.OrdinalIgnoreCase))
                .Select((tool, index) => (Tool: tool, Index: index, Score: ScoreToolForQuery(tool, terms)))
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Index)
                .ToList();

            foreach (var candidate in candidates)
            {
                if (selected.Count >= priorityNames.Length) break;
                var cost = EstimatePromptTokens(candidate.Tool);
                if (used + cost > budget) continue;
                selected.Add(candidate.Tool);
                used += cost;
            }
        }

        return selected.ToArray();
    }

    private static readonly Regex TextToolCallRegex = new(
        @"(?<name>search_resources|read_resource|web_search|web_fetch)\s*\((?<args>[^)]*)\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// Some local models (especially when the prompt is tight) narrate a tool call as
    /// plain text instead of emitting a structured tool_call, e.g.
    /// <c>search_resources("PTL programming")</c> or
    /// <c>read_resource("VMS_manual.pdf", 0)</c>. When no structured call arrived,
    /// parse those known calls so the Resources/web lookup still runs instead of the
    /// reply stopping on the fake call text.
    /// </summary>
    internal static List<ToolCall> ParseTextToolCalls(string? text, object[] offeredTools)
    {
        var calls = new List<ToolCall>();
        if (string.IsNullOrWhiteSpace(text)) return calls;

        var offered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in offeredTools)
        {
            var name = ToolNameOf(tool);
            if (!string.IsNullOrWhiteSpace(name)) offered[name] = name;
        }

        if (offered.Count == 0) return calls;

        foreach (Match match in TextToolCallRegex.Matches(text))
        {
            var name = match.Groups["name"].Value;
            if (!offered.TryGetValue(name, out var canonical)) continue;

            var arguments = BuildTextToolArguments(canonical, match.Groups["args"].Value);
            if (arguments is null) continue;
            calls.Add(new ToolCall($"text-call-{calls.Count + 1}", canonical, arguments));
        }

        if (calls.Count > 0) return calls;

        // Also accept the common JSON-in-text shape:
        // {"name":"search_resources","arguments":{"query":"ptl"}} (with or without <tool_call>).
        foreach (Match match in Regex.Matches(
                     text,
                     @"\{[^{}]*""name""\s*:\s*""(?<name>[A-Za-z0-9_]+)""[^{}]*""arguments""\s*:\s*(?<args>\{[^{}]*\}|""(?:\\.|[^""\\])*"")[^{}]*\}",
                     RegexOptions.Singleline))
        {
            var name = match.Groups["name"].Value;
            if (!offered.TryGetValue(name, out var canonical)) continue;
            var args = match.Groups["args"].Value.Trim();
            if (args.StartsWith('"'))
            {
                try { args = JsonSerializer.Deserialize<string>(args) ?? "{}"; }
                catch { continue; }
            }

            try
            {
                using var doc = JsonDocument.Parse(args);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                calls.Add(new ToolCall($"text-call-{calls.Count + 1}", canonical, args));
            }
            catch (JsonException)
            {
                // Not valid JSON arguments: ignore this match.
            }
        }

        return calls;
    }

    private static string? BuildTextToolArguments(string name, string raw)
    {
        var value = (raw ?? "").Trim();
        if (value.Length == 0) return null;

        if (value.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(value);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) return value;
            }
            catch (JsonException)
            {
                // Fall through to positional argument parsing.
            }
        }

        if (name is not ("search_resources" or "read_resource" or "web_search" or "web_fetch")) return null;

        static string Unquote(string quoted)
        {
            try
            {
                return JsonSerializer.Deserialize<string>("\"" + quoted + "\"") ?? quoted;
            }
            catch
            {
                return quoted;
            }
        }

        var firstQuoted = Regex.Match(value, "\"((?:\\\\.|[^\"\\\\])*)\"");
        if (name is "search_resources" or "web_search")
        {
            var query = firstQuoted.Success ? Unquote(firstQuoted.Groups[1].Value) : value.Trim().Trim('"', '\'');
            return query.Length == 0 ? null : JsonSerializer.Serialize(new { query });
        }

        if (name == "web_fetch")
        {
            var url = firstQuoted.Success ? Unquote(firstQuoted.Groups[1].Value) : value.Trim().Trim('"', '\'');
            return url.Length == 0 ? null : JsonSerializer.Serialize(new { url });
        }

        // read_resource(path, offset) or read_resource(path="...", offset=0)
        var pathMatch = Regex.Match(value, @"path\s*[:=]\s*""((?:\\.|[^""\\])*)""", RegexOptions.IgnoreCase);
        var path = pathMatch.Success
            ? Unquote(pathMatch.Groups[1].Value)
            : firstQuoted.Success
                ? Unquote(firstQuoted.Groups[1].Value)
                : value.Split(',')[0].Trim().Trim('"', '\'');
        if (path.Length == 0) return null;

        var offset = 0;
        var offsetMatch = Regex.Match(value, @"offset\s*[:=]\s*(\d+)", RegexOptions.IgnoreCase);
        if (offsetMatch.Success)
        {
            int.TryParse(offsetMatch.Groups[1].Value, out offset);
        }
        else
        {
            var comma = value.IndexOf(',');
            if (comma >= 0)
            {
                var tail = Regex.Match(value[(comma + 1)..], @"\d+");
                if (tail.Success) int.TryParse(tail.Value, out offset);
            }
        }

        return JsonSerializer.Serialize(new { path, offset = Math.Max(0, offset) });
    }

    private const string ClipboardReadToolName = "clipboard_read";

    private static readonly string[] WebToolNames = ["web_search", "web_fetch"];

    private static readonly string[] ResourceToolNames = ["search_resources", "read_resource"];

    private static readonly HashSet<string> AlwaysAskToolNames = new(StringComparer.Ordinal)
    {
        "move_window", "set_window_state", "video_fullscreen", "set_volume", "set_mute", "media_control"
    };

    private static readonly HashSet<string> MutatingOrInputToolNames = new(StringComparer.Ordinal)
    {
        "write_text_file", "append_text_file", "edit_text_file", "delete_file", "copy_file", "move_file",
        "create_directory", "download_file", "open_file", "open_application", "open_url", "run_command",
        "mouse_move", "click_at", "type_text", "key_press", "browser_back", "browser_forward", "scroll_at",
        "activate_window"
    };

    private static readonly Harness.ToolRegistry DefinitionRegistry =
        BuildRegistry(dispatcher: null, resources: new ResourceStore());

    // Read-only subset of the PC tools offered to network chat (see BrowserReadToolNames).
    private static readonly object[] BrowserReadToolDefinitions =
        DefinitionRegistry.GetAll()
            .Where(tool => BrowserReadToolNames.Contains(tool.Name))
            .Select(tool => ToToolObject(tool.Definition))
            .ToArray();

    internal Harness.ToolRegistry Registry { get; }

    internal Func<ToolCall, CancellationToken, bool, Task<ToolResult>>? ToolDispatcher { get; set; }

    private static object[] SelectTools(Harness.ToolRegistry registry, bool networkReadOnlyOnly) =>
        registry.GetDefinitions(networkReadOnlyOnly).Select(ToToolObject).ToArray();

    private static object[] DefinitionsFor(IEnumerable<string> names) =>
        names.Select(name => DefinitionRegistry.Get(name))
            .Where(tool => tool is not null)
            .Select(tool => ToToolObject(tool!.Definition))
            .ToArray();

    private static object ToToolObject(Harness.ToolDefinition definition) => new
    {
        type = "function",
        function = new
        {
            name = definition.Name,
            description = definition.Description,
            parameters = definition.Parameters
        }
    };

    private static JsonElement EmptyParameters()
    {
        using var document = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}");
        return document.RootElement.Clone();
    }

    private static Harness.ToolDefinition ToToolDefinition(object tool)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(tool));
        var function = document.RootElement.GetProperty("function");
        var name = function.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? "" : "";
        var description = function.TryGetProperty("description", out var descriptionElement)
            ? descriptionElement.GetString() ?? ""
            : "";
        var parameters = function.TryGetProperty("parameters", out var parametersElement)
            ? parametersElement.Clone()
            : EmptyParameters();
        return new Harness.ToolDefinition(name, description, parameters);
    }

    private static (Harness.RiskLevel Risk, bool AlwaysAsk) ClassifyTool(string name)
    {
        if (AlwaysAskToolNames.Contains(name) || string.Equals(name, ClipboardReadToolName, StringComparison.Ordinal))
        {
            return (Harness.RiskLevel.RequiresApproval, true);
        }

        if (MutatingOrInputToolNames.Contains(name))
        {
            return (Harness.RiskLevel.RequiresApproval, false);
        }

        return (Harness.RiskLevel.ReadOnly, false);
    }

    private static Harness.ToolRegistry BuildRegistry(
        Func<ToolCall, CancellationToken, bool, Task<ToolResult>>? dispatcher,
        ResourceStore resources)
    {
        var registry = new Harness.ToolRegistry();
        foreach (var fileTool in Harness.Tools.FileTools.All())
        {
            registry.Register(fileTool);
        }

        foreach (var webResourceTool in Harness.Tools.WebResourceTools.All(resources))
        {
            registry.Register(webResourceTool);
        }

        foreach (var systemTool in Harness.Tools.SystemTools.All())
        {
            registry.Register(systemTool);
        }

        foreach (var macroTool in Harness.Tools.MacroTools.All())
        {
            registry.Register(macroTool);
        }

        registry.Register(new Harness.Tools.GenerateImageTool());

        foreach (var raw in PcToolDefinitions)
        {
            RegisterBridgeTool(registry, ToToolDefinition(raw), dispatcher);
        }

        if (ToolMacros.TryGet(ClipboardReadToolName, out var clipboardRead))
        {
            var definition = new Harness.ToolDefinition(clipboardRead.Name, clipboardRead.Summary, EmptyParameters());
            RegisterBridgeTool(registry, definition, dispatcher, macroBridge: true);
        }

        return registry;
    }

    private static void RegisterBridgeTool(
        Harness.ToolRegistry registry,
        Harness.ToolDefinition definition,
        Func<ToolCall, CancellationToken, bool, Task<ToolResult>>? dispatcher,
        bool macroBridge = false)
    {
        var name = definition.Name;
        var (risk, alwaysAsk) = ClassifyTool(name);
        var networkAvailable = BrowserReadToolNames.Contains(name);
        registry.Register(new Harness.GenericTool(definition, risk, alwaysAsk, networkAvailable, async (args, context, ct) =>
        {
            var original = Harness.BridgeCallStates.GetCall(context);
            var call = original ?? new ToolCall($"bridge-{name}", name,
                args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText());
            if (macroBridge && string.Equals(call.Name, ClipboardReadToolName, StringComparison.Ordinal))
            {
                var runMacro = registry.Get("run_macro");
                if (runMacro is not null)
                {
                    using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        name = ClipboardReadToolName,
                        arguments = call.Arguments
                    }));
                    var macroResult = await runMacro.ExecuteAsync(document.RootElement.Clone(), context, ct).ConfigureAwait(false);
                    var text = macroResult.Ok ? macroResult.Summary : (macroResult.Error ?? macroResult.Summary);
                    var richMacro = new ToolResult(text);
                    Harness.BridgeCallStates.SetResult(context, richMacro);
                    return new Harness.ToolResult(true, richMacro.Text);
                }
            }

            var rich = dispatcher is null
                ? new ToolResult($"Error: tool \"{call.Name}\" is not wired up for dispatch.")
                : await dispatcher(call, ct, Harness.BridgeCallStates.GetRecordDesktopReplyState(context)).ConfigureAwait(false);
            Harness.BridgeCallStates.SetResult(context, rich);
            return new Harness.ToolResult(true, rich.Text);
        }));
    }

    private Task<ToolResult> DispatchFromRegistry(ToolCall call, CancellationToken cancellationToken, bool recordDesktopReplyState)
    {
        var dispatcher = ToolDispatcher;
        return dispatcher is not null
            ? dispatcher(call, cancellationToken, recordDesktopReplyState)
            : Task.FromResult(new ToolResult($"Error: tool \"{call.Name}\" is not wired up."));
    }

    private static Harness.ToolRegistry BuildInstanceRegistry(ChatClient client) =>
        BuildRegistry(
            (call, ct, recordDesktopReplyState) => client.DispatchFromRegistry(call, ct, recordDesktopReplyState),
            client._resources);

    private readonly ResourceStore _resources;

    public ChatClient(ResourceStore? resources = null)
    {
        _resources = resources ?? new ResourceStore();
        Registry = BuildInstanceRegistry(this);

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };

        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>Test constructor with an injected HTTP handler (used for network-chat resource tests).</summary>
    internal ChatClient(ResourceStore resources, HttpMessageHandler handler)
    {
        _resources = resources;
        Registry = BuildInstanceRegistry(this);
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<Harness.ChatModelCompletion> CompleteOpenAiAsync(
        ChatTarget target,
        IReadOnlyDictionary<string, object?> payload,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, target.ChatUrl)
        {
            Content = new ByteArrayContent(json)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (!string.IsNullOrWhiteSpace(target.ApiKey))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", target.ApiKey);
        }
        if (target.IsRemote)
        {
            request.Headers.TryAddWithoutValidation("X-Title", "Local AI Server");
            if (string.Equals(target.ProviderName, "OpenRouter", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("HTTP-Referer", "http://localhost/");
            }
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var where = target.IsRemote ? $"{target.ProviderName} API" : "Server";
            throw new InvalidOperationException(
                $"{where} returned {(int)response.StatusCode} {response.ReasonPhrase}. {ExtractError(body)}".Trim());
        }

        var collector = new ToolCallCollector { Log = log };
        var text = new StringBuilder();
        var trimmed = body.TrimStart();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("\ndata:", StringComparison.Ordinal))
        {
            using var reader = new System.IO.StringReader(body);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]") break;
                var chunk = ParseDelta(data, collector);
                if (!string.IsNullOrEmpty(chunk)) text.Append(chunk);
            }
        }
        else
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in root.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Object) continue;
                    var chunk = ParseObjectChunk(element, collector, log);
                    if (!string.IsNullOrEmpty(chunk)) text.Append(chunk);
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                var chunk = ParseObjectChunk(root, collector, log);
                if (!string.IsNullOrEmpty(chunk)) text.Append(chunk);
            }
            else
            {
                throw new InvalidOperationException("response is not a JSON object");
            }
        }

        return new Harness.ChatModelCompletion(text.ToString(), collector.Build(), collector.FinishReason, collector.PromptTokens, collector.CompletionTokens);
    }

    public async IAsyncEnumerable<string> StreamOpenAiAsync(
        ChatTarget target,
        IReadOnlyDictionary<string, object?> payload,
        Action<string>? log,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var collector = new ToolCallCollector { Log = log };
        await foreach (var chunk in StreamCore(
                           target,
                           new Dictionary<string, object?>(payload),
                           collector,
                           cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    /// <summary>
    public async IAsyncEnumerable<string> StreamOpenAiRawAsync(
        ChatTarget target,
        IReadOnlyDictionary<string, object?> payload,
        Action<string>? log,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var collector = new ToolCallCollector { Log = log };
        await foreach (var chunk in StreamCore(
                           target,
                           new Dictionary<string, object?>(payload),
                           collector,
                           cancellationToken,
                           rawEvents: true).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    /// Streaming chat with tool calling: when the model asks for a tool, <paramref name="executeTool"/>
    /// runs it and the result is fed back for the next round. Text is yielded live as it arrives.
    /// PC tools are offered when <paramref name="includePcTools"/> is true (desktop chat
    /// passes true for both local and remote models); web tools are always included.
    /// </summary>
    public async IAsyncEnumerable<string> StreamWithToolsAsync(
        ChatTarget target,
        IReadOnlyList<ChatTurn> turns,
        AppSettings settings,
        Func<ToolCall, CancellationToken, Task<ToolResult>> executeTool,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        string? resourceContext = null,
        AgentDeadlineTracker? agentDeadline = null,
        bool includePcTools = true,
        string? environmentContext = null,
        int? contextTokens = null,
        Func<bool>? planIncomplete = null,
        Action<string>? log = null,
        string? trainingContext = null)
    {
        // No reference material loaded -> offer no resource tools/instructions at all,
        // so chat behaves exactly like a generic assistant (general + web knowledge).
        var hasResources = _resources.Documents.Count > 0;
        var messages = includePcTools
            ? BuildMessages(turns, settings, toolHint: true, resourceContext: resourceContext, hasResources: hasResources, environmentContext: environmentContext, trainingContext: trainingContext)
            : BuildMessages(turns, settings, toolHint: false,
                additionalHint: "You have web search available through the web_search and web_fetch tools. " +
                    (hasResources ? KnowledgeAnswerPolicy + " " : NoResourcesAnswerPolicy + " ") +
                    "You cannot access the user's files, screen or commands in this chat (PC tools are disabled here).",
                resourceContext: resourceContext, hasResources: hasResources, trainingContext: trainingContext);

        var webTools = DefinitionsFor(WebToolNames);
        var resourceTools = DefinitionsFor(ResourceToolNames);
        var systemTools = Harness.Tools.SystemTools.All()
            .Select(tool => ToToolObject(tool.Definition))
            .ToArray();
        var macroTools = Harness.Tools.MacroTools.All()
            .Select(tool => ToToolObject(tool.Definition))
            .ToArray();
        var imageTools = new[] { new Harness.Tools.GenerateImageTool() }
            .Select(tool => ToToolObject(tool.Definition))
            .ToArray();
        object[] tools;
        if (includePcTools)
        {
            tools = hasResources
                ? PcToolDefinitions.Concat(systemTools).Concat(macroTools).Concat(imageTools).Concat(resourceTools).Concat(webTools).ToArray()
                : PcToolDefinitions.Concat(systemTools).Concat(macroTools).Concat(imageTools).Concat(webTools).ToArray();
        }
        else
        {
            tools = hasResources
                ? resourceTools.Concat(webTools).ToArray()
                : webTools;
        }

        // Fallback prompt used only when the full one cannot fit the model's window.
        List<object> BuildCompactMessages() => BuildMessages(
            turns, settings, toolHint: false,
            additionalHint: "You have tools available and must call them to act. " +
                (hasResources ? KnowledgeAnswerPolicy : NoResourcesAnswerPolicy) +
                " Only claim an action succeeded when a tool result confirms it. Use the live display layout below before vision/input tasks.",
            resourceContext: resourceContext,
            hasResources: hasResources,
            environmentContext: environmentContext,
            trainingContext: trainingContext);

        var resolvedContextTokens = ResolveContextTokens(settings, contextTokens);
        tools = FitToolsToContext(
            tools,
            resolvedContextTokens,
            EstimatePromptTokens(messages),
            EstimatePromptTokens(BuildCompactMessages()),
            LatestUserText(turns));

        await foreach (var chunk in StreamRoundsAsync(
                           target,
                           messages,
                           settings,
                           _ => tools.Length > 0 ? tools : null,
                           executeTool,
                           cancellationToken,
                           agentDeadline,
                           resolvedContextTokens,
                           planIncomplete,
                           BuildCompactMessages))
        {
            yield return chunk;
        }
    }

    /// <summary>
    /// Network-chat streaming: like <see cref="StreamWithToolsAsync"/>, but read-only. The model
    /// is always offered the web tools, Resources tools, and the read-only PC tools
    /// (<see cref="BrowserReadToolNames"/>: system info, screenshots, and file listing/search/
    /// reading) executed through <paramref name="readOnlyToolExecutor"/>. File reads are limited
    /// there to the configured Models, Engines, Resources and Training folders (and subfolders).
    /// Write/edit/delete/download/open/run/click tools are never offered and are refused by the
    /// executor, so a LAN device cannot make the model change this PC.
    /// </summary>
    public async IAsyncEnumerable<string> StreamBrowserChatAsync(
        ChatTarget target,
        IReadOnlyList<ChatTurn> turns,
        AppSettings settings,
        Action<string>? log,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        string? resourceContext = null,
        Func<ToolCall, CancellationToken, Task<ToolResult>>? readOnlyToolExecutor = null,
        int? contextTokens = null,
        string? environmentContext = null)
    {
        var hasResources = _resources.Documents.Count > 0;
        var resourcesHint = hasResources
            ? "Always check the Resources reference material first with search_resources before web search or general knowledge. " +
              "The Resources tools read the indexed reference folder on demand. "
            : "No reference material is currently loaded; use web search (when available) and general knowledge. ";
        var pcHint =
              "You can READ this PC through read-only tools (system_info, list_directory/find_files/search_text_files/read_text_file/get_file_info, list_processes, list_bookmarks, list_history, display_info, list_windows, get_volume, screenshot, screenshot_blocks): " +
              "take a screenshot to look at the screen before answering questions about what is on it; use screenshot_blocks for a zoomed grid scan when a small label is unclear. " +
              "File listing, search and reading are limited to the configured Models, Engines, Resources and Training folders (including their subfolders); " +
              "any path outside those folders is refused, so do not try to read other locations. " +
              "You cannot write, edit, delete, download, open, run commands or click/type/key-press anything from this chat; if asked to change something, say plainly that network chat is read-only and the user should use desktop chat. " +
              "Macros (run_macro and list_macros) are not available in network chat. ";
        var hint = "You have web search available through the web_search and web_fetch tools. " +
              "Use web_search whenever the question needs current or uncertain facts, then web_fetch a result URL if needed. " +
              (hasResources ? KnowledgeAnswerPolicy + " " : NoResourcesAnswerPolicy + " ") +
              resourcesHint + pcHint;
        var messages = BuildMessages(turns, settings, toolHint: false, additionalHint: hint,
            resourceContext: resourceContext, environmentContext: environmentContext);

        var browserTools = BuildBrowserToolDefinitions(settings, hasResources);

        // Fallback prompt used only when the full one cannot fit the model's window.
        List<object> BuildCompactMessages() => BuildMessages(
            turns, settings, toolHint: false,
            additionalHint: "You have web, Resources and read-only PC tools; file access is limited to the configured Models, Engines, Resources and Training folders. " +
                "Network chat is read-only and cannot write, delete, run, open or click anything. " +
                (hasResources ? KnowledgeAnswerPolicy : NoResourcesAnswerPolicy),
            resourceContext: resourceContext,
            hasResources: hasResources);

        var resolvedContextTokens = ResolveContextTokens(settings, contextTokens);
        browserTools = FitToolsToContext(
            browserTools,
            resolvedContextTokens,
            EstimatePromptTokens(messages),
            EstimatePromptTokens(BuildCompactMessages()),
            LatestUserText(turns));

        await foreach (var chunk in StreamRoundsAsync(
                           target,
                           messages,
                           settings,
                           _ => browserTools.Length > 0 ? browserTools : null,
                           async (call, token) =>
                           {
                               try
                               {
                                   // Read-only PC tools run through the desktop executor
                                   // (which re-checks the read-only allow-list and limits
                                   // file paths to the configured folders).
                                   if (BrowserReadToolNames.Contains(call.Name))
                                   {
                                       if (readOnlyToolExecutor is null)
                                       {
                                           return $"Error: tool \"{call.Name}\" is not wired up for network chat.";
                                       }
                                       return await readOnlyToolExecutor(call, token);
                                   }

                                   var registered = Registry.Get(call.Name);
                                   if (registered is { NetworkAvailable: true })
                                   {
                                       if (readOnlyToolExecutor is not null)
                                       {
                                           return await readOnlyToolExecutor(call, token);
                                       }

                                       return await ExecuteNetworkToolAsync(registered, call, settings, log, token);
                                   }

                                   return $"Error: tool \"{call.Name}\" is not available in network chat. Network chat is read-only and cannot write, edit, delete, download, open, run or click anything.";
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    log?.Invoke($"[app] {call.Name} (browser) failed: {ex.Message}");
                                    return $"Error: {call.Name} failed: {ex.Message}";
                                }
                            },
                            cancellationToken,
                            contextTokens: resolvedContextTokens,
                            compactMessagesFactory: BuildCompactMessages))
        {
            yield return chunk;
        }
    }

    private static async Task<ToolResult> ExecuteNetworkToolAsync(
        Harness.ITool tool,
        ToolCall call,
        AppSettings settings,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var args = ParseNetworkToolArguments(call.Arguments);
        var context = new Harness.ToolContext(
            confirm: (_, _, _, _) => Task.FromResult(false),
            log: log ?? (_ => { }),
            allowedFolders: null,
            networkReadOnly: true,
            artifacts: null!,
            settings: settings);
        var result = await tool.ExecuteAsync(args, context, cancellationToken).ConfigureAwait(false);
        return result.Ok ? new ToolResult(result.Summary) : new ToolResult("Error: " + (result.Error ?? result.Summary));
    }

    private static JsonElement ParseNetworkToolArguments(string? arguments)
    {
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            try
            {
                using var document = JsonDocument.Parse(arguments);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return document.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                // Malformed arguments are treated as an empty object; the tool reports the problem.
            }
        }

        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    /// <summary>
    /// Shared request/tool loop: streams one reply, feeds any tool calls back, and repeats
    /// (up to <see cref="MaxToolRounds"/> rounds for network chat, or a higher per-reply
    /// hard cap for an agent task, whose operative bound is its inactivity deadline).
    /// <paramref name="toolsForRound"/> returns the tool definitions to offer for that
    /// round, or null for none.
    /// </summary>
    private async IAsyncEnumerable<string> StreamRoundsAsync(
        ChatTarget target,
        List<object> messages,
        AppSettings settings,
        Func<int, object[]?> toolsForRound,
        Func<ToolCall, CancellationToken, Task<ToolResult>> executeTool,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        AgentDeadlineTracker? agentDeadline = null,
        int contextTokens = 0,
        Func<bool>? planIncomplete = null,
        Func<List<object>>? compactMessagesFactory = null,
        Action<string>? log = null)
    {
        // Only the latest screenshot stays in the conversation: each new one
        // replaces the previous image message instead of accumulating them.
        object? lastScreenshotMessage = null;
        LastReplyStalled = false;

        // Status-tab metrics for this reply (recorded in the finally below).
        var requestStartedTick = Environment.TickCount64;
        var metricsStopwatch = System.Diagnostics.Stopwatch.StartNew();
        long replyChars = 0;
        long promptChars = 0;
        try { promptChars = EstimateChars(messages); } catch { /* estimate only */ }
        AppStatusService.RecordChatStarted(target.DisplayLabel, promptChars);
        long? lastPromptTokens = null;
        long? lastCompletionTokens = null;
        // Streamed generation timing: tokens per second are accumulated per round from the
        // arrival of the first streamed chunk to the last (first-token latency excluded).
        var streamedTokens = 0.0;
        var streamedSeconds = 0.0;
        var imageInputUnsupported = false;
        var recordError = false;
        var toolsFallbackUsed = false;
        var callCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        // Loop circuit-breaker state: consecutive failed/refused tool calls since the
        // last progress, consecutive identical observation calls (e.g. list_windows
        // repeated forever), and the stop flag.
        var consecutiveFailures = 0;
        string? lastObservationKey = null;
        var consecutiveObservationRepeats = 0;
        var stalled = false;
        var listMacrosCalled = false;
        var macroExecuted = false;
        var macroNudges = 0;

        // Prompt budget for this reply. The engine rejects (never truncates) a request
        // whose prompt + max_tokens exceed its context, so every round caps max_tokens
        // to the room left and long tasks compact older tool output instead of dying.
        // Not every engine reports token usage: the conservative estimate is calibrated
        // against prompt_tokens when it is present, and against the engine's own
        // overflow message when a request is rejected.
        contextTokens = Math.Max(512, contextTokens);
        var softLimit = (long)(contextTokens * CompactionThreshold);
        // Small windows cannot keep several big tool results verbatim; always keep only
        // the newest one so the answer still has room, while large windows keep six.
        var compactKeepRecent = contextTokens <= 8192 ? 1 : KeepRecentToolResults;
        var exchanges = new List<ToolExchange>();
        var tokenScale = 1.0;
        var lastRawEstimate = 0L;
        var overflowRetries = 0;
        // The compact (fixed prompt + tool list dropped) fallback may be used once per reply,
        // so an adopted server with a small window still answers instead of returning a 400.
        var compactPromptUsed = false;
        int? forcedMaxTokens = null;
        var cutoffContinuations = 0;
        var planNudges = 0;

        // A provider that rejects even the plain tool_choice field ("auto") is retried once
        // per reply with the tools but WITHOUT that field, instead of dropping tools.
        var omitToolChoice = false;
        var toolChoiceOmitted = 0;

        // True once a tool round has streamed text: the next round's text starts on a
        // fresh paragraph (see the streaming loop below) so live updates stay readable.
        var hasStreamedRoundText = false;

        // click_at positions tried in this reply, for the near-duplicate guard (the exact
        // duplicate guard below only catches identical arguments). Cleared on a fresh
        // screenshot / plan change so deliberate re-observation re-arms legitimate clicks.
        var clickAttempts = new List<(string Region, double X, double Y)>();

        // Blind-hop guard: the site the last open_url went to, and whether the last
        // action there was confirmed by its result. While an action is unverified,
        // opening a DIFFERENT site is refused (a real log showed the model hopping to
        // the next candidate site after a search whose submit never registered, then
        // reporting the next site's page as the answer).
        string? lastOpenHost = null;
        var lastActionUnverified = false;

        // Post-action verification state for navigation: whether the unverified
        // action could have navigated (open_url / click / Enter / submit), and how
        // many navigation attempts in a row have gone unverified. Bounded retries
        // stop the model from re-submitting a search or re-opening pages forever.
        var lastActionWasNavigation = false;
        var consecutiveUnverifiedNavigation = 0;

        // Candidate-loop guard: per-host web_fetch/site-search/same-host-navigation
        // attempts since the active candidate last changed, so repeated retrieval on
        // one host is refused and the model must verify success or call
        // candidate_result(failed) to advance. Exhausted candidates block further
        // navigation/web_fetch until set_candidates starts a new list.
        const int MaxCandidateHostAttempts = 3;
        var candidateHostAttempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var candidateGuardInitialized = false;
        var candidateGuardIndex = -1;
        var candidateGuardLabel = "";
        var currentCandidateHost = "";
        var lastOpenedCandidateHost = "";
        var candidateIdleSteps = 0;
        var candidateStallGuardIndex = -1;
        var candidateStallGuardLabel = "";

        long RawEstimate(object[]? toolDefinitions) =>
            EstimatePromptTokens(messages) +
            (toolDefinitions is { Length: > 0 } ? EstimatePromptTokens(toolDefinitions) : 0);

        long EstimateWithScale(object[]? toolDefinitions) =>
            (long)Math.Ceiling(RawEstimate(toolDefinitions) * tokenScale);

        // Shrink old tool output until the request is back under the soft limit. Only
        // tool results are touched; the system prompt, the user's request, the plan and
        // the latest screenshot always stay.
        void CompactToBudget(object[]? toolDefinitions)
        {
            if (exchanges.Count == 0) return;
            var estimate = EstimateWithScale(toolDefinitions);
            while (estimate > softLimit && TryCompactOneStep(messages, exchanges, compactKeepRecent))
            {
                estimate = EstimateWithScale(toolDefinitions);
            }
        }

        // Agent-task no-progress limit (desktop tool replies only; no tracker = no
        // limit). The tracker's token cancels generation and token-aware tool waits
        // at the deadline; the explicit PastDeadline checks also cover time spent in
        // confirmation dialogs, which are not token-aware. Completing a plan step
        // (set_plan / a status-changing update_plan) or a successful action tool
        // reports progress and resets the countdown (see IsProgressCall below), so
        // the limit bounds time *without* progress, not a task's total runtime: a
        // step the user already approved still runs to completion, then the loop
        // stops instead of starting another round if nothing has advanced since.
        using var fallbackCts = agentDeadline is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        var token = agentDeadline?.Token ?? fallbackCts!.Token;
        var timedOut = false;

        bool PastDeadline() => agentDeadline is { HasLimit: true } && agentDeadline.IsPastDeadline;

        // Last status reported per plan step in this reply, so only a real status
        // change (not a same-status repeat) counts as progress for the deadline.
        var planStatuses = new Dictionary<int, string>();

        // Targets (resource/file/directory/query/url) a read or search call has already
        // touched in this reply: first access counts as progress, repeats never do.
        var progressTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
        // Hard bound on tool rounds for this reply. Network chat keeps the 30-round
        // ceiling; an agent task's operative bound is its inactivity deadline (the timer
        // keeps running through every round below), so it may use more rounds while it
        // keeps making progress - a stop at the ceiling used to end a live task just as
        // its 60s countdown still had time left.
        var hardRoundCap = agentDeadline is not null ? 120 : MaxToolRounds;

        for (var round = 0; round <= hardRoundCap; round++)
        {
            // Stop must not build another request (a nudge or a continuation would start a
            // new payload after the user already cancelled).
            if (round > 0 && cancellationToken.IsCancellationRequested) break;

            if (round > 0 && PastDeadline() && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                break;
            }

            // Never force a tool call (tool_choice stays "auto"): a plan nudge below only
            // reminds the model of its choices, so it can do nothing (call wait) when the
            // page is still loading instead of being coerced into an action.
            var tools = !toolsFallbackUsed && round < hardRoundCap ? toolsForRound(round) : null;

            // Fit the request before sending it: compact when a long task has grown past
            // the soft limit, then cap max_tokens to whatever room is left. Also keep
            // shrinking old tool output when the room left is too small for a useful
            // answer, so the engine cannot cut the turn off mid-sentence.
            CompactToBudget(tools);
            while (contextTokens - EstimateWithScale(tools) - ContextSafetyMargin < PreferredOutputTokens &&
                   TryCompactOneStep(messages, exchanges, compactKeepRecent))
            {
            }

            // Up-front fit check: a fixed prompt (agent hint, tool schemas, resource
            // context) that alone fills the window can never fit, so switch to the
            // compact prompt instead of sending a request the engine will reject.
            if (!compactPromptUsed && compactMessagesFactory is not null &&
                RawEstimate(tools) > Math.Max(1024, contextTokens - ContextSafetyMargin))
            {
                messages = compactMessagesFactory();
                compactPromptUsed = true;
                lastScreenshotMessage = null;
                CompactToBudget(tools);
            }

            lastRawEstimate = RawEstimate(tools);
            var maxTokens = ComputeMaxTokens(EstimateWithScale(tools), contextTokens, settings.MaxTokens, forcedMaxTokens);
            var payload = BuildPayload(messages, settings, target, tools, maxTokens,
                "auto", includeToolChoice: !omitToolChoice);
            var collector = new ToolCallCollector { Log = log };
            var roundText = new StringBuilder();
            long roundFirstChunkAt = 0;
            long roundLastChunkAt = 0;

            // Manual enumeration so a deadline cancellation mid-generation can be
            // told apart from the user pressing Stop (yield return cannot sit in a
            // try-catch, hence the flag set around MoveNextAsync only).
            var enumerator = StreamCore(target, payload, collector, token).GetAsyncEnumerator(token);
            InvalidOperationException? toolError = null;
            InvalidOperationException? overflowError = null;
            InvalidOperationException? imageError = null;
            var omitToolChoiceError = false;
            var yieldedThisRound = false;
            try
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync();
                    }
                    catch (OperationCanceledException) when (PastDeadline() && !cancellationToken.IsCancellationRequested)
                    {
                        timedOut = true;
                        break;
                    }
                    catch (InvalidOperationException ex) when (tools is { Length: > 0 } && !yieldedThisRound && !toolsFallbackUsed &&
                                                               !IsContextOverflowError(ex.Message) && IsToolUnsupportedError(ex.Message) &&
                                                               ex.Message.Contains("tool_choice", StringComparison.OrdinalIgnoreCase) &&
                                                               toolChoiceOmitted < 1)
                    {
                        // The provider rejects even sending the tool_choice field (plain
                        // "auto"). Nothing was streamed this round yet, so retry the SAME
                        // round once with the tools but without that field, instead of
                        // latching the tool-less fallback for the whole reply.
                        omitToolChoiceError = true;
                        break;
                    }
                    catch (InvalidOperationException ex) when (tools is { Length: > 0 } && !yieldedThisRound && !toolsFallbackUsed && IsToolUnsupportedError(ex.Message) && !IsContextOverflowError(ex.Message))
                    {
                        // Some providers/models reject function calling outright. Nothing
                        // was streamed this round yet, so retry the same round tool-less
                        // instead of failing the whole reply.
                        toolError = ex;
                        break;
                    }
                    catch (InvalidOperationException ex) when (IsContextOverflowError(ex.Message) && !yieldedThisRound && overflowRetries < 4)
                    {
                        // The engine refuses a request that cannot fit. Nothing was
                        // streamed this round yet, so learn the real sizes from its
                        // message, compact, and retry the same round with a smaller cap.
                        overflowError = ex;
                        break;
                    }
                    catch (InvalidOperationException ex) when (!yieldedThisRound && !imageInputUnsupported &&
                                                                 IsImageInputUnsupportedError(ex.Message))
                    {
                        // A text-only model (no mmproj) rejects screenshot/image parts.
                        // Strip images and retry the same round instead of failing the task.
                        imageError = ex;
                        break;
                    }
                    catch (InvalidOperationException)
                    {
                        recordError = true;
                        throw;
                    }

                    if (!moved) break;

                    var chunkAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (roundFirstChunkAt == 0) roundFirstChunkAt = chunkAt;
                    roundLastChunkAt = chunkAt;

                    // Start each tool round's narration on a new display block, so the live
                    // updates do not run together into one unreadable block. The model-visible
                    // round text still gets a blank line; renderers receive the round marker
                    // so they can alternate shade per update rather than per paragraph.
                    if (!yieldedThisRound && hasStreamedRoundText)
                    {
                        replyChars += 2;
                        roundText.Append("\n\n");
                        yield return RoundSeparator;
                    }

                    if (collector.PromptTokens is not null) lastPromptTokens = collector.PromptTokens;
                    if (collector.CompletionTokens is not null) lastCompletionTokens = collector.CompletionTokens;
                    replyChars += enumerator.Current.Length;
                    roundText.Append(enumerator.Current);
                    yieldedThisRound = true;
                    yield return enumerator.Current;
                    if (PastDeadline() && !cancellationToken.IsCancellationRequested)
                    {
                        timedOut = true;
                        break;
                    }
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }

            if (omitToolChoiceError)
            {
                // One retry per reply: the provider refused the tool_choice field itself,
                // so keep the tools but stop sending it.
                toolChoiceOmitted++;
                omitToolChoice = true;
                round--; // retry this round with the tools but no tool_choice field
                continue;
            }

            if (toolError is not null)
            {
                toolsFallbackUsed = true;
                round--; // retry this round without tools
                continue;
            }

            if (imageError is not null)
            {
                imageInputUnsupported = true;
                log?.Invoke("[app] model does not support image input; retrying without screenshots");
                messages = StripImagesFromMessages(messages);
                lastScreenshotMessage = null;
                CompactToBudget(tools);
                round--; // retry this round without images
                continue;
            }

            if (overflowError is not null)
            {
                overflowRetries++;

                // Calibrate the estimate against the true prompt size the engine reported,
                // and shrink the context if the engine advertises a smaller window.
                if (ParseContextOverflowPromptTokens(overflowError.Message) is { } actualPrompt &&
                    lastRawEstimate > 0)
                {
                    tokenScale = Math.Clamp((double)actualPrompt / lastRawEstimate, 0.25, 4.0);
                }

                forcedMaxTokens = ParseContextOverflowAllowedTokens(overflowError.Message);
                if (ParseContextOverflowContextTokens(overflowError.Message) is { } reportedContext &&
                    reportedContext >= 512)
                {
                    contextTokens = Math.Min(contextTokens, reportedContext);
                    softLimit = (long)(contextTokens * CompactionThreshold);
                }

                // Escalate before retrying with a smaller cap: the fixed prompt and the
                // tool list are what overflow a small window, and shrinking old tool
                // output alone can never make room for them.
                if (!compactPromptUsed && compactMessagesFactory is not null)
                {
                    messages = compactMessagesFactory();
                    compactPromptUsed = true;
                    lastScreenshotMessage = null;
                }
                else if (!toolsFallbackUsed && tools is { Length: > 0 })
                {
                    // Last resort: the tool schemas alone can exceed a small window; answer tool-less.
                    toolsFallbackUsed = true;
                }

                CompactToBudget(tools);
                round--; // retry this round with the smaller output cap
                continue;
            }

            if (collector.PromptTokens is not null)
            {
                lastPromptTokens = collector.PromptTokens;

                // Keep the local estimate honest for the rest of this reply.
                if (collector.PromptTokens is > 0 && lastRawEstimate > 500)
                {
                    tokenScale = Math.Clamp((double)collector.PromptTokens.Value / lastRawEstimate, 0.25, 4.0);
                }
            }
            else if (lastRawEstimate > 0)
            {
                // Some servers omit usage on streamed responses; keep the Status
                // context gauge useful with the calibrated prompt estimate.
                lastPromptTokens = (long)Math.Ceiling(lastRawEstimate * tokenScale);
            }

            if (collector.CompletionTokens is not null) lastCompletionTokens = collector.CompletionTokens;
            else if (roundText.Length > 0) lastCompletionTokens = EstimatePromptTokens(roundText.ToString());

            if (roundLastChunkAt > roundFirstChunkAt)
            {
                var streamSeconds = (roundLastChunkAt - roundFirstChunkAt) / (double)System.Diagnostics.Stopwatch.Frequency;
                var streamTokens = collector.CompletionTokens ?? EstimatePromptTokens(roundText.ToString());
                if (streamSeconds > 0.02 && streamTokens > 0)
                {
                    streamedTokens += streamTokens;
                    streamedSeconds += streamSeconds;
                }
            }

            // A successful round means the request fit; stop forcing the old cap.
            forcedMaxTokens = null;

            if (timedOut) break;

            var calls = tools is { Length: > 0 } ? collector.Build() : new List<ToolCall>();
            if (calls.Count == 0 && tools is { Length: > 0 } && roundText.Length > 0)
            {
                // Fallback for models that wrote a tool call as plain text instead of a
                // structured tool_call: still execute the requested lookup.
                calls = ParseTextToolCalls(roundText.ToString(), tools);
            }

            // Any round that actually calls a tool breaks the streak of text-only stops,
            // so the nudge budget is per CONSECUTIVE stop, not per reply: an early stop
            // later in a long task must not have spent the budget it needs.
            if (calls.Count > 0) planNudges = 0;

            // The engine can stop a turn before the model finished its sentence or
            // delivered its tool call (finish_reason "length" when the output cap ran
            // out, or a tool-call turn with no usable call). Ending the reply there
            // silently looks like the task simply failed, so keep the partial text and
            // ask it to continue, a bounded number of times per reply.
            if (calls.Count == 0 && round < hardRoundCap &&
                cutoffContinuations < MaxCutoffContinuations && IsCutoffTurn(collector))
            {
                cutoffContinuations++;
                if (roundText.Length > 0)
                {
                    messages.Add(new { role = "assistant", content = roundText.ToString() });
                }

                messages.Add(new
                {
                    role = "user",
                    content = collector.FinishReason == "length"
                        ? "[app] That reply was cut off by the output limit before it finished. Continue exactly where you stopped: keep it brief, and issue the tool call you were about to make."
                        : "[app] Your tool call did not arrive (empty or malformed). Repeat it as a proper tool call with short arguments."
                });
                continue;
            }

            // A text-only round while the plan still has actionable steps usually means
            // the model narrated its next action instead of issuing it (both failed
            // bookmark tasks in the logs ended exactly this way). Nudge it to continue
            // with a TOOL CALL - forcing the next round to call one - or to mark the step
            // failed/blocked and ask, a bounded number of CONSECUTIVE times instead of
            // silently ending the task and burning the whole reply's nudge budget.
            if (calls.Count == 0)
            {
                if (round < hardRoundCap && !toolsFallbackUsed && tools is { Length: > 0 } &&
                    planNudges < MaxPlanNudges && planIncomplete?.Invoke() == true)
                {
                    planNudges++;
                    if (roundText.Length > 0)
                    {
                        messages.Add(new { role = "assistant", content = roundText.ToString() });
                    }
                    messages.Add(new
                    {
                        role = "user",
                        content = "[app] You stopped without a tool call, but the plan still has actionable steps. " +
                                  "You have two choices: (1) DO NOTHING — if any action response/effect/page/app/command is still pending or loading/settling, call wait with 1-2 seconds to extend another second (this is a valid choice; never click/press just to make progress); " +
                                  "(2) CHECK THE TASK RESULT — if the latest action succeeded, call update_plan(step,'done') and move to the next step; if it failed or is unverified, try a different approach, or mark the remaining steps failed/blocked and ask the user. Do not narrate."
                    });
                    continue;
                }

                // A small model sometimes reads the macro catalog and then answers in text
                // ("I need the URL…") instead of calling run_macro. Nudge it once to make
                // the matching macro call; the macro looks up the details itself.
                if (round < hardRoundCap && !toolsFallbackUsed && tools is { Length: > 0 } &&
                    listMacrosCalled && !macroExecuted && macroNudges < 1)
                {
                    macroNudges++;
                    if (roundText.Length > 0)
                    {
                        messages.Add(new { role = "assistant", content = roundText.ToString() });
                    }
                    messages.Add(new
                    {
                        role = "user",
                        content = "[app] You listed the macro catalog but stopped without calling run_macro. " +
                                  "If the user's request matches a macro (for example play_playlist for a playlist request, " +
                                  "open_bookmark/open_history, search_and_open, news_brief, reminders, settings page, clipboard), " +
                                  "call run_macro now with name and arguments as a JSON object string. Pass the description from the " +
                                  "user's message as the macro argument; do not ask the user for a URL or exact name the macro can look up itself."
                    });
                    continue;
                }

                yield break;
            }

            if (yieldedThisRound) hasStreamedRoundText = true;

            var toolCallsPayload = new List<Dictionary<string, object?>>();
            foreach (var c in calls)
            {
                var entry = new Dictionary<string, object?>
                {
                    ["id"] = c.Id,
                    ["type"] = "function",
                    ["function"] = new { name = c.Name, arguments = c.Arguments }
                };
                if (c.ExtraContent.HasValue)
                {
                    entry["extra_content"] = c.ExtraContent.Value;
                }
                else if (!string.IsNullOrEmpty(c.ThoughtSignature))
                {
                    entry["extra_content"] = new { google = new { thought_signature = c.ThoughtSignature } };
                }
                toolCallsPayload.Add(entry);
            }

            var assistantMessage = new
            {
                role = "assistant",
                content = "",
                tool_calls = toolCallsPayload
            };
            messages.Add(assistantMessage);

            // Tracked so a later round can shorten or drop old tool output when the
            // task outgrows the context (see TryCompactOneStep).
            var exchange = new ToolExchange
            {
                AssistantMessage = assistantMessage,
                IsPlanRound = calls.Any(c => IsPlanTool(c.Name))
            };
            exchanges.Add(exchange);

            void AddToolReply(ToolCall call, string text, bool isPlan)
            {
                var toolMessage = new { role = "tool", tool_call_id = call.Id, content = text };
                messages.Add(toolMessage);
                exchange.Replies.Add(new ToolReply
                {
                    Message = toolMessage,
                    CallId = call.Id,
                    Text = text,
                    IsPlan = isPlan
                });
            }

            // Records a guard-blocked call as a failed/no-progress attempt and escalates a
            // run of them into a stall warning, then a stop (returns true when stalled).
            bool NoteBlockedCall(ToolCall call, string message, bool isPlan = false)
            {
                consecutiveFailures++;
                var text = message;
                if (consecutiveFailures >= StallWarningThreshold)
                {
                    text += "\n[app] STALL WARNING: " + consecutiveFailures +
                            " tool calls in a row failed or were refused with no progress. Do not repeat this call: " +
                            "take a fresh screenshot, read the refusal, try a different approach, or mark the current " +
                            "step blocked with update_plan and explain what is blocking you.";
                }
                AddToolReply(call, text, isPlan);
                if (consecutiveFailures >= StallStopThreshold) stalled = true;
                return stalled;
            }

            var roundImages = new List<ToolImage>();
            // Small windows need a smaller tool-result cap so one Read/Search result cannot
            // crowd out the prompt and the answer; large windows keep the full 12k cap.
            var maxRoundResultChars = contextTokens <= 8192
                ? Math.Min(MaxToolResultChars, Math.Max(1200, contextTokens * 3 / 4))
                : MaxToolResultChars;
            var minRoundResultChars = Math.Min(MinToolResultChars, maxRoundResultChars);
            var resultTextCap = Math.Max(minRoundResultChars, maxRoundResultChars / Math.Max(1, calls.Count));
            foreach (var call in calls)
            {
                if (PastDeadline() && !cancellationToken.IsCancellationRequested)
                {
                    timedOut = true;
                    break;
                }

                // Loop guard: the same operation repeated with identical arguments 3+ times
                // in one reply means the model is stuck. Refused/denied actions (browser
                // chrome, stale view, confirmation denial, validation refusal) are not
                // dispatched and do not consume this retry budget, so the model can fix focus
                // and retry. list_bookmarks/list_history ignore the paging limit so merely
                // changing `limit` cannot disguise a repeated lookup.
                var signature = RepeatCallSignature(call);

                // Consecutive identical observation calls (list_windows, list_bookmarks,
                // screenshot, ...) are exempt from the whole-reply duplicate guard because
                // observations legitimately repeat after different actions. But the SAME
                // observation back-to-back with nothing in between returns the same result
                // forever (a real task repeated list_windows 7 times); block the 3rd in a row.
                if (IsConsecutiveObservationGuarded(call.Name))
                {
                    if (string.Equals(signature, lastObservationKey, StringComparison.Ordinal))
                    {
                        consecutiveObservationRepeats++;
                    }
                    else
                    {
                        lastObservationKey = signature;
                        consecutiveObservationRepeats = 1;
                    }

                    if (consecutiveObservationRepeats >= 3)
                    {
                        var blockedRepeat =
                            $"Error: \"{call.Name}\" with the same arguments was just called {consecutiveObservationRepeats} times in a row and returned the same information each time. " +
                            "Stop repeating it: use the result you already have, take a different action, or explain to the user what is blocking you.";
                        if (NoteBlockedCall(call, blockedRepeat)) break;
                        continue;
                    }
                }
                else
                {
                    // Any other call (including wait) breaks a run of identical observations.
                    lastObservationKey = null;
                    consecutiveObservationRepeats = 0;
                }

                var priorSignatureCount = callCounts.TryGetValue(signature, out var seen) ? seen : 0;
                // Read-only observation tools are exempt: screenshot/display/list/get calls
                // legitimately repeat with identical arguments after every action step.
                if (priorSignatureCount >= 2 && !IsDuplicateGuardExempt(call.Name))
                {
                    var blocked = new ToolResult(
                        $"Error: duplicate identical tool call \"{call.Name}\" with the same arguments was already dispatched {priorSignatureCount} times in this reply. " +
                        "Stop repeating it: change approach (take a fresh screenshot / re-read the result), or explain to the user what is blocking you.");
                    if (NoteBlockedCall(call, blocked.Text)) break;
                    continue;
                }

                // Blind-hop guard: opening a different site while the last action on the
                // previous site was never verified hides the failure - the model reports the
                // new site's page as the answer. Blocked here before execution; refused calls
                // do not consume the dispatched-attempt retry budget, but the request still
                // gets a reply telling the model to verify or observe first.
                if (call.Name == "open_url" && lastActionUnverified && lastOpenHost is not null)
                {
                    var requestedHost = NormalizeUrlHost(GetStringArg(call.Arguments ?? "", "url"));
                    if (requestedHost.Length > 0 && !SameSite(requestedHost, lastOpenHost))
                    {
                        if (NoteBlockedCall(call,
                            $"Error: not opening {requestedHost} yet. The previous action on {lastOpenHost} was not verified " +
                            "(the result said the screen did not change, the page was still loading, or the address bar did not match). " +
                            "First verify it: take a screenshot or wait for the settled page, then either mark the step failed with " +
                            "update_plan or continue on that site. Blindly hopping to another site hides the failure."))
                        {
                            break;
                        }
                        continue;
                    }
                }

                // Candidate-loop guard 1: once every candidate is failed/blocked/skipped,
                // refuse further navigation/web retrieval until set_candidates starts a
                // new list; the task must report what was tried.
                if (call.Name is not ("set_candidates" or "candidate_result") &&
                    PcTools.IsTaskCandidateLoopExhausted &&
                    (MayNavigate(call) || call.Name == "web_fetch"))
                {
                    if (NoteBlockedCall(call,
                        "Error: all candidates exhausted — do not retry, report what was tried. " +
                        "No further navigation or web_fetch attempts are allowed for this candidate list; " +
                        "call set_candidates only if the user asks to try a new list."))
                    {
                        break;
                    }
                    continue;
                }

                // Candidate-loop guard 2: while a candidate is active, cap same-host
                // web_fetch / site-search / same-host navigation attempts so the model
                // must verify success or advance with candidate_result(failed).
                var activeCandidateNow = PcTools.GetActiveTaskCandidate();
                var activeCandidateIndexNow = PcTools.ActiveTaskCandidateIndex;
                var activeCandidateLabelNow = activeCandidateNow?.Label ?? "";
                if (!candidateGuardInitialized || activeCandidateIndexNow != candidateGuardIndex ||
                    !string.Equals(activeCandidateLabelNow, candidateGuardLabel, StringComparison.Ordinal))
                {
                    candidateHostAttempts.Clear();
                    candidateGuardInitialized = true;
                    candidateGuardIndex = activeCandidateIndexNow;
                    candidateGuardLabel = activeCandidateLabelNow;
                    currentCandidateHost = NormalizeUrlHost(activeCandidateNow?.Target);
                }
                if (activeCandidateNow is not null &&
                    TryGetCandidateRetrievalHost(call, currentCandidateHost, out var candidateAttemptHost) &&
                    candidateAttemptHost.Length > 0 &&
                    candidateHostAttempts.TryGetValue(candidateAttemptHost, out var candidateHostTries) &&
                    candidateHostTries >= MaxCandidateHostAttempts)
                {
                    var candidateTotal = PcTools.SnapshotTaskCandidates().Length;
                    var candidateNumber = PcTools.ActiveTaskCandidateIndex + 1;
                    var hostLabel = candidateAttemptHost == "current-site" ? "the current site" : candidateAttemptHost;
                    if (NoteBlockedCall(call,
                        $"Error: already {candidateHostTries} web/site attempts on {hostLabel} for candidate #{candidateNumber}/{candidateTotal} ({activeCandidateNow.Label}). " +
                        "Stop retrying the same host: verify whether it succeeded (read the result, take a screenshot or wait), " +
                        "then call candidate_result(status='success', note=...) if it worked, or " +
                        "candidate_result(status='failed', note=...) to advance to the next candidate."))
                    {
                        break;
                    }
                    continue;
                }

                // Candidate-site guard: refuse page actions on the previous candidate's
                // site while a different candidate is active, until the task tab is
                // opened to the active candidate's target site.
                var siteConflict = CandidateSiteConflict(
                    call.Name, call.Arguments, lastOpenedCandidateHost,
                    PcTools.ActiveTaskCandidateIndex, PcTools.SnapshotTaskCandidates().Length);
                if (siteConflict is not null)
                {
                    if (NoteBlockedCall(call, siteConflict))
                    {
                        break;
                    }
                    continue;
                }

                // Candidate stall guard: refuse browser actions / web_fetch on an
                // active candidate once too many idle steps passed since the last
                // verified progress, so the model verifies or advances instead.
                if (activeCandidateNow is not null &&
                    candidateIdleSteps >= CandidateStallBlockSteps &&
                    IsCandidateStallAction(call.Name))
                {
                    if (NoteBlockedCall(call,
                        $"Error: candidate #{PcTools.ActiveTaskCandidateIndex + 1}/{PcTools.SnapshotTaskCandidates().Length} ({activeCandidateNow.Label}) is stalled after {candidateIdleSteps} steps without verified progress. " +
                        "Stop acting on this candidate: verify from the latest screenshot/result whether it worked, " +
                        "call candidate_result(status='success', note=...) if it did, otherwise call " +
                        "candidate_result(status='failed'|'blocked', note=...) to move to the next candidate."))
                    {
                        break;
                    }
                    continue;
                }

                // Verification guard 1: a step cannot be marked done while the previous
                // navigation action is still unverified (its result said the page did not
                // change or was still loading). Marking it done there reports success the
                // tool never showed. failed/blocked/in_progress stay allowed.
                if (call.Name == "update_plan" && lastActionUnverified && lastActionWasNavigation)
                {
                    var requestedStatus = GetStringArg(call.Arguments ?? "", "status").Trim().ToLowerInvariant();
                    if (requestedStatus is "done" or "complete" or "completed")
                    {
                        var stepNumber = Math.Round(GetNumberArg(call.Arguments ?? "", "step", -1));
                        var stepLabel = stepNumber < 1 ? "this step" : $"step {stepNumber:0}";
                        if (NoteBlockedCall(call,
                            $"Error: {stepLabel} cannot be marked done yet. The previous navigation action was not verified " +
                            "(the search/page did not visibly change, or the page was still loading). Take a screenshot or wait for " +
                            "the settled page and read the result, or mark the step failed/blocked with update_plan. " +
                            "Do not move on while the page is unverified."))
                        {
                            break;
                        }
                        continue;
                    }
                }

                // Verification guard 2: bounded retries. Two navigation attempts in a row
                // whose results showed no verified navigation mean the model is retrying
                // blindly (re-submitting a search, re-opening a page). Refuse further
                // navigation until it observes the screen again or asks the user.
                if (MayNavigate(call) && lastActionUnverified && consecutiveUnverifiedNavigation >= 2)
                {
                    if (NoteBlockedCall(call,
                        $"Error: {consecutiveUnverifiedNavigation} consecutive navigation attempts were not verified. " +
                        "Stop retrying: take a fresh screenshot or wait for the page to settle, try a different approach, or ask the user. " +
                        "(Mark the step failed or blocked if the site cannot be reached.)"))
                    {
                        break;
                    }
                    continue;
                }

                // Near-duplicate click guard: clicking (nearly) the same spot again and
                // again - the failures in the logs clicked a few pixels apart while the
                // page was still loading - slips past the identical-arguments guard above.
                // The 2nd such click runs with a warning appended; the 3rd is blocked until
                // the model re-observes (a screenshot / plan change clears the attempts).
                string? nearClickHint = null;
                var hasClickPoint = false;
                var clickRegion = "";
                var clickX = 0.0;
                var clickY = 0.0;
                if (call.Name == "click_at" && TryGetClickPoint(call, out var parsedRegion, out var parsedX, out var parsedY))
                {
                    hasClickPoint = true;
                    clickRegion = parsedRegion;
                    clickX = parsedX;
                    clickY = parsedY;
                    var priorNear = clickAttempts.Count(a =>
                        (a.Region.Length == 0 || clickRegion.Length == 0 ||
                         string.Equals(a.Region, clickRegion, StringComparison.OrdinalIgnoreCase)) &&
                        Math.Abs(a.X - clickX) <= 10 && Math.Abs(a.Y - clickY) <= 10);
                    if (priorNear >= 2)
                    {
                        var blockedNear = new ToolResult(
                            $"Error: near-duplicate click_at at (nearly) the same position ({clickX:0},{clickY:0}) was already dispatched {priorNear} times in this reply. " +
                            "Stop repeating it: take a fresh screenshot (zoom in with crop_* if the target is small), re-plan, or explain to the user what is blocking you.");
                        if (NoteBlockedCall(call, blockedNear.Text)) break;
                        continue;
                    }
                    if (priorNear == 1)
                    {
                        nearClickHint = "\nNote: this is the 2nd click_at at (nearly) the same position in this reply. " +
                                        "changed=false alone is only a hint, not proof of failure; verify the target state from a fresh screenshot/view and do not repeat blindly.";
                    }
                }

                if (string.Equals(call.Name, "list_macros", StringComparison.Ordinal)) listMacrosCalled = true;
                if (string.Equals(call.Name, "run_macro", StringComparison.Ordinal)) macroExecuted = true;

                ToolResult result;
                var toolSucceeded = true;
                try
                {
                    result = await executeTool(call, token);
                }
                catch (OperationCanceledException) when (PastDeadline() && !cancellationToken.IsCancellationRequested)
                {
                    timedOut = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    toolSucceeded = false;
                    result = "Tool execution failed: " + ex.Message;
                }

                // Count only actually dispatched attempts in the duplicate/near-duplicate
                // retry budgets: refused/denied/validated-out actions consume nothing.
                if (toolSucceeded && CountsAsDispatchedAttempt(call, result))
                {
                    callCounts[signature] = priorSignatureCount + 1;
                    if (hasClickPoint) clickAttempts.Add((clickRegion, clickX, clickY));
                }

                // Candidate-loop bookkeeping: reset the per-host budget whenever a
                // candidate changes (set_candidates / candidate_result), track the
                // current site host from open_url, and count dispatched same-host
                // web_fetch/site-search/navigation attempts for the active candidate.
                if (toolSucceeded)
                {
                    if (call.Name is "set_candidates" or "candidate_result")
                    {
                        candidateHostAttempts.Clear();
                        candidateGuardInitialized = false;
                    }
                    else if (!IsErrorText(result.Text))
                    {
                        if (call.Name == "open_url")
                        {
                            var openedCandidateHost = NormalizeUrlHost(GetStringArg(call.Arguments ?? "", "url"));
                            if (openedCandidateHost.Length > 0) currentCandidateHost = openedCandidateHost;
                            if (!IsErrorText(result.Text) && result.Dispatched != false && result.NavigationVerified != false)
                            {
                                lastOpenedCandidateHost = openedCandidateHost;
                            }
                        }
                        if (activeCandidateNow is not null &&
                            TryGetCandidateRetrievalHost(call, currentCandidateHost, out var triedHost) &&
                            triedHost.Length > 0)
                        {
                            candidateHostAttempts.TryGetValue(triedHost, out var priorTriedHostCount);
                            candidateHostAttempts[triedHost] = priorTriedHostCount + 1;
                        }
                    }
                }

                // Progress for the no-progress deadline: a plan step advancing
                // (set_plan / status-changing update_plan) or a successful verified action
                // resets the countdown shown in chat and the loop failure streak.
                var madeProgress = toolSucceeded && IsProgressCall(call, result, planStatuses, progressTargets);
                if (madeProgress)
                {
                    agentDeadline?.ReportProgress(DescribeProgressReason(call));
                    consecutiveFailures = 0;
                }
                else if (!toolSucceeded || IsErrorText(result.Text) || result.SubmitBlocked == true)
                {
                    // A refused/failed action makes no progress: after a short run the model
                    // gets a stall warning; a longer run stops the task early instead of
                    // repeating blocked calls until the inactivity timeout.
                    consecutiveFailures++;
                    if (consecutiveFailures >= StallWarningThreshold)
                    {
                        result = result with
                        {
                            Text = result.Text + "\n[app] STALL WARNING: " + consecutiveFailures +
                                   " tool calls in a row failed or were refused with no progress. Do not repeat this call: " +
                                   "take a fresh screenshot, read the refusal, try a different approach, or mark the current " +
                                   "step blocked with update_plan and explain what is blocking you."
                        };
                    }
                    if (consecutiveFailures >= StallStopThreshold) stalled = true;
                }

                // Candidate stall tracking: count consecutive calls on the active candidate
                // without verified progress; warn at 4-5 idle steps and refuse stall actions
                // at 6+ until candidate_result advances or marks success.
                var activeAfter = PcTools.GetActiveTaskCandidate();
                var activeIndexAfter = PcTools.ActiveTaskCandidateIndex;
                var activeLabelAfter = activeAfter?.Label ?? "";
                if (activeAfter is null)
                {
                    candidateIdleSteps = 0;
                    candidateStallGuardIndex = -1;
                    candidateStallGuardLabel = "";
                }
                else
                {
                    if (activeIndexAfter != candidateStallGuardIndex ||
                        !string.Equals(activeLabelAfter, candidateStallGuardLabel, StringComparison.Ordinal))
                    {
                        candidateStallGuardIndex = activeIndexAfter;
                        candidateStallGuardLabel = activeLabelAfter;
                        candidateIdleSteps = 0;
                    }

                    if (madeProgress)
                    {
                        candidateIdleSteps = 0;
                    }
                    else
                    {
                        candidateIdleSteps++;
                        if (candidateIdleSteps >= CandidateStallWarningSteps &&
                            candidateIdleSteps < CandidateStallBlockSteps &&
                            toolSucceeded && !IsErrorText(result.Text))
                        {
                            result = result with
                            {
                                Text = result.Text +
                                       $"\n[app] CANDIDATE STALL: {candidateIdleSteps} steps on candidate #{activeIndexAfter + 1}/{PcTools.SnapshotTaskCandidates().Length} ({activeLabelAfter}) without verified progress. " +
                                       "Verify whether it succeeded from the latest screenshot/result, or call candidate_result(status='failed', note=...) to advance to the next candidate. Do not keep acting on the same candidate."
                            };
                        }
                    }
                }

                if (toolSucceeded && nearClickHint is not null && !IsErrorText(result.Text))
                {
                    result = result with { Text = result.Text + nearClickHint };
                }

                // Track verification state for the blind-hop guard using the structured
                // action outcome, never pixel/title hints. Observations (screenshot, wait,
                // window listing, plan updates) are allowed for recovery but they do NOT
                // prove the preceding search/action: its unverified state is retained until
                // target-specific semantic evidence exists. Errored/denied/refused calls
                // never move the guard - their result says nothing about the page.
                if (toolSucceeded && !IsErrorText(result.Text))
                {
                    switch (call.Name)
                    {
                        case "screenshot" or "screenshot_blocks" or "mouse_move" or "list_windows" or "activate_window" or "display_info" or
                             "get_volume" or "wait" or "set_plan" or "update_plan" or "set_candidates" or "candidate_result":
                            // Observation/recovery only: retain lastActionUnverified,
                            // lastActionWasNavigation and consecutiveUnverifiedNavigation.
                            break;
                        case "open_application" or "run_command":
                            // A new app/command changes what is on screen (and may change
                            // which window is the browser), so the previous site's hop
                            // guard no longer applies to it.
                            lastOpenHost = null;
                            lastActionUnverified = false;
                            lastActionWasNavigation = false;
                            consecutiveUnverifiedNavigation = 0;
                            break;
                        case "open_url":
                        {
                            var openedHost = NormalizeUrlHost(GetStringArg(call.Arguments ?? "", "url"));
                            if (openedHost.Length > 0)
                            {
                                var verified = IsActionSemanticallyVerified(call, result);
                                lastOpenHost = openedHost;
                                lastActionUnverified = !verified;
                                lastActionWasNavigation = true;
                                if (verified) consecutiveUnverifiedNavigation = 0;
                                else consecutiveUnverifiedNavigation++;
                            }
                            break;
                        }
                        case "click_at" or "type_text" or "key_press" or "scroll_at" or
                             "browser_back" or "browser_forward" or "video_fullscreen":
                            if (IsAddressBarFocusCall(call))
                            {
                                // Ctrl+L only focuses the browser address bar: it does not
                                // verify the previous action (no screen change is expected)
                                // and does not invalidate it, and the site the guard watches
                                // stays the same - the follow-up open_url must not be blocked.
                                break;
                            }
                            if (result.SubmitBlocked == true)
                            {
                                // A blocked Enter/refused input must never reset the
                                // progress/retry guards, even when typing changed pixels.
                                lastActionUnverified = true;
                                lastActionWasNavigation = true;
                                break;
                            }
                            var actionVerified = IsActionSemanticallyVerified(call, result);
                            lastActionUnverified = !actionVerified;
                            lastActionWasNavigation = NavigationCapableResult(call, result);
                            if (actionVerified && (result.NavigationVerified == true ||
                                                   result.AddressClass is "Exact" or "Redirect"))
                            {
                                // The page navigated/verified: the watched site is no longer
                                // the current one, so a later open_url to the new site must
                                // not be blocked under the old host's name.
                                lastOpenHost = null;
                            }
                            if (lastActionUnverified)
                            {
                                if (lastActionWasNavigation) consecutiveUnverifiedNavigation++;
                            }
                            else
                            {
                                consecutiveUnverifiedNavigation = 0;
                            }
                            break;
                    }
                }

                var resultText = result.Text;
                if (toolSucceeded && result.SubmitBlocked != true && !IsErrorText(resultText))
                    resultText = PcTools.PrependTaskPageHistoryIfMissing(resultText);
                if (resultText.Length > resultTextCap)
                    resultText = resultText[..resultTextCap] + "\n…[tool result truncated to fit the context]";
                AddToolReply(call, resultText, IsPlanTool(call.Name));
                if (!imageInputUnsupported)
                {
                    foreach (var image in ExtractResultImages(result))
                    {
                        if (string.IsNullOrEmpty(image.ImageDataUri)) continue;
                        if (image.ImageTokens is { } imageTokens && imageTokens > 0)
                        {
                            ImageCostRegistry.RegisterTokens(image.ImageDataUri, imageTokens);
                        }
                        else if (image.ImageWidth is { } imageWidth && image.ImageHeight is { } imageHeight)
                        {
                            ImageCostRegistry.Register(image.ImageDataUri, imageWidth, imageHeight);
                        }
                        roundImages.Add(image);
                    }
                }

                // A fresh observation or a plan change re-arms the near-duplicate click
                // guard: positions that were blocked before a re-screenshot may be the
                // legitimate target now.
                if (call.Name is "screenshot" or "screenshot_blocks" or "set_plan" or "update_plan" or "set_candidates" or "candidate_result")
                {
                    clickAttempts.Clear();
                }

                if (stalled) break;
            }

            if (stalled) break;

            if (roundImages.Count > 0)
            {
                if (lastScreenshotMessage is not null)
                {
                    RemoveByReference(messages, lastScreenshotMessage);
                }

                var parts = new List<object>
                {
                    new { type = "text", text = "Screenshot(s) returned by the screenshot tool call(s) this round, the current screen state:" }
                };
                foreach (var image in roundImages)
                {
                    parts.Add(new
                    {
                        type = "image_url",
                        image_url = new { url = image.ImageDataUri }
                    });
                }

                lastScreenshotMessage = new { role = "user", content = parts };
                messages.Add(lastScreenshotMessage);
            }

            if (timedOut) break;
        }

        if (stalled)
        {
            LastReplyStalled = true;
            yield return $"\n[app] Agent stopped: {StallStopThreshold} actions in a row failed or were refused with no progress (stuck in a loop), so the task was stopped instead of repeating them. The last error above says what was refused; retry with a different approach (or type \"continue\" to resume from the kept summary).\n";
        }

        if (timedOut)
        {
            var lastProgressText = string.IsNullOrWhiteSpace(agentDeadline?.LastProgressReason) ? "none" : agentDeadline!.LastProgressReason;
            log?.Invoke($"[app] deadline: {agentDeadline?.LimitSeconds ?? 0}s without progress (limit reached) — last progress: {lastProgressText}");
            yield return $"\n[app] Agent task timed out ({agentDeadline?.LimitSeconds ?? 0}s without progress; last progress: {lastProgressText}), stopped so it cannot loop forever. Completing a plan step or finishing an action resets the timer; raise it in Settings (Agent inactivity timeout), or set 0 for no limit.\n";
        }

        if (toolsFallbackUsed)
        {
            yield return "\n[app] Note: this model/provider rejected tool calling, so this reply was generated without tools.\n";
        }
        }
        finally
        {
            metricsStopwatch.Stop();
            if (streamedSeconds > 0.02 && streamedTokens > 0)
            {
                AppStatusService.RecordStreamedTokensPerSecond(streamedTokens / streamedSeconds, requestStartedTick);
            }
            AppStatusService.RecordChatCompleted(
                metricsStopwatch.ElapsedMilliseconds, replyChars,
                lastPromptTokens, lastCompletionTokens, recordError);
        }
    }

    /// <summary>Short human-readable reason for a tool call that counted as progress.</summary>
    internal static string DescribeProgressReason(ToolCall call)
    {
        var args = call.Arguments ?? "";
        switch (call.Name)
        {
            case "update_plan":
            {
                var step = GetNumberArg(args, "step", double.NaN);
                var status = GetStringArg(args, "status").Trim();
                return double.IsFinite(step) && status.Length > 0
                    ? $"update_plan step {(int)Math.Round(step)} -> {status}"
                    : "update_plan";
            }
            case "candidate_result":
            {
                var status = GetStringArg(args, "status").Trim();
                return status.Length > 0 ? $"candidate_result {status}" : "candidate_result";
            }
            case "run_macro":
            {
                var name = GetStringArg(args, "name").Trim();
                return name.Length > 0 ? $"run_macro {name}" : "run_macro";
            }
            default:
                return call.Name;
        }
    }

    /// <summary>
    /// Whether a completed tool call counts as progress for the agent no-progress
    /// deadline (<see cref="AgentDeadlineTracker.ReportProgress"/>): advancing the
    /// plan (<c>set_plan</c>, or <c>update_plan</c> with a status different from
    /// the last one reported for that step — done/failed/blocked/in_progress) and
    /// successful action/wait tools. Error and user-declined results never count,
    /// and neither do plain observation tools (screenshot/list_windows/get_volume/
    /// display_info and the like). Reading or searching a target not yet touched in
    /// this reply (read_resource, read_text_file, search_resources,
    /// search_text_files, find_files, list_directory, get_file_info, web_fetch) is
    /// progress once per distinct target (keyed by <see cref="ReadTargetKey"/>);
    /// repeating a target already seen in this reply is never progress and never
    /// resets the timer, so re-reading the same file or repeating the same search
    /// cannot keep a stalled loop alive.
    /// Action tools must also show real evidence in their settle result
    /// (<see cref="ToolResult.ScreenChanged"/> or <see cref="ToolResult.Navigated"/>):
    /// an action whose result says the screen did not change advances nothing, so it
    /// must not reset the countdown either (a log showed a stale "changed=false"
    /// action resetting the timer forever). <c>click_at</c> also counts as progress
    /// when the observed window visibly changed and settled (input applied, dispatched,
    /// settled and screen changed), in addition to semantic verification; a refused
    /// click never counts. Tools that verify by read-back or an
    /// explicit output (file/run/open_application/volume/media/window placement)
    /// still count as progress, and so does <c>wait</c>: it is a bounded,
    /// model-requested pause (60s cap, budget clamp, duplicate guard) that a loading
    /// page legitimately needs, and its screenshot may be the step's verification.
    /// </summary>
    internal static bool IsProgressCall(ToolCall call, ToolResult result, Dictionary<int, string> planStatuses, ISet<string>? seenTargets = null)
    {
        if (string.IsNullOrWhiteSpace(result.Text) || IsErrorText(result.Text))
        {
            return false;
        }

        switch (call.Name)
        {
            case "set_plan":
                planStatuses.Clear();
                return true;
            case "update_plan":
            {
                var step = GetNumberArg(call.Arguments, "step", double.NaN);
                var status = GetStringArg(call.Arguments, "status").Trim().ToLowerInvariant();
                if (status == "in progress") status = "in_progress";
                if (!double.IsFinite(step) ||
                    status is not ("in_progress" or "done" or "failed" or "blocked"))
                {
                    return false;
                }

                var stepNumber = (int)Math.Round(step);
                if (planStatuses.TryGetValue(stepNumber, out var previous) &&
                    (previous == status || previous == "failed"))
                {
                    return false;
                }

                planStatuses[stepNumber] = status;
                return true;
            }
            case "set_candidates":
                // A fresh candidate list advances the task (same role as set_plan).
                return true;
            case "candidate_result":
            {
                // Only a status-changing result advances the loop; exhausted/terminal
                // and invalid calls return an Error result and are rejected at the top.
                var candidateStatus = GetStringArg(call.Arguments, "status").Trim().ToLowerInvariant();
                return candidateStatus is "success" or "succeeded" or "failed" or "blocked" or "skipped";
            }
            case "write_text_file" or "edit_text_file" or "append_text_file" or "create_directory" or
                 "copy_file" or "move_file" or "delete_file" or "download_file" or
                 "open_file" or "open_application" or "run_command" or
                 "activate_window" or "move_window" or "set_window_state" or
                 "set_volume" or "set_mute" or "media_control":
                return true;
            case "wait":
                // DO-NOTHING is allowed after any action / pending state and must not be
                // blocked by the duplicate guard (exempt above). It also does NOT reset the
                // inactivity deadline: repeated waiting is bounded by the task's global
                // timeout, so a task that only waits is stopped when that timeout expires.
                return false;
            case "click_at":
                if (result.Text.StartsWith("Refused", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                // A verified visible window change (dispatched, applied, settled and
                // observed pixels changed) is real progress for a click; semantic
                // navigation verification also counts.
                return IsActionSemanticallyVerified(call, result) ||
                       (result.InputApplied == true &&
                        result.Dispatched != false &&
                        result.Settled == true &&
                        result.ScreenChanged == true);
            case "open_url" or "type_text" or "key_press" or "scroll_at" or
                 "browser_back" or "browser_forward" or "video_fullscreen":
                // Pixel/title hints (changed/navigated/settled) never count as progress:
                // only the structured outcome of the action does.
                return IsActionSemanticallyVerified(call, result);
            case "read_resource" or "read_text_file" or "search_resources" or "search_text_files" or
                 "find_files" or "list_directory" or "get_file_info" or "web_fetch":
                // Reading or searching a target not yet touched in this reply is progress
                // once; any repeat of the same target is not progression (the model is
                // looping over the same data) and never resets the timer.
                return seenTargets is null || seenTargets.Add(ReadTargetKey(call));
            default:
                return false;
        }
    }

    /// <summary>
    /// Identity of the target a read/search tool call addresses, normalized (trimmed,
    /// lowercased, internal whitespace collapsed to single spaces) so merely re-wording
    /// the same path/query/url is still recognized as the same target for
    /// <see cref="IsProgressCall"/>. Every key is prefixed with its tool name so
    /// different tools cannot collide in the shared seen-target set. read_resource
    /// includes the integer offset (0 when missing, non-integral, negative or otherwise
    /// invalid) because each slice of a large resource is new data; web_fetch ignores
    /// trailing slashes on the url.
    /// </summary>
    internal static string ReadTargetKey(ToolCall call)
    {
        static string Norm(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            var parts = value.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(' ', parts);
        }

        var args = call.Arguments ?? "";
        var rawOffset = GetNumberArg(args, "offset", 0);
        var offset = double.IsFinite(rawOffset) && rawOffset >= 0 && rawOffset == Math.Truncate(rawOffset)
            ? (long)rawOffset
            : 0;
        return call.Name switch
        {
            "read_resource" => $"read_resource|{Norm(GetStringArg(args, "path"))}|{offset}",
            "read_text_file" or "get_file_info" => $"{call.Name}|{Norm(GetStringArg(args, "path"))}",
            "search_resources" => $"search_resources|{Norm(GetStringArg(args, "query"))}",
            "search_text_files" => $"search_text_files|{Norm(GetStringArg(args, "folder"))}|{Norm(GetStringArg(args, "query"))}|{Norm(GetStringArg(args, "pattern"))}",
            "find_files" => $"find_files|{Norm(GetStringArg(args, "folder"))}|{Norm(GetStringArg(args, "pattern"))}",
            "list_directory" => $"list_directory|{Norm(GetStringArg(args, "path"))}",
            "web_fetch" => $"web_fetch|{Norm(GetStringArg(args, "url")).TrimEnd('/')}",
            _ => Norm(call.Name)
        };
    }

    /// <summary>
    /// Whether a completed call counts as an actually dispatched attempt for duplicate /
    /// near-duplicate retry budgets. Refused, declined, validation-blocked and errored actions
    /// do not consume budget; an action tool with Dispatched=false (for example a failed
    /// cursor placement or a stale-view refusal) also does not count.
    /// </summary>
    internal static bool CountsAsDispatchedAttempt(ToolCall call, ToolResult result, bool toolSucceeded = true)
    {
        if (!toolSucceeded || IsErrorText(result.Text)) return false;
        if (IsDuplicateGuardExempt(call.Name)) return false;
        if (IsActionTool(call.Name))
        {
            if (result.Dispatched == false) return false;
            // Partial/unapplied input or a blocked submit is unverified and must not consume
            // the retry budget (Dispatched may still be true because some events were sent).
            if (result.SubmitBlocked == true) return false;
            if (result.InputApplied == false && call.Name is "mouse_move" or "type_text" or "key_press" or "click_at" or "scroll_at" or "browser_back" or "browser_forward" or "video_fullscreen")
            {
                return false;
            }
            return true;
        }
        return true;
    }

    private static bool IsActionTool(string name) => name is
        "open_url" or "mouse_move" or "click_at" or "type_text" or "key_press" or
        "browser_back" or "browser_forward" or "scroll_at" or "video_fullscreen" or
        "write_text_file" or "edit_text_file" or "append_text_file" or "create_directory" or
        "copy_file" or "move_file" or "delete_file" or "download_file" or
        "open_file" or "open_application" or "run_command" or "activate_window" or "move_window" or
        "set_window_state" or "set_volume" or "set_mute" or "media_control";

    /// <summary>
    /// Structured verification of an action result (consumed by progress and retry guards):
    /// open_url requires an exact or observed-redirect address; navigation keys/clicks
    /// require a verified before/after URI change; type_text requires verified field input
    /// and, when submit=true, a dispatched (not blocked) Enter. Screen/title hints are never
    /// evidence on their own.
    /// </summary>
    internal static bool IsActionSemanticallyVerified(ToolCall call, ToolResult result)
    {
        switch (call.Name)
        {
            case "open_url":
                // NavigationVerified alone is only "the URI changed" and can be true for a
                // wrong page; open_url requires the address classification to be Exact or an
                // accepted observed Redirect (matching final URI), never WrongPage/Unknown.
                return result.AddressClass is "Exact" or "Redirect";
            case "click_at" or "browser_back" or "browser_forward":
                return result.NavigationVerified == true;
            case "mouse_move":
                return result.InputApplied == true;
            case "type_text":
                if (result.SubmitBlocked == true) return false;
                if (GetBoolArg(call.Arguments ?? "", "submit"))
                {
                    return result.InputApplied == true &&
                           result.SubmitAttempted == true &&
                           result.SubmitBlocked != true;
                }
                return result.InputApplied == true;
            case "key_press":
                if (IsNavigationKeyArg(GetStringArg(call.Arguments ?? "", "keys")))
                {
                    return result.NavigationVerified == true;
                }
                return result.InputApplied == true;
            case "scroll_at":
            case "video_fullscreen":
                return result.InputApplied == true;
            default:
                return result.NavigationVerified == true;
        }
    }

    /// <summary>Normalized click position + region key (empty region = omitted, matches any) for the near-duplicate guard.</summary>
    private static bool TryGetClickPoint(ToolCall call, out string regionKey, out double x, out double y)
    {
        regionKey = "";
        x = double.NaN;
        y = double.NaN;
        if (call.Name != "click_at") return false;
        x = GetNumberArg(call.Arguments, "x", double.NaN);
        y = GetNumberArg(call.Arguments, "y", double.NaN);
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        var region = GetStringArg(call.Arguments, "region");
        var monitor = GetStringArg(call.Arguments, "monitor");
        regionKey = (monitor.Length > 0 ? monitor : region).Trim().ToLowerInvariant();
        return true;
    }

    /// <summary>
    /// Whether a key argument is a navigation/submit key: Enter, Return, F5, Ctrl+R,
    /// Alt+Left (back) or Alt+Right (forward). Ctrl+L/T/W are not navigation here.
    /// </summary>
    private static bool IsNavigationKeyArg(string? keys)
    {
        var normalized = (keys ?? "").Trim()
            .Replace(" ", "", StringComparison.Ordinal)
            .ToLowerInvariant()
            .Replace("control", "ctrl", StringComparison.Ordinal);
        return normalized is "enter" or "return" or "f5" or "ctrl+r" or
            "alt+left" or "alt+right";
    }

    /// <summary>
    /// Whether a call could navigate (and so needs post-action verification): open_url,
    /// a click, a navigation key press, or type_text with submit=true.
    /// </summary>
    private static bool MayNavigate(ToolCall call) => call.Name switch
    {
        "open_url" => true,
        "click_at" => true,
        "browser_back" or "browser_forward" => true,
        "key_press" => IsNavigationKeyArg(GetStringArg(call.Arguments ?? "", "keys")),
        "type_text" => GetBoolArg(call.Arguments ?? "", "submit"),
        _ => false
    };

    /// <summary>
    /// Whether an executed call actually could have navigated, judged by its result:
    /// open_url always, click_at only when the result reported navigation, a navigation
    /// key press, and type_text with submit=true.
    /// </summary>
    internal static bool NavigationCapableResult(ToolCall call, ToolResult result) => call.Name switch
    {
        "open_url" => true,
        "click_at" => result.NavigationVerified == true || result.Navigated == true,
        "browser_back" or "browser_forward" => true,
        "key_press" => IsNavigationKeyArg(GetStringArg(call.Arguments ?? "", "keys")),
        "type_text" => GetBoolArg(call.Arguments ?? "", "submit") && result.SubmitAttempted == true,
        _ => false
    };

    /// <summary>
    /// Whether a tool result text reports a failure/refusal. Several real failures start
    /// with "Error " without a colon ("Error starting ...", "Error activating window: ..."),
    /// so the check looks at the "Error" prefix; browser guards return "Refused:".
    /// </summary>
    internal static bool IsErrorText(string? text) =>
        !string.IsNullOrEmpty(text) &&
        (text.StartsWith("Error", StringComparison.Ordinal) ||
         text.StartsWith("Refused", StringComparison.Ordinal));

    /// <summary>
    /// Whether a call only focuses the browser address bar (Ctrl+L, via key_press or as
    /// shortcut notation in type_text). That key press neither navigates nor visibly
    /// changes the page, so it must not mark the previous action unverified.
    /// </summary>
    private static bool IsAddressBarFocusCall(ToolCall call)
    {
        var arg = call.Name switch
        {
            "key_press" => GetStringArg(call.Arguments ?? "", "keys"),
            "type_text" => GetStringArg(call.Arguments ?? "", "text"),
            _ => ""
        };
        var normalized = arg.Trim()
            .Replace(" ", "", StringComparison.Ordinal)
            .ToLowerInvariant()
            .Replace("control", "ctrl", StringComparison.Ordinal);
        return normalized == "ctrl+l";
    }

    /// <summary>
    /// Host of a URL argument for the blind-hop guard: lowercase, without a leading
    /// "www."/"m."/"ww2."/"mobile.". Empty when the argument is not an absolute URL (then
    /// the hop is not blocked - the guard only compares real hosts).
    /// </summary>
    /// <summary>
    /// Host key for the candidate-loop same-host retrieval budget: web_fetch/open_url
    /// URL host, or the current page host for a site search (typing into a page field
    /// or pressing Enter to submit). False for unrelated calls.
    /// </summary>
    private static bool TryGetCandidateRetrievalHost(ToolCall call, string currentHost, out string host)
    {
        host = "";
        switch (call.Name)
        {
            case "web_fetch":
            case "open_url":
            {
                var urlHost = NormalizeUrlHost(GetStringArg(call.Arguments ?? "", "url"));
                if (urlHost.Length == 0) return false;
                host = urlHost;
                return true;
            }
            case "type_text":
            {
                var target = GetStringArg(call.Arguments ?? "", "target").Trim().ToLowerInvariant();
                if (target is not ("page_field" or "page field" or "field")) return false;
                host = currentHost.Length > 0 ? currentHost : "current-site";
                return true;
            }
            case "key_press":
            {
                var keys = GetStringArg(call.Arguments ?? "", "keys").Replace(" ", "").ToLowerInvariant();
                if (keys is not ("enter" or "return")) return false;
                host = currentHost.Length > 0 ? currentHost : "current-site";
                return true;
            }
            default:
                return false;
        }
    }

    internal static string? CandidateSiteConflict(string? toolName, string? argumentsJson, string? lastOpenedHost, int activeIndex, int total)
    {
        if (string.IsNullOrWhiteSpace(lastOpenedHost)) return null;
        if (toolName is not ("click_at" or "type_text" or "scroll_at" or "browser_back" or "browser_forward" or "key_press"))
        {
            return null;
        }

        var active = PcTools.GetActiveTaskCandidate();
        if (active is null || string.IsNullOrWhiteSpace(active.Target)) return null;
        var targetHost = NormalizeUrlHost(active.Target);
        if (targetHost.Length == 0) return null;
        var lastHost = NormalizeUrlHost(lastOpenedHost);
        if (lastHost.Length == 0) lastHost = NormalizeHost(lastOpenedHost);
        if (targetHost.Equals(lastHost, StringComparison.OrdinalIgnoreCase)) return null;

        if (toolName == "key_press")
        {
            var keys = GetStringArg(argumentsJson ?? "", "keys").Replace(" ", "").ToLowerInvariant();
            if (keys is "ctrl+w" or "ctrl+t") return null;
        }

        return $"Error: active candidate #{activeIndex + 1}/{total} ({active.Label}) is at {active.Target}, but the task tab was last opened to {lastOpenedHost} (a previous candidate's site). " +
               $"Call open_url with {{\"url\":\"{active.Target}\"}} first to load the active candidate's site, or call candidate_result(status='skipped', note=...) to move on.";
    }

    private static string NormalizeUrlHost(string? url)
    {
        var value = (url ?? "").Trim();
        if (value.Length == 0) return "";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return "";
        return NormalizeHost(uri.Host);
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

    // Multi-part public suffixes: the registrable domain is the last three labels
    // there, not the last two (example.co.uk, not co.uk).
    private static readonly HashSet<string> MultiPartPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "com.au", "co.jp", "co.nz", "com.br", "co.in", "com.mx", "com.tr",
        "co.za", "com.sg", "com.hk", "com.tw", "co.kr", "ne.jp", "or.jp",
        "org.uk", "ac.uk", "gov.uk", "net.au", "org.au", "edu.au", "gov.au",
        "com.cn", "co.il", "com.ar", "com.co", "com.pe", "com.ve",
        "github.io", "pages.dev", "vercel.app", "netlify.app", "herokuapp.com",
        "blogspot.com", "azurewebsites.net"
    };

    /// <summary>
    /// Whether two normalized hosts are the same site for the blind-hop guard: equal, one
    /// a subdomain of the other (a site's video./music./search. hosts are still that site),
    /// or sibling subdomains of the same registrable domain (music.youtube.com and
    /// video.youtube.com).
    /// </summary>
    private static bool SameSite(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.EndsWith("." + b, StringComparison.OrdinalIgnoreCase) ||
            b.EndsWith("." + a, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return string.Equals(RegistrableDomain(a), RegistrableDomain(b), StringComparison.OrdinalIgnoreCase);
    }

    // Second-level labels that combine with a 2-letter country-code TLD into a multi-part
    // suffix (a.com.my and b.com.my are different sites, like a.co.uk and b.co.uk).
    private static readonly HashSet<string> GenericSecondLevelLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "co", "net", "org", "gov", "edu", "ac", "ne", "or", "go"
    };

    /// <summary>The registrable domain of a normalized host: the last two labels, or the last three for a known multi-part public suffix.</summary>
    private static string RegistrableDomain(string host)
    {
        var labels = host.Split('.');
        if (labels.Length <= 2) return host;
        var suffixLength =
            MultiPartPublicSuffixes.Contains(labels[^2] + "." + labels[^1]) ||
            (IsCountryCodeLabel(labels[^1]) && GenericSecondLevelLabels.Contains(labels[^2]))
                ? 3
                : 2;
        return string.Join(".", labels[^suffixLength..]);
    }

    /// <summary>True for a 2-letter alphabetic label, the shape of a country-code TLD (com/net/org are 3+).</summary>
    private static bool IsCountryCodeLabel(string label) =>
        label.Length == 2 && label.All(char.IsLetter);

    /// <summary>
    /// Images carried by a tool result: the multi-image list when present (e.g.
    /// screenshot_blocks), otherwise the legacy single ImageDataUri/width/height fields.
    /// </summary>
    internal static IReadOnlyList<ToolImage> ExtractResultImages(ToolResult result)
    {
        if (result.Images is { Count: > 0 } images) return images;
        if (!string.IsNullOrEmpty(result.ImageDataUri))
        {
            return new[] { new ToolImage(result.ImageDataUri!, result.ImageWidth, result.ImageHeight) };
        }
        return Array.Empty<ToolImage>();
    }

    internal static bool IsDuplicateGuardExempt(string? toolName) => toolName switch
    {
        "screenshot" or "screenshot_blocks" or "display_info" or "list_windows" or "app_monitor" or "get_volume" or
        "system_info" or "list_directory" or "find_files" or "read_text_file" or
        "get_file_info" or "search_text_files" or "list_processes" or
        "search_resources" or "read_resource" or "wait" or
        "set_candidates" or "candidate_result" => true,
        _ => false
    };

    /// <summary>
    /// Observation tools that are exempt from the whole-reply duplicate guard but must
    /// not be repeatable back-to-back with identical arguments: the same call twice in a
    /// row returns the same information and is a loop. wait is excluded because the
    /// prompt explicitly allows repeated waiting while a page loads.
    /// </summary>
    internal static bool IsConsecutiveObservationGuarded(string? toolName) =>
        IsDuplicateGuardExempt(toolName) && toolName is not ("wait" or "set_candidates" or "candidate_result");

    /// <summary>
    /// Signature for the duplicate/loop guards. Bookmark/history lookups ignore the
    /// requested paging limit and media flag so merely changing `limit` / media_only
    /// cannot disguise a repeated same lookup; every other tool uses its exact arguments.
    /// </summary>
    internal static string RepeatCallSignature(ToolCall call)
    {
        if (call.Name is "list_bookmarks" or "list_history")
        {
            var query = GetStringArg(call.Arguments ?? "", "query").Trim().ToLowerInvariant();
            return call.Name + "\n" + query;
        }

        return call.Name + "\n" + (call.Arguments ?? "").Trim();
    }

    private static bool IsToolUnsupportedError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var m = message;
        return m.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("function_call", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("function calling", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("functions.", StringComparison.OrdinalIgnoreCase) && m.Contains("not support", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("unsupported", StringComparison.OrdinalIgnoreCase) && (m.Contains("tool", StringComparison.OrdinalIgnoreCase) || m.Contains("function", StringComparison.OrdinalIgnoreCase)) ||
               m.Contains("tool_choice", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("tool_use", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // Prompt budgeting / context compaction
    // ---------------------------------------------------------------------

    private static readonly Regex PromptTokensRegex = new(
        @"prompt\s*\(?\s*(\d+)\s*tokens?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AllowedMaxTokensRegex = new(
        @"at most\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ContextTokensRegex = new(
        @"exceeds the context\s*\(?\s*(\d+)\)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Context the engine will actually honor for this request: the value the caller
    /// computed (Remote mode uses the configured profile), or the configured size.
    /// </summary>
    internal static int ResolveContextTokens(AppSettings settings, int? contextTokens) =>
        contextTokens is > 0 ? contextTokens.Value : settings.ContextSize;

    /// <summary>Rough token cost of one chat turn's text plus its images.</summary>
    internal static int EstimateTurnTokens(int textChars, int imageCount) =>
        (int)Math.Ceiling(textChars / CharsPerToken) + imageCount * ImageTokenCost;

    /// <summary>Token cost of one chat turn with per-image costs looked up by image data URI (fallback: fixed cost).</summary>
    internal static int EstimateTurnTokens(int textChars, IEnumerable<string> images)
    {
        long imageTokens = 0;
        foreach (var image in images)
        {
            imageTokens += ImageCostRegistry.TryGet(image, out var cost) ? cost : ImageTokenCost;
        }
        return (int)Math.Ceiling(textChars / CharsPerToken) + (int)imageTokens;
    }

    /// <summary>
    /// Token cost of a request fragment (messages, tool definitions): text is charged at
    /// the conservative chars-per-token ratio and an attached image at the fixed vision
    /// cost, never at its base64 length.
    /// </summary>
    internal static long EstimatePromptTokens(object? node)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        return EstimatePromptTokens(node, seen);
    }

    private static long EstimatePromptTokens(object? node, HashSet<object> seen)
    {
        switch (node)
        {
            case null: return 0;
            case string text:
                if (text.StartsWith("data:image/", StringComparison.Ordinal))
                {
                    return ImageCostRegistry.TryGet(text, out var imageCost) ? imageCost : ImageTokenCost;
                }
                return (long)Math.Ceiling(text.Length / CharsPerToken);
            case IDictionary dictionary:
                if (!seen.Add(dictionary)) return 0;
                long dictTotal = 0;
                foreach (DictionaryEntry entry in dictionary)
                {
                    dictTotal += EstimatePromptTokens(entry.Key, seen) + EstimatePromptTokens(entry.Value, seen);
                }
                return dictTotal;
            case IEnumerable items:
                if (!seen.Add(items)) return 0;
                long total = 0;
                foreach (var item in items) total += EstimatePromptTokens(item, seen);
                return total;
            case ValueType: return 0;
            default:
                if (!seen.Add(node)) return 0;
                long objectTotal = 0;
                foreach (var property in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (property.GetIndexParameters().Length > 0) continue;
                    objectTotal += EstimatePromptTokens(property.GetValue(node), seen);
                }
                return objectTotal;
        }
    }

    /// <summary>
    /// Largest output cap that still fits. The user's Max tokens is an upper bound
    /// (a non-positive value means "use all the room left"), minus the estimated prompt
    /// and a safety margin. Never below <see cref="MinOutputTokens"/>.
    /// </summary>
    internal static int ComputeMaxTokens(
        long estimatedPromptTokens,
        int contextTokens,
        int configuredMaxTokens,
        int? forcedMaxTokens = null)
    {
        var room = contextTokens - estimatedPromptTokens - ContextSafetyMargin;
        var ceiling = configuredMaxTokens > 0 ? configuredMaxTokens : contextTokens;
        var value = Math.Min((long)ceiling, Math.Max(MinOutputTokens, room));
        if (forcedMaxTokens is > 0) value = Math.Min(value, forcedMaxTokens.Value);
        return (int)Math.Max(MinOutputTokens, Math.Min(value, int.MaxValue));
    }

    /// <summary>True when an engine error says the request does not fit its context window.</summary>
    internal static bool IsContextOverflowError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var m = message;
        if (m.Contains("exceed", StringComparison.OrdinalIgnoreCase) &&
            m.Contains("context", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (m.Contains("context window", StringComparison.OrdinalIgnoreCase) &&
            m.Contains("max_tokens", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Some local engines report an overlong prompt as "longer than the context length".
        if (m.Contains("longer than the context", StringComparison.OrdinalIgnoreCase)) return true;

        if (m.Contains("context length", StringComparison.OrdinalIgnoreCase) &&
            (m.Contains("token", StringComparison.OrdinalIgnoreCase) ||
             m.Contains("prompt", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return m.Contains("input length", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("too many tokens", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("reduce the length", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum context", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("context size", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when an engine error says image/vision input is unavailable (no mmproj).</summary>
    internal static bool IsImageInputUnsupportedError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var m = message;
        return m.Contains("image input is not supported", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("does not support image", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("images are not supported", StringComparison.OrdinalIgnoreCase) ||
               (m.Contains("mmproj", StringComparison.OrdinalIgnoreCase) &&
                (m.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                 m.Contains("vision", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Rebuilds the outgoing messages without image_url parts (keeping their text) so a
    /// text-only model can continue after a screenshot round instead of failing with 500.
    /// </summary>
    private static List<object> StripImagesFromMessages(List<object> messages)
    {
        var result = new List<object>(messages.Count);
        foreach (var message in messages)
        {
            if (message is null) continue;

            var dict = new Dictionary<string, object?>();
            if (message is IDictionary<string, object?> existing)
            {
                foreach (var pair in existing) dict[pair.Key] = pair.Value;
            }
            else
            {
                foreach (var property in message.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (property.GetIndexParameters().Length > 0) continue;
                    dict[property.Name] = property.GetValue(message);
                }
            }

            if (dict.TryGetValue("content", out var content) &&
                content is not null and not string &&
                content is IEnumerable parts)
            {
                var texts = new List<string>();
                foreach (var part in parts)
                {
                    if (part is string text)
                    {
                        texts.Add(text);
                        continue;
                    }
                    if (part is null) continue;

                    string? kind = null;
                    string? partText = null;
                    foreach (var property in part.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (property.Name == "type") kind = property.GetValue(part) as string;
                        else if (property.Name == "text") partText = property.GetValue(part) as string;
                    }

                    if (string.Equals(kind, "image_url", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrEmpty(partText)) texts.Add(partText!);
                }

                dict["content"] = texts.Count > 0 ? string.Join("\n", texts) : "";
            }

            result.Add(dict);
        }

        return result;
    }

    private static long? ParseContextOverflowPromptTokens(string message)
    {
        var match = PromptTokensRegex.Match(message);
        return match.Success &&
               long.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static int? ParseContextOverflowAllowedTokens(string message)
    {
        var match = AllowedMaxTokensRegex.Match(message);
        return match.Success &&
               int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static int? ParseContextOverflowContextTokens(string message)
    {
        var match = ContextTokensRegex.Match(message);
        return match.Success &&
               int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static bool IsPlanTool(string? toolName) =>
        toolName is "set_plan" or "update_plan" or "set_candidates" or "candidate_result";

    /// <summary>
    /// Whether a turn ended in a way that means the model was stopped before it finished
    /// (output cap reached, or a tool-call turn that produced no usable call) rather than
    /// deliberately ending the reply with an answer.
    /// </summary>
    private static bool IsCutoffTurn(ToolCallCollector collector) =>
        collector.FinishReason is "length" or "max_tokens" or "tool_calls" or "function_call";

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars] + "…";

    private static int IndexOfReference(List<object> items, object target)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], target)) return i;
        }

        return -1;
    }

    private static void RemoveByReference(List<object> items, object target)
    {
        var index = IndexOfReference(items, target);
        if (index >= 0) items.RemoveAt(index);
    }

    /// <summary>
    /// Shrinks the conversation by one step to make room. First shortens the oldest
    /// tool-result body (keeping plan calls and the newest results verbatim), then drops
    /// the oldest whole tool round. Returns false when nothing is left to shrink. Only
    /// tool output is ever touched: the system prompt, the user's request, the plan and
    /// the latest screenshot always stay.
    /// </summary>
    private static bool TryCompactOneStep(
        List<object> messages, List<ToolExchange> exchanges, int keepRecentToolResults = KeepRecentToolResults)
    {
        var replies = exchanges
            .SelectMany(exchange => exchange.Replies)
            .Where(reply => !reply.IsPlan)
            .ToList();
        var keepRecent = Math.Min(keepRecentToolResults, replies.Count);

        for (var i = 0; i < replies.Count - keepRecent; i++)
        {
            var reply = replies[i];
            if (reply.IsCompacted) continue;

            var index = IndexOfReference(messages, reply.Message);
            if (index < 0) continue;

            var shortened = Truncate(reply.Text, CompactedToolResultChars) +
                            "\n…[earlier tool result compacted to save context]";
            reply.Message = new { role = "tool", tool_call_id = reply.CallId, content = shortened };
            reply.IsCompacted = true;
            messages[index] = reply.Message;
            return true;
        }

        // Still too big after shortening every body: drop the oldest complete tool round
        // (assistant tool_calls + its replies, removed together to keep the format valid).
        // The two newest rounds always stay, so the model keeps its immediate context.
        if (exchanges.Count <= 2) return false;

        for (var i = 0; i < exchanges.Count; i++)
        {
            var exchange = exchanges[i];
            if (exchange.IsPlanRound) continue;

            RemoveByReference(messages, exchange.AssistantMessage);
            foreach (var reply in exchange.Replies) RemoveByReference(messages, reply.Message);
            exchanges.RemoveAt(i);
            return true;
        }

        return false;
    }

    /// <summary>One tool round (assistant tool_calls + its tool replies), kept so it can be compacted.</summary>
    private sealed class ToolExchange
    {
        public required object AssistantMessage { get; init; }

        public required bool IsPlanRound { get; init; }

        public List<ToolReply> Replies { get; } = new();
    }

    /// <summary>One tool result inside a <see cref="ToolExchange"/>.</summary>
    private sealed class ToolReply
    {
        public required string CallId { get; init; }

        public required string Text { get; init; }

        public required bool IsPlan { get; init; }

        public required object Message { get; set; }

        public bool IsCompacted { get; set; }
    }

    /// <summary>Serialized tool definitions for prompt/contract tests.</summary>
    internal static string ToolContractsJsonForTests() =>
        JsonSerializer.Serialize(PcToolDefinitions
            .Concat(Harness.Tools.SystemTools.All().Select(tool => ToToolObject(tool.Definition)))
            .Concat(Harness.Tools.FileTools.All().Select(tool => ToToolObject(tool.Definition)))
            .Concat(Harness.Tools.MacroTools.All().Select(tool => ToToolObject(tool.Definition)))
            .Concat(new[] { new Harness.Tools.GenerateImageTool() }.Select(tool => ToToolObject(tool.Definition)))
            .Concat(DefinitionsFor(ResourceToolNames))
            .Concat(DefinitionsFor(WebToolNames)));

    /// <summary>Full desktop agent tool list (PC, Resources and web tools) for tests.</summary>
    internal static object[] AllToolDefinitionsForTests() =>
        PcToolDefinitions
            .Concat(Harness.Tools.SystemTools.All().Select(tool => ToToolObject(tool.Definition)))
            .Concat(Harness.Tools.FileTools.All().Select(tool => ToToolObject(tool.Definition)))
            .Concat(Harness.Tools.MacroTools.All().Select(tool => ToToolObject(tool.Definition)))
            .Concat(new[] { new Harness.Tools.GenerateImageTool() }.Select(tool => ToToolObject(tool.Definition)))
            .Concat(DefinitionsFor(ResourceToolNames))
            .Concat(DefinitionsFor(WebToolNames))
            .ToArray();

    /// <summary>
    /// Tool definitions offered to LAN network chat for the current settings and resource
    /// snapshot: the read-only PC tools are always available (the executor limits file
    /// paths to the configured folders), Resources tools are offered when documents are
    /// loaded, and the web tools are always offered. Never any write/edit/delete/download/
    /// open/run/click/type/key/window/volume tool.
    /// </summary>
    internal static object[] BuildBrowserToolDefinitions(AppSettings settings, bool hasResources)
    {
        var browserTools = new List<object>();
        browserTools.AddRange(BrowserReadToolDefinitions);
        if (hasResources) browserTools.AddRange(DefinitionsFor(ResourceToolNames));
        browserTools.AddRange(DefinitionsFor(WebToolNames));
        return browserTools.ToArray();
    }

    /// <summary>Tool names offered to network chat (contract tests).</summary>
    internal static IReadOnlyList<string> BrowserToolNamesForTests(AppSettings settings, bool hasResources) =>
        BuildBrowserToolDefinitions(settings, hasResources)
            .Select(ToolNameOf)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToArray();

    /// <summary>System tool hint (also used by prompt contract tests).</summary>
    internal static string BuildToolHint(AppSettings settings, bool hasResources)
    {
        return "You have tools available for reading/writing/copying/moving/appending/deleting files on this PC, searching file contents, checking file metadata, listing processes, running PowerShell commands, opening apps/URLs/files, web search and page fetching. " +
                       "When the user asks you to create, edit, delete, download, open or run anything, call the appropriate tool; never claim an action was performed without a tool result; verify from fresh observations before claiming success. " +
                       "The first write/edit/delete/download/open/run/click/type operation of a reply asks the user to confirm; if approved, the rest of that reply's operations run without asking again until the reply finishes or the agent inactivity timeout stops it. If declined, explain what you wanted to do and ask when blocked. " +
                       "Task macros: call list_macros for the deterministic catalog and argument hints, then run_macro with name and a JSON-object arguments string. Prefer macros first for common tasks: open a bookmark or history entry, play a playlist, search the web and open the result, news brief, reminders (create/list/delete), Windows Settings pages, clipboard copy/read, notifications, and folder/lock helpers. Bookmark-site search: for requests like \"search and play <title> episode 1\" or \"search my bookmarked sites for ...\", call the read-only macro list_bookmark_sites (or list_bookmarks with no query) to see the bookmarked sites before opening anything. For a playlist request (for example \"play my anime playlist from youtube\"), call run_macro with name \"play_playlist\" and arguments like {\"name\":\"anime playlist\",\"site\":\"youtube\"} directly; the macro searches bookmarks and history itself, so never ask the user for the URL or exact playlist name first. list_macros is read-only; mutating macros follow the normal confirmation rules and sensitive/always-ask macros confirm every time. " +
                       (settings.BypassToolConfirmations
                           ? "IMPORTANT: the user has turned OFF tool confirmations in Settings, so action tools run immediately without asking - do not ask for permission in your text, just proceed (carefully). "
                           : "") +
                       "For multi-step tasks, call set_plan with the ordered steps BEFORE the first action, execute ONE step at a time, call update_plan after verifying each step, and only claim success after verification. If a step is blocked (login wall, CAPTCHA, ambiguous choice), stop and ask. Only make changes the user explicitly asked for: no unrequested fullscreen, volume/mute, window resize/move/minimize, theme or layout changes. " +
                       "Candidate loops: for a list (bookmarks, results, options, files, sites), call set_candidates first and work only on the active candidate; use scope='push' for a site's search results/options to keep the current list as a parent, and an exhausted sub-list returns to the parent list automatically. Call candidate_result after each verified attempt ('success'|'failed'|'blocked'|'skipped'); never retry a finished candidate; when all candidates are exhausted, stop and report what was tried; do not repeat web_fetch on the same host beyond the small retry budget. " +
                       "Bookmark-site pipeline: when the user asks to search for and play or watch a title (anime, episode, movie, series) on their bookmarked sites, follow this order: call list_bookmark_sites (or list_bookmarks with no query) to get the bookmarked sites, call set_candidates with one candidate per site, open the active candidate with open_url, search inside that site with type_text target=\"page_field\" (submit), click the matching result, verify the page from a fresh screenshot, then call candidate_result(status='success', note=...) or candidate_result(status='failed', note=...) to advance to the next bookmarked site. Never substitute browser-history entries or a web search for the user's bookmarked sites; never keep acting on a stalled candidate. " +
                       "WAIT / CHECK LOOP: after ANY action (open_url, click_at, type_text, key_press, mouse_move, scroll_at, open_application, run_command) or pending state, either call wait (about once per second; it extends by another second while the browser still reports loading; repeated waits are allowed; the task's global inactivity timeout is what stops the request; a timeout is NEVER a reason to act or rush) or CHECK THE TASK RESULT and read it; if a step failed or is unverified, try a DIFFERENT approach. DO NOTHING applies to EVERY action/pending state. " +
                       "Computer use: read the live Display layout in the PC environment before any vision task - it gives every monitor's app number ('primary'/'1'/'2'...), relative position, orientation, resolution and Windows display number; layouts vary (a home PC may have two landscape monitors, this PC three with a portrait middle), so never assume. open_url/open_application report the exact monitor where the window opened and attach that monitor's screenshot; use that monitor for following screenshots/waits/typing instead of guessing primary. Then screenshot to look, then ONE action (mouse_move/click_at/type_text/key_press/scroll_at). Every mouse_move/click_at/scroll_at MUST pass the view_id returned with the exact screenshot/action image; a newer screenshot/action image makes older view_ids stale and they are rejected, and region alone is not sufficient; coordinates are normalized 0-1000 across the view identified by view_id. changed=false is only a hint and not proof of failure, and title stability is not proof of no navigation. If the task tab STILL reports loading, do not click or press yet - call wait and verify from the fresh screenshot. If the user declines, or a login/CAPTCHA/blocker appears, or you are unsure where to click, stop and ask. Window-scoped screenshots follow their window: if a window is moved, resized or maximized after the screenshot, the same view_id still aims at the same relative spot in it, and every tool result ends with 'App monitor changes since your last step' when a window changed position, size or state; use app_monitor or list_windows for the live task-manager view. " + VisionTierGuidance + " " +
                       "Browser tabs and safety: every browser task works in its own tab - never use or navigate a tab the user already had open; the first open_url creates the task tab, later calls reuse it; browser_back and browser_forward navigate within it; use open_url rather than run_command. Closing the assistant's tab: key_press 'ctrl+w' closes ONLY that exact assistant-opened tab, never the user's other tabs or windows; never close browser tabs or windows with run_command PowerShell/UIA scripts (Stop-Process, taskkill, CloseMainWindow, SendKeys, ctrl+w and similar are refused). A click/type/key/scroll outside the task tab, on browser chrome, or on the Local AI Server chat window is refused. Never use the browser address bar for searches or navigation: no key_press 'ctrl+l', no type_text with target=\"address_bar\", and no guessed search/filter URLs. Site searches use type_text target=\"page_field\" with verified readback; never use the browser's bookmarks sidebar, toolbar or manager and never click bookmarks in browser chrome. Never invent or guess search/filter URLs or page slugs: if a site has a visible search box, search there with type_text target=\"page_field\"; web_fetch is only for URLs returned by search tools or supplied by the user, not for guessing site routes. Do not use site: queries as a substitute for a site's own search bar. " +
                       (hasResources
                           ? " For questions about products, devices, manuals or any topic the reference material may cover, ALWAYS check the Resources folder first with search_resources (and read_resource for the full file) before web search or general knowledge, and base your answer on what you find there. " +
                             KnowledgeAnswerPolicy
                           : " No reference material is currently loaded; use general knowledge and web tools (when available) as appropriate. " +
                             NoResourcesAnswerPolicy);
    }

    /// <summary>System messages for tests: full PC tool hint plus optional training context.</summary>
    internal static List<object> BuildMessagesForTests(
        IReadOnlyList<ChatTurn> turns,
        AppSettings settings,
        string? trainingContext = null) =>
        BuildMessages(turns, settings, toolHint: true, trainingContext: trainingContext);

    private static List<object> BuildMessages(
        IReadOnlyList<ChatTurn> turns,
        AppSettings settings,
        bool toolHint = false,
        string? additionalHint = null,
        string? resourceContext = null,
        bool hasResources = true,
        string? environmentContext = null,
        string? trainingContext = null)
    {
        var messages = new List<object>();

        var systemPrompt = settings.SystemPrompt;
        if (toolHint)
        {
            var hint = BuildToolHint(settings, hasResources);
            systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? hint : systemPrompt + "\n\n" + hint;
        }

        if (!string.IsNullOrWhiteSpace(additionalHint))
        {
            systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? additionalHint : systemPrompt + "\n\n" + additionalHint;
        }

        systemPrompt = string.IsNullOrWhiteSpace(systemPrompt)
            ? "Reply in natural sentence case; do not shout."
            : systemPrompt + "\n\nReply in natural sentence case; do not shout.";

        if (!string.IsNullOrWhiteSpace(resourceContext))
        {
            systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? resourceContext : systemPrompt + "\n\n" + resourceContext;
        }

        if (!string.IsNullOrWhiteSpace(environmentContext))
        {
            systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? environmentContext : systemPrompt + "\n\n" + environmentContext;
        }

        if (!string.IsNullOrWhiteSpace(trainingContext))
        {
            systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? trainingContext : systemPrompt + "\n\n" + trainingContext;
        }

        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(new { role = "system", content = systemPrompt });
        }

        foreach (var turn in turns)
        {
            object content;
            if (turn.Images.Count == 0)
            {
                content = turn.Text;
            }
            else
            {
                var parts = new List<object>();
                if (!string.IsNullOrWhiteSpace(turn.Text))
                {
                    parts.Add(new { type = "text", text = turn.Text });
                }

                foreach (var image in turn.Images)
                {
                    parts.Add(new
                    {
                        type = "image_url",
                        image_url = new { url = image }
                    });
                }

                content = parts;
            }

            messages.Add(new { role = turn.Role, content });
        }

        return messages;
    }

    /// <summary>
    /// Cheap prompt-size estimate (chars) without serializing the whole conversation:
    /// serializing a multi-screenshot history just to measure it allocated a second copy
    /// of every base64 image. Walks strings/collections/dictionaries and the anonymous
    /// payload objects' properties, counting each referenced object once.
    /// </summary>
    private static long EstimateChars(object? node)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        return EstimateChars(node, seen);
    }

    private static long EstimateChars(object? node, HashSet<object> seen)
    {
        switch (node)
        {
            case null: return 0;
            case string text: return text.Length;
            case IDictionary dictionary:
                if (!seen.Add(dictionary)) return 0;
                long dictTotal = 0;
                foreach (DictionaryEntry entry in dictionary)
                {
                    dictTotal += EstimateChars(entry.Key, seen) + EstimateChars(entry.Value, seen);
                }
                return dictTotal;
            case IEnumerable items:
                if (!seen.Add(items)) return 0;
                long total = 0;
                foreach (var item in items) total += EstimateChars(item, seen);
                return total;
            case ValueType: return 0;
            default:
                if (!seen.Add(node)) return 0;
                long objectTotal = 0;
                foreach (var property in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (property.GetIndexParameters().Length > 0) continue;
                    objectTotal += EstimateChars(property.GetValue(node), seen);
                }
                return objectTotal;
        }
    }

    private static Dictionary<string, object?> BuildPayload(
        List<object> messages,
        AppSettings settings,
        ChatTarget target,
        object[]? tools,
        int maxTokens,
        string toolChoice = "auto",
        bool includeToolChoice = true)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = string.IsNullOrWhiteSpace(target.Model) ? "local" : target.Model,
            ["messages"] = messages,
            ["stream"] = true,
            // Ask OpenAI-compatible servers (including llama.cpp) to include token
            // usage on the final stream chunk so Status can show context occupancy.
            ["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true },
            ["temperature"] = settings.Temperature
        };

        // The caller sizes this from the estimated prompt: the user's Max tokens setting
        // is an upper bound, not a fixed value, because prompt + output must fit the
        // context window (engines reject such a request instead of truncating it).
        if (maxTokens > 0)
        {
            payload["max_tokens"] = maxTokens;
        }

        if (tools is { Length: > 0 })
        {
            payload["tools"] = tools;
            // Some providers reject the tool_choice field itself: the caller can then omit
            // it while still offering the tools (see the omitToolChoice retry).
            if (includeToolChoice) payload["tool_choice"] = toolChoice;
        }

        return payload;
    }

    private static string GetStringArg(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
            {
                return value.GetString() ?? "";
            }
        }
        catch
        {
            // Malformed arguments: treat as empty; the tool itself reports the problem.
        }

        return "";
    }

    private static bool GetBoolArg(string? json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? "");
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.True) return true;
                if (value.ValueKind == JsonValueKind.String &&
                    bool.TryParse(value.GetString(), out var parsed))
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Malformed arguments: treat as false.
        }

        return false;
    }

    private static double GetNumberArg(string json, string name, double fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
                {
                    return number;
                }
                if (value.ValueKind == JsonValueKind.String &&
                    double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Malformed arguments: fall back; the tool itself reports the problem.
        }

        return fallback;
    }

    private async IAsyncEnumerable<string> StreamCore(
        ChatTarget target,
        Dictionary<string, object?> payload,
        ToolCallCollector collector,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        bool rawEvents = false)
    {
        // Serialize straight to UTF-8 bytes: a string copy plus StringContent's own
        // UTF-8 copy doubled the (screenshot-heavy) request allocation.
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);

        using var request = new HttpRequestMessage(HttpMethod.Post, target.ChatUrl)
        {
            Content = new ByteArrayContent(json)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (!string.IsNullOrWhiteSpace(target.ApiKey))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", target.ApiKey);
        }
        if (target.IsRemote)
        {
            request.Headers.TryAddWithoutValidation("X-Title", "Local AI Server");
            if (string.Equals(target.ProviderName, "OpenRouter", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("HTTP-Referer", "http://localhost/");
            }
        }

        using var response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var where = target.IsRemote ? $"{target.ProviderName} API" : "Server";
            throw new InvalidOperationException(
                $"{where} returned {(int)response.StatusCode} {response.ReasonPhrase}. {ExtractError(body)}".Trim());
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (line.Length == 0) continue;
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;

            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;
            if (rawEvents)
            {
                var rawPayloads = new List<string>();
                try
                {
                    using var rawDoc = JsonDocument.Parse(data);
                    if (rawDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var rawEl in rawDoc.RootElement.EnumerateArray())
                        {
                            if (rawEl.ValueKind == JsonValueKind.Object)
                            {
                                rawPayloads.Add(rawEl.GetRawText());
                            }
                        }
                    }
                    else
                    {
                        rawPayloads.Add(data);
                    }
                }
                catch (JsonException)
                {
                    rawPayloads.Add(data);
                }
                foreach (var rawPayload in rawPayloads)
                {
                    yield return rawPayload;
                }
                continue;
            }

            var text = ParseDelta(data, collector);
            if (!string.IsNullOrEmpty(text))
            {
                yield return text;
            }
        }
    }

    private static string? ParseDelta(string json, ToolCallCollector collector)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;

            // Root may be an array-shaped chunk (some providers wrap chunks in an array).
            // Iterate and parse each object element instead of throwing.
            if (root.ValueKind == JsonValueKind.Array)
            {
                var builder = new StringBuilder();
                var any = false;
                foreach (var element in root.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Object) continue;
                    var r = ParseObjectChunk(element, collector);
                    if (r is not null)
                    {
                        if (builder.Length > 0 && r.Length > 0) builder.Append(r);
                        else builder.Append(r);
                        any = true;
                    }
                }
                if (!any && !collector.SkipLogged)
                {
                    collector.SkipLogged = true;
                    collector.Log?.Invoke("[remote] skipped chunk shape: " + TruncateForLog(json));
                }
                return builder.Length > 0 ? builder.ToString() : null;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                if (!collector.SkipLogged)
                {
                    collector.SkipLogged = true;
                    collector.Log?.Invoke("[remote] skipped chunk shape: " + TruncateForLog(json));
                }
                return null;
            }

            var result = ParseObjectChunk(root, collector);
            if (result is null && !collector.SkipLogged)
            {
                // Only log when nothing useful was extracted AND shape was unexpected.
            }
            return result;
        }
    }

    private static string? ParseObjectChunk(JsonElement root, ToolCallCollector collector, Action<string>? log = null)
    {
        if (TryGetObjectProperty(root, "error", out var error))
        {
            var message = TryGetString(error, "message") ?? error.ToString();
            throw new InvalidOperationException(message);
        }
        // error as non-object (string/array) handled below via TryGetProperty guard
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var errEl) &&
            errEl.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException(errEl.ToString());
        }

        // Token usage, when the provider reports it (often only on the final chunk).
        if (TryGetObjectProperty(root, "usage", out var usage))
        {
            if (usage.TryGetProperty("prompt_tokens", out var promptTokens) &&
                promptTokens.TryGetInt64(out var promptValue))
            {
                collector.PromptTokens = promptValue;
            }
            if (usage.TryGetProperty("completion_tokens", out var completionTokens) &&
                completionTokens.TryGetInt64(out var completionValue))
            {
                collector.CompletionTokens = completionValue;
            }
        }

        if (!TryGetObjectProperty(root, "choices", out var choicesWrapper))
        {
            // choices may be an array directly under root
        }
        // choices handling: expect array
        JsonElement choices;
        if (root.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array)
        {
            choices = ch;
        }
        else
        {
            return null;
        }

        if (choices.GetArrayLength() == 0) return null;

        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object) return null;

        // finish_reason
        if (TryGetString(choice, "finish_reason") is { } fr)
        {
            collector.FinishReason = fr;
        }
        else if (choice.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
        {
            collector.FinishReason = frEl.GetString();
        }

        if (!TryGetObjectProperty(choice, "delta", out var delta) &&
            !TryGetObjectProperty(choice, "message", out delta))
        {
            return null;
        }

        // tool_calls: array or single object
        if (delta.TryGetProperty("tool_calls", out var toolCalls))
        {
            IEnumerable<JsonElement> calls = toolCalls.ValueKind == JsonValueKind.Array
                ? toolCalls.EnumerateArray()
                : (toolCalls.ValueKind == JsonValueKind.Object ? new[] { toolCalls } : Array.Empty<JsonElement>());

            var fallbackIndex = 0;
            foreach (var call in calls)
            {
                if (call.ValueKind != JsonValueKind.Object) continue;
                var index = fallbackIndex++;
                if (call.TryGetProperty("index", out var indexElement) &&
                    indexElement.ValueKind == JsonValueKind.Number &&
                    indexElement.TryGetInt32(out var parsedIndex))
                {
                    index = parsedIndex;
                }

                string? name = null;
                string? arguments = null;
                if (TryGetObjectProperty(call, "function", out var function))
                {
                    name = TryGetString(function, "name");
                    if (function.TryGetProperty("arguments", out var argsEl))
                    {
                        arguments = argsEl.ValueKind == JsonValueKind.String
                            ? argsEl.GetString()
                            : argsEl.GetRawText();
                    }
                }

                JsonElement? extra = null;
                    if (call.TryGetProperty("extra_content", out var ec) && ec.ValueKind == JsonValueKind.Object)
                    {
                        extra = ec.Clone();
                    }
                    string? ts = null;
                    if (call.TryGetProperty("thought_signature", out var tsEl) && tsEl.ValueKind == JsonValueKind.String)
                    {
                        ts = tsEl.GetString();
                    }

                    collector.Add(index, TryGetString(call, "id"), name, arguments, extra, ts);
            }
        }

        var builder = new StringBuilder();
        if (delta.TryGetProperty("content", out var content))
        {
            AppendContent(builder, content);
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }

    public static bool TryGetObjectProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (!element.TryGetProperty(propertyName, out value)) return false;
        return value.ValueKind == JsonValueKind.Object;
    }

    private static string TruncateForLog(string s) => s.Length > 200 ? s[..200] + "..." : s;

    private static void AppendContent(StringBuilder builder, JsonElement content)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                builder.Append(content.GetString());
                break;

            case JsonValueKind.Array:
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(part.GetString());
                        continue;
                    }

                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var text) &&
                        text.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(text.GetString());
                    }
                }
                break;
        }
    }

    private static string? TryGetString(JsonElement element, string property)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            // Array-shaped body: try the first object element.
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object)
                    {
                        root = el;
                        break;
                    }
                }
                if (root.ValueKind != JsonValueKind.Object) return body.Length > 500 ? body[..500] : body;
            }

            if (root.ValueKind != JsonValueKind.Object) return body.Length > 500 ? body[..500] : body;

            if (TryGetObjectProperty(root, "error", out var error))
            {
                return TryGetString(error, "message") ?? error.ToString();
            }
            if (root.TryGetProperty("error", out var errEl))
            {
                if (errEl.ValueKind == JsonValueKind.String) return errEl.GetString() ?? "";
                return errEl.ToString();
            }
        }
        catch (JsonException)
        {
            // Fall back to the raw body below.
        }

        return body.Length > 500 ? body[..500] : body;
    }

    /// <summary>Accumulates streamed tool-call fragments (id/name arrive once, arguments in pieces).</summary>
    private sealed class ToolCallCollector
    {
        private readonly SortedDictionary<int, (string Id, string Name, StringBuilder Arguments, JsonElement? ExtraContent, string? ThoughtSignature)> _calls = new();

        /// <summary>Token usage reported by the provider on any chunk, if present.</summary>
        public long? PromptTokens { get; set; }
        public long? CompletionTokens { get; set; }

        /// <summary>Last finish_reason reported by the provider ("stop", "length", "tool_calls", …).</summary>
        public string? FinishReason { get; set; }

        /// <summary>Whether a skipped-chunk diagnostic has already been logged for this reply.</summary>
        public bool SkipLogged { get; set; }

        /// <summary>Optional diagnostic logger for this reply.</summary>
        public Action<string>? Log { get; set; }

        public void Add(int index, string? id, string? name, string? argumentsDelta,
            JsonElement? extraContent = null, string? thoughtSignature = null)
        {
            if (!_calls.TryGetValue(index, out var entry))
            {
                entry = ("", "", new StringBuilder(), null, null);
                _calls[index] = entry;
            }

            if (!string.IsNullOrEmpty(id)) entry.Id = id;
            if (!string.IsNullOrEmpty(name)) entry.Name = name;
            if (!string.IsNullOrEmpty(argumentsDelta)) entry.Arguments.Append(argumentsDelta);
            if (extraContent.HasValue) entry.ExtraContent = extraContent.Value.Clone();
            if (!string.IsNullOrEmpty(thoughtSignature)) entry.ThoughtSignature = thoughtSignature;
            _calls[index] = entry;
        }

        public List<ToolCall> Build() =>
            _calls.Values
                .Select(e => new ToolCall(e.Id, e.Name, e.Arguments.ToString(), e.ExtraContent, e.ThoughtSignature))
                .Where(c => !string.IsNullOrEmpty(c.Name))
                .ToList();
    }

    public void Dispose() => _http.Dispose();
}
