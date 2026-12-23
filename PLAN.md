# Plan: Agent macros, 3-tier vision, complete tool guide, transferable skills, compact logs

## Context

- Stack: .NET `net10.0-windows` WPF app (`UseWPF` + `UseWindowsForms`), `Nullable` enabled, `ImplicitUsings` disabled. Test project: `LocalAiServer.Tests` (xunit). `[assembly: InternalsVisibleTo("LocalAiServer.Tests")]` is set in `AssemblyInfo.cs`.
- Build/test commands (run from repo root):
  - `dotnet build LocalAiServer.slnx -c Debug`
  - `dotnet test LocalAiServer.Tests\LocalAiServer.Tests.csproj --nologo -v q`
- Current uncommitted state (do NOT revert): the worktree already contains prior session work. The most recent changes added an agent loop circuit-breaker to `Services/ChatClient.cs` (`StallWarningThreshold=3`, `StallStopThreshold=5`, `LastReplyStalled`, repeated-observation guard, `RepeatCallSignature`, `IsConsecutiveObservationGuarded`), a tight-context tool-schema budget (`ToolSchemaBudgetFraction = 0.35` in `FitToolsToContext`), distinctive-token skill matching in `Services/TrainingStore.cs` (plus `GenericRequestWords`), improved site-search refusal text in `Services/PcTools.Agent.cs`, `LastReplyStalled` handling in `Services/ChatController.cs`, `LocalAiServer.Tests/AgentLoopGuardTests.cs`, and `docs/AGENT_TOOLSET.md`. All 735 tests passed at the time this plan was written.
- Key architecture files:
  - `Services/ChatClient.cs`: OpenAI-compatible streaming, tool definitions (`PcToolDefinitions`, `ResourceToolDefinitions`, `WebToolDefinitions`), `ToolResult` record, `StreamRoundsAsync` (tool loop, guards, images, context budgeting/compaction, stall breaker), `FitToolsToContext`/`CompactToolDefinitions`, `BuildToolHint`.
  - `Services/ChatController.cs`: `ExecuteToolAsync` dispatcher, confirmation (`ConfirmToolAsync`, `_agentActionsApproved`, `alwaysAsk`, bypass), plan state, training evidence snapshot/recording, task lifecycle/continuation summary, network read-only executor.
  - `Services/PcTools.cs` + `Services/PcTools.Agent.cs` + `Services/PcTools.Vision.cs` can be added as a new partial (`PcTools` is `public static partial class PcTools`): screenshots (`ScreenshotCrop`, `CaptureScreenshotAsync`), vision sizing (`VisionOverviewMaxSide`, `ComputeOverviewSize`, `ComputeCropSize`), input, task tab, browser guards.
  - `Services/BrowserAutomation.cs`: `BrowserViewRecord`, `BrowserViewRegistry` (currently single `_current` view; `TryResolve`, `TryMapPoint`), `BrowserTargetRevalidation`, UIA backend.
  - `Services/BrowserPageInfo.cs`, `Services/WindowTools.cs`, `Services/WebTools.cs`, `Services/BookmarkReader.cs`, `Services/BrowserHistoryReader.cs`, `Services/AudioControl.cs`, `Services/LinkOpener.cs`.
  - `Services/TrainingStore.cs`, `Services/TrainingIntegration.cs`: skill/reflection records, outcome building, generalization, retrieval, GC.
  - `MainWindow.xaml.cs`: `AppendLog`, `QueueLogLine`, `LogKey`, `FlushPendingLog`, `MaxLogLength=200_000`, `MaxPendingLogChars=200_000`, `MaxLogLineChars=4_000`, export; `OnServerLog` catches context-fit errors before logging.
  - `StatusView.xaml.cs`: second log buffer (`MaxLogLength=200_000`, `AppendLogBatch`, `BuildDiagnostics`).
  - `docs/AGENT_TOOLSET.md`, `README.md`.
- Standing constraints:
  - Do not change UI layout, themes, colors, or window behavior; the log view/status panel may only change where this plan explicitly requires it.
  - Preserve all safety behavior: confirmations, per-reply first-action approval, `alwaysAsk` tools (window move/state, fullscreen, volume, mute, media), `BypassToolConfirmations` handling, network chat read-only restrictions/path limits, browser task-tab guards, no address bar/guessed search URLs, no secrets in logs (never log typed text contents).
  - `AgentToolsetTests` requires every advertised tool name to have a `case "<name>":` in `ChatController` (or the test must be extended for macro dispatch intentionally).
  - `BrowserPromptContractTests` checks many exact substrings in `BuildToolHint` and `ToolContractsJsonForTests`; keep required contracts and update only deliberately when wording is intentionally changed.
  - No reformatting/reordering unrelated code. Keep edits small.

