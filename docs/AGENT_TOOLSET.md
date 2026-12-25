# Agent toolset (developer map)

The desktop AI agent is offered OpenAI-compatible `tools` definitions from the
harness `ToolRegistry` (`ChatClient.Registry`) and dispatches them through the
same registry (`ITool`/`PolicyGate`) into `ChatController.ExecuteToolAsync`.
Definitions are still seeded from the `ChatClient` tool-definition arrays for
non-migrated tools (bridged as `GenericTool` entries), while the migrated
file/web/resources/system/macro/image-generation tools live in
`Services/Harness/Tools/`. Every advertised tool has a matching dispatcher
case (verified by `AgentToolsetTests`). **Authoritative catalog, permission
model, macros, vision tiers, guardrails, training and coverage matrix:
[AGENT_GUIDE.md](AGENT_GUIDE.md).** This file is the short developer map.

## Where things live

| Area | Source |
| --- | --- |
| Harness core | `Services/Harness/` (`ITool`, `ToolRegistry`, `PolicyGate`, `ArtifactStore`, `IChatModelClient`; tools in `Services/Harness/Tools/`: `FileTools`, `WebResourceTools`, `SystemTools`, `MacroTools`, `GenerateImageTool`; image providers in `Services/Harness/ImageGen/`: `IImageGenProvider`, `ComfyUiImageProvider`, `OpenAiImageProvider`, `GeminiImageProvider`) |
| Tool definitions | `Services/ChatClient.cs` (`Registry`; still seeded from `PcToolDefinitions`, `ResourceToolDefinitions`, `WebToolDefinitions`, `BrowserReadToolDefinitions` for non-migrated tools) |
| Dispatcher + confirmations + network read-only | `Services/ChatController.cs` (`ExecuteToolAsync`, `ConfirmToolAsync`, `ExecuteBrowserReadToolAsync`, `BrowserReadToolNames`) |
| Task macros | `Services/ToolMacros.cs` (`MacroRegistry`, `ToolMacros`, built-in 17 macros incl. `list_bookmark_sites` and `play_youtube_playlist` alias) |
| Vision tiers | `Services/PcTools.Vision.cs`, `Services/PcTools.cs`, `Services/PcTools.Agent.cs`, `Services/BrowserAutomation.cs` (`screenshot motion_seconds` motion check) |
| Loop/verification guards | `Services/ChatClient.cs` (`StreamRoundsAsync`), `Services/ChatController.cs`, `Services/PcTools.Agent.cs` |
| System app monitor | `Services/SystemAppMonitor.cs` (task-manager window snapshot, per-step change notes) |
| Training | `Services/TrainingStore.cs`, `Services/TrainingIntegration.cs` (generic `bookmark_sites.*` templates, self-improving best routines via `BestExecutionSteps`/`ImprovementCount`, one-shot readiness via `BestStreak`/`OneShotReady`) |
| Self-training | `Services/TrainingCurriculum.cs` (15 generic drills), `SelfTrainingRunner.cs`, `SelfTrainingControllerExecutor.cs` (SelfTrainingExecutor), `SelfTrainingProgress.cs` |
| Log condensation | `Services/LogCondenser.cs`, `MainWindow.xaml.cs`, `StatusView.xaml.cs` |

## Toolset snapshot

- Planning: `set_plan`, `update_plan`, `set_candidates`, `candidate_result`
  (candidate loop state is plan state; all are always advertised and free).
- Files/folders: list/find/search/read/info + write/append/edit/copy/move/delete/
  create_directory/download/open (`open_file`).
- PC/windows/input/media: system/process/display/window tools, `app_monitor` (live task-manager window snapshot), screenshots,
  mouse/keyboard input, `open_application`, `open_url`, `browser_back/forward`,
  `wait`, `video_fullscreen`, volume/mute/media, `run_command`.
- Web/resources/knowledge: `web_search`, `web_fetch`, `search_resources`,
  `read_resource`, `list_bookmarks`, `list_history`, `search_training`.
- Macros: `list_macros` (read-only catalog), `run_macro` (deterministic
  built-ins: `list_bookmark_sites`, open bookmark/history, play playlist, search and open, news brief,
  open settings page, reminder create/list/delete, clipboard copy/read,
  notification show, lock workstation, open recycle bin/downloads/user folder).
  Mutating macros follow first-action confirmation; `reminder_delete`,
  `lock_workstation` and `clipboard_read` confirm every time; reads log length/
  ok only; macros route browser opens through the same task-tab/guessed-URL
  guards as `open_url` and never run in network chat.

