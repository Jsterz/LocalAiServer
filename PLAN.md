# Local AI Server v0.3 — Implementation Plan

## Objective

Produce a reliable v0.3 Windows x64 release with a truly cleanable build-output layout, one compressed self-contained executable, the new quick-chat hotkey and export names, safer browser automation, and a shorter user-focused README.

## Current-state findings

- **Clean:** `LocalAiServer.csproj` currently has a custom `CleanConfigurationOutput` target that deliberately preserves `AiModels`, `Resources`, `LocalAiServer.json*` and logs. `BuildConfigurationTests.cs` enforces that preservation. This conflicts with the new requirement that `bin\Debug` or `bin\Release` be completely empty after Clean.
- **Release:** Release currently publishes a single **framework-dependent** executable (`SelfContained=false`) and therefore requires the .NET 10 Desktop Runtime. Compression is not enabled. The app version is `0.2.0`; `AppInfo.VersionText` derives the About/menu text from that value.
- **Hotkey:** The current default is `Ctrl+Win+Tab`, with migration from `Ctrl+Shift+S`. Hotkey parsing/display is centralized in `HotkeyGesture.cs`; Restore defaults also mentions the old combination.
- **Exports:** Chat export already defaults to `LocalAiServer-chat.txt`. Both server-log export dialogs default to `LocalAiServer.log`; diagnostics also refer to that name.
- **README:** It is detailed and implementation-oriented (roughly 2,700 words), duplicates some behavior notes, and currently documents the .NET runtime requirement and data-preserving Clean behavior.
- **Live test:** YouTube playlist playback eventually succeeded, although it also needed recovery from an incorrect click. The bookmark search task mixed automation failures with genuine external-site failures.
- **Existing browser safeguards:** The source already contains address-bar conflict checks, post-type readback, crop tracking, browser-chrome guards, task-tab history, and retry guards. The implementation work is to close their concrete fail-open/weak-verification paths, not to assume no safeguards exist or replace the whole computer-use stack.

### Log evidence for the browser-agent work

- On 9anime, a click returned `changed=false`, but `type_text(submit=True)` still ran and navigated to a search title (`LocalAiServer.log`, lines 142–151).
- On Aniwave, several clicks returned `changed=false` before text was submitted without navigation (lines 170–193). Guessed `/filter?keyword=...` navigation did not produce the intended result (lines 226–229). A later attempt required a separate Enter key before results appeared (lines 260–269).
- Browser-chrome clicks were refused in some cases (lines 203 and 401), but the observed behavior shows that focus/target validation is not consistently preventing address-bar input.
- KickAssAnime and Kissanime included repeated unchanged clicks and typing with `changed=false`; guessed filter URLs produced an error or no verified navigation.
- Not every failure is an app bug: HiAnime was explicitly security-blocked, KickAssAnime returned a site error, and Kissanime ultimately returned Cloudflare 523. These must be reported as site/security failures rather than as proof that the title is unavailable.
- The final plan was marked blocked and its context compacted/reset (lines 460–475).

## Important Clean behavior decision

The requested empty-folder result means Clean will delete **everything** below the active app configuration folder, including any settings, exported/runtime logs, `AiModels`, or `Resources` that a user placed there. Only `bin\Debug` or `bin\Release` itself will remain.

Before testing this behavior, stop the app/engine and move any valuable runtime data out of the build folders or use a disposable copy of the repository. Do not run the first verification against the only copy of a model or settings file.

## Work items

### 1. Make Visual Studio Clean leave one empty configuration folder

**Files:** `LocalAiServer.csproj`, `LocalAiServer.Tests/BuildConfigurationTests.cs`, `README.md`

1. Replace the preservation-based `CleanConfigurationOutput` target with a guarded target that runs after Clean for both configurations.
2. Resolve the target only to `$(MSBuildProjectDirectory)\bin\$(Configuration)`; reject an empty/unexpected root so a property-expansion mistake cannot delete a broader directory.
3. Delete all descendant files and recursively remove all child directories, including the normal TFM folder, Release `_build`, publish output, and any runtime folders. Do not carry over the current exclusion lists.
4. Keep or recreate `bin\$(Configuration)` itself after cleanup, so the postcondition is an existing directory with zero files and zero subdirectories.
5. Replace the XML contract tests that currently require preservation with tests that require:
   - the target hooks `Clean` in every configuration;
   - deletion covers the entire configuration tree without runtime-data exclusions;
   - recursive child-directory removal is included;
   - no task removes an unrelated path;
   - the configuration root is explicitly retained/recreated.
