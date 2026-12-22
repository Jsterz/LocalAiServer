# LocalAI Server — Skill Memory + Two-Tier Vision Plan

## Goal

Make the desktop agent learn reusable procedures from its own verified experience,
without changing model weights, while making screen reading/clicking more reliable.

The agent should:

1. Stop carrying hardcoded site/task recipes in its prompts and tool descriptions.
2. Keep a separate, user-controlled `Training` folder containing learned **skills**
   (verified playbooks) and temporary **reflections** (draft lessons).
3. Consult matching skills before falling back to the normal Observe -> Reason -> Act
   loop, verify results on the live screen, and promote success / discard noisy failure.
4. Use two-tier vision: a token-light full-monitor overview ("squint"), then native
   resolution zoomed crops around target areas for reading labels and precise clicks.
5. Use a minimum 1-second post-action wait that extends while the browser/action is
   still pending, bounded only by the task's existing inactivity deadline (default 60 s).

## Agreed decisions

- Remove predetermined task/site workflows from prompts and tool descriptions.
  Keep capability semantics and all safety/verification plumbing.
- `Training` is a **separate top-level folder**, configured directly below the
  `Resource folder` field in General. It is not inside or indexed by `Resources`.
- Deleting the `Training` folder resets the agent's learned experience completely.
  No hidden copy is stored anywhere else.
- Learning is stored automatically after each task, with verified success/failure,
  clean-up of noisy failures, dedupe, TTL for drafts, and periodic GC.
- Skills are compact verified playbooks with a verifier, not blind pixel-coordinate
  macros. Every run still observes the current screen and verifies critical steps.
- Vision defaults to overview + zoom crop (two-tier, chainable). Native full-monitor
  capture remains a configurable option.
- Post-action settle minimum is 1 second; extension continues while loading/pending
  and is cancelled by the existing agent deadline or user Stop. No arbitrary fixed
  short cap.
- This is **not LLM training**. No weights, gradients, fine-tuning, or dataset files.

---

## 1. Strip hardcoded task recipes (keep safety and capabilities)

### Remove

- The long workflow blocks in `Services/ChatClient.cs` `BuildToolHint`
  (`~lines 2742-2766`):
  - playlist workflow and YouTube Library fallback,
  - bookmark search workflow,
  - candidate-list instructions,
  - evidence-rule essays,
  - site-search/result-list browsing instructions,
  - "prefer direct link..." / "for requests like..." guidance.
- Strategy/recipes embedded in `PcToolDefinitions` descriptions
  (`Services/ChatClient.cs`, `~lines 140-780`): keep only factual tool behavior,
  parameter meanings, coordinate/view_id rules, confirmation behavior, and result
  field meanings.
- Hardcoded default-action hints such as `Default to YouTube` guidance in
  `list_history` (`Services/PcTools.Agent.cs` around `~1124-1137`) and similar
  "next step" instructions in tool return text.
- Task-specific coaching text inside guard refusals; keep the refusal itself and the
  factual reason, not a workflow. Review `ChatController.cs` and `PcTools.Agent.cs`
  for `"Refused: ..."` / `"WARNING: ..."` messages that prescribe multi-step behavior.

### Keep

- Tool parameter contracts and result fields.
- Confirmation dialogs and per-task approval logic.
- Task-tab ownership and selected-tab verification.
- Browser-chrome click refusal, chat-window click refusal.
- `view_id` / crop / geometry validation, stale-view rejection, cursor read-back,
  input-lock, loading gate, mouse/key/type/UIA read-back verification.
- Agent inactivity deadline, duplicate/near-duplicate guard, blind-hop guard and
  loop limits (keep behavior; shorten/neutralize explanatory text where it is a
  recipe).
- Minimal operational instruction needed to use tools truthfully: call tools for
  actions, verify from fresh observations, ask when blocked, never claim unverified
  success. No site/task playbooks.

### Tests

- Replace prompt-contract assertions that expect recipe text.
- Add contract tests asserting removed strings (playlist workflow, canonical bookmark
  workflow, candidate list, etc.) are absent.
- Keep safety regression tests unchanged and passing.

---

## 2. Separate `Training` folder and store

### Settings / UI

- Add `AppSettings.TrainingFolder` with default `"Training"` (resolved like Models/
  Engines/Resources via `SettingsService.ResolveRuntimePath` / stored-path helpers).