## Orchestration (full orchestra)

Run in waves so concurrent agents never edit the same file. Shared files are the main conflict risk: `ChatClient.cs` and `ChatController.cs` are touched by several items.

| Wave | Parallel lane | Slice(s) | Files owned |
| --- | --- | --- | --- |
| 1 | Macro core | M1 | new `Services/ToolMacros.cs` (or `Services/Macros/*`), new `LocalAiServer.Tests/ToolMacrosTests.cs` |
| 1 | Vision core | V1 | new `Services/PcTools.Vision.cs` (partial), new `LocalAiServer.Tests/ScreenshotBlocksTests.cs` |
| 1 | Training model | T1 | `Services/TrainingStore.cs`, new focused test file or additions to `TrainingStoreTests.cs` |
| 1 | Log core | L1 | new `Services/LogCondenser.cs`, new `LocalAiServer.Tests/LogCondenserTests.cs` |
| 1 | Vision view registry | V2 | `Services/BrowserAutomation.cs`, `Services/PcTools.Agent.cs`, `LocalAiServer.Tests/BrowserClickViewTests.cs` / new view tests |
| 2 | Integration lane (single builder, sequential) | M2 → V3 → T2 | `Services/ChatClient.cs`, `Services/ChatController.cs` each step; update prompt/tool contracts/tests deliberately |
| 2 | Log integration (parallel) | L2 | `MainWindow.xaml.cs`, `StatusView.xaml.cs`, `LocalAiServer.Tests/StatusViewTests.cs` + log tests |
| 3 | Guide + gaps (after Wave 2) | G1, G2 | `docs/AGENT_GUIDE.md`, `docs/AGENT_TOOLSET.md`, `README.md`, new `ToolDocsContractTests.cs`; gap tools only after macros/vision/training APIs are stable |
| 3 | Final verification | F1 | no code edits: build, full tests, log fixture check, reviewer/preflight |

Rules: each slice must build and test its own touched area before handoff; the integration lane owns `ChatClient.cs`/`ChatController.cs` and re-runs the full suite after each step. If a later slice needs data from an earlier one, read it from disk rather than editing the other slice's new file concurrently.

---

## [ ] Item 1 — Common task macros (deterministic, no training required)