6. Verify through **Visual Studio → Build → Clean Solution**, once with Debug selected and once with Release selected. Check with `Get-ChildItem -Force` that the selected `bin\Debug`/`bin\Release` exists and is empty. Confirm the other configuration was not unexpectedly removed by that configuration's Clean.
7. Document the destructive empty-folder semantics in the README's short developer/build note.

### 2. Publish v0.3 as one compressed self-contained executable

**Files:** `LocalAiServer.csproj`, `AppInfo.cs`, `MainWindow.xaml`, `LocalAiServer.Tests/BuildConfigurationTests.cs`, `README.md`

1. Change `<Version>` to `0.3.0`; keep `AppInfo.VersionText` derived from the assembly so About and the menu display **v0.3**. Update static XAML/design-time version text and relevant examples from v0.2.
2. In the Release property group, retain `RuntimeIdentifier=win-x64` and `PublishSingleFile=true`, but set:
   - `SelfContained=true`;
   - `EnableCompressionInSingleFile=true`.
3. Retain native-library bundling/extraction required by the existing single-file setup. Do not add trimming or ReadyToRun: neither was requested and trimming would add unnecessary WPF compatibility risk.
4. Keep intermediate Release output under `bin\Release\_build` and the distributable publish at `bin\Release\LocalAiServer.exe`. Update all project comments that currently describe a framework-dependent build.
5. Add build-configuration tests for version `0.3.0`, Release self-containment, single-file publishing, compression, and the output location.
6. Build/publish Release and verify that the publish folder contains the executable without a required accompanying .NET runtime DLL set, `.deps.json`, or `.runtimeconfig.json`.
7. Smoke-test the exact published file from a folder containing only `LocalAiServer.exe`, ideally on a clean Windows x64 VM with no .NET 10 SDK or Desktop Runtime. Confirm startup, About **v0.3**, chat/settings initialization, and read-aloud initialization (`System.Speech`) so bundled dependencies are exercised.

### 3. Change the default quick-chat hotkey to <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>&#96;</kbd>

**Files:** `Models/AppSettings.cs`, `Services/HotkeyGesture.cs`, `Services/GlobalHotkeyService.cs`, `Services/SettingsService.cs`, `MainWindow.xaml.cs`, `README.md`, new hotkey tests

1. Use WPF's backtick key (`Key.OemTilde`, mapped by `KeyInterop` to the OEM-3 virtual key) for registration. Store a canonical value such as `Ctrl+Shift+OemTilde`, while displaying <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>&#96;</kbd> to the user.
2. Change both default initializers (`HotkeyGesture.DefaultGesture` and `AppSettings.QuickChatHotkey`) and update the Restore-defaults confirmation and invalid-gesture example.
3. Add display formatting so `OemTilde` appears as a backtick keycap rather than `OemTilde`. Accept a literal backtick as a parsing alias as well, so hand-edited settings using the displayed combination work.
4. Migrate settings that still match either previous stock default (`Ctrl+Shift+S` or `Ctrl+Win+Tab`) to the new stock default. Preserve an explicitly disabled hotkey and unrelated custom combinations.
5. Add tests for default parity, parsing, modifier/key mapping, display text, round-tripping, both legacy-default migrations, and preservation of disabled/custom values.
6. Manually register the hotkey with the main window visible and minimized to tray. Verify one press toggles Quick Chat, the Settings keycaps show the backtick, capture/reassignment still works, and Restore defaults returns to the new combination. If Windows/another app owns the combination, retain the existing error-and-tray fallback.

### 4. Standardize chat/system export filenames

**Files:** `AppInfo.cs`, `ChatView.xaml.cs`, `MainWindow.xaml.cs`, `StatusWindow.cs`, `StatusView.xaml.cs`, `README.md`, optionally a small `AppInfoTests.cs`