- In `MainWindow.xaml` General card, add a **Training folder** row directly below
  **Resource folder** (`~lines 404-419`) with TextBox + Browse button.
- Wire it in `MainWindow.xaml.cs` and `SettingsService` load/save/normalization.
- Add controls for usability: **Open** (open folder in Explorer), **Clear** (confirm
  then delete contents / recreate empty folder), and a small status/count readout.
- `ResourceStore` must never scan this folder; it is a separate root.

### Folder layout

```text
Training/
  skills/<intent-key>.json       verified playbooks
  reflections/<id>.json          draft lessons with TTL
```

- Delete superseded failures instead of archiving them.
- On startup, if the folder is missing, create it empty. If deleted while the app is
  running, treat it as empty and recreate before the next write.
- No copies in `LocalAiServer.json`, AppData, logs, or elsewhere. The folder alone is
  the source of truth; deleting it is a full reset.

### New `Services/TrainingStore.cs`

Responsibilities:

- Ensure folders exist, scan/read/write records atomically (temp file + move) under
  a semaphore.
- Bounded: max file size, max skills/reflections counts, max injected chars.
- Safe handling of malformed JSON: skip/log, never crash.
- `Search/Retrieve(query, context)` for task-start injection.
- `RecordOutcome(...)` for post-task promotion/reflection writing.
- `RunGc(...)` for TTL expiry, dedupe, contradiction resolution, pruning.
- `Clear()` deletes contents and recreates empty structure.

Suggested record schema:

**Skill**

- `id`, `intentKey` (normalized site/app + task pattern)
- `title`, `tags`, `intentPattern` / example requests
- `site` / `host` / `app`, `preconditions`
- `steps`: ordered list of semantic steps (tool name, visible label/landmark,
  expected state/evidence; no authoritative raw coordinates)
- `verifier`: expected end state / checks
- `gotchas`: array of concise notes
- `successCount`, `failureCount`, `createdUtc`, `lastVerifiedUtc`, `lastUsedUtc`
- `sourceEvidence`: brief structured summary of how it was proven (no screenshots)

**Reflection**

- `id`, `intentKey`, `site`/`app`, `lesson` (one compact rule)
- `seenCount`, `confidence`, `createdUtc`, `expiresUtc`, `evidence`
- Optional category: UI quirk, candidate-selection constraint, site behavior.

### Retrieval

- Before the agent loop, match skills/reflections against the user request using
  normalized keywords/intent tags; include site hints when already known.
- Inject at most 1 primary skill and 1-2 relevant reflections, capped to a small
  token budget (~1-1.5k chars/tokens total), clearly labeled:
  `"Prior verified experience — hints only; verify against the current screen"`.
- Provide a read-only training lookup tool (e.g. `search_training(query)`) so the
  model can look up a site-specific skill after it opens a site, without hardcoded
  steps in the prompt.
- Retention/matching must be conservative: a weak match should inject nothing.
- Skills are hints/checklists; they never override user instructions, confirmations,
  safety guards, or current-screen evidence.

---

## 3. Skill lifecycle and cleanliness

### Execution flow

1. User request arrives.
2. `TrainingStore` matches `skills/` (verified, unexpired, high enough score).
3. If matched: inject the playbook and run it step-by-step through the normal tools.
   Every action still captures a fresh screen and verifies the expected state.
   Verifier checks each critical step and the final outcome.
4. Verifier passes -> update `lastUsedUtc`, success count, return result.
5. No skill, verifier fails, or UI drifted -> fall back to the normal Observe ->
   Reason -> Act agent loop. If a skill failed because the UI drifted, mark it
   stale/failed suspicion; do not keep replaying it blindly.
6. On task completion, record outcome automatically.

### Post-task recording (automatic)

- Outcome classification uses existing structured evidence (plan statuses, verified
  actions, URL/address verification, input/read-back, settle result) plus the task's
  final verification, not just the model's claim.
- **Verified success:**
  - Create/update the skill for the intent key from the verified trace: semantic
    steps, verifier, preconditions, environment basics if useful (browser/site).
  - Merge the short gotcha note (model may contribute; sanitized/concise).
  - Delete all reflections/failures for the same intent.
  - Update success count / timestamps; save atomically.
