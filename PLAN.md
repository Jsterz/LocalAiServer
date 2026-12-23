# Plan: LocalAiServer cleanup — bug fixes, dead-code removal, no behavior changes

## Context

- Stack: modern .NET — `net10.0-windows` WPF app (`UseWPF` + `UseWindowsForms` for the tray), `Nullable` enabled, `ImplicitUsings` disabled, single PackageReference `System.Speech 10.0.0`. Solution file: `LocalAiServer.slnx` (app + `LocalAiServer.Tests` xunit project).
- Conventions: code-behind windows/usercontrols (no MVVM framework, no DI/MEF). `Services/ChatController` is the chat view-model and implements `INotifyPropertyChanged`; themes are applied at runtime by `Services/ThemeManager` over the brush keys in `App.xaml` (all brushes listed there are palette keys in `Services/ThemeCatalog.cs`, lines 131–260). `[assembly: InternalsVisibleTo("LocalAiServer.Tests")]` is set in `AssemblyInfo.cs`.
- Build/test commands (verify in Debug; a Release build additionally publishes a single-file exe — do not use it for verification):
  - `dotnet build C:\GitHub\LocalAiServer\LocalAiServer.slnx -c Debug`
  - `dotnet test C:\GitHub\LocalAiServer\LocalAiServer.slnx -c Debug` (xunit; ~39 test files, all currently expected to pass)
- Build status: not verified by the planner (shell access was unavailable). Existing `bin\Release\LocalAiServer.exe`, test suite, and fresh `obj` artifacts indicate a buildable project. Assumption: the Debug build succeeds. If the very first preflight `dotnet build` fails, STOP and report the errors to the user instead of continuing with any slice.
- Audit conclusions (all verified with grep/reads): the codebase is otherwise clean — all `async void` are UI event handlers, timers are stopped/disposed, event subscriptions are cleaned up, `ChatController`/`ChatMessage` raise PropertyChanged for every bound property, disposal chains in `App.OnExit`/`MainWindow.Closed` are complete, and the chat list already uses a virtualizing panel. Rejected as NOT bugs/NOT dead: quick-chat↔main `DraftText` mirroring (by design, shared draft), missing try/catch around `Chat_Drop` (`ChatController.AttachFile`/`TryAddImage` handle errors internally), the 4 theme-only brushes (used by `ThemeCatalog`), and an earlier report of "missing methods" `BuildHotkeyKeycaps`/`ApplyQuickChatHotkey` (both exist; defined at `MainWindow.xaml.cs:2892` and `:2972`).
- Standing UI constraints for EVERY slice: the app must look and behave the same except where fixing a confirmed bug. Do not change layout, panel order, styling, themes, colors, typography, margins, padding, sizes, control types or window behavior. XAML may only be edited to fix a bug or remove items confirmed unused. Do not reformat or reorder XAML or C#; make the smallest possible edits. No architecture rewrites, MVVM conversion, package upgrades, or style refactors.