1. Define shared constants for the two defaults to prevent the main and pop-out windows drifting apart:
   - `LocalAiServer-chat.txt` (chat transcript);
   - `LocalAiServer-system.log` (app/server/system log).
2. Use the chat constant in the existing chat Save dialog; its current visible filename is already correct.
3. Use the system constant in both server-log Save dialogs and update the diagnostics lookup/label that currently references `LocalAiServer.log`.
4. Leave `startup-error.log` unchanged; it is a separate startup-crash artifact, not the requested exported system log.
5. Verify the default name and extension in all three Save dialogs and confirm exported content remains unchanged. Update README references.

### 5. Harden browser search, clicking, focus, and recovery

**Files:** `Services/PcTools.cs`, `Services/PcTools.Agent.cs`, `Services/BrowserPageInfo.cs`, `Services/ChatClient.cs`, `Services/ChatController.cs`, `ConfirmDialog.cs`, and new focused browser-tool tests

#### 5.1 Replace pixel/title inference with factual action outcomes

1. Treat `changed`, `navigated`, and `settled` as observational hints only. The current 96×54 screen fingerprint can miss a caret, focus outline, small search field, or same-title SPA result; animation/ads can also create unrelated change.
2. Extend `ToolResult` minimally with structured state such as `InputApplied`, `SubmitAttempted`, `SubmitBlocked`, tri-state `AddressMatch`, `FocusKind`, and a screenshot `ViewId`. Keep existing display fields for compatibility, but make `ChatClient` verification/progress and retry decisions consume the semantic state.
3. In `TypeTextAndObserveAsync`, capture a new post-type/pre-Enter baseline after successful field readback. Pixel changes from typing alone must never verify submission. A blocked Enter must never reset progress/retry guards, even if the screen changed.
4. Use the target browser window/tab for observation instead of the foreground window title. A foreground switch is not navigation, and an unchanged title does not prove that a same-title search or SPA navigation failed.
5. Add structured diagnostic logging for target HWND/tab identity, view ID, focus kind, exact/redirect/unknown address classification, input/submit status, and final semantic verification. Log value length/match rather than sensitive field contents.

#### 5.2 Verify complete URLs without optimistic fallbacks

1. Replace the host-only fallback comparisons in `TryNavigateTaskTabAsync` and `VerifyOpenedUrlAsync` with the same normalized full-URI comparison used by `BrowserPageInfo.WriteAddressBar`. A stale same-host path/query must not pass readback or have Enter pressed.
2. Keep exact requested URL, observed final URL after redirects, same-host relationship, and unreadable address as separate states. Redirects may be accepted only from the actual observed final URI and must not be described as an exact requested-URL match.
3. Remove the `match != false` optimism for unknown addresses. Never substitute `requestedUri` for an unreadable observed URI, save it as `_taskTabUri`, or use it as visited-page evidence.
4. Determine navigation from before/after full URIs within the verified selected tab. This must recognize same-host path/query navigation even when the title is unchanged, without treating title-only or pixel-only changes as proof.

#### 5.3 Make site-search focus and input fail safely

1. Add an explicit typing intent such as `target="page_field"|"address_bar"|"any"`, defaulting to `any` for backward compatibility. Site search uses `page_field`; deliberate browser web search may use `address_bar`.
2. Close the current fail-open branches in `BrowserTextInputConflictAsync` and `CheckBrowserTextAfterTypingAsync`: for a page-field site search, require a readable `PageField` immediately before typing and again immediately before Enter. `AddressBar`, `Page`, `Unknown`, or empty/unreadable field state must return a recovery result rather than blindly typing/submitting.
3. Prefer UIA `ValuePattern.SetValue` plus exact readback when available. For keyboard fallback, deliberately select existing content, type in bounded chunks, and verify exact field equality—not `Contains`, which can accept stale-plus-new text. Stop after one bounded correction attempt.
4. Report partial `SendInput` insertion counts and preserve the actual field state for recovery. Never describe partial input as atomic success or blindly retry it in a way that duplicates text.
5. Capture the intended browser target before confirmation, reactivate it after approval, and repeat focus validation immediately before input. `ConfirmDialog.Ask`/first-action approval must not leave typing or keys going to the chat/owner window.