### [ ] Slice M1: Macro framework + macro catalog core
- Owner: backend
- Files: new `Services/ToolMacros.cs` (may split into `Services/Macros/MacroRegistry.cs`, `Services/Macros/MacroModels.cs`, `Services/Macros/BuiltInMacros.cs`), new `LocalAiServer.Tests/ToolMacrosTests.cs`.
- Requirements:
  - Define a `MacroDefinition` model with: `Name` (snake_case), optional aliases, `Summary` (one sentence), `ArgumentsSchema` (JSON-like object description), `ReadOnly`/`Mutating`, `AlwaysAsk` (for destructive/irreversible macros), and an async handler `Func<MacroContext, JsonElement args, CancellationToken, Task<ToolResult>>`.
  - `MacroContext` must provide the existing task capabilities instead of duplicating safety logic: open URL in the task browser + remember screenshot region + page-history note, list matching bookmarks/history (structured), run web search/fetch, current task tab info, log sink, time/date provider (injectable for tests), reminder scheduler abstraction (injectable for tests), clipboard backend (injectable for tests), process launch/settings opener.
  - Add structured helpers where needed (refactor small pieces of `PcTools.Agent.cs`: bookmark/history gathering currently formats strings; expose internal structured lists for macros without changing existing `list_bookmarks`/`list_history` output).
  - Register at least these built-in macros (adjust names only if documented; keep a small stable catalog):
    - `open_bookmark` `{query, open=true?}` — search bookmarks; exact/title/token match; opens the single best match in the task browser; if ambiguous returns ranked candidates and does not open.
    - `open_history` `{query, media_only=false?, open=true?}` — ranked history lookup, same unambiguous-open rule.
    - `play_playlist` `{name, site="youtube"?, url?}` — resolves a playlist URL from the given URL, bookmarks, or history (`playlist?list=...` / YouTube playlist paths), opens it in the task browser, verifies the URL; aliases `play_youtube_playlist`.
    - `search_and_open` `{query, site?}` — runs `WebTools.SearchAsync`, picks top logical result (optionally filtered to the given site/host), opens it in the task browser; returns the chosen URL and up to 5 candidates.
    - `news_brief` `{topic, count=3}` — `WebTools.SearchAsync` + `WebTools.FetchAsync` top results, returns compact excerpts with source URLs (no browser needed; model summarizes).
    - `open_settings_page` `{page}` — maps safe pages (`display`, `sound`, `bluetooth`, `network`, `notifications`, `apps`, `about`, `windows_update`, `privacy`, `time_language`) to `ms-settings:` URIs and launches via existing Shell/Process helper.
    - `reminder_create` `{title, at? (ISO local datetime), in_minutes?, note?}` — validates exactly one of `at`/`in_minutes`, writes a reminder record (`%LocalAppData%\LocalAiServer\Reminders\reminders.json` or an injectable store path) and creates a Windows scheduled one-time task (injectable scheduler; quote/validate args; reject past times; return reminder id + local time).
    - `reminder_list` `{}` — lists pending reminders sorted by time.
    - `reminder_delete` `{id}` — deletes record + scheduled task; `AlwaysAsk=true`.
    - `clipboard_copy` `{text}` and `clipboard_read` `{}` — STA-safe clipboard access (WPF `Clipboard` on dispatcher/STA); `clipboard_read` is privacy-sensitive and requires confirmation (`RequiresConfirmation=true` even though read-only).
    - `notification_show` `{title, message}` — tray/Windows notification or safe PowerShell toast/balloon; non-destructive; used by reminders; test pure argument builder.
    - Optional common additions if low-risk: `lock_workstation` (always confirm), `open_recycle_bin`, `open_downloads_folder`, `open_user_folder` — implement via existing `open_application`/folder opening semantics.
  - Confirmation policy: read-only non-sensitive macros (`open_bookmark`/`open_history`/`play_playlist` are browser-mutating → confirm; `news_brief`, `reminder_list` no confirm), mutating macros use the controller's normal first-action confirmation, `AlwaysAsk` macros ask every time, `RequiresConfirmation` sensitive reads ask every time. The prompt/detail must show resolved action text (not raw JSON).
  - Logging: one concise line per macro execution `[app] macro <name>: <summary>` (no secrets/typed content; for clipboard only length/ok, never contents).
  - Safety: macros must never bypass task-tab guards, path restrictions, address-bar/guessed-URL policies, or network-chat read-only rules. Opening browser URLs goes through the same open/locate helper as `open_url`. `play_playlist`/`search_and_open` must reject non-http(s) URLs.
  - Tests (pure, no real scheduled task/clipboard required): macro matching/ranking/ambiguity, URL selection, settings URI mapping, reminder store CRUD/validation/scheduler command quoting, news/search parsing with fake HTTP/results, confirmation-policy metadata, and no secret text in generated logs. Use injected fakes for scheduler/clipboard/clock/browser opener.
- Acceptance: `dotnet build LocalAiServer.slnx -c Debug` succeeds; new tests pass; macros can be invoked from a `MacroContext` test harness end to end without touching the UI.

### [ ] Slice M2: Wire macros into the toolset, dispatcher, and prompt
- Owner: builder (integration lane)
- Files: `Services/ChatClient.cs`, `Services/ChatController.cs`, `LocalAiServer.Tests/AgentToolsetTests.cs`, `LocalAiServer.Tests/BrowserPromptContractTests.cs`, new tests for dispatcher/confirmation/session flow.
- Requirements:
  - Add compact tool definitions `run_macro` (`name`, `arguments`) and `list_macros` (`{}`) to `PcToolDefinitions`. `list_macros` returns catalog names + summaries + argument hints (bounded). Keep descriptions short so the tight-context schema budget still behaves.
  - Add `case "run_macro":` and `case "list_macros":` to `ChatController.ExecuteToolAsync`. `list_macros` is read-only/no confirm. `run_macro` resolves the macro, validates args, applies confirmation policy (reuse `ConfirmToolAsync`; `AlwaysAsk`/`RequiresConfirmation` pass `alwaysAsk: true`), executes with a `MacroContext` wired to real helpers, logs `[app] macro ...`, records training/action evidence (`RecordTrainingActionEvidence` / verification signals) and returns `ToolResult`.
  - Add `run_macro`/`list_macros` and macro guidance to `BuildToolHint` (mention `list_macros`, use macros first for common tasks such as open bookmark/history, play playlist, search and open, news brief, reminders, settings pages). Keep all strings required by existing `BrowserPromptContractTests` intact.
  - Network chat: do not offer/execute `run_macro`/`list_macros`; add to forbidden-tool test lists. `ExecuteBrowserReadToolAsync` must refuse them.
  - Add `[app]`-style auto-refusal/guard behavior for unknown macro names with a hint to call `list_macros`.
  - Tests: tool contract JSON includes both tools with dispatcher cases; every registered macro documented/listable; confirmation invoked for mutating and `AlwaysAsk`, not for read-only; network chat excludes them; `run_macro` malformed JSON returns actionable error, no throw; macro open URL routes through task-browser open path (verify with fake opener or pure adapter test where possible).
