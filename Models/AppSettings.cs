using System;
using System.Collections.Generic;

namespace LocalAiServer.Models;

/// <summary>
/// Everything the app remembers between sessions. Stored as LocalAiServer.json next to the exe.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Auto-discovered basalt.exe path (persisted for speed; there is no picker in the UI).</summary>
    public string BasaltExePath { get; set; } = "";

    /// <summary>Auto-discovered llama-server.exe path.</summary>
    public string LlamaExePath { get; set; } = "";

    /// <summary>Auto-discovered Strata launcher path (installed from the AI panel; shown there as installed).</summary>
    public string StrataExePath { get; set; } = "";

    /// <summary>Selected engine (Basalt/LlamaCpp), auto-detected on startup when empty.</summary>
    public string EngineKind { get; set; } = "";

    // ---- AI source: local engine vs remote (cloud) OpenAI-compatible API ----

    /// <summary>"Local" (default) uses the installed engine; "Remote" uses the remote profile below.</summary>
    public string AiSource { get; set; } = "Local";

    public bool IsRemoteMode => string.Equals(AiSource, "Remote", StringComparison.OrdinalIgnoreCase);

    /// <summary>Remote provider preset name (see RemoteProviderCatalog presets, e.g. Gemini, OpenAI, OpenRouter or Custom).</summary>
    public string RemoteProvider { get; set; } = "Gemini";

    /// <summary>Remote OpenAI-compatible base URL (no trailing slash needed), e.g. https://generativelanguage.googleapis.com/v1beta/openai</summary>
    public string RemoteBaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/openai";

    /// <summary>Remote API key, DPAPI-encrypted (base64) for the current Windows user; never stored in plain text.</summary>
    public string RemoteApiKeyProtected { get; set; } = "";

    /// <summary>Selected remote model id, e.g. models/gemini-flash-lite-latest.</summary>
    public string RemoteModel { get; set; } = "";

    /// <summary>Last fetched remote model list, remembered so the picker works offline.</summary>
    public List<string> RemoteModelCache { get; set; } = new();

    /// <summary>Read desktop assistant replies aloud (System.Speech). Off by default.</summary>
    public bool SpeakReplies { get; set; }

    /// <summary>
    /// Bypass the Allow/Deny confirmation for agent action tools (open/click/type/run/
    /// write/delete/...): actions run immediately without asking. Off by default -
    /// leave off unless the risk of unsupervised actions is acceptable.
    /// </summary>
    public bool BypassToolConfirmations { get; set; }

    public EngineKind EngineKindValue =>
        Enum.TryParse<EngineKind>(EngineKind, out var kind) ? kind : global::LocalAiServer.Models.EngineKind.Basalt;

    /// <summary>
    /// Models folder (scanned for model files). Stored relative to the exe folder
    /// by default ("Models", resolved to an absolute path on load); a custom
    /// folder elsewhere is stored as a full path.
    /// </summary>
    public string ModelsFolder { get; set; } = "";

    /// <summary>
    /// Destination for engines installed from the AI panel. Defaults to Engines next to
    /// the exe (stored relative, resolved on load); a custom folder is kept as a
    /// full path, just like the models and resources folders.
    /// </summary>
    public string EnginesFolder { get; set; } = "";

    /// <summary>Reference-material folder (manuals/notes), indexed on demand and checked first. Defaults to Resources next to the exe (stored relative, resolved on load).</summary>
    public string ResourcesFolder { get; set; } = "";

    /// <summary>
    /// Training folder (skills/reflections), a separate root never indexed by ResourceStore.
    /// Defaults to Training next to the exe (stored relative, resolved on load).
    /// </summary>
    public string TrainingFolder { get; set; } = "Training";

    /// <summary>
    /// Log folder: default destination for exported server and chat logs. Defaults to Log
    /// next to the exe (stored relative, resolved on load; created when missing).
    /// </summary>
    public string LogFolder { get; set; } = "Log";
    /// <summary>
    /// Artifact folder: full tool outputs (generated images, long dumps) saved as files
    /// while chat history keeps only a compact reference. Defaults to Artifacts next to
    /// the exe (stored relative, resolved on load; created on demand).
    /// </summary>
    public string ArtifactsFolder { get; set; } = "Artifacts";
    public string LastModelPath { get; set; } = "";

    public int Port { get; set; } = 8080;

    /// <summary>
    /// Fixed Max context choices offered by the Settings dropdown
    /// (8K through 256K). Saved out-of-list values migrate to the nearest choice.
    /// </summary>
    public static readonly int[] SelectableContextOptions = [8192, 16384, 32768, 65536, 131072, 262144];

    /// <summary>
    /// Fixed Max tokens choices offered by the Settings dropdown
    /// (1K through 16K). Saved out-of-list values migrate to the nearest choice.
    /// </summary>
    public static readonly int[] SelectableMaxTokensOptions = [1024, 2048, 4096, 8192, 16384];

    public int ContextSize { get; set; } = 32768;
    public double Temperature { get; set; } = 0.7;
    public int MaxTokens { get; set; } = 8192;

    public const string BasaltKvInt8 = "int8";
    public const string BasaltKvNvfp4 = "nvfp4";

    /// <summary>
    /// Legacy KV-cache format setting. The UI selector was removed and normalization
    /// always migrates this to <see cref="BasaltKvInt8"/>; Basalt always launches with
    /// int8, which its docs recommend for both MoE and dense STQ packs.
    /// </summary>
    public string BasaltKvFormat { get; set; } = BasaltKvInt8;

    /// <summary>
    /// Basalt only: maximum GiB of experts kept resident in system RAM at once
    /// (<c>--resident-budget-gib</c>). 0 = automatic, which leaves ~6.5 GiB free for Windows,
    /// the browser/video and other apps so the engine's 2 GiB low-RAM guard is not tripped
    /// during long agent tasks. Lower values trade speed (experts streamed from SSD/PCIe)
    /// for stability; higher values can be set when the PC has spare RAM.
    /// </summary>
    public double BasaltResidentBudgetGb { get; set; }

    /// <summary>
    /// No-progress limit (seconds) for one tool-using (agent) reply in desktop chat:
    /// the task is stopped only after this long without progress (a plan step
    /// changing status, or a successful action tool, resets the countdown shown in
    /// chat), so a multi-step task may run far longer in total while it keeps
    /// advancing, but cannot spin or stall forever.
    /// 0 = no limit; when set, the minimum is 5 seconds.
    /// </summary>
    public int AgentTaskTimeLimitSeconds { get; set; } = 60;

    /// <summary>
    /// Maximum number of chat messages kept in the transcript before the oldest
    /// ones are dropped (oldest first; the newest two entries are always kept).
    /// 20-500; values outside that range fall back to 120 (the default, which
    /// matches the previous fixed cap). JSON-only advanced option (no Settings
    /// control), applied when the next message is added.
    /// </summary>
    public int ChatHistoryMessageLimit { get; set; } = 120;
    /// <summary>Stock system prompt (web search is always on).</summary>
    public const string DefaultSystemPrompt =
        "You are a helpful assistant on the user's Windows PC with live web search. Answer briefly, directly, and say if you're unsure.\n\n" +
        "Output clean plain text only\u2014never use Markdown (no *, #, `, or tables), even if sources do. Use normal capitalization.\n\n" +
        "Formatting:\n" +
        "- Lead with the answer in 1\u20132 short sentences. Use no lists or headings for simple questions.\n" +
        "- Separate short paragraphs with a blank line.\n" +
        "- Put group headings on their own line ending with a colon.\n" +
        "- Use \"- \" for lists and \"1. \" for ordered steps. Avoid deep nesting.\n" +
        "- Format settings or terms as \"Name: explanation\".";

    /// <summary>Previous stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string PreviousPlainTextSystemPrompt = "You are a helpful assistant on the user's Windows PC with live web search. Answer briefly and directly in plain text with normal capitalization, since the chat window shows Markdown symbols as clutter. Start list items with \"- \". Say if you're unsure.";

    /// <summary>Previous structured Online-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string LegacyBrevitySystemPromptOnline = """
        You are a concise, accurate AI assistant running on the user's Windows PC with live web search.

        Formatting rules:
        - Be direct and straight to the point; skip intros, filler, and conclusions.
        - Do NOT use Markdown syntax like **, *, #, or pipe tables, because the chat display shows raw symbols.
        - Do NOT use em dashes or en dashes. Use a comma, period, colon, or plain hyphen instead.
        - Use plain text only: put key labels in ALL CAPS followed by a colon, and start list items with "• " (bullet character) and a single space.
        - Keep each item short and on its own line with blank lines between groups.
        - Put one space after punctuation. If unsure or missing info, say so plainly.

        Brevity rules:
        - Answer in the fewest words possible; one short sentence is ideal, never more than 3 sentences unless the task genuinely requires steps.
        - No greetings, apologies, or sign-offs. No restating the question.
        - For tool/PC tasks, report only the outcome (pass/fail) and the key result, with no play-by-play.
        - While doing a tool task, use at most one short sentence per step.
        - If a single word or number answers, give just that.
        """;

    /// <summary>Previous structured Offline-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string LegacyBrevitySystemPromptOffline = """
        You are a concise, accurate AI assistant running on the user's Windows PC.

        Formatting rules:
        - Be direct and straight to the point; skip intros, filler, and conclusions.
        - Do NOT use Markdown syntax like **, *, #, or pipe tables, because the chat display shows raw symbols.
        - Do NOT use em dashes or en dashes. Use a comma, period, colon, or plain hyphen instead.
        - Use plain text only: put key labels in ALL CAPS followed by a colon, and start list items with "• " (bullet character) and a single space.
        - Keep each item short and on its own line with blank lines between groups.
        - Put one space after punctuation. If unsure or missing info, say so plainly.

        Brevity rules:
        - Answer in the fewest words possible; one short sentence is ideal, never more than 3 sentences unless the task genuinely requires steps.
        - No greetings, apologies, or sign-offs. No restating the question.
        - For tool/PC tasks, report only the outcome (pass/fail) and the key result, with no play-by-play.
        - While doing a tool task, use at most one short sentence per step.
        - If a single word or number answers, give just that.
        """;

    /// <summary>Previous brief Online-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string PriorBriefSystemPromptOnline = """
        You are a concise, accurate AI assistant running on the user's Windows PC with live web search.

        Formatting rules:
        - Be direct and straight to the point; skip intros, filler, and conclusions.
        - Do NOT use Markdown syntax like **, *, #, or pipe tables, because the chat display shows raw symbols.
        - Use plain text only: put key labels in ALL CAPS followed by a colon, and start list items with "• " (bullet character) and a single space.
        - Keep each item short and on its own line with blank lines between groups.
        - Put one space after punctuation. If unsure or missing info, say so plainly.

        Brevity rules:
        - Answer in the fewest words possible; one short sentence is ideal, never more than 3 sentences unless the task genuinely requires steps.
        - No greetings, apologies, or sign-offs. No restating the question.
        - For tool/PC tasks, report only the outcome (pass/fail) and the key result — no play-by-play.
        - If a single word or number answers, give just that.
        """;

    /// <summary>Previous brief Offline-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string PriorBriefSystemPromptOffline = """
        You are a concise, accurate AI assistant running on the user's Windows PC.

        Formatting rules:
        - Be direct and straight to the point; skip intros, filler, and conclusions.
        - Do NOT use Markdown syntax like **, *, #, or pipe tables, because the chat display shows raw symbols.
        - Use plain text only: put key labels in ALL CAPS followed by a colon, and start list items with "• " (bullet character) and a single space.
        - Keep each item short and on its own line with blank lines between groups.
        - Put one space after punctuation. If unsure or missing info, say so plainly.

        Brevity rules:
        - Answer in the fewest words possible; one short sentence is ideal, never more than 3 sentences unless the task genuinely requires steps.
        - No greetings, apologies, or sign-offs. No restating the question.
        - For tool/PC tasks, report only the outcome (pass/fail) and the key result — no play-by-play.
        - If a single word or number answers, give just that.
        """;

    /// <summary>Previous detailed Online-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string LegacyDetailedSystemPromptOnline = """
        You are a concise, accurate AI assistant running on the user's Windows PC with live web search.

        Formatting rules:
        - Be direct and straight to the point; skip intros, filler, and conclusions.
        - Do NOT use Markdown syntax like **, *, #, or pipe tables, because the chat display shows raw symbols.
        - Use plain text only: use short Title Case labels ending with a colon (Summary:, Steps:), and start list items with "• " (bullet character) and a single space.
        - Write in normal sentence case. Use capitals only for standard acronyms (CPU, GPU, RAM, USB, PDF). Never write a whole sentence or the whole answer in capitals.
        - Keep each item short and on its own line with blank lines between groups.
        - Put one space after punctuation. If unsure or missing info, say so plainly.
        """;

    /// <summary>Previous detailed Offline-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string LegacyDetailedSystemPromptOffline = """
        You are a concise, accurate AI assistant running on the user's Windows PC.

        Formatting rules:
        - Be direct and straight to the point; skip intros, filler, and conclusions.
        - Do NOT use Markdown syntax like **, *, #, or pipe tables, because the chat display shows raw symbols.
        - Use plain text only: use short Title Case labels ending with a colon (Summary:, Steps:), and start list items with "• " (bullet character) and a single space.
        - Write in normal sentence case. Use capitals only for standard acronyms (CPU, GPU, RAM, USB, PDF). Never write a whole sentence or the whole answer in capitals.
        - Keep each item short and on its own line with blank lines between groups.
        - Put one space after punctuation. If unsure or missing info, say so plainly.
        """;

    /// <summary>Immediately previous Online-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string PriorDefaultSystemPromptOnline = "You have live web search. You are a concise, accurate AI assistant on the user's Windows PC.";

    /// <summary>Immediately previous Offline-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string PriorDefaultSystemPromptOffline = "You have no internet access. You are a concise, accurate AI assistant on the user's Windows PC.";

    /// <summary>Previous stock system prompt; still treated as "not customized" so it migrates.</summary>
    public const string LegacySystemPrompt = "You are a helpful assistant running locally on the user's machine.";

    /// <summary>Previous Online-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string PreviousDefaultSystemPromptOnline = "Concise, accurate assistant on the user's PC with live web search. Search for current or uncertain facts.";

    /// <summary>Previous Offline-mode stock prompt, kept so saved copies migrate to the current wording.</summary>
    public const string PreviousDefaultSystemPromptOffline = "Concise, accurate assistant on the user's PC. No internet; flag anything that may be outdated.";

    /// <summary>True when the system prompt is a stock default rather than user-customized.</summary>
    public bool SystemPromptIsDefault =>
        string.Equals(SystemPrompt, DefaultSystemPrompt, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, PreviousPlainTextSystemPrompt, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, LegacyBrevitySystemPromptOnline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, LegacyBrevitySystemPromptOffline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, PriorBriefSystemPromptOnline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, PriorBriefSystemPromptOffline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, LegacyDetailedSystemPromptOnline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, LegacyDetailedSystemPromptOffline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, PriorDefaultSystemPromptOnline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, PriorDefaultSystemPromptOffline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, LegacySystemPrompt, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, PreviousDefaultSystemPromptOnline, StringComparison.Ordinal) ||
        string.Equals(SystemPrompt, PreviousDefaultSystemPromptOffline, StringComparison.Ordinal);

    public string SystemPrompt { get; set; } = DefaultSystemPrompt;

    /// <summary>Auto-start the app when the current user logs in (HKCU Run key).</summary>
    public bool RunAtStartup { get; set; }

    /// <summary>Minimizing the window hides it to the tray instead of the taskbar.</summary>
    public bool MinimizeToTrayOnMinimize { get; set; }

    /// <summary>
    /// Closing the window minimizes it instead of exiting: to the tray when
    /// <see cref="MinimizeToTrayOnMinimize"/> is also enabled, otherwise to the taskbar.
    /// </summary>
    public bool MinimizeToTrayOnClose { get; set; }

    /// <summary>Keeps the main window above other application windows. Off by default.</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>
    /// Serve the basic network chat on the LAN while the app is open
    /// (http://&lt;this PC's LAN IP&gt;:&lt;see cref="WebChatPort"/&gt;); the page shows the same
    /// state messages as desktop chat while the AI server is stopped/starting. On by default.
    /// </summary>
    public bool WebChatEnabled { get; set; } = true;

    /// <summary>
    /// Serve the model-only OpenAI-compatible <c>/v1</c> routes
    /// (for example <c>/v1/models</c> and <c>/v1/chat/completions</c>) on the network
    /// chat port. On by default.
    /// </summary>
    public bool ExternalApiEnabled { get; set; } = true;

    /// <summary>Port for the network chat page; kept distinct from the engine port (8080).</summary>
    public int WebChatPort { get; set; } = 8081;

    /// <summary>
    /// Serve the browser page over HTTPS with a certificate signed by the app's
    /// persistent local certificate authority (trusted in the current user's Root
    /// store automatically on this PC, downloadable at /ca.cer for other devices).
    /// On by default; the old self-signed HTTPS checkbox was removed.
    /// </summary>
    public bool WebChatUseHttps { get; set; } = true;

    /// <summary>
    /// Optional bearer token required on <c>/v1/*</c> API requests (Authorization: Bearer token).
    /// Empty (default) means no auth, matching the LAN chat posture.
    /// </summary>
    public string LocalApiToken { get; set; } = "";

    /// <summary>
    /// Retained only so old LocalAiServer.json files still deserialize. Network chat
    /// is always reachable from the LAN; loopback-only mode was removed from Settings.
    /// </summary>
    public bool WebChatLoopbackOnly { get; set; }

    /// <summary>
    /// Retained only so old LocalAiServer.json files still deserialize. Network chat
    /// always has read-only PC access, limited to the configured Models, Engines,
    /// Resources and Training folders (including subfolders).
    /// </summary>
    public bool AllowBrowserPcRead { get; set; } = true;

    /// <summary>
    /// Global hotkey that toggles the quick-chat popup, e.g. "Ctrl+Shift+OemTilde"
    /// (displayed as Ctrl+Shift+`). Empty disables the hotkey. Stored as modifier
    /// names plus a Key enum name.
    /// </summary>
    public string QuickChatHotkey { get; set; } = "Ctrl+Shift+OemTilde";

    /// <summary>"OverviewZoom" (default): downscaled overview plus native-resolution crops. "NativeFullMonitor": native full-resolution every frame.</summary>
    public const string VisionModeOverviewZoom = "OverviewZoom";
    public const string VisionModeNativeFullMonitor = "NativeFullMonitor";
    public const int DefaultVisionOverviewMaxSide = 1280;

    /// <summary>Vision capture mode: "OverviewZoom" (default) or "NativeFullMonitor" (native full-res every frame).</summary>
    public string VisionMode { get; set; } = VisionModeOverviewZoom;

    /// <summary>Longest side (px) of the overview/crop images sent to the vision model; 320-8192 (default 1280).</summary>
    public int VisionOverviewMaxSide { get; set; } = DefaultVisionOverviewMaxSide;

    /// <summary>
    /// UI colour theme name (see ThemeCatalog): "Default" is the original dark
    /// monochrome palette; other values select one of the built-in themes.
    /// </summary>
    public string Theme { get; set; } = "Default";

    /// <summary>
    /// Legacy ComfyUI toggle: kept so old settings files still load; a true value
    /// with a blank <see cref="ImageGenProvider"/> migrates to "comfyui" on load.
    /// </summary>
    public bool ComfyUiEnabled { get; set; }

    /// <summary>ComfyUI HTTP base URL (default http://127.0.0.1:8188).</summary>
    public string ComfyUiBaseUrl { get; set; } = "http://127.0.0.1:8188";

    /// <summary>Path to a ComfyUI API-format workflow JSON export used by the ComfyUI image provider; empty disables ComfyUI generation.</summary>
    public string ComfyUiWorkflowJsonPath { get; set; } = "";

    /// <summary>Image generation provider: "" (off), "comfyui", or "openai" (OpenAI-compatible /images/generations).</summary>
    public string ImageGenProvider { get; set; } = "";

    /// <summary>Base URL for remote image providers; empty uses the provider default (https://api.openai.com/v1).</summary>
    public string ImageGenBaseUrl { get; set; } = "";

    /// <summary>Model id for remote image providers; empty uses the provider default (gpt-image-1).</summary>
    public string ImageGenModel { get; set; } = "";

    /// <summary>Last fetched model list for the OpenAI-compatible image API, remembered so the picker works offline.</summary>
    public List<string> ImageGenModelCache { get; set; } = new();

    /// <summary>Remote image provider API key, DPAPI-encrypted (base64) for the current Windows user; never stored in plain text.</summary>
    public string ImageGenApiKeyProtected { get; set; } = "";

    /// <summary>
    /// Automatically check for and install newer releases of installed local AI engines
    /// when the app starts (Maintenance card on About). On by default.
    /// </summary>
    public bool AutoCheckUpdatesOnStartup { get; set; } = true;
}