## Vision tiers and screenshots

1. **Overview** — `screenshot` first (downscaled to `VisionOverviewMaxSide`,
   default 1280); optional `monitor`/`region`.
2. **Crop** — `screenshot` with `crop_x`/`crop_y`/`crop_width`/`crop_height`
   (or chained parent `view_id` + `crop_*`) for one small control/label; up to
   4x zoom, capped 1280.
3. **Block scan** — `screenshot_blocks` for ambiguous overviews or scanning
   several areas/items. Args: `monitor`/`region`, optional `focus_*`, `cols`,
   `rows`, `overlap`, `detail_max_side` (default 1024, clamped 512-1600),
   `max_total_image_tokens` (default 2400). Returns a manifest plus every block
   image, each block with its own `view_id`; use that block's `view_id` for
   `click_at`/`scroll_at`/`mouse_move` (coordinates 0-1000 across that block).
   Blocks from one scan resolve together as a view group until the next
   screenshot/scan/action/epoch/tab change. Never request more blocks than
   needed; tight context returns manifest-only with a budget error.

**Window-scoped vision.** `screenshot` accepts a `window` parameter (`task`,
`active`, or title/substring/number); during a task it defaults to `task` when
no monitor/region/crop/view_id is given, and `open_url`/`open_application`/
`activate_window` results include a window screenshot. `CaptureWindowViewAsync`
captures the window's on-screen rectangle (or a crop of it) and registers a
`WindowScoped` view anchored by `WindowAnchorBounds`. Window views follow
moved/resized/maximized windows (including another monitor): coordinates are
re-mapped onto the window's current screen rect and the result names the
current monitor; they are refused only when the window is minimized, closed or
off-screen (with a restore message). Zoom parents (`screenshot` with `view_id`
+ crop) stay strict and refuse changed geometry as stale. Minimized windows are
reported with the monitor and restore rectangle instead of an image. Change
detection uses a window-scoped fingerprint (160px side) and a 0.2% significance
threshold, and click/type results report the changed percent of the window's
pixels.

- A newer `screenshot`/`screenshot_blocks`/action result makes older `view_id`s
  stale; stale/unknown views and conflicting `crop_*`/`region` are refused.
- Only the latest screenshot/scan message stays in history; all images are
  registered in `ImageCostRegistry`; repeated scans do not accumulate images.
- `VisionZoomTests`, `ScreenshotBlocksTests`, `BrowserViewGroupTests` cover
  these rules.

## Safety and confirmation model (developer notes)

- First mutating/action tool in a reply asks Allow/Deny; approval
  (`_agentActionsApproved`) covers later non-`alwaysAsk` actions in that reply.
  `move_window`, `set_window_state`, `video_fullscreen`, `set_volume`,
  `set_mute`, `media_control` always ask separately. `BypassToolConfirmations`
  bypasses prompts only (unsafe; off by default).
- Sensitive read `clipboard_read` (`RequiresConfirmation`) and `AlwaysAsk`
  macros always confirm. Denied/refused actions do not consume retry budgets.
- Network chat gets only the read-only subset in
  `ChatClient.BrowserReadToolNames` (including `screenshot_blocks`) plus
  Resources/Web tools; file-based reads are restricted to configured Models,
  Engines, Resources and Training folders. Mutating tools, `run_macro` and
  `list_macros` are never offered/executed there.
