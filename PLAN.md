# PLAN

## Context

Two failure reports from 2026-12-17, plus five follow-up decisions/observations:

1. **Local Ollama:** request 1 answered, request 2 was blocked by this app's own 1 GiB free-RAM guard (`692 MiB free`, `Services/ChatController.cs`). Memory stayed high after stopping the app until Ollama was closed.
2. **Remote API:** `search_resources` ran, then the task failed with `The requested operation requires an element of type 'Object', but the target element has type 'Array'`.
3. **User decisions:**
   - Leave the Ollama server running; only unload the model(s) this app fed it.
   - There is no Start/Stop button in Remote mode.
   - Context memory seems to differ per engine.
   - Add all common PC read tools (only write/edit/delete need confirmations).
   - Fix replies that come back in ALL CAPS.

> Note: the re-attached chat/system logs were no longer present at the given Desktop path during this revision, so items 3-5 are based on the code and the earlier logs. Re-attach them to confirm the "secret key" context observation.

---

## Part 1 - Stop releases the models this app loaded (revised)

### Behavior
- **Never stop an Ollama server the app did not launch.** Only unload the models this app sent to it, using `POST /api/generate` with `{"model": "<name>", "keep_alive": 0}`.
- Track model names as they are used: `EngineServerManager.NoteModelUsed(string)` is called from `ChatController` when a local request starts (`_modelNameForChat()`).
- On **Stop**: unload every tracked model, log each result, clear the set, then run the existing process-tree kill for engines the app launched (Ollama/llama.cpp/Basalt).
- On **switching AI source to Remote**: run the same unload even when `ServerState` is already `Stopped` (the Toggle button is hidden in Remote mode, so this is the only chance to release a leftover model). Also unload the persisted `LastModelPath` Ollama model if it is not in the tracked set, so a restart does not strand it.
- On **app exit (`Dispose`)**: best-effort unload with a bounded wait (~3 s).
- If the unload fails (server gone, timeout), log it and continue to `Stopped`; never throw.
- No new "shut down adopted Ollama" setting - the server stays running by decision.

### Files
- `Services/EngineServerManager.cs` - tracked-model set, `NoteModelUsed`, `ReleaseLoadedModelsAsync`, calls in `StopAsync`/`Dispose`.
- `Services/ChatController.cs` - note the model before streaming.
- `MainWindow.xaml.cs` - call release on the Remote switch (`AiSourceCombo_SelectionChanged`).
- `LocalAiServer.Tests/EngineServerManagerTests.cs` - update source-contract tests; add unload tests with a fake HTTP handler.
- `README.md` - document that Stop unloads models but leaves an external Ollama server running.

### Steps
1. Add an internal constructor/test seam for `HttpClient` if needed, or a loopback listener in tests.
2. Implement `NoteModelUsed` (case-insensitive set, ignore empty/"local").
3. Implement `ReleaseLoadedModelsAsync`: POST `keep_alive: 0` per tracked model on `http://127.0.0.1:{Port}` with a 3 s timeout.
4. Call it in `StopAsync` before the process capture/kill and before `_adoptedServer = false`; keep the existing generation/lock ordering.
5. Call it from `AiSourceCombo_SelectionChanged` when switching to Remote, regardless of `ServerState`.
6. Call it best-effort from `Dispose`.
7. Tests:
   - Adopted Ollama + tracked model → Stop posts `keep_alive: 0` for that model and leaves the server process alone.
   - Untracked loaded model is not unloaded.
   - Unload failure still ends in `Stopped`.
   - Source contracts: Stop still invalidates callbacks before killing, captures ownership under the lock, uses its own generation.
8. Manual: load `qwen3.5:9b`, press Stop → `ollama ps` no longer lists it, Task Manager memory drops, the Ollama process is still running.

### Acceptance
After Stop or switching to Remote, the models this app loaded are gone from the running Ollama server and their RAM/VRAM is released; the server process itself is untouched.

---

## Part 2 - Remote API + Resources must not crash

### Root cause
`JsonElement.TryGetProperty` throws exactly the logged `Object`/`Array` exception when the element is a JSON array. Unguarded calls reachable during a remote chat stream:
- `Services/ChatClient.cs`, `ParseDelta`: root (`"error"`), `choice` (`"finish_reason"`, `"delta"`), `delta` (`"tool_calls"`, `"content"`).
- `Services/ChatClient.cs`, `ExtractError`: root (`"error"`).

The provider streamed an array-shaped chunk after the tool round and the exception killed the task. Resources access itself is already engine-independent: desktop chat always passes `includePcTools = true`, resource tools are added when documents exist, and `ChatController.ExecuteToolAsync` runs `search_resources`/`read_resource` for local and remote alike (the log shows the search ran).