- Acceptance: full `dotnet test` passes; manual smoke (if app run): `list_macros`, `run_macro` `open_bookmark` and `play_playlist`, reminder create/list/delete, clipboard copy/read, notification.
- Verify: reviewer + preflight.

---

## [ ] Item 2 — 3-tier vision: overview → zoom crop → block scan

Current behavior to preserve: `screenshot` captures a monitor overview downscaled by `VisionOverviewMaxSide` (default 1280) and returns a `view_id`; optional `crop_*` / chained `view_id` parent gives a zoomed crop (up to 4x, capped 1280) normalized 0-1000; all input tools must consume the current `view_id`; a newer image makes older views stale; one latest screenshot message is kept in the model conversation.

### [ ] Slice V1: Block-tile planner/capture core
- Owner: backend
- Files: new `Services/PcTools.Vision.cs` (partial `PcTools`), new `LocalAiServer.Tests/ScreenshotBlocksTests.cs`.
- Requirements:
  - Define a `ScreenBlock`/`ScreenshotScan` model: block index/id (e.g., `A1`..), `ViewId`, monitor-relative normalized rect, screen pixel bounds, output pixel size, estimated image tokens, and text label.
  - Add a pure tiling function: given monitor bounds, optional focus crop (`focus_x/y/width/height` normalized 0-1000 over the monitor, default full monitor), grid `cols x rows` (allowed e.g. 1x2, 2x1, 2x2, 2x3, 3x2; cap total blocks at 6 by default, configurable max 9), and overlap percentage (default ~8% of each block, clamped at monitor edges) produce non-duplicated overlapping tiles covering the region; clamp normalized coordinates and guarantee every pixel in focus is in at least one tile.
  - Add capture: take one native monitor bitmap (`CopyFromScreen` like `CaptureScreenshotAsync`), then for each tile crop/scale/encode sequentially with `using` disposal (only one native + one tile/resized bitmap alive at a time; do not retain all bitmaps). Scale each block to at most `detail_max_side` (default 1024, allowed 512–1600; smaller on tiny context if passed) with bilinear/bicubic as existing; JPEG quality consistent with existing capture (65). Compute image tokens via `ChatClient.EstimateImageTokens`; enforce `max_total_image_tokens` (default 2400, caller may lower) by reducing block resolution or returning fewer blocks with a manifest note — never exceed the cap.
  - Return both a text manifest and the list of images; do not allocate the full native bitmap per block. Each block has its own registered view; view ids must map a point in the block image back to the correct screen coordinates (`MapNormalizedToScreen` over block bounds).
  - Also add a mid-tier helper if needed: keep existing tier-1/overview and tier-2 crop behavior unchanged; no changes to `screenshot` default output/contract tests.
- Acceptance: pure tests pass for tiling coverage/overlap/clamps, block count/token caps, mapping block-normalized points to screen pixels, and that no block exceeds max side. Build succeeds.

### [ ] Slice V2: Multi-view registry for one scan
- Owner: backend
- Files: `Services/BrowserAutomation.cs`, `Services/PcTools.Agent.cs`, tests `BrowserClickViewTests.cs` + new tests.
- Requirements:
  - Extend `BrowserViewRegistry` so a scan call can register a group of current views (all block `view_id`s from one `screenshot_blocks` result) that are simultaneously valid until the next screenshot/action or task epoch/window/tab change. Single-view callers/behavior and all existing stale-view error contracts stay byte-for-byte compatible for `screenshot`/actions (a normal screenshot still replaces the current view; old ids become stale).
  - `TryResolve`/`TryMapPoint` accept a view in the current group when epoch/window/tab identity/region checks pass, and map using that block's bounds/crop; unknown/stale/epoch-mismatched ids keep clear error messages. After any dispatched action or new screenshot/scan, the previous group is stale (or a new scan replaces the group).
  - Add registry methods used by `PcTools.Agent` (`RegisterScreenshotViewGroup`, `TryResolveViewPoint`) without breaking existing public/internal method signatures used by tests unless updating the call sites in the same slice.
  - Prompt wording: result text for each block must say `pass this block's view_id with click_at/scroll_at/mouse_move aimed from that block; coordinates are normalized 0-1000 across that block image`. Keep `view_id`/stale/crop contract strings required by tests.
  - Tests: all block views of a group resolve; mapping points lands inside block bounds; after an action or a new screenshot the old group ids are stale with the existing style error; epoch/window/tab mismatches rejected; existing `BrowserClickViewTests` still pass.
- Acceptance: build + view tests pass.

