# Agent guide (authoritative)

This guide is the single source of truth for the desktop agent: its permission
model, every advertised tool, every built-in macro, the 3-tier vision workflow,
the loop/verification guards, the training system, and human-task coverage.
Names, arguments and policies are derived from `Services/ChatClient.cs`
(tool definitions), `Services/ChatController.cs` (dispatcher), and
`Services/ToolMacros.cs` (macro registry). `ToolDocsContractTests` keeps this
file in sync with the code.

For a short developer map, see [AGENT_TOOLSET.md](AGENT_TOOLSET.md).

---

## 1. Safety and permission model

### Confirmation policies

| Policy | Meaning |
| --- | --- |
| `none` | Read-only/observation tool; no prompt. |
| `first-action` | The first mutating action in a reply asks Allow/Deny. Approval (`_agentActionsApproved`) covers later non-`alwaysAsk` actions in the **same reply**. A new reply/task asks again. |
| `always` | `alwaysAsk: true` in the confirmation call. Always prompts separately, even after the reply was approved. |

- `BypassToolConfirmations` (Settings) skips prompts when enabled. It is off by
  default and not recommended; it is a global unsafe switch and never removes
  the other guards (network read-only, browser task-tab, chrome, path limits).
- Every `ConfirmToolAsync` prompt shows resolved action text, not raw JSON
  (macros show the resolved action summary and details).
- A denied action is not dispatched and does not consume duplicate/near-duplicate
  retry budgets or progress credit.

### `alwaysAsk` tool list

These tools always prompt individually, even from an approved reply:

- `move_window`
- `set_window_state`
- `video_fullscreen`
- `set_volume`
- `set_mute`
- `media_control`

Macros marked `AlwaysAsk` (`reminder_delete`, `lock_workstation`) and the
sensitive read `clipboard_read` (`RequiresConfirmation`) also confirm every
time.

### Sensitive-read confirmation

`run_macro clipboard_read` is `ReadOnly` but `RequiresConfirmation = true`, so
the controller passes `alwaysAsk: true` and the user confirms every read.
Clipboard contents are never logged (only length/empty status).

### Network chat (LAN) restrictions

- Network chat is **always read-only**. It is offered only
  `ChatClient.BrowserReadToolDefinitions` (PC tools in
  `ChatClient.BrowserReadToolNames`: `system_info`, `list_directory`,
  `find_files`, `read_text_file`, `get_file_info`, `search_text_files`,
  `list_processes`, `list_bookmarks`, `list_history`, `display_info`,
  `list_windows`, `app_monitor`, `get_volume`, `screenshot`, `screenshot_blocks`), plus Web
  tools and Resources tools when documents are loaded.
- Mutating tools (`write_text_file`, `edit_text_file`, `append_text_file`,
  `create_directory`, `copy_file`, `move_file`, `delete_file`, `download_file`,
  `open_file`, `open_application`, `open_url`, `run_command`, input/window/audio
  tools, `run_macro`, `list_macros`) are never offered over network chat and are
  refused by `ExecuteBrowserReadToolAsync` ("not available in network chat").
- File-based read tools are restricted to the configured **Models**,
  **Engines**, **Resources** and **Training** folders (including subfolders);
  paths outside return access denied.

### Browser task-tab and identity guards

- Browser actions (`open_url`, `click_at`, `type_text`, `key_press`,
  `scroll_at`, `mouse_move`, `browser_back`, `browser_forward`) operate only on
  the **task tab** this task opened. Existing user tabs/windows are never
  navigated or reused; `open_url` launches explicit new-tab flags and later
  calls navigate the same task tab in place.
- **Task tab guard**: when the foreground/target browser is not the task tab,
  input is refused with a recovery message (activate the task window first).
- **Own window guard**: a click or move over this Local AI Server app's own chat
  window during a browser task is refused; it is not the task's page.
- **Browser chrome guard**: points classified as the browser's own chrome (tab
  strip, bookmarks toolbar/sidebar, address bar) are refused via UIA
  point/ancestor checks (unknown targets in the top chrome band are treated
  conservatively).