### Fix
1. Add `TryGetObjectProperty(JsonElement, string, out JsonElement)` (returns false unless `ValueKind == Object`) and use it everywhere above.
2. `ParseDelta`:
   - Root `Object`: parse as today.
   - Root `Array`: iterate and parse each object element as a chunk instead of throwing.
   - Require `choice` and `delta` to be objects.
   - Accept `tool_calls` as an array or a single object.
   - Accept `function.arguments` as a string, or as object/array via `GetRawText()`, so structured arguments still reach the tool.
3. `ExtractError`: guard the root; for an array, try the first object element, else return the raw body.
4. Diagnostics: add an optional `Action<string>? log` to `StreamWithToolsAsync` (pass `_log` from `ChatController`); log a truncated raw snippet once per reply when a chunk shape is skipped.
5. Regression test that a remote target with resources is offered `search_resources`/`read_resource` and their results are fed back.

### Files
- `Services/ChatClient.cs`
- `Services/ChatController.cs`
- `LocalAiServer.Tests/ChatClientRemoteStreamTests.cs` (new) or `BrowserChatResourceTests.cs` + `BrowserTestFakes.cs`

### Tests
- Array-shaped SSE chunk keeps its text/tool calls and does not throw.
- Tool call with object `arguments` is normalized and executed.
- `ExtractError` with an array body returns a friendly message.
- Remote target + loaded resources: resource tools offered, `search_resources` runs, result is in the next request, final answer arrives.
- Existing suite passes.

### Manual
Remote Gemini with the Resources folder: `How to program my PTL?` → `search_resources`, `read_resource`, answer from the manuals, no error bubble.

---

## Part 3 - Context memory differs by engine (explain + fix visibility)

### Current rules (confirmed in code)
`EngineServerManager.ResolveEffectiveContextTokens` / `ChatClient.ResolveContextTokens`:

| Situation | Effective context |
|---|---|
| Remote API | `settings.ContextSize` (default 32768) |
| Basalt (launched by app) | `settings.ContextSize` passed at launch |
| llama.cpp (launched by app) | `settings.ContextSize` passed at launch |
| Ollama launched by app | `settings.ContextSize` via `OLLAMA_CONTEXT_LENGTH` |
| **Ollama adopted (already running)** | `min(settings.ContextSize, 4096)` - the server keeps its own default |

Then `ChatController.TrimHistory` gives history only ~40% of that (`HistoryBudgetFraction`), with a floor of 2000 tokens:
- Adopted Ollama: 4096 → **2000-token history budget** (about 4-8 short bubbles; each image costs 880).
- Remote or Basalt at 32768: **13107 tokens** of history.
- At a small configured context (4096): 2000 as well.

This explains "only 4 bubbles" on one setup versus remembering an earlier secret key on another. The transcript still shows old bubbles; trimming only affects what is sent to the model. The UI limit (`ChatHistoryMessageLimit`, default 120) is separate.

### Problems to fix
- `MainWindow.UpdateAiSourceUi` hides `ContextBox` in Remote mode, even though Remote mode uses `ContextSize` for its prompt budget.
- The Status page shows the configured context, not the effective one, so the 4096 Ollama clamp is invisible.
- No warning when the configured context exceeds what the engine will honor.

### Plan
- Always show the Max context field (label it "Max context (prompt budget)") including Remote mode.
- Add a status/settings line: `Effective context: N tokens (engine: remote / Basalt / llama.cpp / Ollama / adopted Ollama)` using `EffectiveContextTokens`.
- When adopted Ollama clamps below the configured size, show a hint: "The running Ollama server uses its own context (4096). Start Ollama from this app to use your configured size, or set OLLAMA_CONTEXT_LENGTH before starting it."
- Extend `EngineContextTests` with the display/description helper.
- Decision: whether to add native Ollama `/api/chat` with `options.num_ctx` so an adopted server can honor the configured context (larger change). Recommendation: do the UI/warning first, then decide.

---

## Part 4 - Common PC read tools

### Current coverage
`Services/ChatClient.cs` `PcToolDefinitions` already offers file reads, bookmarks, screenshots, window/display/audio control, browser actions, plan tools, and `system_info` (specs + uptime). There is no dedicated time tool.