## [x] Slice 1: Bug — LAN web-chat tool calls mutate desktop reply state off the UI thread
- Owner: backend
- Files: `Services/ChatController.cs` (edit), `LocalAiServer.Tests/ChatControllerTests.cs` (edit)
- Requirements:
  - Problem/evidence: `WebChatServer` invokes `ChatController.ExecuteBrowserReadToolAsync` (`MainWindow.xaml.cs:191` wires it as `readOnlyToolExecutor`) on its TCP background threads (`WebChatServer.cs:179`, `HandleChatAsync`). That method calls `ExecuteToolAsync` (`ChatController.cs:1860`), which unconditionally performs desktop-reply bookkeeping on the caller's thread: lines 1873–1882 set `_replyUsedTools = true`, `_lastToolBoundary = _streamTextLength`, `_hasToolBoundary = true`, and — while a desktop reply is streaming (`_currentAssistant` set at line 432, cleared at 693/881) — overwrites the desktop assistant bubble's bound text `_currentAssistant.Text = TrimToLatestSentences(_currentAssistant.Text)`. The `catch` block (lines 3009–3014) also calls `SetActionStatus(...)` (`:1543`), which writes `assistant.Status` on that same background thread. These cross-thread writes race the UI-thread streaming loop and can corrupt/garble the streaming bubble. `ExecuteBrowserReadToolAsync` saves/restores `_lastScreenshotRegion` and `_replyUsedTools` (1855–1866), but `_lastToolBoundary`/`_hasToolBoundary` are never restored, and the text trim/status write are not restoreable at all.
  - Fix (smallest change, desktop behavior identical): add an optional parameter to the internal method — `internal async Task<ToolResult> ExecuteToolAsync(ToolCall call, CancellationToken cancellationToken, bool recordDesktopReplyState = true)` — and guard the bookkeeping block (lines 1873–1882) and the `SetActionStatus(...)` call inside the catch with `if (recordDesktopReplyState)`. Keep the `_log(...)` lines in the catch unguarded. Keep `cancellationToken.ThrowIfCancellationRequested()` unguarded.
  - In `ExecuteBrowserReadToolAsync` (line 1860) pass `recordDesktopReplyState: false` to `ExecuteToolAsync`. Change nothing else in that method (save/restore stays as is).
  - Desktop call sites keep the default (`true`), so desktop streaming behavior is byte-for-byte unchanged.
  - Add test-only accessors next to the fields: `internal bool HasToolBoundaryForTest => _hasToolBoundary;` (nothing else exposed).
  - Regression tests in `LocalAiServer.Tests/ChatControllerTests.cs`, following its existing pattern (constructor helper at lines 21–28; enable PC reads via the injected `SettingsService` instance, e.g. `settingsService.Settings.AllowBrowserPcRead = true` before constructing the controller):
    1. `ExecuteBrowserReadToolAsync` with a read tool (e.g. `new ToolCall("call-1", "list_directory", "{\"path\":\".\"}")`) must leave `HasToolBoundaryForTest == false` afterwards (before the fix it became `true`), and must return a normal (non-"Error:") result.
    2. Plain `ExecuteToolAsync` with the same call must set `HasToolBoundaryForTest == true` (desktop path still records).
  - Do not touch any other member, thread, or ordering; no reformatting.
- Acceptance: `dotnet build C:\GitHub\LocalAiServer\LocalAiServer.slnx -c Debug` succeeds; `dotnet test C:\GitHub\LocalAiServer\LocalAiServer.slnx -c Debug` passes including the two new tests.
- Verify: reviewer + preflight
- Pause for user: yes (changes threading behavior). Hand-test: run the app, open `http://127.0.0.1:8081` (or from another LAN device), with Settings → Network Chat → "Allow network chat to READ this PC" ON: ask the web chat for a directory listing and a screenshot and confirm both work and return content; while a desktop reply is streaming, trigger a web-chat read tool and confirm the desktop bubble text is not corrupted; run one desktop task with tools and confirm action status lines still appear under the bubble. Check the Visual Studio Output window for binding errors.
  - Done: added `recordDesktopReplyState` gating to `ExecuteToolAsync`, lambda adapter at the desktop call site, `HasToolBoundaryForTest` accessor, 2 regression tests. Build 0 errors; 667 tests pass; reviewer PASS.