- **No address bar / no guessed search URLs**: `key_press` `ctrl+l` is refused
  during a browser task for searches; `type_text target="address_bar"` is
  refused while a task tab is open; typing requires `target="page_field"` with a
  readable focused page field for site search. Both `open_url` and `web_fetch`
  refuse guessed search/filter URLs (`GuessedSearchUrlConflict`, e.g. query keys
  `?s=`, `?q=`, or paths like `/search`, `/filter`, `/results`). `web_fetch` on
  a task-visited host is allowed only for per-task observed URLs
  (`ObservedTaskUrlConflict`: user text, bookmarks/history, `web_search`
  results, or URLs observed in this task's real page attempts). Use the site's
  visible search box, a visible result link, or a known/observed URL.
- `key_press ctrl+t` creates the task tab only when needed; `ctrl+w` closes only
  the exact task tab by identity; closing browser tabs/windows via
  `run_command` PowerShell/UIA is refused.
- View identity and revalidation: input needs the current `view_id`; stale or
  unknown views, conflicting `region`/`crop_*`, selected-tab mismatch, and
  changed targets are refused. After a confirmation dialog the target window is
  restored and revalidated before dispatch.

### Secret redaction in logs

- Typed text contents are never logged (shortcut/action name or length only);
  clipboard logs length/ok only; macro logs are one concise
  `[app] macro <name>: <summary>` line without secrets/typed content.
- Training strips secrets, raw coordinates, URLs query values and user-specific
  entities into slots/templates (see Section 6).
- `LogCondenser` caps lines (~512 chars) and keeps critical lines (errors,
  refusals, task outcomes, training, confirmations/denials, server events).

---

## 2. Tool catalog

Every tool advertised by `ChatClient.AllToolDefinitionsForTests()` is listed.
Mode is read-only (observation, no PC/file change) or mutating. Planning tools
change only task-plan state. Policy values: `none`, `first-action`, `always`.

### 2.1 Planning

| Tool | Policy | Mode | Key args | Failure/refusal cases |
| --- | --- | --- | --- | --- |
| `set_plan` | none | mutating (plan state) | `steps` (array; `goal` optional) | Empty/invalid steps rejected; asks nothing. |
| `update_plan` | none | mutating (plan state) | `step` (1-based), `status` (`in_progress`/`done`/`failed`/`blocked`), `note` | Invalid step/status rejected; status equal to the last reported status for a step is a duplicate plan status and does not count as progress; `done` is refused while the previous navigation action is unverified. A step marked failed is terminal for that plan: reopening it is refused (Error: step N is already failed and cannot be reopened); use set_plan to revise the remaining steps and a failed step never counts as progress again. |
| `set_candidates` | none | mutating (plan state) | `goal` (optional), `candidates` (array of candidate labels/sites/URLs), `scope` (optional; default replaces the list, `push` tries a shorter sub-list such as one site's search results/options while keeping the current list as a parent, and an exhausted sub-list returns to the parent automatically) | Empty list or no non-empty candidate label rejected; blanks/duplicate labels skipped; first candidate becomes active; asks nothing and needs no confirmation; always advertised and free like `set_plan`/`update_plan`. An http(s):// URL inside a candidate label becomes its target URL; the result tells the model to call open_url with the active candidate's target first. |
| `candidate_result` | none | mutating (plan state) | `status` (`success`/`failed`/`blocked`/`skipped`), `note` (optional) | No candidate list or unknown status rejected; `failed`/`blocked`/`skipped` marks the active candidate finished and automatically returns the next pending candidate (or an explicit exhausted message when none remain); `success` marks the candidate loop complete; candidate states are pending/active/succeeded/failed/blocked/skipped; always advertised and free like `set_plan`/`update_plan`. When the next candidate has a target URL the result prints "Next required action: call open_url with {"url":"<target>"} now". |

### 2.2 Files and folders

| Tool | Policy | Mode | Key args | Failure/refusal cases |
| --- | --- | --- | --- | --- |
| `list_directory` | none | read-only | `path` | Missing path/access denied; network chat restricted to configured folders. |
| `find_files` | none | read-only | `folder`, `pattern` | Missing folder or invalid glob; restricted roots denied in network chat. |
| `search_text_files` | none | read-only | `folder`, `query`, `pattern`, `max_results`, `case_sensitive` | Missing folder/access denied outside allowed roots; result bounded/truncated. |
| `read_text_file` | none | read-only | `path` | Missing/binary/too large; bounded and truncated; network chat path-limited. |
| `get_file_info` | none | read-only | `path` | "not found" for missing path; path-limited in network chat. |
| `write_text_file` | first-action | mutating | `path`, `content` | Confirmation denied; invalid path; never in network chat. |
| `append_text_file` | first-action | mutating | `path`, `content` | Confirmation denied; invalid path. |
| `edit_text_file` | first-action | mutating | `path`, `old_text`, `new_text` | Confirmation denied; exact snippet missing or ambiguous. |
| `copy_file` | first-action | mutating | `source`, `destination`, `overwrite` | Destination exists without `overwrite`; missing source; denied. |
| `move_file` | first-action | mutating | `source`, `destination`, `overwrite` | Destination exists without `overwrite`; missing source; denied. |
| `delete_file` | first-action | mutating | `path` | Confirmation denied (permanent delete warning); missing file. |
| `create_directory` | first-action | mutating | `path` | Confirmation denied; invalid path. |
| `download_file` | first-action | mutating | `destination`, `url` | Confirmation denied; non-HTTPS URL rejected (or generates a test file); network restrictions. |
| `open_file` | first-action | mutating | `path` | Confirmation denied; missing path; opens with default Windows app. |

### 2.3 PC, windows, input and media

| Tool | Policy | Mode | Key args | Failure/refusal cases |
| --- | --- | --- | --- | --- |
| `system_info` | none | read-only | none | Read-only snapshot (CPU, RAM, GPU/VRAM, disks, OS, uptime). |
| `list_processes` | none | read-only | `name`, `limit` | Optional filter; bounded list. |
| `display_info` | none | read-only | none | Monitors, default audio, default browser. |
| `list_windows` | none | read-only | none | Visible top-level windows and monitors; safe in network chat. |
| `app_monitor` | none | read-only | `filter`, `limit` | Task-manager view of open app windows: state, monitor, exact rect, memory; optional filter; optional [task] marker. |
| `activate_window` | first-action | mutating | `window` | Confirmation denied; window not found or not revalidated after prompt. |
| `move_window` | always | mutating | `window`, `monitor` | Always confirms; window/monitor not found; never network chat. |
| `set_window_state` | always | mutating | `window`, `state` (`maximize`/`restore`/`minimize`/`fullscreen` etc.) | Always confirms; window not found; invalid state. |
| `screenshot` | none | read-only | `window` (`task`/`active`/title/substring/number), `monitor`/`region`, optional `view_id` + `crop_x`/`crop_y`/`crop_width`/`crop_height`, optional `motion_seconds` (0.5-5; 0/omitted = off) | `window` scans that window's on-screen rectangle (defaults to `task` during a task when no monitor/region/crop/view_id is given); minimized windows return text telling where they restore; window-scoped views follow their window when moved, resized, maximized or moved to another monitor (coordinates are re-mapped onto the window's current screen rect, so the same relative spot is still hit and the result names the current monitor), refused only when the window is minimized, closed or off-screen (the message says where it restores); zoom parents (`screenshot` with `view_id` + crop) still refuse changed geometry as stale; stale/unknown parent `view_id` or conflicting crop values refused; `motion_seconds` invalid (non-number/NaN/Infinity) returns an error; valid 0.5-5 measures the same view after that delay and prefixes `Motion: X% of pixels changed in Ns — ...`; capture error; previous views become stale. |
| `screenshot_blocks` | none | read-only | `monitor`/`region`, `focus_x`/`focus_y`/`focus_width`/`focus_height`, `cols`, `rows`, `overlap`, `detail_max_side`, `max_total_image_tokens` | Invalid grid/budget clamped; tight context returns manifest-only with budget error; token cap never exceeded. |
| `mouse_move` | first-action | mutating | `x`, `y`, `view_id`, optional `region`/legacy `crop_*` | Missing/stale `view_id`, conflicting crop/region, browser chrome, not task tab, own window, loading gate, target not revalidated; placement/readback failure sends no input. |
| `click_at` | first-action | mutating | `x`, `y`, `view_id`, `button`, `double_click`, optional `region`/legacy `crop_*` | Same view/chrome/task-tab/own-window/loading refusals; near-duplicate guard; target not revalidated after confirmation; placement failure = not dispatched. The result attaches a fresh window screenshot with a new `view_id` and reports the changed percent of the window's pixels; if the window did not visibly change, zoom in with that `view_id` + `crop_*` and re-aim instead of repeating the click. Every screenshot image carries a labelled `10x10 normalized grid` (lines mark normalized 100-900); post-action screenshots from `click_at`/`mouse_move`/`scroll_at` show a red target ring where the pointer was placed; cursor placement read-back is retried up to 3 times before a click is refused. |
| `scroll_at` | first-action | mutating | `x`, `y`, `delta_y`, `view_id`, optional `region`/legacy `crop_*` | Missing/stale `view_id`, conflicting crop, chrome/task-tab/loading refusals; placement failure sends nothing. |
| `type_text` | first-action | mutating | `text`, `submit`, `target` (`page_field`/`address_bar`/`any`), `region` | `page_field` needs readable focused page field before typing and before Enter; `address_bar` refused with task tab; repeat site search refused; loading gate; exact readback mismatch after one correction; partial SendInput reported; shortcut notation sent as key press. |
| `key_press` | first-action | mutating | `keys`, `region` | `ctrl+t` refused when a task tab already exists — reuse the task tab or close it first with `ctrl+w`; `ctrl+l` refused for search with task tab; bookmark/address-bar shortcuts refused; `ctrl+w` closes only the task tab (confirms close); loading gate blocks Enter/F5/back/forward; invalid key. |
| `open_application` | first-action | mutating | `name`, `arguments` | Confirmation denied; application not found. |
| `open_url` | first-action | mutating | `url`, `new_window`, `browser` | Confirmation denied; non-HTTP(S) or guessed search/filter URL refused (`GuessedSearchUrlConflict`); tab identity mismatch; exhausted candidate loop blocks navigation; never network chat. |
| `browser_back` | first-action | mutating | `region` | No task tab or selected tab changed refused; loading gate; confirmation denied. |
| `browser_forward` | first-action | mutating | `region` | Same as `browser_back`. |
| `wait` | none | read-only | `seconds`, `monitor` | Capped at 60s and the remaining inactivity budget; extends while the page still reports loading; bounded by deadline. |
| `video_fullscreen` | always | mutating | `window`, `region` | Always confirms; window not found; never network chat. |
| `get_volume` | none | read-only | none | Read-only default output volume/mute. |
| `set_volume` | always | mutating | `percent` | Always confirms; value clamped 0-100. |
| `set_mute` | always | mutating | `muted` | Always confirms. |
| `media_control` | always | mutating | `action` (`play_pause`/`next`/`previous`/`stop`) | Always confirms; invalid action rejected. |
| `run_command` | first-action | mutating | `command` | Confirmation denied; destructive system actions/disabling task-tab close scripts refused (e.g. Stop-Process/taskkill on the browser; use `key_press ctrl+w`); output/exit code returned bounded. |

### 2.4 Browser, web and resources

Browser navigation itself uses the PC tools above (`open_url`, `click_at`,
`type_text`, `key_press`, `browser_back`, `browser_forward`, `screenshot`,
`screenshot_blocks`, `wait`). Additional web/resource/knowledge tools:

| Tool | Policy | Mode | Key args | Failure/refusal cases |
| --- | --- | --- | --- | --- |
| `web_search` | none | read-only | `query` | Use after `search_resources` for manual/product questions; search failure/empty results returned as text. |
| `web_fetch` | none | read-only | `url` | Public HTTP(S) URLs only; guessed search/filter URLs refused (`GuessedSearchUrlConflict`) and on a task-visited host only per-task observed URLs are allowed (`ObservedTaskUrlConflict`); exhausted candidate loop blocks `web_fetch`; fetch failure/oversized content returned as error. |
| `search_resources` | none | read-only | `query` | Indexes the configured Resources folder recursively; empty/no-match message. |
| `read_resource` | none | read-only | `path`, `offset` | Path must be a resource from `search_resources`; missing/offset out of range; chunked with next offset. |
| `list_bookmarks` | none | read-only | `query`, `limit` | Firefox/Chromium bookmark backups; no matches message; safe in network chat. |
| `list_history` | none | read-only | `query`, `media_only`, `limit` | Browser history; paging-only variations ignored by repeat signatures; no matches message. |
| `generate_image` | none | read-only | `prompt`, `provider`, `model`, `size`, `seed`, `negative_prompt` | Generates an image through the configured provider (ComfyUI, OpenAI-compatible images API or Gemini) and saves it as an artifact; refused when no provider or required workflow/API key is configured; never in network chat. |

### 2.5 Training

| Tool | Policy | Mode | Key args | Failure/refusal cases |
| --- | --- | --- | --- | --- |
| `search_training` | none | read-only | `query` | Looks up skills/reflections; hints only, never override user instructions or safety guards; empty result allowed. |

### 2.6 Macros

| Tool | Policy | Mode | Key args | Failure/refusal cases |
| --- | --- | --- | --- | --- |
| `list_macros` | none | read-only | none | Returns macro catalog names, argument hints and confirmation policy; bounded text. |
| `run_macro` | first-action or always (per macro) | mutating/read-only as the macro | `name`, `arguments` (JSON object string) | Unknown macro name returns an error hinting `list_macros`; malformed/non-object arguments return actionable error (no throw); argument validation errors; confirmation denied; browser-open macros use the same task-tab/guessed-URL guards; network chat refuses both macro tools. |

---

## 3. Macro catalog

Built-in deterministic macros live in `Services/ToolMacros.cs` and are
registered in `ToolMacros.Registry` / `ToolMacros.All`. Invoke them with
`run_macro {name, arguments}`; `list_macros` prints the catalog. Browser-opening
macros go through the same open/locate helper as `open_url` (task-tab guards,
no guessed search URLs, reject non-http(s) URLs), and log one concise
`[app] macro <name>: <summary>` line (never clipboard/typed contents).
Confirmation is applied via `ConfirmToolAsync`: `AlwaysAsk`/`RequiresConfirmation`
use `alwaysAsk: true`; other mutating macros use normal first-action approval;
read-only macros do not ask.

| Macro | Mode | Confirmation | Args | Flow / example |
| --- | --- | --- | --- | --- |
| `open_bookmark` | mutating | first-action | `{query, open?=true}` | Rank bookmarks by exact/title/token match; open the single unambiguous best match in the task browser; if ambiguous return ranked candidates and do not open. Example: `run_macro open_bookmark {"query":"anime"}`. |
| `open_history` | mutating | first-action | `{query, media_only?=false, open?=true}` | Ranked history lookup with the same unambiguous-open rule. Example: `{"query":"anime playlist","media_only":true}`. |
| `list_bookmark_sites` | read-only | none | `{folder?, query?, limit?=20}` | Groups http/https bookmarks one per host (optionally filtered by bookmark `folder`/title/`query`) into candidate-ready site lines with folder and URL plus the next-step hint; nothing is opened; no match returns a hint. Example: `run_macro list_bookmark_sites {"folder":"anime"}`. |
| `play_playlist` (alias `play_youtube_playlist`) | mutating | first-action | `{name, site?="youtube", url?}` | Resolve a playlist URL from explicit URL, bookmark, or history (`playlist?list=...` / YouTube playlist paths); generic words ("play", "my", "playlist", site name) are ignored when matching titles (e.g. "anime playlist" -> `Anime - YouTube`); a site-wide request with no distinctive word opens the most recently visited playlist when clear. Opens the playlist page in the task browser and verifies the URL; rejects non-http(s). The result tells the model playback has not started yet: for "play" requests it must click the first video/Play control, wait and verify playback before saying it is playing. Example: `{"name":"anime playlist"}`. |
| `search_and_open` | mutating | first-action | `{query, site?}` | Run `WebTools.SearchAsync`, pick the top logical result (optionally filtered to site/host), open in task browser; returns chosen URL + up to 5 candidates; rejects non-http(s). Example: `{"query":"latest .NET release","site":"microsoft.com"}`. |
| `news_brief` | read-only | none | `{topic, count?=3}` | `WebTools.SearchAsync` + `WebTools.FetchAsync` top results; compact excerpts with source URLs, no browser; model summarizes. Example: `{"topic":"AI chips","count":3}`. |
| `open_settings_page` | mutating | first-action | `{page}` | Maps safe pages to `ms-settings:` URIs: `display`, `sound`, `bluetooth`, `network`, `notifications`, `apps`, `about`, `windows_update`, `privacy`, `time_language`; launches via Shell/Process helper. Unsupported page returns error. Example: `{"page":"bluetooth"}`. |
| `reminder_create` | mutating | first-action | `{title, at? (ISO local datetime), in_minutes?, note?}` | Requires exactly one of `at`/`in_minutes`; rejects past times; writes `%LocalAppData%\LocalAiServer\Reminders\reminders.json` (injectable store) and creates a one-time Windows scheduled task with quoted/validated args; returns reminder id + local time. Example: `{"title":"Stretch","in_minutes":10}`. |
| `reminder_list` | read-only | none | `{}` | Lists pending reminders sorted by time. |
| `reminder_delete` | mutating | always | `{id}` | Deletes reminder record + scheduled task (destructive; confirms every time). |
| `clipboard_copy` | mutating | first-action | `{text}` | STA-safe clipboard write; logs length/ok only (never contents). |
| `clipboard_read` | read-only | always (sensitive read) | `{}` | STA-safe clipboard read; `RequiresConfirmation=true`, so confirms every time; logs length/ok only (never contents). |
| `notification_show` | read-only | none | `{title, message}` | Windows toast/balloon notification (used by reminders); non-destructive. |
| `lock_workstation` | mutating | always | `{}` | Locks the workstation (disruptive; confirms every time). |
| `open_recycle_bin` | mutating | first-action | `{}` | Opens the Recycle Bin folder. |
| `open_downloads_folder` | mutating | first-action | `{}` | Opens the user's Downloads folder. |
| `open_user_folder` | mutating | first-action | `{}` | Opens the user's profile folder. |

Training evidence: successful macro runs count as verified action evidence
(`RecordTrainingActionEvidence`/action trace) and macro steps are preferred when
building generic ActionSteps.

---

## 4. 3-tier vision guide

Use the cheapest tier that can read the target. A newer image always makes
older views stale.

1. **Tier 1 — overview**: `screenshot` captures the primary monitor (or
   `monitor`/`region`) downscaled to `VisionOverviewMaxSide` (default 1280) and
   returns a `view_id`. Start here to see layout and state.
   - **Window scan**: `screenshot` accepts `window` (`'task'`, `'active'`, or a
     title/substring/number); during a task, `screenshot` with no
     monitor/region/crop/view_id/window defaults to the task window;
     `open_url`/`open_application`/`activate_window` results already include a
     window screenshot; minimized windows are reported with the monitor and
     rectangle they restore on; window views carry the window's screen
     rectangle and follow their window when moved, resized, maximized or moved
     to another monitor (coordinates are re-mapped onto the window's current
     screen rect, so the same relative spot is still hit and the result names
     the current monitor); they are refused only when the window is minimized,
     closed or off-screen (the message says where it restores), and zoom parents
     (`screenshot` with `view_id` + crop) still refuse changed geometry as stale;
     clicks/typing from a window view map 0-1000 across the window. Browser window screenshots mark the browser's own tabs/address bar/bookmarks bar with a red-hatched band labelled "browser controls - not clickable" (normalized y range printed in the capture text); aim at page content below the band. A click/move refused for browser chrome returns a fresh task-window screenshot with the band. After a click that produced no visible change the result attaches a zoomed view centered on the cursor read-back (red ring) with a fresh view_id; the red ring always marks the real cursor position read back after placement.
2. **Tier 2 — crop/zoom**: `screenshot` with `crop_x`/`crop_y`/`crop_width`/
   `crop_height` normalized 0-1000 over the chosen monitor (or chained via
   `view_id` + `crop_*` over that parent view) for one small control/label.
   Crops zoom up to 4x from the native bitmap, capped at 1280, with a fresh
   `view_id` and `parent_view_id`.
3. **Tier 3 — block scan**: `screenshot_blocks` for ambiguous/too-small
   overviews or scanning several areas/items. Captures a `cols x rows` grid
   (default 2x2; max 3x3 and 6 blocks) with ~8% overlap (clamped at edges)
   over the monitor or `focus_*` crop. Returns a text manifest plus every block
   image, each with its own `view_id`. Each block is bounded:
   `detail_max_side` default 1024 (clamped 512-1600), JPEG quality 65, and
   `max_total_image_tokens` default 2400 (caller may lower; token cap never
   exceeded; blocks reduced/omitted with a manifest note, and very tight context
   returns the manifest-only budget error). Use a block's own `view_id` for
   `click_at`/`scroll_at`/`mouse_move` aimed from that block image; coordinates
   are normalized 0-1000 across that block. Never request more blocks than
   needed; blocks are slower but more accurate.

**Motion check**: pass `motion_seconds` (0.5-5; 0 or omitted is off) to
`screenshot` to measure the same view again after that delay. The result is
prefixed `Motion: X% of pixels changed in Ns — ...`: 2% or more of pixels
changed means the content is visibly changing (video, animation or loading is
active), 0.2% or more is a slight visible change (the page may still be
settling or animating), and below that the content looks static (paused,
finished loading or not started). Use it to verify video playback or that a
page has settled.

**App monitor**: the PC environment lists open app windows with their state (normal/minimized/maximized/fullscreen), monitor, exact rect and memory. Use `app_monitor` to refresh that live task-manager view (optional `filter` and `limit`); `list_windows` marks the task window `[task]`. Every tool result ends with "App monitor changes since your last step" when a window moved, resized, minimized, maximized or closed, or the active window changed.

Every screenshot image (overview, crop, window, blocks) carries a labelled
`10x10 normalized grid` (lines mark normalized 100-900). Post-action
screenshots from `click_at`/`mouse_move`/`scroll_at` show a red target ring
where the pointer was placed.

View rules:

- `mouse_move`, `click_at`, `scroll_at` REQUIRE the `view_id` of the image you
  aim from; the view carries region/crop. An older/stale/unknown `view_id` is
  rejected (stale view), never silently replaced by the latest crop.
- Legacy `crop_*`/`region` arguments on input tools must match the `view_id`'s
  geometry; conflicting crop values are rejected (crop conflict).
- All block views from one `screenshot_blocks` scan resolve together as a view
  group until the next screenshot/scan, dispatched action, task epoch/window/tab
  change, or task end; then they are stale with the existing stale-view errors.
- Each `screenshot`/`screenshot_blocks`/action result returns a fresh `view_id`
  (and a screenshot after settle). Only the latest screenshot/scan message stays
  in the model conversation, images are registered in `ImageCostRegistry`, and
  repeated scans do not accumulate history.
- A window view is anchored to the window rectangle (`WindowAnchorBounds`),
  and cropped window views share that same anchor; the task-window default
  only applies when no monitor/region/crop/view_id is given.
- Monitor layout: read `display_info` (and the PC environment) instead of
  assuming monitor count/arrangement; default is primary monitor only.
- Cursor placement read-back is retried up to 3 times before a click is
  refused.

---

## 5. Guardrail catalog

Every loop/verification guard in `StreamRoundsAsync`, `ChatController` and
`PcTools.Agent`/`PcTools.Vision`, with trigger, behavior and recovery.

| Guard | Trigger | Behavior | Recovery |
| --- | --- | --- | --- |
| Duplicate identical tool call | Same call name + normalized arguments dispatched 3+ times in one reply (repeat call signature; `list_bookmarks`/`list_history` ignore paging `limit` so changing `limit` cannot disguise a repeat) | 3rd identical call blocked with error, not dispatched; refused/denied calls do not consume the budget; read-only observations (`screenshot`, `list_*`, `get_*`, etc.) and `wait` are exempt from this whole-reply guard | Take a fresh screenshot/re-read the result, change approach, or explain what is blocking |
| Consecutive observation | Same observation call (e.g. `list_windows`, `list_bookmarks`, `screenshot`, `screenshot_blocks`) with identical arguments back-to-back with nothing in between, 3rd in a row | 3rd blocked with error; any other call breaks the run | Use the result you already have or take a different action |
| Near-duplicate click | `click_at` at (nearly) the same position within 10 normalized units and region already dispatched twice in the reply | 2nd click runs with a warning note; 3rd blocked until re-observation | Take a fresh `screenshot` (zoom with `crop_*`), re-plan, or explain; a fresh screenshot/`screenshot_blocks` or plan change clears attempts |
| Blind-hop | `open_url` to a different host while the previous action on the last host was unverified | Blocked before execution with error | Verify first: screenshot or wait for settled page, then mark step failed or continue on that site; observations retain unverified state until real evidence exists |
| Unverified navigation (step done) | `update_plan` `done` while the previous navigation action is unverified | Blocked; `failed`/`blocked`/`in_progress` stay allowed | Take a screenshot/wait for the settled page, then update plan truthfully |
| Unverified navigation (bounded retries) | 2+ consecutive navigation attempts whose results were not verified | Further navigation-capable calls refused until observation | Fresh screenshot/wait, different approach, or mark failed/blocked/ask user |
| Repeated site search | Submitting the same query again or excessive site searches on one host (`MaxTaskSearchesPerSite = 2`) | Refused with improved site-search refusal text | Use the existing results/visible page or a different approach |
| Guessed search URL | `open_url` or `web_fetch` to invented search/filter URLs such as `/search?keyword=...`, `/filter?keyword=...`, `/results`, `?s=...` or `?q=...` (`GuessedSearchUrlConflict`) | Refused before opening/fetching | Use the site's visible search box with `type_text target="page_field"` or a known/observed URL |
| Observed URL provenance | `web_fetch` URL on a host this task already visited that was not observed in this task (user text, bookmarks/history, `web_search`, or real page attempts) | Refused (`ObservedTaskUrlConflict`); unvisited hosts and network chat are unaffected | Use a visible result link, the site's search box, or a URL supplied by the user or returned by `web_search`/bookmark/history tools |
| Candidate stall | A candidate from `set_candidates` is active and 4+ consecutive tool calls since the last verified progress/plan/candidate change made no progress | At 4-5 idle steps the result gets a `[app] CANDIDATE STALL` note; at 6 idle steps browser actions and `web_fetch` (`open_url`, `click_at`, `type_text`, `key_press`, `scroll_at`, `mouse_move`, `browser_back`, `browser_forward`, `web_fetch`) are refused until `candidate_result` advances/marks success | Verify from the latest screenshot/result, then call `candidate_result(status='success')` or `candidate_result(status='failed'|'blocked')` to advance; observations and `wait`/plan updates stay allowed |
| Candidate same-host attempt budget | Active candidate from `set_candidates` already made `MaxCandidateHostAttempts = 3` web/site retrieval or same-host navigation attempts on one host since the active candidate changed | Refused with recovery message saying how many web/site attempts were made on that host for the current candidate: verify whether it succeeded, then call `candidate_result(status='success', note=...)` if it worked or `candidate_result(status='failed', note=...)` to advance | Verify from the result/screenshot/wait, then mark success or advance with `candidate_result`; do not keep retrying the host |
| Exhausted candidate loop | Every candidate in the root list is failed/blocked/skipped (`IsTaskCandidateLoopExhausted`); a nested `scope='push'` sub-list keeps the parent list and its parent is restored automatically on exhaustion instead of blocking | Further navigation-capable calls and `web_fetch` refused ("all candidates exhausted — do not retry, report what was tried") until `set_candidates` starts a new list; an exhausted sub-list returns to the parent | Report what was tried; call `set_candidates` only if the user asks to try a new list |
| Active candidate site | An active candidate has a target URL and the task tab was last opened to a different host (open_url tracking) | click_at, type_text, scroll_at, browser_back, browser_forward and key_press (except ctrl+t/ctrl+w) are refused with the active candidate's target URL; a failed/unverified open_url never updates the last-opened host | Call open_url with the active candidate's target URL, or candidate_result(status='skipped') to move on |
| Failed plan step terminal | update_plan tries to change a step already marked failed | Refused before mutating; the step stays failed; IsProgressCall never counts a transition out of failed as progress | Call set_plan with the revised remaining steps, or continue with the next step |
| Address bar | `key_press ctrl+l` during a browser task for search; `type_text target="address_bar"` while a task tab exists; bookmark/sidebar shortcuts | Refused | Use visible site search (`page_field`) and `open_url` for known URLs |
| Browser chrome | UIA point/ancestor classification says the click/move point is the tab strip, bookmarks bar, address bar or unknown top chrome | Refused (conservative on unknown top-chrome targets) | Interact with page content only; use `open_url`/`key_press` for browser UI |
| Task tab | Input identity is the task window handle + selected-tab UIA runtime id; a different tab or browser window, or a selected-tab mismatch, is refused | In-tab navigation (search results, links, redirects) is allowed while the selected tab is verified; the URL/address rule applies only when no runtime id was captured; identity revalidated before dispatch | `activate_window` the task window, fresh screenshot, re-aim |
| Own window | Click/move lands on this Local AI Server app's own window during a browser task | Refused | Activate the browser task window, re-observe |
| Loading gate | Task tab still reports loading before click/key/submit/scroll/mouse actions (`BrowserLoadingGateAsync`) | Action not sent; fresh screenshot returned; `wait` extends while loading (bounded) and settles early | Call `wait` (1-2s checks), confirm loading finished, re-aim from the new `view_id` |
| Stale view / crop conflict | Missing/stale/unknown `view_id`, view epoch/window/tab mismatch, or `crop_*`/`region` conflicting with the view | Refused; older views are never silently reused | Take a fresh screenshot/crop; pass the new `view_id` only |
| Window view geometry | A window-scoped view's window moved, resized, maximized or moved to another monitor since the view was captured (`WindowAnchorBounds` changed; cropped window views share the anchor) | The view follows its window: coordinates are re-mapped onto the window's current screen rect, so the same relative spot is still hit and the result names the current monitor; refused only when the window is minimized, closed or off-screen (the message says where it restores). Zoom parents (`screenshot` with `view_id` + crop) still refuse changed geometry as stale | For a minimized/closed/off-screen window, restore/activate it and take a fresh window screenshot (`screenshot window="task"`); for a zoom parent, take a fresh crop from a new `view_id` |
| Confirmation revalidation | After Allow/Deny dialog, the target window/tab may have changed | `RestoreAndRevalidateInputTargetAsync` restores and revalidates the view-aware intended window (the clicked view's window, else the task/target window) before sending; up to two activation attempts plus a foreground check, and a detailed titled refusal naming the intended and actual foreground windows when it cannot be restored; late chrome and view checks re-run; failure = not sent | Re-activate the target window and retry with a fresh view |
| Inactivity deadline | No progress (`AgentDeadlineTracker`, configurable in Settings; 0 = no limit) | Task times out and stops with explanation; completing a plan step or verified action resets the timer; a `click_at` with a verified visible window change counts as progress; the countdown also resets on the first successful read/search of a new target in a reply (`read_resource` per path+offset so each new chunk counts, `read_text_file`, `search_resources` new query, `search_text_files`, `find_files`, `list_directory`, `get_file_info`, `web_fetch`), repeating the same target or query does not reset it; `wait`/screenshots/other observations still do not reset it; the countdown is paused while the confirmation dialog is open; the tracker keeps `AgentDeadlineTracker.LastProgressReason` (from `DescribeProgressReason`: `update_plan step N -> status`, `candidate_result status`, `run_macro name`, or the tool name), at expiry logs `[app] deadline: Ns without progress (limit reached) — last progress: <reason>`, and the timeout message names the last progress; a status change on a step already failed never counts as progress; each tool task logs `[app] task outcome: <outcome>; verified actions=N; final verification=passed\|not passed; plan=done/total; candidates=completed/total; candidate attempts=N`. | Continue/resume with a different approach or raise the setting |
| Confirmation dialog pause | Allow/Deny confirmation dialog open around `ConfirmToolAsync` | `AgentDeadlineTracker.Pause`/`Resume` pauses the countdown while the confirmation dialog is open; the chat shows "Timeout paused while waiting for your confirmation" | Answer the Allow/Deny prompt so the countdown resumes |
| Stall warning / stall stop | Consecutive failed or refused/no-progress tool calls (`StallWarningThreshold = 3`, `StallStopThreshold = 5`) | Warning appended at 3; task stops at 5 (`LastReplyStalled`, classified failed, compact continuation summary kept) instead of burning the inactivity timeout | Read the refusal, try a different approach, or type "continue" to resume from the kept summary |
| Plan nudge | Text-only stop while the plan still has incomplete steps, bounded to `MaxPlanNudges = 3` consecutive times | Nudges the model to continue/update_plan instead of silently ending | Model executes next step or marks failed/blocked |
| Cutoff continuation | Reply hits the completion/token cutoff, up to `MaxCutoffContinuations = 3` | Automatically continues the reply | — |
| Context compaction | Prompt approaches the context window (`CompactionThreshold = 0.65`) or engine context errors | Older tool results compacted (`CompactedToolResultChars = 300`, keeps recent), tool schemas shortened/fitted (`FitToolsToContext`, `ToolSchemaBudgetFraction = 0.35`), compact-prompt fallback used once; images/scan messages replaced by the latest only; task memory (candidate ledger + task page history) is prepended idempotently to every successful tool result before truncation so it survives compaction | Keep results concise; use scan manifest budget |
| Duplicate plan status | `update_plan` sets a status equal to the last reported status for that step | Not counted as progress (so it cannot reset the deadline) | Advance the step status truthfully |

Other safety guards are covered in Section 1 (network read-only, path limits,
task-tab/chrome/own-window, address bar, secret redaction).

Task memory (the candidate ledger and task page history) is a prefix computed
once and prepended idempotently to every successful tool result (never doubled
when the browser path already added it) so it survives result truncation and
context compaction. Candidate scope is nested: a `push` sub-list keeps the
parent list as its parent, and the parent restored on exhaustion; only an
exhausted root list blocks further navigation and `web_fetch`.

---

## 6. Training system

What is stored: bounded JSON records under the configured Training folder —
`Training/Skills` and `Training/Reflections` (legacy lowercase folders are
migrated; malformed files skipped). Skills use a **generic template** model:

- `TemplateKey` (e.g. `youtube.play_playlist`, site/app + verb + object class),
  not the literal request. `Slots` (name/description/example values),
  `ActionSteps` (tool/macro + normalized arguments template + verify flags),
  `ExampleRequests` (deduped, max 10), `Title`, `Tags`, `Verifier`, `Gotchas`,
  `SuccessCount`, `Draft`, `ExpiresUtc`.
- One-off tasks with no reusable pattern (only fixed constants/unknown site)
  are not promoted: outcome is skipped non-reusable with a concise
  `[app] training: skipped non-reusable` log; a bounded task memory may remain.
- Deduplication/merge: skills are keyed by the generic template key; a second
  successful instance with a different slot value merges into the same file,
  increments `SuccessCount`, and appends unique example/slot values
  (`[app] training: merged skill instance`). `anime` and `disney` produce one
  template skill, not two.
- Generic derivation strips user-specific entities (titles, names, search
  terms, ids, paths, URL query values) into slots/templates and never stores
  raw screen coordinates or secrets. Action traces record normalized tool/macro
  calls from actual execution (macro preferred); failed/refused/noise traces do
  not promote skills, and successful macro runs count as verified evidence.
- Noise/failure rules: timeouts, user stops, cancellation, network/DNS/offline
  failures, popups/ads, captcha/verification, rate limits/429 and transient
  errors are classified noise (no skill promotion).
- Promotion/draft/TTL/GC: new records are drafts when `SeenCount < 2`; draft TTL
  14 days (`DraftTtlDays`), established TTL 30 days (`EstablishedTtlDays`);
  `MinConfidence = 0.2`; caps `MaxSkills = 200`, `MaxReflections = 300`,
  `MaxFileBytes = 256 KB`; list caps: steps 30, tags 20, gotchas 20, examples
  10, slots 8, action steps 20. `RunGc` expires low-quality/stale records,
  dedupes by intent/template, merges duplicates and enforces caps.
- Generic candidate playbook: `BuildToolHint` includes the baseline candidate
  playbook (call `set_candidates` before trying items from a list; work only on
  the active candidate; verify each attempt then call `candidate_result`; move
  to the returned next candidate on failed/blocked/skipped; never retry a failed
  candidate; stop on success or exhaustion; when trying one site's search
  results/options, call `set_candidates` with `scope='push'` for a nested `push`
  sub-list — the current list stays the parent, and the parent restored on
  exhaustion means an exhausted sub-list returns to the parent list
  automatically). The site-agnostic
  `generic.candidate_backtrack` record (canonical `set_candidates`/active
  attempt/`candidate_result` steps, no site/anime/bookmark entities) is promoted
  only on a verified success whose action trace has `set_candidates`, at least
  one failed/blocked/skipped `candidate_result` transition, and a later
  `candidate_result` success; failures/timeouts never promote it, and repeats
  merge under the same template key. Retrieval injects it when
  `HasCandidateLoopCues` matches list/fallback cues (for example "from my
  list"/"from my bookmarks"/"from my bookmark list", "options", "alternative",
  "try each", "one by one", "if not", "candidates", "fallback") alongside at
  most one site-specific skill.
- Task memory: the task's candidate ledger and page history are prepended
  idempotently to every successful tool result (the `PrependTaskPageHistory`
  prefix; a result already carrying it is left unchanged) so the bounded task
  memory survives result truncation and context compaction even when no
  reusable skill is promoted.
- Retrieval/injection: template-aware matching (verb + object class + optional
  site/context) with slot extraction from the current request; generic request
  words that are part of a template (`play`, `playlist`) may match a template,
  while the earlier distinctive-token rule prevents unrelated skills from
  matching. At most one primary skill plus reflections; injection text contains
  the procedure with placeholders and current slot values, capped at
  `MaxInjectedChars = 1500`.
- Legacy files with specific `IntentKey`s load without error (JSON defaults /
  case-insensitive); they are ignored for generic injection unless safely
  normalizable.
- What retries can/cannot improve: retries and reflections can capture
  recovery strategies (e.g. wait/re-observe, alternate UI path) for similar
  template requests; they cannot fix site-side blockers (captcha, ads, offline,
  auth, missing content) — those stay noise and should not be retried blindly.
- Relation to macros: macros are deterministic and need no training; when a
  macro ran successfully in a task, it is the preferred ActionStep recorded in
  generic skills (e.g. `open_bookmark`/`play_playlist`), and skill hints never
  override macros' confirmation or safety guards.
- Bookmark-site skills: bookmark-site tasks (e.g. "from my list of bookmark
  sites, search and play ...") derive the generic template
  `bookmark_sites.<verb>_<object>` (for example
  `bookmark_sites.play_episode`): `HasBookmarkSiteCues` overrides the
  host-derived site token, prefers a `play`/`watch` verb, drops
  bookmark/site/play noise from slot examples (`episode_name` example = the
  title, e.g. `mushoku tensei`), merges repeated successes, and retrieval
  matches later requests like `search and play <title> episode 1` without
  bookmark words.
- Final verification evidence: `candidate_result(status='success')` counts as
  verified final evidence; passive observations (`wait`, `screenshot`,
  `screenshot_blocks`, `mouse_move`) never clear a passed final verification
  (errors still do); dropped outcomes log
  `[app] training: dropped noisy failure (<reason>)` with reason
  `stopped`/`timeout`/`engine-error`/`failed-step`/`paused`/`hard-failed`/`unverified`.
- Action trace and skill steps: the action trace keeps up to 48 steps and skill
  `ActionSteps` skip `set_plan`, `update_plan`, `screenshot`, `screenshot_blocks`,
  `wait`, `mouse_move` so the final `candidate_result` survives.
- Retrieval logging: retrieval logs
  `[app] training: no skill matched for request` when nothing matched.
- Skill self-improvement: `ExecutionSteps` = recorded trace length;
  `BestExecutionSteps` is the lowest verified step count seen; a verified
  success with fewer steps replaces `ActionSteps`/`Steps`/`Verifier` (not a
  union), increments `ImprovementCount`, updates `LastImprovedUtc`, and logs
  `[app] training: improved skill <key> (steps <old> -> <new>)`; equal/longer
  runs never replace or merge into the best routine (they only fill it when
  empty); legacy outcomes with `ExecutionSteps = 0` keep the additive merge.
- One-shot readiness: `BestStreak` increments on verified successes matching
  the best step count (an improved run resets it to 1, a longer run resets it
  to 0, and a matching failure resets `BestStreak` and `OneShotReady` while
  keeping the best routine); reaching `OneShotStreak = 2` sets `OneShotReady`
  and logs `[app] training: one-shot ready <key> (best N step(s), streak N)`;
  injection leads with `One-shot routine (verified xN, best N step(s), streak N): execute these steps directly in order without re-planning or exploring; verify each step and finish.`
  (otherwise `Best verified routine: N step(s), improved M time(s).`).
- Macro evidence: successful `run_macro` runs count as verified training
  evidence; failed or unknown macros do not.
- Self-training mode: Services/TrainingCurriculum.cs defines 15 generic drills (Web/Browser/Media/Mail/Files/Settings/Reminders/Productivity; slots resolved by TrainingDrill.BuildRequest; Safe vs Changes tier). SelfTrainingRunner runs them sequentially (skip-mastered via TrainingIntegration.RetrieveForRequest OneShotReady, change drills only with the opt-in flag, stops after 2 consecutive failures), records attempts in SelfTrainingProgressStore (<Training>/SelfTraining/progress.json) and runs each drill through SelfTrainingExecutor's private ChatController with SelfTrainingAutoApprove (auto-approves non-alwaysAsk actions except Run command, Delete file, Lock workstation, Delete reminder, Move window, Set window state, Set volume, Set mute, Media control, Video fullscreen; logs "auto-approved (self-training mode)"). Verified drills promote/merge skills into the same generic store. Entry points: Settings -> Self-training (Start/Stop, Skip mastered skills, Allow change-making drills) and /train [status|start|stop] (desktop chat only).

---

## 7. Human-task coverage matrix

Statuses: `covered` (direct tools), `macro-covered` (deterministic macro),
`gap -> deferred` (not implemented; reason + suggested next tool).

| Human task area | Tool(s) / macro(s) | Status |
| --- | --- | --- |
| Web search / news / current info | `web_search`, `web_fetch`, `news_brief` | covered / macro-covered |
| Bookmarks / history lookup and open | `list_bookmarks`, `list_history`, `open_bookmark`, `open_history` | macro-covered |
| Bookmark site discovery / search candidates | `list_bookmark_sites`, `list_bookmarks`, `set_candidates` | macro-covered |
| Playlists and media playback | `play_playlist` (`play_youtube_playlist`), `open_url`, `click_at`, `media_control`, `video_fullscreen`, `screenshot` | macro-covered |
| General web navigation | `open_url`, `click_at`, `type_text`, `key_press`, `scroll_at`, `browser_back`, `browser_forward`, `wait` | covered |
| Files: list/find/search/read/info | `list_directory`, `find_files`, `search_text_files`, `read_text_file`, `get_file_info` | covered |
| Files: write/edit/append/copy/move/delete/create folder | `write_text_file`, `edit_text_file`, `append_text_file`, `copy_file`, `move_file`, `delete_file`, `create_directory` | covered |
| File download / open with default app | `download_file`, `open_file` | covered |
| Common folders (Recycle Bin/Downloads/profile) | `open_recycle_bin`, `open_downloads_folder`, `open_user_folder` (plus `open_file` on a path) | macro-covered |
| Apps, processes, commands | `open_application`, `list_processes`, `run_command`, `system_info` | covered |
| Windows / monitors / fullscreen | `list_windows`, `app_monitor`, `activate_window`, `move_window`, `set_window_state`, `display_info`, `video_fullscreen` | covered |
| Vision / mouse / keyboard / clipboard / notifications | `screenshot`, `screenshot_blocks`, `mouse_move`, `click_at`, `scroll_at`, `type_text`, `key_press`, `wait`, `clipboard_copy`, `clipboard_read`, `notification_show` | covered / macro-covered |
| Image generation (provider-agnostic: ComfyUI / OpenAI-compatible / Gemini) | `generate_image` | covered |
| Audio and media controls | `get_volume`, `set_volume`, `set_mute`, `media_control` | covered |
| Windows settings (display/sound/bluetooth/network/notifications/apps/about/update/privacy/time-language) | `open_settings_page` | macro-covered |
| Power / lock workstation | `lock_workstation`; sleep/shutdown/restart: gap -> deferred (destructive system-wide actions are not default tools; use `run_command` with explicit confirmation if truly required). Suggested next tool: guarded `power_action` macro with always-ask | macro-covered / gap -> deferred |
| Reminders | `reminder_create`, `reminder_list`, `reminder_delete`, `notification_show` | macro-covered |
| Self-training (generic common computer skills, searched/played/opened and verified by the agent) | TrainingCurriculum.DefaultDrills via /train or Settings -> Self-training (SelfTrainingRunner/SelfTrainingExecutor) | covered |
| Alarms (repeating daily/weekly) | gap -> deferred (reminders are one-shot scheduled toasts only; no recurrence or alarm clock model). Suggested next tool: optional recurrence field on `reminder_create` | gap -> deferred |
| Calendar events | gap -> deferred (no calendar/account integration or credentials store; reminder is a local scheduled task only). Suggested next tool: provider-specific calendar macro via an authenticated web flow or a local ICS file tool | gap -> deferred |
| Notes | `write_text_file`, `append_text_file`, `edit_text_file`, `read_text_file` | covered (local files) |
| Notes app integration (OneNote/Notion/Obsidian sync) | gap -> deferred (no app-specific API/auth; can open the app/web and type with confirmation). Suggested next tool: notes-folder macro with configurable path | gap -> deferred |
| Email / messaging | gap -> deferred (sending messages/email is high-risk and needs account auth; not offered as a default tool). Suggested next tool: `open_url` to webmail with confirmation, or a provider-scoped compose macro after explicit opt-in | gap -> deferred |
| Bluetooth pairing / Wi-Fi connect | `open_settings_page` opens the page; actual pairing/credential entry is not automated: gap -> deferred (security/credential prompts; user handles the dialog). Suggested next tool: `set_bluetooth`/`wifi_connect` only with explicit opt-in and credential handling | gap -> deferred (settings page macro-covered) |
| Training memory lookup | `search_training` | covered |
| Macro discovery / execution | `list_macros`, `run_macro` | covered |

No destructive/system-wide actions (shutdown/restart/format/registry edits) are
default tools; they remain intentionally deferred and require explicit
`run_command` confirmation if ever used.