### [ ] Slice V3: Tool `screenshot_blocks` + multi-image transport + guidance
- Owner: builder (integration lane; after M2)
- Files: `Services/ChatClient.cs`, `Services/ChatController.cs`, `Services/PcTools.Vision.cs`, `docs/AGENT_TOOLSET.md`, new/extended tests (`VisionZoomTests.cs`, `ScreenshotBlocksTests.cs`, prompt contract tests).
- Requirements:
  - Extend `ToolResult` to carry multiple images for one result without breaking existing single-image callers: e.g., `IReadOnlyList<ToolImage>? Images` (or `IReadOnlyList<string>? ImageDataUris` + width/height/token info) while keeping `ImageDataUri`/`ImageWidth`/`ImageHeight` working for existing tools. `ChatClient` should register all images in `ImageCostRegistry`, add all to the next screenshot user message in one round, and still replace the previous screenshot message so history does not accumulate scans. Ensure image-count limit/context safety: for tight windows reduce block count/resolution or include only the manifest with an error explaining the budget.
  - Add tool definition `screenshot_blocks` (or extend `screenshot` with a clearly documented `blocks` mode; prefer a separate compact tool for clarity): arguments `monitor`/`region`, optional `focus_x/focus_y/focus_width/focus_height`, `cols`, `rows`, `overlap`, `detail_max_side`, `max_total_image_tokens`. Returns the manifest text + all block images. Add `case "screenshot_blocks":` in `ChatController.ExecuteToolAsync`, log `[app] screenshot_blocks: N blocks ...` (not huge per-block lines; include block token total), remember screenshot region/current views, and update near-duplicate/observation guards so a scan counts as an observation (exempt from whole-reply duplicate guard; consecutive repeat guard applies via `IsConsecutiveObservationGuarded` if added to the set).
  - Update `BuildToolHint` and `screenshot`/`screenshot_blocks` descriptions with tier guidance: (1) overview screenshot first; (2) `screenshot` with `crop_*` (or chained `view_id`) for one small control/label; (3) `screenshot_blocks` when the overview is too small/ambiguous or when scanning several areas/items; use the block's own `view_id` for click/scroll; never request more blocks than needed; blocks may be slower but more accurate and each block is bounded in pixels/tokens.
  - Preserve `BrowserPromptContractTests` required substrings (`view_id`, `stale`, `crop_*`, etc.). Update docs and add tests.
  - Tests: fake HTTP/chat layer sends multiple `image_url` parts for one scan and only the latest scan remains after another screenshot; `ToolResult` backward compatibility; block bounds/view resolution through `screenshot_blocks` handler; token cap honored; tool contract + dispatcher case; hint contains tier guidance; network chat behavior if screenshot_blocks offered there (read-only screen tool: decide explicitly; if offered to browser chat, add to `BrowserReadToolNames` tests and ensure executor allows screenshot only—simplest: include `screenshot_blocks` in read-only set if controller supports it; otherwise document not offered).
- Acceptance: full tests pass; hand-test on multi-monitor/high-DPI: overview → crop → blocks reads a small label clearly; clicking with a block `view_id` lands on the intended control; memory does not grow across repeated scans; 16k model stays within context.
- Verify: reviewer + preflight.

---

## [ ] Item 3 — Complete consolidated guide, tool/macro catalog, guardrail/permission map, human-task coverage