## [x] Slice 2: Bug — speech replies cannot be cancelled and overlap
- Owner: backend
- Files: `Services/ChatController.cs` (edit)
- Requirements:
  - Problem/evidence: `SpeakAssistantText` (`ChatController.cs:825–850`) runs blocking `synthesizer.Speak(spoken)` on a threadpool thread and `CancelSpeech` (`:852–855`, called from `SendAsync:407`, `Stop():821`, `Clear():869`, and the `SpeakReplies` setter) only calls `SpeakAsyncCancelAll()` — which cannot interrupt an in-progress blocking `Speak`. Result: Esc/Stop/new-message/turning Speak-replies off does not stop ongoing speech, and two utterances can play simultaneously.
  - Fix: keep `SpeakAssistantText`'s signature, trimming (4000-char cap at line 829), empty-string early return, preceding `CancelSpeech()` call, log message text, `finally` semantics (clear `_activeSynthesizer` via the existing `ReferenceEquals` guard, then dispose), and the fire-and-forget `_ =` pattern. Replace the blocking `Speak` with an awaited asynchronous speak on a background task:
    - Keep `Task.Run`, but make the lambda call a new private `async Task SpeakCoreAsync(string spoken)` method (or inline an async lambda) that: creates the `SpeechSynthesizer { Volume = 100, Rate = 0 }`, assigns `_activeSynthesizer` BEFORE starting speech, subscribes `SpeakCompleted += (_, _) => completed.TrySetResult();` (use `new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)`), calls `synthesizer.SpeakAsync(spoken)` (System.Speech's `SpeakAsync` returns a `Prompt`, not a `Task` — the event is required), then `await completed.Task;`.
    - Wrap everything in the existing try/catch/finally: catch logs the exact same message `"[app] Speak replies failed (no speech voice available?): " + ex.Message`; finally clears `_activeSynthesizer` when `ReferenceEquals` matches and disposes the synthesizer. `SpeakCompleted` fires for normal completion and cancellation, so a cancelled prompt releases the task and the synthesizer gets disposed.
  - Do not change `CancelSpeech`, `SpeakReplies` gating, `_activeSynthesizer`'s `volatile` declaration, or any UI code. No reformatting of untouched code.
- Acceptance: `dotnet build C:\GitHub\LocalAiServer\LocalAiServer.slnx -c Debug` succeeds and `dotnet test C:\GitHub\LocalAiServer\LocalAiServer.slnx -c Debug` passes (no new test — speech audio cannot be unit-tested deterministically).
- Verify: reviewer + preflight
- Pause for user: yes (changes threading behavior). Hand-test: turn on Speak replies, send a message → speech plays; press Esc mid-speech → speech stops (previously it kept talking); send another message while speaking → old speech stops and only the new one plays; toggle Speak replies off mid-speech → speech stops. Check the Visual Studio Output window for binding errors.
  - Done: new `SpeakCoreAsync` (SpeakAsync + SpeakCompleted TCS) replaces blocking `Speak`; cancel/overlap now works. Build 0 errors; 667 tests pass; reviewer PASS.

## [x] Slice 3: Dead code — remove 4 unused design tokens from App.xaml
- Owner: frontend
- Files: `App.xaml` (edit)
- Requirements:
  - Repeat the standing UI constraints from Context (verbatim is fine).
  - Evidence: `App.xaml` defines `<sys:Double x:Key="InputCornerRadius">` (line 74), `<Thickness x:Key="InputBorderThickness">` (line 76), `<CornerRadius x:Key="CardCornerRadius">` (line 77), `<Thickness x:Key="CardPadding">` (line 78). A repo-wide grep finds zero references to these four keys anywhere else (not in any style, template, window, usercontrol, or .cs file; templates hardcode their values, e.g. `CornerRadius="8"`).
  - Remove exactly those four resource entries (each is one line). Do NOT remove any brush keys — all `App.xaml` brushes are palette keys used by `Services/ThemeCatalog.cs` at runtime. Do not remove `InputHeight`, `InputPadding`, or `InputFontSize` (used by styles and `ChatView.xaml:364`). Do not reformat, reorder, or re-indent any other line.
  - If `LocalAiServer.Tests/XamlContractTests.cs` asserts the existence of these four keys, update only that assertion to reflect the removal; change no other test.
- Acceptance: `dotnet build ... -c Debug` succeeds; `dotnet test ... -c Debug` passes; the four keys no longer appear in `App.xaml`.
- Verify: reviewer + preflight
- Pause for user: yes (deletes code). Hand-test: open the main window and the ☰ menu → Settings, AI, Status, About panels; confirm they look exactly as before (the tokens were unused, so nothing should shift). Check the Visual Studio Output window for binding errors.
  - Done: removed `InputCornerRadius`, `InputBorderThickness`, `CardCornerRadius`, `CardPadding` from App.xaml. XamlContractTests needed no changes. Build 0 errors; 667 tests pass; reviewer PASS.

## [x] Slice 4: Dead code — drop unused IValueConverter from MessageTextConverter
- Owner: frontend
- Files: `MessageTextConverter.cs` (edit)
- Requirements:
  - Repeat the standing UI constraints from Context.
  - Evidence: `MessageTextConverter` (line 23) implements `IValueConverter`, but `Convert`/`ConvertBack` are never referenced — no XAML file declares a `MessageTextConverter` resource or uses it as a `Converter`, and no .cs file calls them. The class itself IS used: `MessageInlinesBehavior.cs:70` calls the static `MessageTextConverter.BuildInlines(...)`.
  - Remove the `IValueConverter` interface from the class declaration and delete the `Convert` and `ConvertBack` methods. Keep the class itself, its XML doc (update it if the doc text mentions value conversion), and `BuildInlines` plus all its private helpers exactly as they are. Remove the `using System.Windows.Data;` import only if nothing else in the file uses it. Do not change `BuildInlines` behavior or formatting of any kept member.
- Acceptance: `dotnet build ... -c Debug` succeeds; `dotnet test ... -c Debug` passes; `grep MessageTextConverter` shows no remaining `IValueConverter` reference; chat rendering unchanged.
- Verify: reviewer + preflight
- Pause for user: yes (deletes code). Hand-test: send a message that produces a reply containing a URL, a bold/heading markdown fragment, and a list; confirm bubble rendering (links clickable, formatting) is identical to before. Check the Visual Studio Output window for binding errors.
  - Done: removed IValueConverter interface + Convert/ConvertBack from MessageTextConverter; BuildInlines kept for MessageInlinesBehavior. Build 0 errors; 667 tests pass; reviewer PASS.

## [ ] Slice 5: Dead code — remove unused ResponsiveCardPanel.Span attached property (NOT PERFORMED — premise incorrect)
- Owner: frontend
- Status: stopped before any edit. Evidence correction: `GetSpan` is called internally by `ResolveSpan` (`ResponsiveCardPanel.cs:449`), which `MeasureLayout` (212), `ArrangeOverride` (292) and `MeasureUsedWidth` (317) use to drive cell widths, wrapping and centering. The attached property is never SET from XAML, but it is READ with a live default (1), so it is not dead. Removing it would require rewriting the span layout math (behavior change, out of scope). Kept as-is.
- Files: `ResponsiveCardPanel.cs` (edit)
- Requirements:
  - Repeat the standing UI constraints from Context.
  - Evidence: `SpanProperty` (line 52), `GetSpan` (line 109), `SetSpan` (line 111) are referenced nowhere outside `ResponsiveCardPanel.cs` — no `.xaml` uses `local:ResponsiveCardPanel.Span` and no `.cs` calls `SetSpan`/`GetSpan`. In contrast, `OrderProperty` IS used (`MainWindow.xaml` lines 346, 408, 533, 653, 828, 942) and must stay; `CenterContent` (default `true`, read at line 247/251), `BalanceRows`, `MinColumnWidth`, `MaxColumnWidth`, `MaxColumns`, `ColumnGap`, and `HandleMouseWheel` are all used and must stay.
  - Remove the `SpanProperty` field and the `GetSpan`/`SetSpan` methods. Update the class XML doc comment (lines 23–24) to drop the `<see cref="SpanProperty"/>` line while keeping the `OrderProperty` sentence. Nothing else changes; no reformatting.
- Acceptance: `dotnet build ... -c Debug` succeeds; `dotnet test ... -c Debug` passes; grep shows no remaining `SpanProperty`/`GetSpan`/`SetSpan` references.
- Verify: reviewer + preflight
- Pause for user: yes (deletes code). Hand-test: resize the main window across widths with the Settings, AI, and About panels open, and the Status panel (docked and popped out); confirm card wrapping/reflow and row balancing look exactly as before. Check the Visual Studio Output window for binding errors.

## Open questions

0. `ResponsiveCardPanel.Span` (Slice 5): the attached property is never set from XAML but is read internally (`ResolveSpan`, default 1) to drive card layout, so it is NOT dead and was not removed. If you want the API gone, that means simplifying the span layout math in `ResponsiveCardPanel` — a layout-behavior change needing your explicit approval.
1. `ResponsiveCardPanel.Span` (Slice 5) is confirmed unused today. If you kept it deliberately as an API for future XAML, skip the slice.
2. Optimization candidates that were NOT planned because any fix changes visible behavior — say the word if you want one anyway:
   - `ResourceStore.EnsureLoadedAsync` (`ResourceStore.cs:154–166`, called from `ChatController.SendAsync` on every send) rescans the Resources folder (name enumeration + stat, no content reads) to pick up file changes instantly without a watcher. Caching with a TTL or a `FileSystemWatcher` would delay/alter when edited resources take effect.
   - `MessageInlinesBehavior` rebuilds all RichTextBox inlines on every streaming text chunk (O(message length) per chunk during streaming). Throttling updates would change the perceived streaming cadence.
   - `ChatController.ReleaseMemory` runs an aggressive blocking `GC.Collect` at task boundaries (`:918–923`) — intentional and documented; removing it trades memory footprint for CPU spikes.
   - The messages list already has `VirtualizingStackPanel` with recycling; no further virtualization work applies.
3. The 4 brushes with no control consumers (`NeutralPillBrush`, `InfoBannerBorderBrush`, `StepBadgeBrush`, `StepBadgeForegroundBrush`) are still overwritten by `ThemeCatalog` palettes at runtime, so they are not dead; removing them would mean editing `ThemeCatalog.cs` too. Only worth doing if you want the theme palettes trimmed as well.