#### 5.4 Bind clicks to a fresh view and the selected task tab

1. Check `SetCursorPos` and read back the cursor before click/scroll dispatch. If placement fails, send no mouse input and return the actual error rather than clicking at the old cursor position.
2. Return a `view_id` with every screenshot/action image and associate it with region, crop, window handle, task epoch, and selected-tab identity. `click_at` must consume that identity and reject stale/ambiguous coordinates instead of silently reusing the latest mutable crop.
3. Store the selected tab's UIA runtime ID at adoption and validate it before input. Do not re-adopt a different selected tab merely because it has a previously visited host; same-host redirects may update the URI only inside that verified tab.
4. Use explicit new-tab flags for known browsers on initial task-tab creation rather than relying on shell defaults.
5. Strengthen chrome detection with UIA point/ancestor classification where possible: permit page document/content, reject tab/address/bookmark controls, and treat unknown targets in the top chrome band conservatively. Invalidate inferred/cached page bounds on window or layout changes.

#### 5.5 Make recovery instructions consistent and bounded

1. Establish one canonical bookmark-search workflow in `ChatClient`: `list_bookmarks` → open the chosen bookmark → fresh view → click visible page search field → verified page-field focus → exact query replacement → one submit → verified results state. Remove the contradictory instruction to open the bookmarks menu/folder.
2. Align `key_press`/Ctrl+L documentation with explicit address-bar intent, and make crop documentation match actual `view_id` behavior.
3. Use the site's visible search UI rather than inventing `/filter?keyword=...` routes. Only follow a URL pattern actually observed from that site.
4. Explain that `changed=false` is not proof of failure and title stability is not proof of no navigation. Require target-specific evidence before declaring a field focused, a query submitted, or results found.
5. Do not let an arbitrary screenshot, wait, window listing, or plan update prove the preceding search. Allow those observations for recovery while retaining the action's unverified state until target-specific evidence exists.
6. Count only actually dispatched attempts in duplicate/near-duplicate guards; refused/denied actions must not consume retry budget. Bound repeated focus/click correction, then recapture, restore the last known-good page, or report blocked instead of wandering through tabs.
7. Distinguish **verified no results**, **automation/focus failure**, **site error/outage**, and **security block**. Never conclude that a title is unavailable when its site search was not successfully performed, and keep playback steps incomplete until the intended episode is visibly playing.
8. Keep the current screenshot/UI Automation architecture; do not introduce Playwright/Selenium or a browser-specific debugging dependency.

#### Browser-agent tests

- Add pure unit tests with fake UIA, input, frame, and tab providers; `InternalsVisibleTo` already permits testing internal helpers without desktop input.
- **URL/outcome cases:** stale same-host path/query rejected; exact URL, allowed redirect, wrong page, and unknown address distinguished; unknown readback cannot mutate task URI; same-title path/SPA behavior is not inferred from title alone; typing-only changes and blocked submits cannot verify progress.
- **Typing cases:** AddressBar, Page, Unknown, empty PageField, truncated text, and stale-plus-new text cannot submit a site query; exact PageField text submits once; partial input is reported without blind retry; first-action confirmation restores and revalidates the intended target.
- **Click/view cases:** failed cursor placement sends zero clicks; older crop/view IDs are rejected; identical normalized coordinates in different crops are distinguished; refused actions do not count as dispatched attempts; page controls remain clickable while address/bookmark controls are refused; selected-tab mismatch is refused even on the same host.
- **Prompt contracts:** no contradictory bookmark-menu workflow, crop wording matches implementation, and address-bar guidance matches typing guards.
- Add focused Windows integration coverage with a dedicated browser/profile and local pages for a tiny search field, same-title delayed SPA results, wrong same-host URL readback, dropped characters, stale crop clicks, confirmation focus, and negative multi-monitor origins.
- Repeat the manual YouTube playlist scenario as a regression check with continuous video animation.
- Repeat a bookmark/search/playback scenario on a known-working site. Confirm the exact query appears in the site's own field, the address bar is not used as a fallback, the intended result is clicked, and playback is verified. Deliberately move focus to the address bar once and verify safe refusal/recovery.
- Exercise an unavailable/error/security-blocked site and verify the final response names that condition accurately instead of claiming the content does not exist. Do not make automated tests depend on live bookmark sites, ads, or Cloudflare.