### [ ] Slice G1: Authoritative documentation + contract test
- Owner: docs + reviewer (after M2/V3/T2/L2 final tool names known)
- Files: new `docs/AGENT_GUIDE.md`, update `docs/AGENT_TOOLSET.md`, `README.md` (link), new `LocalAiServer.Tests/ToolDocsContractTests.cs`.
- Requirements:
  - `docs/AGENT_GUIDE.md` is the single source of truth covering, with concrete names/arguments/examples:
    1. Safety and permission model: first-action approval semantics, `alwaysAsk` tool list, sensitive-read confirmation, `BypassToolConfirmations` warning, network chat read-only subset/path limits, browser task-tab/chrome/own-window guards, no address bar / guessed search URLs, secret redaction in logs.
    2. Complete tool catalog grouped by domain: Planning; Files/folders; PC/windows/input/media; Browser & screenshots/vision; Web/Resources; Training; Macros. Every tool in `ChatClient.AllToolDefinitionsForTests()` must appear with its name, confirmation policy, read-only/mutating status, key args, and failure/refusal cases.
    3. Macro catalog: every registered macro from `ToolMacros`, arguments, read-only/mutating/always-ask, examples, and the deterministic flow it uses (bookmark/history → open URL, reminders, etc.).
    4. 3-tier vision guide: overview vs crop vs block scan, view identity/stale rules, coordinate mapping, token/context costs, when to use which.
    5. Guardrail catalog: every loop/verification guard in `StreamRoundsAsync`/`ChatController`/`PcTools.Agent` (duplicate call, consecutive observation, near-duplicate click, blind-hop, unverified navigation, repeated site search, guessed search URL, address bar, browser chrome/task tab/own window, loading gate, stale view/crop conflict, confirmation revalidation, inactivity deadline, stall warning (`3`) / stop (`5`), plan nudges, cutoff continuations, context compaction, duplicate plan status), with trigger, behavior, and recovery.
    6. Training system: what is stored, generic template/slot model (Item 4), promotion/dedupe/TTL/GC/noise rules, retrieval/injection caps, what retries can/cannot improve, relation to macros.
    7. Human-task coverage matrix: rows for common human operations across web/news/bookmarks/history/playlists/media playback; files/search/edit/download; apps/processes/commands; windows/monitors/fullscreen; vision/input/clipboard/notifications; audio/media; system settings/network/Bluetooth/power/lock; reminders/alarms/calendar; notes; email/messaging; each with "Tool(s)/Macro(s)" and status (`covered`, `macro-covered`, `gap -> planned/deferred`). Mark any true gaps explicitly with reason and suggested next tool.
  - Update `docs/AGENT_TOOLSET.md` to stay a concise developer map (link to the guide, include new tools/macros/vision tiers and loop breaker notes) and README's agent bullet to link the guide.
  - `ToolDocsContractTests`: parse the guide tables/lists and assert every advertised tool name appears in `AGENT_GUIDE.md`; every macro name from the registry appears; every `case "..."` in `ChatController.ExecuteToolAsync` is documented (or explicitly listed as internal/non-advertised); required guard names/sections exist; guide is not stale relative to definitions. Keep test robust to formatting (Contains checks over normalized text / known headings).
- Acceptance: build/tests pass including docs contract; reviewer confirms guide is accurate against code (no invented tools/claims).

### [ ] Slice G2: Human-task gap closures (small, explicit)
- Owner: backend (coordinate with macro/vision APIs)
- Files: only files needed for agreed gaps (prefer macros registered in M1; otherwise `ChatClient`/`ChatController`/`PcTools` + tests).
- Requirements:
  - Implement the high-value gaps identified in G1 matrix that are safe and deterministic; at minimum verify macros cover: clipboard read/copy, notifications/reminders, settings pages, bookmark/history open, playlist playing, web search + open, news brief, folders/apps/files/processes/windows/media/volume already covered by existing tools.
  - Do not add highly destructive/system-wide actions (shutdown/format/registry edits) as default tools; document them as intentionally requiring `run_command` + explicit confirmation, or defer. Record every deferred gap in the guide matrix with rationale.
  - Add tests for any new tool/macro and update docs contract list.
- Acceptance: full tests pass; guide coverage matrix matches implementations.

---

## [ ] Item 4 — Transferable/generic training skills (templates + slots, not specific requests)

### [ ] Slice T1: Generic skill schema + generalization + matching
- Owner: backend
- Files: `Services/TrainingStore.cs`, `LocalAiServer.Tests/TrainingStoreTests.cs`, `LocalAiServer.Tests/TrainingIntegrationTests.cs`.
- Requirements:
  - Extend `SkillRecord` (backward-compatible JSON defaults, `JsonSerializer` ignores missing new fields): add generic template data, e.g. `TemplateKey` (or make `IntentKey` the generic key going forward), `TemplateVersion`, `Slots` (`name`, `description`, `example`), `ActionSteps` (`Tool`, `ArgumentsTemplate`, `Verify`), `ExampleRequests` already exists (allow multiple; cap ~10, dedupe), and keep `Title`/`Tags`/`Verifier`/`Gotchas`.
  - Generic intent/template derivation:
    - Skills are keyed by a transferable procedure pattern, not the full literal request. Example: requests `"play my anime playlist"` and `"play my disney playlist"` map to one template such as `youtube.play_playlist` (site/app + verb + object class), with slot `playlist_name` = `anime` / `disney` stored as examples. Procedure steps: locate playlist via bookmarks/history/search → open playlist URL → start playback → verify.
    - Generalize plan/action steps: strip/park user-specific entities (titles, names, search terms, ids, paths, URLs query values) into slots or templates; never store raw screen coordinates, raw playlist IDs that are not reusable, or secrets. If a task has no reusable pattern (e.g., a one-off task on an unknown site/file with only fixed constants), do not promote it to a skill: skip skill creation (return ignored/noise with a clear `[app] training:` log, keep only non-injected task memory if desired).
    - Prefer recording actual tool calls/macro invocations (normalized) as `ActionSteps` when a macro ran; plan labels alone are insufficient (existing `BuildSkillSteps` only labels). Keep per-step verification metadata bounded.
  - Dedupe/merge: `SameIntent`/dictionary key uses the generic template key; recording a second successful instance with a different slot value increments `SuccessCount`, appends unique example/slot values, and keeps a single skill file. Do not let `anime`/`disney` create two skills.
  - Retrieval: template-aware matching (verb + object class + optional site/context) with slot extraction from the current request; generic request words that are part of a template (e.g., `play`, `playlist`) are allowed to match template patterns, while the earlier specificity rule still prevents unrelated skills from matching. Injected text includes the procedure with placeholders and the extracted current slot values; respect `MaxInjectedChars` (keep prompt small). If multiple templates match, prefer site/host match then `SuccessCount`/recency; return at most one primary skill.
  - Legacy handling: old skill files with specific IntentKeys (`...play-my-anime-playlist`) load without error; either ignore for generic injection unless migratable or normalize only when safe. Tests must cover old JSON.
  - Reflection generalization: strip/replace specific entities in lessons similarly; keep existing noise/TTL rules.
  - Tests: anime + disney records produce one generic skill with `SuccessCount=2` and both examples; retrieval for `"play my workout playlist"` matches template and injects `playlist_name=workout`; unrelated request does not match; one-off non-reusable task is not stored as a skill; legacy JSON loads; JSON roundtrip; caps/GC unchanged; search/injection budget respected.