- **Failure / paused / stopped:**
  - Noise filter: do not save timeouts, user Stop, network errors, ads/popups, CAPTCHA
    noise, random bad guesses, or transient failures.
  - Only save a reflection when there is a repeatable lesson (specific UI constraint,
    wrong-candidate pattern, deterministic mismatch).
  - First occurrence -> draft reflection with TTL (e.g. 14 days).
  - Seen >= 2 times or high-confidence deterministic constraint -> compact reflection
    with TTL.
  - On a later verified success, reflections for that intent are folded into the
    skill gotchas or deleted.
- If an existing skill succeeds, refresh it (optional re-derive steps from latest
  verified run if they changed) and remove stale same-intent drafts.

### GC / contradiction policy

- Run GC on startup and after task writes:
  - expire TTL reflections/low-score records,
  - deduplicate identical or overlapping reflections,
  - collapse multiple skills for the same intent into one current record.
- Verified skill beats an unverified reflection. If repeated verified failures show
  a skill is stale, mark/rewrite/remove the skill rather than keeping both.
- Logging: `[app] training: matched skill ...`, `promoted skill ...`,
  `deleted N failures`, `dropped noisy failure`, `GC removed ...` for diagnostics.

---

## 4. Two-tier vision (overview + native zoom)

### Default flow

1. **Overview / squint:** full-monitor capture, token-light cap (default longest side
   1280 px, configurable). The model locates the approximate area.
2. **Zoom:** capture a crop around that area from the **native captured bitmap**,
   upscaled/sized to at most the vision cap on its longest side, returned with a fresh
   `view_id` and crop metadata. Example: `crop 100,110 300x110` -> 1280x264.
3. **Chainable zoom:** if still unreadable, allow another tighter crop relative to the
   parent `view_id`, preserving view geometry and coordinate mapping.
4. The model reads/selects using the zoomed view; `click_at`/`scroll_at` use that
   view's `view_id` and normalized coordinates, mapped to the crop's real bounds.

### Tools / code changes

- Keep/refine existing `screenshot(crop_*)` and make it easy to use, or add a
  convenient `zoom`/`inspect` tool accepting `view_id`, center point, and size
  (normalized), returning a new view. Support parent-relative crops so multi-tier
  zoom does not require full-monitor math every time.
- `PcTools.TakeScreenshotAsync`: always capture native bitmap once; produce overview
  by downscaling; produce crops from the native bitmap before downscale.
- Preserve existing view registry, geometry checks, browser-chrome guards, and stale
  view rejection; crop views carry bounds + parent metadata.
- Settings: configurable full-monitor capture size, with modes:
  - **Overview + zoom (default):** overview capped (1280), native-res zoom crops.
  - **Native full monitor:** for users who prefer native full-res every frame.
- JPEG quality bump for text clarity (e.g. 80-85) if benchmarks show benefit.

### Token / context accounting

- Replace fixed `ChatClient.ImageTokenCost = 880` assumption with per-image cost based
  on the actual view dimensions (and/or server-reported media tokens).
- Carry image dimensions/cost with the screenshot/turn so `EstimatePromptTokens`,
  history budgeting, and compaction stay accurate.
- Keep only the latest screenshot in context.
- Log actual `image_tokens`, capture dimensions, and media encode time so the real
  cost of overview vs native vs crop is measurable on 1080p/1440p monitors.

### Click reliability

- Reading and selection happen on zoom views when targets are small/dense; clicks
  use the zoom view's coordinates.
- Two-tier avoids full native-resolution frames every turn while giving higher
  effective resolution exactly where needed.

---

## 5. Wait / settle contract

- After any action that can change UI state (click, type, key, scroll, open_url,
  app launch, window actions), enforce a **minimum 1.0 s** settle before the result
  screenshot is captured.
- Screen-state check is lightweight (browser load state + screen fingerprint); do
  not add extra fixed sleeps.
- After the minimum 1 s, extend indefinitely while concrete pending-state signals
  remain (browser reports loading, action/response still pending), in short
  increments. There is no arbitrary fixed upper settle cap.
- Bounded by:
  - the existing agent inactivity deadline token (default 60 s; setting can be 0 /
    no limit — in that case use a generous fallback ceiling so a stuck settle can
    never hang forever),
  - the user's Stop token,
  - any action/stream cancellation.