### 6. Rewrite the README for end users

**File:** `README.md`

1. Lead with what the app does and a short Windows x64 quick start. State clearly that the v0.3 executable is self-contained: **no .NET SDK or .NET Desktop Runtime installation is required**.
2. Use two simple setup paths:
   - **Local AI:** install one supported engine, place/select a model, press **Start**, then chat. Keep engine-specific prerequisites in a compact section and point to the app's About instructions for detail.
   - **Remote API:** choose Remote API in Settings, select/enter provider, API key and model, then chat without Start.
3. Add a short everyday-use section for chat, image/file attachments, Quick Chat (<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>&#96;</kbd>), confirmations, tray controls, logs/exports, and the new filenames.
4. Retain concise but prominent safety notes for PC-control confirmations, remote-provider data sharing, unauthenticated LAN chat/READ-this-PC exposure, and firewall/loopback behavior.
5. Consolidate advanced material into a small troubleshooting/build section. Remove duplicated implementation details, internal token/context accounting, exhaustive tool tables, and notes that are already explained clearly in the app.
6. Update every affected statement: self-contained packaging, v0.3, hotkey, system-log name, and Clean deleting all content under the selected configuration folder.
7. Check headings, links, keyboard formatting, command examples, and all folder/file names against the implemented behavior.

## Verification and delivery order

1. Stop the app/engine and safeguard any user data under `bin` before Clean testing.
2. Implement code and unit/contract tests; run the full test suite in Debug and Release.
3. Build Debug, perform Visual Studio Clean Solution, and verify `bin\Debug` exists and is empty.
4. Build Release, perform Visual Studio Clean Solution, and verify `bin\Release` exists and is empty.
5. Rebuild/publish Release **after the Clean checks** so the final `bin\Release\LocalAiServer.exe` exists for delivery. Verify the single-file/self-contained/compressed properties and clean-machine smoke test.
6. Run hotkey/export UI checks and the controlled browser-agent regression tests; then perform the best-effort live bookmark test.
7. Review `git diff --check`, the complete diff, and `git status --short`. Ensure no logs, settings, models, test results, or build output are added to source control and that only intended files changed.

## Acceptance checklist

- [ ] Debug Clean leaves an existing, completely empty `bin\Debug` folder.
- [ ] Release Clean leaves an existing, completely empty `bin\Release` folder.
- [ ] A subsequent Release build produces `bin\Release\LocalAiServer.exe` as a compressed, self-contained, single-file Windows x64 app.
- [ ] The published app runs without a .NET SDK/Desktop Runtime and displays **v0.3**.
- [ ] Fresh/default settings use and display <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>&#96;</kbd>; old stock defaults migrate and custom/disabled choices survive.
- [ ] Chat export defaults to `LocalAiServer-chat.txt`; both system-log exports default to `LocalAiServer-system.log`.
- [ ] Site-search typing requires confirmed page-field focus and exact readback; unknown/document/address-bar focus cannot blindly submit, while deliberate address-bar searches remain explicitly supported.
- [ ] URL verification distinguishes exact matches, observed redirects, wrong same-host pages, and unknown addresses; unknown readback cannot corrupt task-tab state.
- [ ] Stale screenshot/crop views and selected-tab mismatches refuse input; cursor-placement failures dispatch no click.
- [ ] Pixel/title changes alone cannot verify typing, submission, navigation, or task progress; blocked actions never reset retry/progress guards.
- [ ] The agent no longer invents site search routes or reports unperformed searches as “no results,” and recovery avoids repeated blind clicking.
- [ ] YouTube playback still works; a working bookmark search can reach verified playback, while outages/security blocks are reported honestly.
- [ ] README is substantially simpler and matches v0.3 behavior, including safety and Clean warnings.
- [ ] All automated tests pass, final manual checks are recorded, and the git worktree contains only intended source/document changes.