- Acceptance: `TrainingStoreTests`/`TrainingIntegrationTests` (updated intentionally where schema changes) pass; build succeeds.

### [ ] Slice T2: Capture real action trace for generalization integration
- Owner: builder (integration lane; after M2/V3)
- Files: `Services/ChatController.cs`, `Services/TrainingIntegration.cs`, `Services/ChatClient.cs` (only if a tool-call callback/hook is needed), tests.
- Requirements:
  - Record a bounded per-task action trace during `ExecuteToolAsync` (and macro execution): tool/macro name, normalized semantic args (slots instead of concrete entities where detectable; no secrets/typed text contents), result class (verified success/refused/error), and verification flags. Reset at task start/end alongside `_taskVerificationSignals`.
  - Pass the trace into `TrainingTaskEvidence` and `BuildOutcome` so verified successes build generic `ActionSteps`/template from what actually succeeded (macro name preferred when present). Keep outcome classification/noise rules; a stalled/timeout loop remains non-learning noise unless it produces an actionable generic lesson (do not promote failed tasks as skills).
  - Update `TrainingIntegration` logging: `[app] training: promoted skill <template>` / `skipped non-reusable` / `merged skill instance` concise and useful.
  - Ensure macros used in completed tasks count as verified action evidence (`TrainingIntegration.AddActionEvidence`/signals) so successful macro runs positively influence skill training as intended.
  - Tests: simulated success trace with two slot values yields one generic template skill; a trace with failed/refused steps only does not promote; secret/typed text not retained in stored/action template; macro-based trace records macro step.
- Acceptance: full tests pass; hand-check Training folder after two playlist requests shows one generic template skill and the injection text is short/transferable.
- Verify: reviewer + preflight.

---

## [ ] Item 5 — Log minimization / compaction (keep readability + integrity)

