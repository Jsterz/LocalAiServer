# PLAN.md — LocalAiServer changes

Source of request: user-described changes + UI image reference, informed by
`LocalAiServer-chat.txt` and `LocalAiServer-system.log` (exported 2026-12-16).
Repository: `C:\Users\J_ste\source\repos\LocalAiServer` (WPF/.NET, single solution).

> We are in **Plan mode**: this file only documents the plan. No source files are
> modified here. Implementation happens in a separate step after the plan is
> agreed.

---

## Item 1 — Settings "Restore defaults" dialog: add "Everything", split "Approve" vs "Everything"

### Current behavior
`SettingsPanel` has a "⟳ Restore defaults" button (`MainWindow.xaml:761`) that calls
`RestoreDefaults_Click` (`MainWindow.xaml.cs:2652`). It opens `ConfirmDialog.Ask(...)` with two
buttons:
- "Deny (Esc)" → cancel
- "Allow (Enter)" → **full reset**: every setting (engine, models folder, port, context,
  temperature, max tokens, AI source/remote profile, system prompt, behavior checkboxes,
  quick-chat hotkey) **plus** all Windows permissions granted to the app (startup entry via
  `StartupManager.Apply` and every LocalAiServer Windows Firewall rule via
  `RemoveAppFirewallRulesElevated`, which raises a UAC admin prompt).

`ConfirmDialog` (`ConfirmDialog.cs`/`ConfirmDialog.xaml`) currently only knows `Allow`/`Deny`
and returns a plain `bool`. Enter = Allow, Esc = Deny (`ConfirmDialog.cs:49-65`).

### Desired behavior
Three buttons, in this left-to-right order:
- **Deny (Esc)** — cancel, nothing changes.
- **Everything** — full reset: all listed settings **and** all Windows permissions
  (startup entry + firewall rules, UAC prompt). This is what "Allow" does today.
- **Approve (Enter)** — settings-only reset: clear/restore the settings shown inside the
  settings window (shortcut/hotkey, system prompt, engine/models folder, port, context,
  temperature, max tokens, AI source, behavior checkboxes, etc.). Does **NOT** touch Windows
  permissions (no startup removal, no firewall-rule removal, no UAC prompt).

Default/primary action on **Enter = Approve** (settings only). "Everything" is mouse-only
(the destructive, permission-clearing option).

### Files to touch
- `ConfirmDialog.xaml` — add a third button "Everything" between Deny and Approve.
- `ConfirmDialog.cs` — change `Ask` to return an enum (`Deny` / `Approve` / `Everything`)
  instead of `bool`; keep `Window_PreviewKeyDown` mapping Enter→Approve, Esc→Deny.
- `MainWindow.xaml.cs:RestoreDefaults_Click` — branch on the returned value:
  - `Approve` → apply only `new AppSettings()` field copies that are pure settings (skip
    `RunAtStartup` permission change and skip `RemoveAppFirewallRulesElevated`).
  - `Everything` → current full behavior (settings + permissions + firewall UAC).
  - `Deny` → return early.

### Acceptance
- Clicking Restore defaults shows Deny / Everything / Approve.
- Approve (Enter) resets in-window settings only; no admin/firewall prompt appears.
- Everything resets settings AND clears permissions (UAC prompt for firewall rules).
- Dialog detail text makes the difference clear (mention permissions only for Everything).

---

## Item 2 — Menu button: slide left to expand, slide back right to disappear

### Current behavior
`MenuBtn_Click` (`MainWindow.xaml.cs:381`) toggles `MenuPanel.Visibility` between
`Visible` and `Collapsed` instantly — no animation. `CloseMenuAndSettings` (line 402)
collapses instantly too. The content panels (Settings/About/Status) already slide via a
`DoubleAnimation` on `Width` (0→`_sidePanelWidth` on show, `ActualWidth`→0 on hide), but the
menu panel itself just pops in/out.

### Desired behavior
- First click: menu panel **slides left to expand** (width animates 0 → 322, anchored to the
  right edge so it grows leftward).
- Second click (or clicking away / on a tab ✕): menu panel **slides back right to disappear**
  (width animates `ActualWidth` → 0), then `Visibility = Collapsed`.

### Files to touch
- `MainWindow.xaml.cs`:
  - `MenuBtn_Click` — when opening, run a show animation on `MenuPanel.Width` (0 →
    `MenuSidebarWidth`, EaseOut, ~180 ms) instead of just setting Visibility.
  - `CloseMenuAndSettings` / a new `HideMenuPanel(animate)` — when closing, run a hide
    animation (`ActualWidth` → 0, EaseIn, ~150 ms), then set `Visibility = Collapsed` in the
    `Completed` handler (mirroring `HideSettingsPanel`/`HideAboutPanel`/`HideStatusPanel`).
  - Add a `_menuAnimating` guard so a second click mid-animation cannot restart or conflict.

### Acceptance
- Opening the menu is a smooth leftward slide; closing slides it back right before it
  disappears. No instant pop-in/pop-out. Rapid repeated clicks don't break layout.

---

## Item 3 — Give the AI the PC tools it needs (from the logs: 2nd request went in circles)

### Evidence from the logs
`LocalAiServer-chat.txt` turn 2 ("search and play episode 1 of Konosuba") and
`LocalAiServer-system.log` lines ~106–760 show the agent looping:
- `type_text refused: wrong/unreadable browser field focus` (lines 157, 197, 281, 493, 603,
  754...) — the agent retypes into a field it cannot confirm is focused.
- `click_at refused: target not revalidated after confirmation` (lines 286, 339, 354, 402,
  739...) — coordinates go stale between confirmation and dispatch.