- Browser task-tab guard (only the task's own tab): input identity is the task
  window handle plus the selected-tab UIA runtime id, so in-tab navigation
  (search results, links, redirects) is allowed while the selected tab is
  verified; the task-URI policy is a fallback when no runtime id was captured
  and re-anchors after in-tab navigation when the selected tab is verified.
  Own-window guard, chrome guard, address-bar refusal, guessed search/filter
  URL refusal for both `open_url` and `web_fetch` (`GuessedSearchUrlConflict`),
  observed-URL provenance on task-visited hosts (`ObservedTaskUrlConflict`:
  per-task observed URLs only), loading gate, stale view/crop conflicts, window
  view geometry refusals, and confirmation revalidation
  (`RestoreAndRevalidate`) run in `ChatController`/`PcTools.Agent`.

## Loop circuit-breaker and guards

- Duplicate identical tool call: 3rd identical dispatch in a reply is blocked
  (observations/`wait` exempt; bookmark/history lookups ignore `limit`); refused/
  denied calls do not consume the budget.
- Consecutive observation guard: same observation back-to-back blocked on the
  3rd; scans (`screenshot_blocks`) count as observations.
- Near-duplicate click: 2nd click near the same point warns; 3rd blocked until
  a fresh screenshot/plan change re-arms it.
- Blind-hop + unverified navigation + step-done blockers + bounded navigation
  retries; repeated site search ledger (`MaxTaskSearchesPerSite = 2`).
- Candidate loop guards: per-candidate same-host attempt budget
  (`MaxCandidateHostAttempts = 3`) with refusal recovery text (verify success
  or call `candidate_result(status='failed')` to advance), and
  exhausted-candidate blocking that refuses further navigation/`web_fetch`
  ("all candidates exhausted — do not retry, report what was tried") until
  `set_candidates` starts a new list. When trying a site's search results/
  options, `set_candidates` accepts optional `scope='push'` to create a nested
  sub-list with the current list as its parent; an exhausted sub-list returns
  to the parent list automatically (the default replaces the current list).
  The idempotent task-memory prefix (candidate ledger + task page history) is
  prepended to every successful tool result so it survives truncation and
  compaction; every tool result also ends with the per-step app monitor change
  note "App monitor changes since your last step" on window move/resize/
  minimize/maximize/close or active-window change.
- Stall warning at `StallWarningThreshold = 3` consecutive failed/refused
  calls with no progress; stall stop at `StallStopThreshold = 5`
  (`LastReplyStalled`) and keeps its compact continuation summary.
- Plan nudges (`MaxPlanNudges = 3`), cutoff continuations
  (`MaxCutoffContinuations = 3`), inactivity deadline (no-progress reset only
  on real progress), context compaction (`CompactionThreshold = 0.65`, kept
  recent results, 300-char compacted results), duplicate plan status not
  counted as progress. Continuation summaries include the candidate ledger and
  preserve the active candidate index (resume the same candidate; do not
  restart finished candidates).
- On small/medium context windows (e.g. 16k), `FitToolsToContext` shortens tool
  descriptions (`ToolSchemaBudgetFraction = 0.35`) while keeping every tool
  name/parameter schema.

## Training and logs

- Training stores generic template skills (`Training/Skills`, `Training/
  Reflections`) keyed by `TemplateKey` with `Slots` and `ActionSteps` derived
  from the real action trace (macro steps preferred), merged by template key
  (`SuccessCount`, examples), noise-filtered, draft/established TTL 14/30 days,
  GC caps `MaxSkills=200`/`MaxReflections=300`, injection capped at 1500 chars.
- Generic `bookmark_sites.*` templates (e.g. `bookmark_sites.play_episode`)
  learn bookmark-site search/play tasks; verified fewer-step successes replace
  the best routine and increment `ImprovementCount` (`BestExecutionSteps`), and
  repeated best streaks set `OneShotReady` (`BestStreak`) so injection leads
  with a direct one-shot routine.
- Generic candidate playbook (`generic.candidate_backtrack`): promoted only on
  verified success after a failed/blocked/skipped `candidate_result` transition
  followed by success (failures/timeouts never promote); merged by template
  key; `scope='push'` keeps a nested sub-list under its parent with automatic
  parent return on exhaustion (parent restored on exhaustion); the idempotent
  task-memory prefix (candidate ledger + task page history) is prepended to
  every successful tool result; retrieved via `HasCandidateLoopCues`
  list/fallback cues (including "from my bookmark list") alongside at most one
  site-specific skill; the baseline candidate playbook is included in
  `BuildToolHint`.
- Self-training mode runs `TrainingCurriculum.DefaultDrills` through a private `ChatController` (`SelfTrainingExecutor`, scoped `SelfTrainingAutoApprove`, `/train [status|start|stop]`, Settings -> Self-training Start/Stop); progress in `<Training>/SelfTraining/progress.json`; stops after 2 consecutive failures; learned skills land in the same generic store.
- `LogCondenser` condenses UI/export logs (~512-char lines, progress/repeat
  collapsing) while keeping errors/refusals/outcomes/training/confirmations;
  typed text and clipboard contents are never logged.
- Contract tests: `AgentToolsetTests`, `MacroDispatchTests`, `VisionZoomTests`,
  `ScreenshotBlocksTests`, `BrowserViewGroupTests`, `AgentLoopGuardTests`,
  `GenericSkillTests`, `ActionTraceTests`, `LogCondenserTests`, and
  `ToolDocsContractTests` (keeps `AGENT_GUIDE.md` in sync).