### [ ] Slice L1: Pure log condenser + fixtures/tests
- Owner: backend
- Files: new `Services/LogCondenser.cs`, new `LocalAiServer.Tests/LogCondenserTests.cs`, optional fixture text in test file.
- Requirements:
  - Stateful, thread-safe-enough-for-UI-dispatch `LogCondenser` with: `string? Process(string line)` (returns condensed line or null when suppressed), `IReadOnlyList<string> Flush()` (flush pending repeat/progress summaries), and `Reset()`. Pure, no WPF dependencies; deterministic; configurable limits.
  - Rules (ordered), preserving crucial info:
    1. Normalize: strip ANSI escapes, trim CR/whitespace, collapse odd spacing; cap each emitted line to ~512 chars with a clear `…[truncated N]` marker (preserve beginning/ending of error lines sensibly; never drop the error keyword/status).
    2. Drop/condense noisy progress families (match real log lines): `[health] Checking download links… n/44` / `[updates]` progress sequences → suppress intermediate lines and emit a single coalesced summary at milestone/completion (keep the existing final summary/error lines; if aborted, flush a line `… N intermediate progress lines`); `[app] Loading model… n%` → suppress intermediate percentages, keep start and final result/server-ready; `[server] live | s1 tg=…` periodic progress lines → drop intermediate live ticks (or keep at most one per ~5s/slot only if needed), always keep `[server] s1 done …` completion lines; `[server]` legend/ready/loaded/warning/error lines always kept; Compress repeated identical/near-identical warnings (e.g., `model has unused tensor …`) into a counted summary `… repeated Nx` (extend existing MainWindow `LogKey` behavior to pattern keys stripping numeric counters/percentages/timestamps).
    3. Compact `[app] <tool> result:` diagnostic lines for successful actions: omit fields that are `-`/unchanged, only include target hwnd/tab/epoch when they changed or for the first action of a task; for errors/refusals include the full existing diagnostic fields + refusal text (never suppress error/refusal lines).
    4. Coalesce consecutive progress/status lines using normalized pattern keys (digits/percentages/durations normalized) with a bounded pending window; emit `    ... (N similar lines suppressed)` summary on next non-matching line or flush.
    5. Keep all critical event categories verbatim/compact-unchanged: errors/exceptions, refusals/guards, task outcomes/failures/continuation summaries, training promotions/changes, plan set/update, server start/stop/ready/port/context/model, training folder/clear, update/health final summaries, confirmations/denials (maybe compress detail but keep action + decision), exports.
    6. Never log secret contents (typed text remains length only; clipboard shows length/ok only).
  - Verify with a fixture built from the user's attached log patterns (~750 lines); assert output is readable and at least ~45–60% shorter in chars/lines while every critical line category (`Error`/`Refused`/`task failed`/`Server is ready`/`s1 done` totals/`training:`/`macro` etc.) is still identifiable; progress families are collapsed; error lines intact.
- Acceptance: pure tests pass; `dotnet build` succeeds.

### [ ] Slice L2: Apply condenser in the app + memory caps
- Owner: frontend/integration lane (parallel with Wave 2; avoid ChatClient/ChatController edits)
- Files: `MainWindow.xaml.cs`, `StatusView.xaml.cs`, `LocalAiServer.Tests/StatusViewTests.cs` + new tests if needed.
- Requirements:
  - Route all log lines in `MainWindow.AppendLog` through a single `LogCondenser` instance before `QueueLogLine`; keep `OnServerLog`'s raw-line context-fit detection intact (it runs before `AppendLog`). Use `Flush()` when exporting and before final queue flush; ensure existing duplicate suppression `LogKey`/`FlushLogSummary` doesn't conflict (replace/merge cleanly, keep the `"    ... (N similar lines suppressed)"` convention). `WriteLog` callers and engine `LogReceived` continue to work unchanged.
  - Reduce memory retention: lower `MaxLogLineChars` from 4_000 to ~512–1024 (condenser already caps), tune `MaxLogLength`/`MaxPendingLogChars` to ~128k/64k (keep enough history for debugging; update diagnostics/export tests if they assume 200k), and trim `StatusView.LogBox` consistently (`MaxLogLength` there should match/align with main log; still keep pop-out/expanded behavior and read-only display). Avoid adding any new duplicate full-log buffer.
  - Export: write the condensed canonical log (`_logText` / status diagnostics) — no raw uncondensed buffer; ensure exported file still contains diagnostics header + condensed log.
  - Tests/checks: `StatusViewTests` still pass after any cap updates; add tests for `AppendLog`/export behavior if accessible via existing test hooks (or rely on `LogCondenserTests` + hand-test); check no binding/UI behavior changes.
- Acceptance: build/tests pass; hand-test Status page + expanded log + export: log stays readable, progress spam gone, errors/refusals/outcomes/server/training critical lines present, memory/text length bounded; compare before/after on a real run.

---

## Final verification (F1)

- Run `dotnet build LocalAiServer.slnx -c Debug` and full `dotnet test LocalAiServer.Tests\LocalAiServer.Tests.csproj --nologo -v q`; all tests pass (update contract tests intentionally where wording/fields changed; never delete coverage).
- Confirm no uncommitted temp files (`TempMeasureTests.cs`, fixture dumps) remain.
- Reviewer pass on each slice: safety/confirmation invariants preserved, network chat still read-only, no secret logging, prompt contract strings kept, no UI regressions.
- Hand-test checklist (when app is runnable):
  1. `list_macros` + `run_macro open_bookmark` / `play_playlist` for two playlists (anime and disney) → single generic skill recorded, short injection, no loop.
  2. `screenshot` overview → crop → `screenshot_blocks` on a small UI target; click via block `view_id` lands correctly; memory stays bounded.
  3. Reminder create/list/delete + notification; clipboard copy/read + confirmation; settings page open.
  4. Long task log: Status page + export readable/condensed; error/refusal/training/server info intact.
  5. Trigger a refused-action loop and confirm stall warning at 3, stop at 5, compact continuation summary kept.