- It kept opening the wrong season/OVA, guessed URLs that 404'd, and cycled through sites
  instead of navigating back cleanly. It used `key_press: alt+Left` (browser back) implicitly
  but had no dedicated back/forward tool and no way to place the mouse precisely before
  clicking.

### Desired behavior — tools to add/expose so the AI can act "like a normal human"
1. **mouse move** — a dedicated `mouse_move(x, y)` tool (normalized screen coords) so the
   agent can position the cursor before clicking. Today only `click_at` exists (which jumps
   and clicks); there is no move-only tool.
2. **Browser back / forward** — explicit `browser_back` and `browser_forward` tools (the
   agent currently does back via `key_press alt+Left`, which works but is opaque and easy to
   misuse; a dedicated tool makes intent clear and revalidatable).
3. **Vision for precise placement** — ensure the agent always gets a fresh screenshot (and
   zoom/crop `crop_*` support for small targets) before `mouse_move`/`click_at`, so it can
   see exactly where the arrow will land. Screenshots/vision already exist
   (`PcTools`, `BrowserAutomation` view_id/crop system); the plan is to make them a required
   step before move/click and to add a small-target zoom path.
4. Keep the existing guards: `click_at`/`scroll_at`/input must be revalidated against the
   current task tab/view (already enforced in `BrowserAutomation`/`ChatController`), and
   `type_text` must refuse when field focus is unreadable (already enforced).

### Files to touch
- `BrowserAutomation.cs` — implement `mouse_move` (cursor placement via `SendInput`/`SetCursorPos`,
  with optional drag), and `browser_back`/`browser_forward` (or route through
  `key_press alt+Left/Right` with a named tool). Add revalidation of the task tab/view.
- `ChatController.cs` / `ChatClient.cs` (`PcToolDefinitions`) — add the new tool definitions
  (`mouse_move`, `browser_back`, `browser_forward`) so the desktop agent is offered them;
  add dispatch cases in `ExecuteToolAsync`.
- `PcTools.cs` — low-level input helpers for cursor movement if not already present.

### Acceptance
- Agent can move the mouse to a coordinate, inspect a fresh screenshot, then click.
- Agent has explicit back/forward browser tools and stops guessing URLs / looping.
- All input still requires a current `view_id` from a screenshot and is refused when the
  target tab changed ("target not revalidated").

---

## Item 4 — Web API / browser chat: read the "Resource" folder (read-only)

### Current state finding
`ResourceStore` (`Services/ResourceStore.cs`) is a single instance shared by desktop chat
(`_chatController`) and browser chat (`_webChat`, `MainWindow.xaml.cs:172`). The Resources
folder is indexed on server start (`MainWindow.xaml.cs:222-225`) and reloaded when the folder
setting changes (line 2637).

In `ChatClient.StreamBrowserChatAsync` (`Services/ChatClient.cs:842`):
- Resource tools **are** offered to the browser model when `_resources.Documents.Count > 0`
  (line 870: `browserTools.AddRange(ResourceToolDefinitions)`).
- `search_resources` / `read_resource` **are** executed directly in the browser tool switch
  (lines 916-928), **not** routed through the `readOnlyToolExecutor`, so they work in browser
  chat today without `AllowBrowserPcRead` (they are inherently read-only and confined to the
  Resources folder by `ResourceStore.ResolveFullPath`).
- Prompt-context injection (`BuildPromptContextAsync`) already happens for browser chat
  (`WebChatServer.HandleChatAsync` lines 619-633).

So the read-only Resource-folder access in browser chat already exists in the current code.
The plan item is to **verify it end-to-end via the web API** (open `http://<LAN IP>:<port>`,
confirm `search_resources`/`read_resource` are offered and return folder content, confirm no
write tools are offered), and harden/guard it so it cannot be extended to write. If a gap is
found (e.g., resources not indexed for the browser path), close it by ensuring the shared
`_resources` snapshot is populated before browser tool definitions are built.

### Files to touch
- `Services/WebChatServer.cs` — confirm resource context + tool definitions are passed (likely
  no change; verification item).
- `Services/ChatClient.cs` — confirm `search_resources`/`read_resource` remain in the browser
  tool list and execution switch (no change expected).
- `Services/ResourceStore.cs` — confirm reads stay confined to the Resources folder (already
  enforced via `ResolveFullPath` symlink/junction checks); no change expected.
- Add a manual test: place `txt`/`md`/`pdf` in the Resources folder, open browser chat, ask a
  question answerable only from that file, confirm `search_resources` + `read_resource` are
  used and the answer comes from the file.

### Acceptance
- Browser chat can read the Resources folder via `search_resources`/`read_resource` (read-only).
- No write/edit/delete/download/open/run/click tools are offered in browser chat.
- Verified via the web API URL from a browser on the LAN.

---

## Implementation order (suggested)

1. Item 1 (ConfirmDialog + RestoreDefaults) — isolated UI/settings change.
2. Item 2 (Menu slide animation) — isolated UI/animation change.
3. Item 4 (Browser chat Resource folder verification/test) — low risk, mostly verification.
4. Item 3 (mouse_move, back/forward, vision guards) — most involved; new tools + dispatch +
   revalidation, highest test burden.

## Testing notes (from logs)
- Reproduce the Konosuba loop scenario after Item 3 to confirm the agent no longer circles:
  it should use `search_resources`/`read_resource` where relevant, explicit back/forward, and
  `mouse_move` + `click_at` with fresh screenshots instead of blindly retyping.
- Confirm `type_text` still refuses on unreadable focus and `click_at` refuses stale
  `view_id`s (the two dominant refusal reasons in the log).