### Proposed additions (all read-only, no confirmation)
- `get_time` - local date/time, UTC, timezone, UTC offset, ISO-8601. **Explicit user request.**
- `get_system_status` - live CPU load, RAM used/free, process count, uptime (complements static `system_info`).
- `list_processes` - top processes with PID, name, memory, CPU.
- `network_info` - hostname, IPv4/IPv6 addresses, gateway, DNS, connected adapter/SSID.
- `get_power_status` - AC/battery, charge %, estimated time remaining.
- `list_installed_apps` - installed applications (helps `open_application`).
- `get_clipboard` - clipboard text (desktop only, not offered to LAN browser chat).
- `get_environment` - a filtered safe set (OS, COMPUTERNAME, USERPROFILE, TEMP, PATH length) with secret-looking variables (KEY/TOKEN/SECRET/PASSWORD) omitted.

Keep write/edit/delete/download/open/run/click/type as they are: they still ask for confirmation.

### Files
- `Services/PcTools.cs` (or a new `PcTools.System.cs`) - implementations.
- `Services/ChatClient.cs` - tool definitions + `BrowserReadToolNames` classification (safe reads only for browser chat).
- `Services/ChatController.cs` - execute cases.
- `Services/EnvironmentProbe.cs` - include timezone with local time.
- `LocalAiServer.Tests/` - extend `PcToolsFileTests` or add `PcToolsSystemTests`.
- README / tool hint.

### Steps
1. Implement each read function with bounded output and no exceptions (return an `Error:` string on failure).
2. Add definitions with clear descriptions; add to browser read-only set only the privacy-safe ones (`get_time`, `get_power_status`, `network_info`, `get_system_status`).
3. Wire the `ExecuteToolAsync` switch cases.
4. Tests for each tool (happy path + failure path), and a contract test that browser chat never gets clipboard/environment tools.
5. Manual: ask "what time is it?", "what's running?", "what's my battery/network?".

---

## Part 5 - Natural response style (ALL CAPS)

### Cause
This is partly the model, but the app currently invites it:
- `Models/AppSettings.cs` default system prompt says: "put key labels in ALL CAPS followed by a colon".
- `Services/ChatClient.cs` `BuildToolHint` and many tool descriptions are written with MUST / ALWAYS / NEVER / ONLY / IMPORTANT.
A model that already tends to shout (Qwen3.5) over-applies those cues; Qwen4 at home follows them differently.

### Plan
1. Rewrite the default prompt formatting rule:
   - "Use short Title Case labels ending with a colon (Summary:, Steps:). Write in normal sentence case. Use capitals only for standard acronyms (CPU, GPU, RAM, USB, PDF). Never write a whole sentence or the whole answer in capitals."
2. Add a short, unconditional style line after the system prompt: "Reply in natural sentence case; do not shout."
3. Tone down built-in uppercase emphasis in `BuildToolHint` and tool descriptions (MUST → must, ALWAYS → always, NEVER → never, ONLY → only, IMPORTANT → Important) while keeping safety-critical meaning.
4. If caps persist after the prompt fix, add a conservative `NormalizeShoutyText` applied only to assistant display text:
   - Trigger only when >70% of letters are uppercase and the text is long enough to be prose.
   - Preserve code blocks, inline code, paths, URLs, file names and a whitelist of acronyms.
   - Behind a setting ("Normalize ALL-CAPS replies", default on).
5. Tests:
   - Default prompts no longer instruct ALL-CAPS labels.
   - Tool hint has no shouting directives beyond whitelisted acronyms.
   - Normalizer tests (prose converted, acronyms/code/URLs untouched) if implemented.

### Files
- `Models/AppSettings.cs` (default prompts, migration constants)
- `Services/ChatClient.cs` (tool hint, optional normalizer)
- `Services/ChatController.cs` (apply normalizer to assistant text if added)
- `LocalAiServer.Tests/` (prompt contract + normalizer tests)

---

## Sequencing
1. Part 2 - remote stream parser hardening (blocks Resources on Remote).
2. Part 5 - prompt/style fix (small, high visibility).
3. Part 4 - PC read tools.
4. Part 3 - context visibility/warnings.
5. Part 1 - tracked-model unload on Stop / Remote switch / exit.
6. README and settings docs.

## Open decisions
- Part 3: add native Ollama `num_ctx` support or only surface the 4096 clamp?
- Part 5: prompt-only first, or include the conservative normalizer immediately?
- Part 4: is the proposed tool list the right scope, or should any be dropped/added?

---

## Plan - Settings: auto context/tokens, layout, and dark-theme contrast

### Part 1 - Auto context / Max tokens for Remote API
- In Remote mode show an Auto button (`AutoContextBtn`) next to Max context / Max tokens.
- Clicking computes recommendations via `RecommendContextTokens` and applies to settings.

### Part 2 - Put Max context next to Max tokens
- Reorganize grids: Port | Temperature, then Max context | Max tokens.

### Part 3 - Dark-theme contrast
- ComboBox editable text box and dropdown contrast fixes in App.xaml.