- **Do not extend solely because pixels keep moving** (video playback never settles).
  For continuously moving content, use loading-state completion + minimum 1 s (or a
  short bounded post-action window) and return; otherwise video tasks would be
  cancelled by the task timeout.
- The settle wait does not count as task progress and must not reset the inactivity
  deadline.
- Include settle + capture/encode time before returning the screenshot; log
  `settle_ms` and `media_ms` separately.
- Apply the same contract to action-result screenshots and `open_url`.

---

## 6. Files likely touched

- `Models/AppSettings.cs` — `TrainingFolder`, vision/settle settings defaults.
- `Services/SettingsService.cs` — resolve/normalize/save `TrainingFolder`; migrations.
- `MainWindow.xaml` / `MainWindow.xaml.cs` — General "Training folder" row below
  Resource folder, Browse/Open/Clear, status; optional vision settings.
- `Services/TrainingStore.cs` — new store (skills/reflections, retrieval, outcome
  promotion, GC, atomic writes, clear).
- `Services/ChatController.cs` — inject training context; optional `search_training`
  tool wiring; automatic outcome recording in the send `finally`; keep safety.
- `Services/ChatClient.cs` — strip recipe prompt/tool text; minimal operational hint;
  train lookup tool definition; dynamic image-token accounting.
- `Services/PcTools.cs` / `Services/PcTools.Agent.cs` — screenshot pipeline,
  two-tier/relative crop, settle wait contract, neutralize recipe text in results,
  remove default-action hints.
- `Services/BrowserAutomation.cs` — view metadata for crop/chained views, settle/load
  handling if needed.
- Tests in `LocalAiServer.Tests/` — update prompt contracts, add TrainingStore,
  vision token/view, settle/deadline, XAML contract tests.

---

## 7. Test / acceptance plan

### Automated

- TrainingStore:
  - skill promotion on verified success; file written, success count updated;
  - same-intent failures deleted on success;
  - noisy failure dropped; actionable failure becomes TTL reflection;
  - reflection folded/removed on success; TTL expiry and dedupe/GC;
  - missing/deleted folder treated as empty and recreated; Clear works;
  - malformed files ignored safely; atomic writes; caps enforced;
  - not indexed by `ResourceStore` (separate folder).
- Prompt contracts:
  - removed recipe strings absent; minimal tool semantics present.
  - safety guards and confirmations still present.
- Vision:
  - overview dimensions respect cap; crop captured from native and upscaled within
    cap; chained crop coordinates map correctly; stale view rejection intact;
  - token estimates vary with image dimensions; compaction uses updated estimate.
- Settle:
  - minimum 1 s enforced;
  - extends while loading, cancelled promptly by agent deadline/Stop;
  - does not extend forever on changing-only (video) screens;
  - timeout=0 fallback prevents infinite wait;
  - settle does not reset inactivity countdown.

### Manual / scenario

- Run the two logged scenarios:
  1. "play my asian playlist" — after first successful navigation, do not backtrack;
     verify playback on a fresh screenshot.
  2. "from my bookmark list, search and play konosuba episode 1" — zoom results to
     read the full candidate title before clicking; reject `3 OVA`; proceed to the
     next booked site when appropriate; no long confused loop.
- Confirm the first run after deleting `Training` starts clean; after a verified
  success a skill file appears; the next similar request retrieves it and uses fewer
  actions; failed same-intent drafts are removed by the success.
- Measure overview vs native vs zoom image tokens and latency; verify token budgeting
  and that context does not overflow.

---

## 8. Out of scope

- Fine-tuning, LoRA, RL, or any modification of model weights / `.basalt` files.
- Storing raw screenshots in Training.
- Blind deterministic pixel-coordinate macro playback (possible later only for
  verified tool-level steps with re-validated preconditions).
- Putting Training inside Resources or mixing it with manual/document indexing.

---

## 9. Suggested implementation order

1. Settings/UI: separate `Training` folder below Resource folder; folder lifecycle.
2. `TrainingStore` with schema, retrieval, promotion/reflection/GC, delete = reset;
   tests.
3. Strip hardcoded recipes from prompts/tool text; update contract tests.
4. Two-tier vision + dynamic image-token accounting + settings.
5. Unified 1 s-minimum settle contract wired to existing deadline/cancellation.
6. Automatic Training integration in task loop + actions tools (`search_training`).
7. End-to-end evaluation with the two real scenarios and repeat runs.
