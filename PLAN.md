# Plan: Upgrade LocalAiServer chat app into a full AI harness / agent
Rate-limited: backend

## Context
- Stack: .NET 10 WPF app (`LocalAiServer.csproj`, `net10.0-windows`, xunit test project `LocalAiServer.Tests`). No DI container — `App.xaml.cs` wires services manually with `new()`. Build: `dotnet build LocalAiServer.slnx`. Tests: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj`.
- Current architecture (from codebase): tool definitions are OpenAI-shaped anonymous-object arrays in `Services/ChatClient.cs` (`PcToolDefinitions`, `ResourceToolDefinitions`, `WebToolDefinitions`, `BrowserReadToolDefinitions`, `SelectTools`); dispatch is a giant `switch (call.Name)` in `Services/ChatController.cs` (`ExecuteToolAsync` → `ExecuteToolCoreAsync`); confirmation via `ConfirmToolAsync` (Allow/Deny `ConfirmDialog`, first-action approval `_agentActionsApproved`, `AppSettings.BypassToolConfirmations`). Macros already registry-based: `Services/ToolMacros.cs` (`MacroDefinition`, `MacroRegistry`, `BuiltInMacros`). Model selection: `Services/ChatTargetResolver.cs` (`ChatTarget`: local → `http://127.0.0.1:{8080}/v1`, remote → preset base URL); `ChatClient.StreamWithToolsAsync` POSTs OpenAI SSE `/chat/completions` (`StreamRoundsAsync` = multi-round tool loop). LAN server: `Services/WebChatServer.cs` (TcpListener, HTTPS via `LocalCertificateAuthority`, routes `GET /`, `/ca.cer`, `/api/status`, `/health`, `POST /api/chat` — NOT OpenAI-compatible). Settings: `Models/AppSettings.cs` + `Services/SettingsService.cs` (`LocalAiServer.json`). Contract tests keep docs in sync: `AgentToolsetTests`, `MacroDispatchTests`, `ToolDocsContractTests` (docs/AGENT_GUIDE.md must stay in sync with code).
- Target architecture (per user's guideline image): `Services/Harness/` namespace with (1) `IChatModelClient` abstraction over llama.cpp/local + remote API, (2) `ITool` registry (Name, Description, JsonSchema, RiskLevel, ExecuteAsync), (3) single policy & execution gate (risk check, Allow/Deny, timeouts, CancellationToken, error-strings-not-exceptions), (4) artifact store (tool outputs to `Artifacts` folder, compact reference into chat history, rich preview in WPF), (5) OpenAI-compatible `/v1/chat/completions` + `/v1/models` endpoints on the existing server so external apps (opencode) can use this app as their AI engine, (6) ComfyUI adapter as a registered tool.
- Conventions to follow: file-scoped `namespace LocalAiServer.Services.Harness`, `sealed` classes, records for DTOs, explicit `using`s (ImplicitUsings disabled), `internal` members where tests need access (`InternalsVisibleTo("LocalAiServer.Tests")` exists in AssemblyInfo.cs), `*Async` + `CancellationToken` everywhere, System.Text.Json for schemas.
- Decisions: browser/vision tools (`screenshot`, `screenshot_blocks`, `click_at`, `type_text`, `key_press`, `scroll_at`, `mouse_move`, `browser_back`, `browser_forward`, and their guard logic in `PcTools.Agent`/`ChatController`) STAY on the bridge path — their guard logic is not migrated in this plan. Never inject the desktop toolset into external `/v1` API callers (opencode sends its own tools). All behavior changes must keep `AgentToolsetTests`, `MacroDispatchTests`, `ToolDocsContractTests` green.

## [ ] Slice 1: Harness contracts — ITool, ToolResult, RiskLevel, ToolRegistry
- Owner: builder
- Files: Services/Harness/ITool.cs (create), Services/Harness/ToolRegistry.cs (create), LocalAiServer.Tests/HarnessContractsTests.cs (create)
- Requirements:
  - `namespace LocalAiServer.Services.Harness`.
  - In ITool.cs: `enum RiskLevel { ReadOnly, SafeWrite, RequiresApproval }`; `sealed record ToolResult(bool Ok, string Summary, string? Error = null, string? ErrorKind = null)`; `sealed record ToolDefinition(string Name, string Description, JsonElement Parameters)` where `Parameters` is an OpenAI-style `{"type":"object","properties":{...},"required":[...]}` JSON element; interface `ITool` with: `string Name { get; }`, `string Description { get; }`, `ToolDefinition Definition { get; }`, `RiskLevel Risk { get; }`, `bool AlwaysAsk { get; }` (false default OK via interface default not needed — implement in each class), `bool NetworkAvailable { get; }` (true for read-only tools that are in today's `ChatClient.BrowserReadToolNames` set, false otherwise), `Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)`.
  - In ITool.cs also: `sealed class ToolContext` with ctor params `(IAsyncOperation<bool> confirm, Action<string> log, IReadOnlyList<string>? allowedFolders, bool networkReadOnly, IArtifactStore artifacts, AppSettings settings)` where `IAsyncOperation<bool>` is a delegate `Func<string, string, bool, CancellationToken, Task<bool>>` named `ConfirmAsync(action, detail, alwaysAsk, ct)` — matching today's `ConfirmToolAsync(action, detail, alwaysAsk)` semantics. ToolContext exposes those as get-only properties.
  - ToolRegistry.cs: `sealed class ToolRegistry` with `void Register(ITool tool)` (throws `InvalidOperationException` on duplicate name), `ITool? Get(string name)` (case-sensitive exact match), `IReadOnlyList<ITool> GetAll()`, `IReadOnlyList<ToolDefinition> GetDefinitions(bool networkReadOnlyOnly)` (filters by `NetworkAvailable` when the flag is set), `bool TryGetRisk(string name, out RiskLevel risk)`.
  - AppSettings.cs is NOT touched in this slice; ToolContext takes `AppSettings` by reference (the type already exists in `LocalAiServer.Models` namespace — add the needed `using`).
  - Tests in HarnessContractsTests.cs: duplicate registration throws; Get/GetAll round-trip; GetDefinitions filters network-available vs all; ToolResult default Error is null.
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj --filter HarnessContractsTests` passes and `dotnet build LocalAiServer.slnx` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 2: Policy & execution gate
- Owner: backend
- Files: Services/Harness/PolicyGate.cs (create), LocalAiServer.Tests/PolicyGateTests.cs (create)
- Requirements:
  - `sealed class PolicyGate` with method `Task<ToolResult> GateAsync(ITool tool, JsonElement args, ToolContext context, CancellationToken cancellationToken)`.
  - Gate order (single gatekeeper, matches today's model): (1) if `context.NetworkReadOnly` and `!tool.NetworkAvailable` → return `new ToolResult(false, "", "not available in network chat", "refused")` without calling the tool; (2) confirmation: if `tool.AlwaysAsk` or `tool.Risk != RiskLevel.ReadOnly`, call `context.ConfirmAsync(tool.Name, tool.Description, tool.AlwaysAsk, ct)`; if it returns false → `ToolResult(false, "", "denied by user", "denied")`; a denied result must NOT be retried and must not throw; (3) execute: wrap `tool.ExecuteAsync(args, context, linkedCt)` where `linkedCt` links the caller's token with a per-tool timeout of 120 seconds via `CancellationTokenSource.CreateLinkedTokenSource`; on timeout return `ToolResult(false, "", "timed out after 120s", "timeout")`; on any exception return `ToolResult(false, "", exception.Message, "error")` — the gate NEVER lets an exception escape to the chat loop; on success return the tool's `ToolResult` unchanged; (4) when `cancellationToken` is already cancelled, return immediately with `("cancelled", "cancelled")` without executing.
  - The gate must not log tool argument contents (convention: typed text/contents are never logged); logging goes through `context.Log` with the tool name only.
  - Tests: read-only tool with no confirmation runs straight through; RequiresApproval tool with confirm=false returns denied and does NOT execute; AlwaysAsk confirms every call; exception inside ExecuteAsync surfaces as Ok=false with message; timeout (simulate with a tool that awaits a never-completing task honoring ct) returns timeout result; network gate blocks non-NetworkAvailable tool.
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj --filter PolicyGateTests` passes; full `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` still green.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 3: Artifact store
- Owner: backend
- Files: Services/Harness/ArtifactStore.cs (create), Models/AppSettings.cs (edit), Services/SettingsService.cs (edit), LocalAiServer.Tests/ArtifactStoreTests.cs (create)
- Requirements:
  - In ArtifactStore.cs: `interface IArtifactStore` with `Task<ArtifactRef> SaveAsync(string kind, string fileName, byte[] content, CancellationToken ct)` and `Task<ArtifactRef> SaveTextAsync(string kind, string fileName, string text, CancellationToken ct)`; `sealed record ArtifactRef(string Id, string RelativePath, string Kind, long Bytes)`; `sealed class ArtifactStore : IArtifactStore` — writes files under a root folder, generates `Id` as 8-char hex (RandomNumberGenerator or Guid substring), `RelativePath` uses forward slashes relative to the root, overwrites nothing (adds a numeric suffix `-1`, `-2` on collision), creates the folder on demand.
  - `AppSettings`: add `public string ArtifactsFolder { get; set; } = "Artifacts";` (follow the existing folder-property pattern in AppSettings.cs, e.g. `LogFolder`).
  - `SettingsService`: in the same place `LogFolder` is normalized/migrated to an absolute path, normalize `ArtifactsFolder` identically.
  - ArtifactStore must refuse paths that escape the root (no `..` segments in fileName; sanitize to the file name only).
  - Tests: SaveAsync writes the file and returns an existing relative path; second save of the same fileName yields `-1` suffix; path traversal attempt (`..\evil.png` as fileName) is contained inside the root; SaveTextAsync writes UTF-8 text.
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj --filter ArtifactStoreTests` passes and full test run green.
- Verify: preflight
- Pause for user: no

## [ ] Slice 4: Registry bridge — all existing tools flow through ToolRegistry
- Owner: builder
- Files: Services/Harness/GenericTool.cs (create), Services/ChatClient.cs (edit), Services/ChatController.cs (edit), LocalAiServer.Tests/HarnessBridgeTests.cs (create)
- Requirements:
  - GenericTool.cs: `sealed class GenericTool : ITool` — ctor `(ToolDefinition definition, RiskLevel risk, bool alwaysAsk, bool networkAvailable, Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> execute)`. ExecuteAsync delegates to the func unchanged.
  - ChatClient.cs: add a method that builds the registry once per ChatClient instance: convert every entry of the existing definition arrays (`PcToolDefinitions`, `ResourceToolDefinitions`, `WebToolDefinitions`, `BrowserReadToolDefinitions`) into a `ToolDefinition` (serialize the existing anonymous objects with System.Text.Json into `ToolDefinition` — do NOT rewrite the schemas by hand) and register a `GenericTool` whose execute func calls back into a new delegate property `Func<ToolCall, CancellationToken, bool, Task<ToolResult>>? ToolDispatcher` set by ChatController (the bool mirrors `recordDesktopReplyState`). Risk/alwaysAsk/networkAvailable per tool: networkAvailable = name is in the existing `BrowserReadToolNames` set; ReadOnly risk + alwaysAsk=false for everything EXCEPT the names that today trigger `AlwaysAsk` (`move_window`, `set_window_state`, `video_fullscreen`, `set_volume`, `set_mute`, `media_control`) or `RequiresConfirmation` (`clipboard_read`) — those get `RequiresApproval` risk / `alwaysAsk=true`. Mutating/action tools (write/delete/copy/move/create_directory/download/open_file/open_application/open_url/run_command/input tools) get `RequiresApproval` risk, alwaysAsk=false (first-action confirmation stays in the existing confirmation flow).
  - `SelectTools` now sources definitions from the registry via `GetDefinitions(networkReadOnlyOnly)` instead of reading the static arrays directly; the arrays remain as the seed data this slice. Keep `CompactToolDefinitions`/`FitToolsToContext` behavior unchanged.
  - ChatController.cs: constructs/holds the registry (via ChatClient), sets `ToolDispatcher` to a shim that calls the existing `ExecuteToolCoreAsync` switch (unchanged), and routes every `ExecuteToolAsync` through the PolicyGate from slice 2 BEFORE the switch — the existing `ConfirmToolAsync`/`_agentActionsApproved` flow stays, so behavior must be identical: `PolicyGate`'s confirm callback delegates to `ConfirmToolAsync`. Network path (`ExecuteBrowserReadToolAsync`) keeps using the existing read-only executor; the gate's network check must not double-refuse (if the browser-read path is taken, construct ToolContext with networkReadOnly=false for it or skip gate — pick whichever keeps today's exact behavior and error strings).
  - Tests (HarnessBridgeTests): registry contains every name that `AgentToolsetTests` expects advertised (assert count > 0 and that the 6 alwaysAsk names plus `clipboard_read` carry RequiresApproval/alwaysAsk, and that every `BrowserReadToolNames` entry has NetworkAvailable=true).
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` fully green (especially `AgentToolsetTests`, `MacroDispatchTests`, `HarnessBridgeTests`); `dotnet build LocalAiServer.slnx` succeeds.
- Verify: reviewer + preflight
- Pause for user: yes (milestone: single gate + registry live with zero behavior change; user can review before tool migrations start)

## [ ] Slice 5: Migrate file/content tools to ITool classes
- Owner: backend
- Files: Services/Harness/Tools/FileTools.cs (create), Services/ChatClient.cs (edit), Services/ChatController.cs (edit)
- Requirements:
  - Move the file/content tool definitions and dispatch cases out of the static arrays and the `ExecuteToolCoreAsync` switch into `FileTools.cs`: `sealed class FileTools : ITool` per tool OR one `sealed class FileTools` registering multiple ITool instances via a static `IEnumerable<ITool> All()` — choose ONE file with a static `All()` returning: `list_directory`, `find_files`, `search_text_files`, `read_text_file`, `get_file_info`, `write_text_file`, `edit_text_file`, `append_text_file`, `copy_file`, `move_file`, `delete_file`, `create_directory`, `download_file`, `open_file`.
  - Each ITool: hand-written `ToolDefinition` (copy the JSON schema of the current definition verbatim), RiskLevel per slice-4 rules (reads = ReadOnly, writes = RequiresApproval, `download_file`/`open_file` = RequiresApproval), NetworkAvailable=true only for `list_directory`, `find_files`, `search_text_files`, `read_text_file`, `get_file_info`.
  - ExecuteAsync implementations call the SAME underlying static PcTools methods the switch cases call today; keep today's exact folder-restriction behavior using `context.AllowedFolders` (models/engines/resources/training folders) and today's success/error strings.
  - Remove these 14 definitions from `ChatClient`'s arrays and their cases from the `ExecuteToolCoreAsync` switch; `ChatClient` seeds the registry with `FileTools.All()` plus the remaining GenericTools. The dispatcher shim in ChatController drops to the switch only for non-migrated names.
  - AllowedFolders/byte limits, path guards and the exact tool result text must match the current switch cases (grep the case bodies in ChatController.cs; do not invent new messages).
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` green (`AgentToolsetTests` still verifies every advertised tool dispatches); build succeeds.
- Verify: preflight
- Pause for user: no

## [ ] Slice 6: Migrate web + resources tools to ITool classes
- Owner: backend
- Files: Services/Harness/Tools/WebResourceTools.cs (create), Services/ChatClient.cs (edit), Services/ChatController.cs (edit)
- Requirements:
  - New `WebResourceTools.cs` with static `All()` returning ITool instances for: `web_search`, `web_fetch` (backed by existing `Services/WebTools.SearchAsync/FetchAsync`), `search_resources`, `read_resource` (backed by existing `ResourceStore` methods used by today's switch cases).
  - Schemas copied verbatim from current definitions; all four are RiskLevel.ReadOnly and NetworkAvailable=true (they are web/read tools offered in network chat today).
  - Remove the four definitions and switch cases; registry seeds include `WebResourceTools.All()`.
  - Resource-backed tools receive `ResourceStore` via a ctor parameter (ChatController already has it); no new settings.
- Acceptance: full `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` green; build succeeds.
- Verify: preflight
- Pause for user: no

## [ ] Slice 7: Migrate PC system/observation tools to ITool classes
- Owner: backend
- Files: Services/Harness/Tools/SystemTools.cs (create), Services/ChatClient.cs (edit), Services/ChatController.cs (edit)
- Requirements:
  - New `SystemTools.cs` with static `All()` for: `system_info`, `list_processes`, `display_info`, `list_windows`, `get_volume`, `screenshot` (screenshot definition only — execution keeps using the existing PcTools vision path exactly as the current switch case does; `screenshot_blocks` and all click/type/scroll/input tools STAY as GenericTool bridge cases this slice).
  - All ReadOnly; NetworkAvailable=true for all five (they are in today's `BrowserReadToolNames`); screenshot execution must preserve today's view-group/ImageCostRegistry behavior — implement ExecuteAsync by calling the same code path the switch case uses (extract the case body into an internal static method on the tool class if needed, and have the switch delegate or the shim call it — the vision code itself must not be rewritten).
  - Remove these definitions/cases from the arrays/switch.
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` green including `VisionZoomTests`, `ScreenshotBlocksTests`; build succeeds.
- Verify: preflight
- Pause for user: no

## [ ] Slice 8: Macros as harness tools (user + AI callable)
- Owner: backend
- Files: Services/Harness/Tools/MacroTools.cs (create), Services/ChatController.cs (edit), Services/ToolMacros.cs (edit), LocalAiServer.Tests/MacroHarnessTests.cs (create)
- Requirements:
  - MacroTools.cs: two ITool instances — `list_macros` (ReadOnly, NetworkAvailable=false) returning the existing `MacroRegistry.DescribeCatalog()` text, and `run_macro` (RequiresApproval; AlwaysAsk must mirror `MacroAlwaysAsks`/`RequiresConfirmation` per macro at call time) whose ExecuteAsync resolves the macro via `MacroRegistry.TryGet`, parses args with the existing `ToolMacros.TryParseArguments`, and invokes the existing execution path used by `RunMacroCoreAsync` (route through it — do not duplicate macro execution logic). User-calling already works via the `/macro <name> [json]` slash command and must keep working unchanged.
  - run_macro's confirmation text stays the resolved action summary (existing behavior) — pass through the existing `MacroNeedsConfirmation` summary via `ConfirmAsync`.
  - Macros never run in network chat (keep existing rule: NetworkAvailable=false for both tools).
  - Remove the `list_macros`/`run_macro` definitions and cases from the ChatClient arrays/switch.
  - Tests: run_macro with unknown macro name returns Ok=false with the existing error text; list_macros returns the catalog; ToolDocsContractTests stays green (docs already document these tools — no doc change needed this slice).
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` green including `MacroDispatchTests`, `MacroHarnessTests`, `ToolDocsContractTests`.
- Verify: preflight
- Pause for user: yes (stable point: harness registry + gate + macros migrated; remaining slices add API surface and ComfyUI)

## [ ] Slice 9: IChatModelClient abstraction
- Owner: backend
- Files: Services/Harness/IChatModelClient.cs (create), Services/ChatClient.cs (edit), Services/ChatController.cs (edit)
- Requirements:
  - IChatModelClient.cs: `interface IChatModelClient` with `IAsyncEnumerable<string> StreamWithToolsAsync(ChatTarget target, IReadOnlyList<ChatMessage> history, AppSettings settings, ToolDispatcher dispatcher, AgentDeadlineTracker deadline, long contextTokens, bool planIncomplete, Action<string> log, string? trainingContext, CancellationToken ct)` — copy the EXACT parameter list from the existing `ChatClient.StreamWithToolsAsync` (match real names/types from the code; do not invent parameters). `ChatClient : IChatModelClient` (existing implementation unchanged, just add the interface).
  - `ChatController` field type changes to `IChatModelClient` (constructor still news `ChatClient`).
  - Parsing differences between llama.cpp (local, port 8080, OpenAI-compatible) and remote APIs already live inside `ChatClient.ParseDelta`/`ParseObjectChunk` — add a brief comment at the interface documenting that adapters own parsing differences, so the harness loop is provider-agnostic. Do NOT split into separate adapter classes (both sources are OpenAI-SSE; ChatClient already abstracts them via ChatTarget).
- Acceptance: build succeeds; full test suite green; swapping `AiSource` between Local and Remote requires no code changes (existing behavior — verified by existing tests).
- Verify: preflight
- Pause for user: no

## [ ] Slice 10: OpenAI-compatible API — /v1/models + non-streaming /v1/chat/completions
- Owner: backend
- Files: Services/OpenAiApiHandler.cs (create), Services/WebChatServer.cs (edit), Models/AppSettings.cs (edit), Services/SettingsService.cs (edit), LocalAiServer.Tests/OpenAiApiTests.cs (create)
- Requirements:
  - New routes on the existing WebChatServer (same TcpListener/HTTPS stack, same routing pattern as `/api/chat`): `GET /v1/models` and `POST /v1/chat/completions`.
  - `GET /v1/models` → `{"object":"list","data":[{"id":"<resolved model name>","object":"model","owned_by":"local-ai-server"}]}` using the same model name `ChatTargetResolver` resolves for the desktop chat.
  - `OpenAiApiHandler.cs`: `sealed class OpenAiApiHandler` with a method handling a chat-completions request: parse the OpenAI body (`model`, `messages[{role,content}]`, `stream`, `tools`, `temperature`, `max_tokens`), forward `tools` from the CALLER verbatim into the underlying payload (opencode sends its own tools — the desktop toolset is NEVER injected, and no PolicyGate/confirmation runs for API callers because no desktop tool executes), call `IChatModelClient` through the same `ChatTargetResolver` target as desktop chat, and (this slice) return NON-STREAMING format when `"stream":false` or absent: aggregate the full text into `{"id":"chatcmpl-<n>","object":"chat.completion","created":<unix>,"model":"<model>","choices":[{"index":0,"message":{"role":"assistant","content":"<text>"},"finish_reason":"stop"}],"usage":{...omitted ok}}`. Caller tool_calls made by the model must be surfaced in `message.tool_calls` in OpenAI format if the model emits them (use the existing ToolCallCollector parsing).
  - Auth: add `public string LocalApiToken { get; set; } = "";` to AppSettings (normalized in SettingsService like other strings); if non-empty, requests to `/v1/*` must carry `Authorization: Bearer <token>` else 401. Empty = no auth (matches LAN chat posture; documented in a later docs slice).
  - HTTP status codes: 400 on unparseable body, 401 on bad token, 503 when the local engine is not started and AiSource is Local (message "engine not started"), 200 otherwise.
  - Tests: non-stream happy path returns chat.completion JSON with the assistant text; caller tools are passed through (assert payload construction); 401 with token set and missing/bad header; 400 on bad JSON.
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` green including new OpenAiApiTests; build succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 11: SSE streaming for /v1/chat/completions
- Owner: backend
- Files: Services/OpenAiApiHandler.cs (edit), Services/WebChatServer.cs (edit)
- Requirements:
  - When the request body has `"stream":true`, respond `Content-Type: text/event-stream` and emit OpenAI-format SSE chunks: `data: {"id":"chatcmpl-<n>","object":"chat.completion.chunk","created":<unix>,"model":"<model>","choices":[{"index":0,"delta":{"role":"assistant","content":"<delta>"}}]}` per delta from the underlying stream, reusing the existing `WebChatServer.WriteChunkAsync` chunked-response pattern for transport, then `data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}` and `data: [DONE]`.
  - Respect client `Authorization`/401 and cancellation (client disconnect cancels the CancellationToken passed into the model stream).
  - Non-streaming path from slice 10 remains unchanged.
  - Manual check (acceptance note): run app, point a raw HTTP client at `https://<LAN-IP>:<port>/v1/chat/completions` with stream:true and observe incremental chunks.
- Acceptance: full `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj` green; build succeeds.
- Verify: preflight
- Pause for user: yes (external API complete; user can wire opencode against the endpoint here)

## [ ] Slice 12: ComfyUI adapter tool (generate_image)
- Owner: backend
- Files: Services/Harness/Tools/ComfyUiTool.cs (create), Models/AppSettings.cs (edit), Services/SettingsService.cs (edit), LocalAiServer.Tests/ComfyUiToolTests.cs (create)
- Requirements:
  - AppSettings additions: `ComfyUiEnabled` (bool, default false), `ComfyUiBaseUrl` (default `http://127.0.0.1:8188`), `ComfyUiWorkflowJsonPath` (default ""). SettingsService normalizes `ComfyUiWorkflowJsonPath` like other folder/file paths.
  - `ComfyUiTool : ITool` — Name `comfyui_generate_image`, RiskLevel.ReadOnly (it only renders an image; no PC mutation), NetworkAvailable=false, AlwaysAsk=false. Schema parameters: `prompt` (string, required), `seed` (integer, optional), optional `negative_prompt` (string).
  - ExecuteAsync flow: (1) if `!ComfyUiEnabled` → `ToolResult(false, "", "ComfyUI is not enabled in settings", "refused")`; (2) load the workflow template JSON file at `ComfyUiWorkflowJsonPath` (ComfyUI "API format" export); if missing/unset → `ToolResult(false, "", "set ComfyUiWorkflowJsonPath in settings to an API-format workflow export", "refused")`; (3) inject `prompt` into the first `CLIPTextEncode` class-type node's `text` input and `seed` (if provided) into any node input named `seed`; (4) `POST {ComfyUiBaseUrl}/prompt` with `{"prompt": workflow}`; on non-success return a clear error string with the status code; (5) poll `GET /history/{prompt_id}` every 1s up to 180s; (6) download the first output image via `GET /view?filename=...&subfolder=...&type=output`; (7) save through `IArtifactStore.SaveAsync("image", filename, bytes, ct)`; (8) return `ToolResult(true, "generated image [artifact:<id>] <relativePath> (<bytes> bytes)", artifact compact reference — the LLM history receives ONLY this short summary, never base64)`.
  - All HTTP via HttpClient with the linked CancellationToken; network/HTTP errors become `ToolResult(false, ...)` error strings, never exceptions to the loop.
  - Tests: disabled → refused result; missing workflow path → refused; workflow injection puts the prompt into the CLIPTextEncode node text (use a fixture workflow JSON string in the test); error responses become error strings.
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj --filter ComfyUiToolTests` green; full suite green; build succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 13: Chat UI artifact rendering + settings exposure
- Owner: frontend
- Files: ChatView.xaml (edit), ChatView.xaml.cs (edit), MainWindow.xaml.cs (edit)
- Requirements:
  - When an assistant message contains a `[artifact:<id>] <relativePath>` reference (pattern produced by ComfyUiTool/ArtifactStore), the chat renders a clickable image card for kind `image` — follow the EXISTING image-rendering pattern in ChatView (links in replies already open/expand images via `ImageViewerWindow`/`MessageTextConverter`); clicking opens the artifact file in the existing viewer. The compact reference text stays in the message (that is what goes to the model).
  - ChatController: when an ITool result carries an artifact summary, the existing tool-outcome rendering path displays it (no change to what the model receives — only the local history/appended message may hold the compact reference).
  - MainWindow menu ☰ → AI: add a "ComfyUI" entry opening a small settings row in the EXISTING settings UI pattern used for AI source (enabled checkbox, base URL, workflow path browse). Follow existing settings-page controls conventions (no new frameworks).
- Acceptance: build succeeds; full test suite green; manual: enabling ComfyUI and running `comfyui_generate_image` renders the image card in chat and only the compact reference is appended to history.
- Verify: preflight
- Pause for user: no

## [ ] Slice 14: Docs + README sync (harness, API, opencode usage, ComfyUI)
- Owner: frontend
- Files: README.md (edit), docs/AGENT_TOOLSET.md (edit), docs/AGENT_GUIDE.md (edit)
- Requirements:
  - `ToolDocsContractTests` keeps AGENT_GUIDE.md in sync with tool names — add `comfyui_generate_image` to the tool catalog in docs/AGENT_GUIDE.md (and AGENT_TOOLSET.md catalog section) with its arguments, read-only risk and "never in network chat" note; `ToolDocsContractTests` must pass unchanged after the edit.
  - README: new section "Use from other apps (OpenAI-compatible API)" — when the server is started, external apps such as opencode point at `https://<LAN-IP>:<port>/v1` (OpenAI-compatible provider, model = the app's active model, optional bearer token via `LocalApiToken` setting, set in `LocalAiServer.json`); example opencode provider JSON block; warning that LAN API has no password unless a token is set; desktop toolset is NOT exposed to API callers.
  - README: document the ComfyUI settings (enable, base URL, API-format workflow export path) and that generated images save to the `Artifacts` folder and appear as image cards in chat.
  - AGENT_TOOLSET.md: update the "Where things live" table to add `Services/Harness/` (ITool, ToolRegistry, PolicyGate, ArtifactStore, IChatModelClient) and note the registry-based dispatch.
- Acceptance: `dotnet test LocalAiServer.Tests/LocalAiServer.Tests.csproj --filter ToolDocsContractTests` green; README/doc text matches implemented behavior.
- Verify: docs + preflight
- Pause for user: yes (final slice)
