# Plan: Stabilize and extend Local AI Server

## Context
Single .NET 10 `net10.0-windows` WPF/WinForms app; entry is `App.xaml.cs`, shell is `MainWindow.xaml(.cs)`, shared chat logic is in `Services/ChatController.cs`, and the solution currently has no tests or lint target.
Use `dotnet build LocalAiServer.slnx --configuration Debug` and `dotnet test LocalAiServer.slnx --configuration Debug`; avoid Release/Clean acceptance runs because Release publishes and the current Clean target deletes output data.
Slice 1 establishes an xUnit `LocalAiServer.Tests` project and `InternalsVisibleTo`; later tests use only temp directories, fake HTTP handlers/streams, and pure helpers—never live engines, real LAN clients, API keys, or desktop automation.
Preserve file-scoped namespaces, nullable annotations, explicit usings in the main project, existing user-facing wording, and current defaults unless a slice explicitly changes them.
Observed line numbers refer to the current source; keep changes inside the listed files and do not split the large service/UI modules as part of this work.
Assume execution on Windows with the .NET 10 SDK and NuGet restore access; no build was run during planning, and no CI/lint command is being introduced.

## [x] Slice 1: Add an isolated regression-test project — xUnit test project, solution entry, app-source exclusion, internals grant, smoke test, and reusable temp-directory helper; filtered test and Debug build pass.
- Owner: builder
- Files: LocalAiServer.csproj (edit), LocalAiServer.slnx (edit), AssemblyInfo.cs (edit), LocalAiServer.Tests/LocalAiServer.Tests.csproj (create), LocalAiServer.Tests/SmokeTests.cs (create), LocalAiServer.Tests/TestDirectory.cs (create)
- Requirements:
  - Add `LocalAiServer.Tests/LocalAiServer.Tests.csproj` to `LocalAiServer.slnx`, targeting `net10.0-windows` with `<IsTestProject>true</IsTestProject>`, nullable enabled, `UseWPF` and `UseWindowsForms` enabled, and a `ProjectReference` to `..\LocalAiServer.csproj`.
  - Use only `Microsoft.NET.Test.Sdk` 17.14.1, `xunit` 2.9.3, and `xunit.runner.visualstudio` 2.8.2 (runner marked `PrivateAssets=all`); do not add mocking/assertion frameworks.
  - In the main csproj add `<Compile Remove="LocalAiServer.Tests\**\*.cs" />` so its SDK glob cannot compile test sources into the app. Keep all existing publish/clean properties unchanged in this slice.
  - Add `[assembly: InternalsVisibleTo("LocalAiServer.Tests")]` to `AssemblyInfo.cs` with the required `System.Runtime.CompilerServices` using.
  - `SmokeTests.cs` must verify `new ChatTarget("http://127.0.0.1:8080/v1", null, "local", false, "Local").ChatUrl` equals `http://127.0.0.1:8080/v1/chat/completions`, proving project reference and discovery.
  - `TestDirectory.cs` is an `internal sealed class TestDirectory : IDisposable` that creates a unique directory under `Path.GetTempPath()/LocalAiServer.Tests`, exposes `string Path { get; }`, and recursively deletes it in `Dispose` with a best-effort catch. Reuse it in later tests.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~SmokeTests"` builds both projects and passes the smoke test; `dotnet build LocalAiServer.slnx --configuration Debug` succeeds without duplicate test-source compilation.
- Verify: reviewer + preflight
- Pause for user: no

## [x] Slice 2: Stop Clean from deleting user data — file-based Clean deletion now preserves settings, logs, AiModels, and Resources across configurations; XML regression tests and README note added, with Debug build/tests and isolated Clean simulation passing.
- Owner: builder
- Files: LocalAiServer.csproj (edit), LocalAiServer.Tests/BuildConfigurationTests.cs (create), README.md (edit)
- Requirements:
  - The Release branch of `CleanConfigurationOutput` currently removes all of `bin\Release` (`LocalAiServer.csproj:72-77`), including the runtime `LocalAiServer.json`, models, reference documents, and logs described at lines 55-70.
  - Replace whole-configuration `RemoveDir` deletion for every configuration with file-based deletion modeled on the existing Debug exclusions at lines 79-87. Exclude all `AiModels\**` and `Resources\**` files in configuration root, TFM, and `_build` layouts.
  - Also preserve `LocalAiServer.json`, `LocalAiServer.json.tmp`, `LocalAiServer.json.bak`, `LocalAiServer.log`, and `startup-error.log` at configuration root, TFM, and `_build` levels. Published build artifacts may still be deleted; runtime folders may be removed only when empty. Never remove the configuration directory itself.
  - Update the target comments to describe the preservation guarantee and correct the Release comment at lines 23-25 to say framework-dependent single-file output, matching `<SelfContained>false</SelfContained>` and README requirements.
  - Add an MSBuild/XML regression test that parses the csproj and proves there is no `RemoveDir` for `bin\$(Configuration)`, while runtime and named-user-data exclusions exist. The test must not invoke Clean. Document in README Notes that Clean preserves settings, models, resources, and logs.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~BuildConfigurationTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds; no acceptance step runs Release Clean.
- Verify: reviewer + preflight + docs
- Pause for user: yes

## [x] Slice 3: Normalize invalid numeric settings deterministically — numeric rules extracted with finite-value handling and Load-time change tracking; 49 parameterized regression tests pass.
- Owner: backend
- Files: Services/SettingsService.cs (edit), LocalAiServer.Tests/SettingsServiceTests.cs (create)
- Requirements:
  - `SettingsService.Load` resets some values without setting `changed` (`SettingsService.cs:316-318`), and comparisons alone let non-finite `Temperature`/`BasaltResidentBudgetGb` values through.
  - Extract `internal static bool NormalizeNumericSettings(AppSettings settings)` and call it once during `Load`, OR-ing its return into `changed` before `Save`.
  - Return true iff a value changed. Preserve current rules: `ContextSize < 512` → 32768; `MaxTokens == 0 || MaxTokens < -1` → 16384; negative agent timeout → 0, 1-4 → 5, and legacy 300 → 60.
  - Reset `Temperature` to 0.7 when `!double.IsFinite(value)` or outside 0-2. For `BasaltResidentBudgetGb`, non-finite or negative → 0, values above 32 → 32. Do not impose a new ContextSize upper bound.
  - Add parameterized tests for every boundary, NaN, positive/negative infinity, unchanged valid settings, and verification that a corrected instance would make `changed` true so the normalized values are persisted.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~SettingsServiceTests"` passes.
- Verify: reviewer + preflight
- Pause for user: no

## [x] Slice 4: Recover from malformed persisted paths — safe load-path fallback, isolated Basalt root handling, and per-engine detection isolation; 57 settings tests and Debug build pass.
- Owner: backend
- Files: Services/SettingsService.cs (edit), Services/EngineCatalog.cs (edit), Services/BasaltLocator.cs (edit), LocalAiServer.Tests/SettingsServiceTests.cs (edit)
- Requirements:
  - `ResolveRuntimePath` calls `Path.GetFullPath` (`SettingsService.cs:32-40`), `Load` invokes it outside the deserialization catch, and `BasaltLocator.FindBasalt` performs path operations on settings before its enumeration catch (`BasaltLocator.cs:52-79`). A hand-edited null/invalid path can therefore prevent startup.
  - Add `internal static string ResolveFolderForLoad(string? path, string defaultFolderName)`: empty input resolves the named default; valid input uses `ResolveRuntimePath`; `ArgumentException`, `NotSupportedException`, and `PathTooLongException` fall back to the resolved default. Use it for ModelsFolder and ResourcesFolder while retaining the existing relative-path migration and `changed` tracking.
  - Make `BasaltLocator.FindBasalt` skip malformed model/last-model roots without throwing and continue checking PATH and remaining roots. In `EngineCatalog.Detect`, isolate each engine’s `FindExecutable` call so one malformed engine path cannot prevent detection of the other engines.
  - Do not change `ResolveRuntimePath` itself: UI callers still need invalid input to fail visibly rather than silently rewriting it.
  - Tests cover null-character and overlong persisted values, default fallback, malformed `FindBasalt` inputs not throwing, and `Detect` continuing after one bad engine path.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~SettingsServiceTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [x] Slice 5: Honor Ollama refresh cancellation and reuse connections — Ollama model refresh now reuses one HttpClient, propagates cancellation, and stops before fallback probes/CLI; parsing and cancellation tests pass.
- Owner: backend
- Files: Services/EngineCatalog.cs (edit), LocalAiServer.Tests/EngineCatalogTests.cs (create)
- Requirements:
  - `ListOllamaModelsFromServerAsync` creates an `HttpClient` per refresh and catches every exception (`EngineCatalog.cs:247-285`); the CLI fallback also catches cancellation (`342-401`). A cancelled UI refresh can consequently continue to another port or CLI process.
  - Introduce one process-lifetime `private static readonly HttpClient OllamaHttp` with the existing 1500 ms timeout and use it in `ListOllamaModelsFromServerAsync`.
  - In server and CLI helpers, add `catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }` before other catches. `ListOllamaModelsAsync` must not probe the fallback port or launch `ollama list` after cancellation.
  - Preserve the existing preferred-port → default-port → CLI order when not cancelled and the current empty-list behavior for unavailable Ollama installations.
  - Tests use an already-cancelled token and prove `ListOllamaModelsAsync` throws `OperationCanceledException` without invoking CLI, plus normal model parsing through a testable internal helper if extraction is needed; no real Ollama process or network listener is allowed.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~EngineCatalogTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [x] Slice 6: Make engine callbacks and shutdown ownership-safe — generation-guarded process callbacks, atomic launch generations, locked ownership handoffs, and generation-qualified job cleanup; stale processes and Stop no longer clobber newer launches. 23 engine-manager tests and Debug build pass.
- Owner: builder
- Files: Services/EngineServerManager.cs (edit), LocalAiServer.Tests/EngineServerManagerTests.cs (create)
- Requirements:
  - Process `Exited` handlers and `MonitorUntilReadyAsync` use shared `State`/`Port` without proving that the callback still belongs to the active launch (`EngineServerManager.cs:214-225,555-650`). A stale process can fail or mark a newer launch ready.
  - Capture the launch generation and selected port in each callback. Add `internal static bool ShouldApplyProcessUpdate(int callbackGeneration, int currentGeneration, bool stopRequested, bool isCurrentProcess)` returning true only for equal generations, no stop request, and the same `_process` instance. Check it before every Exited/monitor state mutation and use `Volatile.Read` for `_startGeneration`.
  - Change the monitor signature to receive its launch generation and port, build its health URL from that captured port, and make `IsRunning` return false rather than throw if `_process` is concurrently disposed. Stop/restart increments must invalidate callbacks before killing the old process.
  - Remove `KillPortListener` and its `netstat.exe` parsing (`772-835`) instead of killing any listening process whose name merely contains Basalt/llama/Ollama. `CleanupAfterStop` must rely on the tracked process tree and kill-on-close job handle, and must never sweep adopted Ollama or an unrelated user engine.
  - Keep `CloseJobHandle` idempotent and call it on Stop, start-failure cleanup, timeout cleanup, and Dispose without closing a newly assigned job.
  - Tests exercise the generation predicate and read the source to assert no `netstat.exe`/`KillPortListener` path remains; no real process is killed by tests.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~EngineServerManagerTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: yes

## [ ] Slice 7: Use configured context for standalone Ollama
- Owner: builder
- Files: Services/EngineServerManager.cs (edit), Services/ChatController.cs (edit), Services/WebChatServer.cs (edit), MainWindow.xaml.cs (edit), LocalAiServer.Tests/EngineContextTests.cs (create)
- Requirements:
  - Ollama standalone receives `OLLAMA_CONTEXT_LENGTH=settings.ContextSize` (`EngineCatalog.cs:179-184`), but desktop and browser budgeting always clamp Ollama to 4096 (`ChatController.cs:898-905`, `WebChatServer.cs:524-529`). Only an adopted server needs that conservative clamp.
  - Add `public int EffectiveContextTokens(AppSettings settings)` to `EngineServerManager`, delegating to `internal static int ResolveEffectiveContextTokens(AppSettings settings, bool adoptedServer)`: Remote → `ContextSize`; Ollama adopted → `Math.Min(ContextSize,4096)`; all other cases → `ContextSize`. Mark `_adoptedServer` volatile because browser/status callers read it off the UI thread.
  - Replace `ChatController.EffectiveContextTokens` logic with a call to the server method. Add an optional `Func<int>? contextTokensProvider` constructor argument/field to `WebChatServer`, plus `internal int ContextTokensForRequest(AppSettings settings)` that invokes the provider when supplied and otherwise applies the conservative existing fallback; `HandleChatAsync` calls this helper.
  - Pass `() => _server.EffectiveContextTokens(_settingsService.Settings)` from `MainWindow` at its `new WebChatServer` call (`MainWindow.xaml.cs:167-174`). Keep `ChatClient.ResolveContextTokens` unchanged for callers that explicitly provide the computed value.
  - Tests cover remote, Basalt/llama.cpp, standalone Ollama above/below 4096, adopted Ollama, and provider delegation; no running server is needed.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~EngineContextTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 8: Propagate cancellation through desktop tool execution
- Owner: backend
- Files: Services/ChatController.cs (edit), LocalAiServer.Tests/ChatControllerTests.cs (create)
- Requirements:
  - `ChatController.ExecuteToolAsync` catches `OperationCanceledException` in its general catch and converts Stop into a tool result (`ChatController.cs:2209-2214`). It also omits the supplied token for web search/fetch, system info, and download calls (`1470-1486,1554-1569`).
  - Change visibility to `internal` for direct regression testing, call `cancellationToken.ThrowIfCancellationRequested()` before dispatch, and add `catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }` before the general catch.
  - Pass the token to `WebTools.SearchAsync`, `WebTools.FetchAsync`, `PcTools.SystemInfoAsync`, and `PcTools.DownloadFileAsync`; keep existing `run_command` and action-tool token behavior unchanged.
  - Wrap the best-effort `await PcTools.RestoreTaskLayoutAsync()` in `SendAsync.finally` (`577`) in try/catch logging so cleanup failure cannot bypass `_streamCts = null`, `cancellation.Dispose`, and `IsStreaming = false` at lines 596-599.
  - Tests construct a controller with `SettingsService`, `EngineServerManager`, `ResourceStore`, no owner, and a no-op log; pre-cancel a token and assert tool execution throws rather than returning an `"Error:"` ToolResult. Dispose the engine manager and use no live network.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~ChatControllerTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 9: Validate every public web request and redirect
- Owner: builder
- Files: Services/WebTools.cs (edit), Services/PcTools.cs (edit), LocalAiServer.Tests/WebToolsTests.cs (create)
- Requirements:
  - `WebTools.FetchAsync` currently resolves once then uses auto-redirecting `HttpClient` (`WebTools.cs:76-103`), so redirects bypass private-address checks; DNS is synchronous and unbounded. `PcTools.DownloadFileAsync` uses the same client (`PcTools.cs:353-384`).
  - Add `internal static Task<HttpResponseMessage> SendPublicAsync(Uri uri, HttpClient client, Func<string,CancellationToken,Task<IPAddress[]>> resolveHost, CancellationToken cancellationToken)` and a production overload that supplies `WebTools.Http` and `Dns.GetHostAddressesAsync`.
  - Before every request, resolve with a linked five-second DNS timeout and fail closed on DNS error. Reject loopback, unspecified, IPv4-mapped private, `0.0.0.0/8`, `10/8`, `100.64/10`, `127/8`, `169.254/16`, `172.16/12`, `192.168/16`, IPv6 `fc00::/7`, `fe80::/10`, `fec0::/10`, and multicast addresses. Only absolute HTTP/HTTPS URIs are valid.
  - Disable auto-redirect on the shared handler. Handle 301/302/303/307/308 manually with at most three redirects, resolving relative `Location` values against the current URI, disposing each redirect response, and revalidating each target. Missing/invalid Location or a fourth redirect throws `InvalidOperationException` with a concise user-safe message.
  - Route `SearchAsync`, `FetchAsync`, and `PcTools.DownloadFileAsync` through this helper; retain existing success-status handling and PcTools’ 100 MB download cap. Never send the initial request before validation.
  - Tests use fake resolvers/handlers to prove no request for private input, DNS failure/timeout fail-closed behavior, relative redirect success, redirect-to-private rejection after exactly one request, and IPv4-mapped/IPv6 private rejection.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~WebToolsTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 10: Stream and bound web response bodies
- Owner: backend
- Files: Services/WebTools.cs (edit), LocalAiServer.Tests/WebToolsTests.cs (edit)
- Requirements:
  - `FetchAsync` checks `ContentLength` but otherwise calls `ReadAsStringAsync` (`WebTools.cs:91-100`), allowing an unknown-length or misreported response to allocate without the intended 3,000,000-byte cap.
  - Add `internal static Task<string> ReadBoundedTextAsync(HttpContent content, CancellationToken cancellationToken)` and use it for search/fetch responses. Reject declared lengths above 3,000,000 bytes before reading; otherwise read the content stream in chunks and stop with `InvalidOperationException("The page is too large to fetch.")` as soon as the cap is exceeded.
  - Accept missing content type for backwards compatibility and text-like `text/*`, `application/xhtml+xml`, and `application/json`; reject other media types before buffering. Honor a valid declared charset and BOM, defaulting to UTF-8 for absent/invalid charsets.
  - Keep script/style removal, HTML decoding, whitespace collapsing, and the final 6000-character truncation. Network/status exceptions retain current caller behavior; size/type validation errors become `"Error: …"` results from `FetchAsync`, not partially decoded content.
  - Tests cover declared oversize, unknown-length oversize one byte over cap, exact-cap success, UTF-8 and BOM input, unsupported binary content, HTML cleanup, cancellation, and a stream that ends prematurely.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~WebToolsTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 11: Make network-chat startup atomic and check actual ports
- Owner: builder
- Files: Services/WebChatServer.cs (edit), MainWindow.xaml.cs (edit), LocalAiServer.Tests/WebChatServerTests.cs (create)
- Requirements:
  - `TryStart` assigns `_listener` before `CreateSelfSignedCertificate` (`WebChatServer.cs:125-149`) and can throw instead of returning false, leaving a listener/certificate behind. It also compares only the configured engine port (`119-123`), not the running adopted port.
  - Wrap listener/certificate/accept-loop initialization in one failure path that stops and disposes partial resources, clears listener/port/LAN/HTTPS state, and returns `false` with the original exception message in `error`. A subsequent `TryStart` on the same port must be able to succeed.
  - Add optional constructor dependencies `Func<int>? enginePortProvider = null` and `Func<string?,X509Certificate2>? certificateFactory = null`; default the factory to `CreateSelfSignedCertificate`. Validate the requested port range and, in local mode, reject it when it equals either settings.Port or a positive actual provider port **before** the already-running no-op check. Pass `() => _server.Port` from `MainWindow.xaml.cs` at the existing constructor call.
  - Do not change certificate generation/store cleanup behavior beyond guaranteeing cleanup on initialization failure. Keep the existing no-op fast path only when port and HTTPS mode match.
  - Tests inject a throwing certificate factory and assert false/no running listener, then switch HTTPS off and prove a retry on the same port succeeds; use a fake actual port to prove conflict rejection before binding. No certificate is written by tests.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~WebChatServerTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 12: Bound and validate network-chat HTTP parsing
- Owner: builder
- Files: Services/WebChatServer.cs (edit), LocalAiServer.Tests/WebChatServerTests.cs (edit)
- Requirements:
  - `BufferedNetworkReader.ReadLineAsync` permits an 8 MB header line (`WebChatServer.cs:951-972`), header count is unbounded, and chunked bodies discard any two trailing bytes without checking CRLF (`851-854`).
  - Add a 16,384-byte request/header-line cap and a 100-header cap, returning HTTP 400 JSON rather than only logging `HttpStatusException`. Keep the existing 30-second read timeout and 8 MB total body cap.
  - Require exactly `\r\n` after every nonempty chunk; malformed chunk size or terminator → 400. Preserve support for chunk extensions and discarded trailers.
  - Make `HttpStatusException`, `BufferedNetworkReader`, `ReadBodyAsync`, `ParseChatTurns`, and `IsValidImageDataUri` internal only as needed for tests. Avoid `uri.ToLowerInvariant()` in image validation (`783-803`); use `StartsWith(..., StringComparison.OrdinalIgnoreCase)` so multi-megabyte photos are not copied merely to check their prefix.
  - Preserve role filtering, last-user requirement, 200-message/100k-message/400k-history caps, two-image/message and five-million-total-image-character caps, and 1,500,000 decoded-byte/image limits.
  - Tests use MemoryStream for valid/invalid Content-Length and chunked bodies, overlong lines, bad CRLF, malformed JSON, non-user final turn, image count/size/base64 edges, and a mixed-case valid data-URI prefix.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~WebChatServerTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 13: Index eligible resources with one metadata scan
- Owner: builder
- Files: Services/ResourceStore.cs (edit), LocalAiServer.Tests/ResourceStoreTests.cs (create)
- Requirements:
  - `ReloadAsync` and `ComputeSignature` sort/take the first 500 filesystem entries before supported-type/size filtering (`ResourceStore.cs:109-148,206-249`), so 500 unsupported or oversized names can hide every later valid document. A changed folder is also enumerated/stat’ed twice by `EnsureLoadedAsync` → `ReloadAsync`.
  - Introduce `private sealed record ResourceScan(IReadOnlyList<ResourceDocument> Documents, string Signature, int Skipped)` and `private static ResourceScan ScanFolder(string folder)` shared by reload/signature logic.
  - Deterministically order relative paths, count unsupported/oversize entries as skipped, and cap at 500 **eligible** documents (supported extension and length ≤20 MiB). Signature data must describe the same eligible set; stat failures use stable `?` markers, and missing/enumeration-failed folders retain current empty behavior.
  - `ReloadAsync` scans once under `_reloadGate`. `EnsureLoadedAsync` captures the snapshot it compares against, scans once off the caller thread, then takes the gate only on mismatch. Publish the precomputed scan only if that captured snapshot is still current; if another reload published meanwhile, return when the new signature matches or discard the stale scan and rescan before publishing. Keep one immutable snapshot assignment so a stale scan cannot overwrite a newer snapshot.
  - Tests create 500 alphabetically earlier `.bin` files plus a later `.txt`, an oversized earlier `.txt` plus a valid later one, and verify valid files are indexed. Also verify unchanged `EnsureLoadedAsync` preserves the Documents reference and add/modify/delete produces a new snapshot.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~ResourceStoreTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 14: Bound attachment reads before allocation
- Owner: backend
- Files: Services/ChatController.cs (edit), LocalAiServer.Tests/ChatAttachmentTests.cs (create)
- Requirements:
  - `AttachFile` calls `File.ReadAllText` before truncating to 100,000 chars (`ChatController.cs:2435-2449`), and `TryAddImage` calls `File.ReadAllBytes` before its 25 MiB check (`2464-2473`). Large attachments can exhaust memory before validation.
  - Add `internal static string ReadTextAttachment(string path)` that opens a `FileStream` with `FileShare.Read`, uses `StreamReader` with BOM detection, and reads at most 100,000 chars into a bounded buffer/StringBuilder. `AttachFile` appends exactly that result using its existing newline rule.
  - In `TryAddImage`, stat first and reject missing, empty, or >25 MiB files before reading; preserve the existing >25 MiB user message and PNG/JPEG/re-encoding behavior for accepted files. No attachment-count limit is introduced.
  - Tests use sparse files larger than each limit, prove rejection/capping without full-file allocation, verify an existing draft gets one newline, and check unsupported extensions remain ignored. Use `TestDirectory` and no actual image decode for the oversize test.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~ChatAttachmentTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 15: Make chat-link downloads bounded and failure-safe
- Owner: backend
- Files: Services/LinkOpener.cs (edit), LocalAiServer.Tests/LinkOpenerTests.cs (create)
- Requirements:
  - `LinkOpener.DownloadAsync` has no byte cap, leaves partial files on error, and uses check-then-`File.Create` (`LinkOpener.cs:102-116,150-162`), unlike the bounded image path at lines 119-147.
  - Add `private const long MaxDownloadBytes = 500L * 1024 * 1024` and `internal static Task<string> DownloadAsync(string url, HttpClient client, string downloadsFolder, long maxDownloadBytes, CancellationToken cancellationToken)`; the existing public overload delegates with the static client, user Downloads folder, and constant.
  - Use `ResponseHeadersRead`, reject declared/actual content above the limit, and apply one linked five-minute timeout across headers and copying. Preserve HTTP/HTTPS validation, filename sanitization, suffix naming, cancellation, and HTTP exceptions for `ChatView`’s browser fallback.
  - Write with `FileMode.CreateNew` so a race cannot overwrite an existing file; retry the next numeric suffix only when the candidate now exists. On timeout, cancellation, oversize, HTTP, or copy failure, dispose the stream and delete only the partial file created by this operation.
  - Tests use fake handlers and small injected limits for declared/unknown-length oversize, mid-stream failure cleanup, pre-cancel cleanup, existing-file preservation, suffix creation, and successful exact-limit content.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~LinkOpenerTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 16: Cache bounded resource extractions
- Owner: builder
- Files: Services/ResourceStore.cs (edit), LocalAiServer.Tests/ResourceStoreTests.cs (edit)
- Requirements:
  - `SearchAsync`, `BuildPromptContextAsync`, and `ReadAsync` independently call `ExtractTextAsync` (`ResourceStore.cs:301,473,380`), reparsing the same Office/PDF/text file several times in one conversation.
  - Add a thread-safe four-entry LRU keyed by folder, relative path, indexed size, and modified UTC ticks. Cache the result of extracting at `MaxStoredCharsPerFile`, including empty/failed-to-extract results; never cache beyond the existing 200,000-char/file and 20 MiB limits.
  - Serve smaller requested windows from a cached full extraction, recomputing the returned `Truncated` flag for that window. Do not hold the cache lock during file I/O; concurrent duplicate extraction is acceptable, but insertion and lookup must be atomic and bounded to four entries.
  - Clear the cache whenever a new resource snapshot is published. Changed file metadata must miss, and different folders/documents must never share entries.
  - Add `internal int ExtractionCount` incremented only for actual extraction (useful diagnostics and assertions), not cache hits. Tests prove repeated reads with different chunk sizes parse once, edit + `EnsureLoadedAsync` invalidates stale text, and a fifth document evicts the least-recently-used entry.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~ResourceStoreTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 17: Coalesce each network stream chunk into one write
- Owner: backend
- Files: Services/WebChatServer.cs (edit), LocalAiServer.Tests/WebChatServerTests.cs (edit)
- Requirements:
  - `WriteChunkAsync` currently performs header, payload, CRLF, and flush as separate stream operations for every streamed token (`WebChatServer.cs:918-925`), multiplying socket/TLS work.
  - Change it to `internal static async Task WriteChunkAsync(Stream stream, byte[] data, CancellationToken cancellationToken = default)` and update callers to pass their generation/server token.
  - Keep empty writes as a no-op. For nonempty data, rent one buffer from `ArrayPool<byte>.Shared`, encode the same uppercase-hex chunk header, payload, and trailing CRLF contiguously, perform one `WriteAsync(ReadOnlyMemory<byte>, token)` and one `FlushAsync(token)`, then return the buffer in `finally`. Preserve chunk framing and error behavior.
  - Tests use a write-counting MemoryStream to assert exactly one data write and identical bytes for empty, ASCII, multibyte UTF-8, and boundary-sized chunks, plus pre-cancellation and propagation of a failed write.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~WebChatServerTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 18: Reduce file-search and window-enumeration overhead
- Owner: backend
- Files: Services/PcTools.cs (edit), Services/WindowTools.cs (edit), LocalAiServer.Tests/PcToolsFileTests.cs (create)
- Requirements:
  - `PcTools.FindFiles` currently allocates both `Directory.GetFiles` and `Directory.GetDirectories` arrays per visited directory (`PcTools.cs:193-224`), up to 5000 directories per call.
  - Replace this with one `DirectoryInfo.EnumerateFileSystemInfos()` pass per directory: process `FileInfo` matches and push `DirectoryInfo` children except `.venv`, `__pycache__`, `.git`, and `node_modules`. Preserve wildcard semantics, `MaxFindResults=100`, `MaxFindFolders=5000`, and current messages.
  - In `WindowTools.EnumerateWindows`, dispose the `Process` returned by `Process.GetProcessById` (`WindowTools.cs:509-515`) after reading `ProcessName`; use a using declaration inside the try so repeated list operations do not retain process objects.
  - Tests cover nested results, `*`/`?` matching, skipped directories, inaccessible/missing roots returning current errors/empty results, and the 100-result footer. Tests do not assert OS enumeration order beyond sorting before comparison.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~PcToolsFileTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 19: Virtualize desktop chat message containers
- Owner: frontend
- Files: ChatView.xaml (edit), LocalAiServer.Tests/XamlContractTests.cs (create)
- Requirements:
  - The shared message `ItemsControl` materializes every RichTextBox/image/storyboard container (`ChatView.xaml:67-232`); the 120-message cap limits growth but not the cost of off-screen containers.
  - On `ChatScroll`, enable content scrolling. On `MessagesList`, set `VirtualizingPanel.IsVirtualizing="True"` and `VirtualizingPanel.VirtualizationMode="Recycling"`, and supply an `ItemsPanelTemplate` containing `VirtualizingStackPanel`.
  - Keep the existing DataTemplate, bottom-scroll capture in `Controller_ScrollRequested`, shared two-window bindings, selection/copy behavior, and retention caps unchanged. Do not enable row virtualization on the attachment list.
  - Add an XML contract test that loads `ChatView.xaml`, resolves WPF attached-property names, and asserts the virtualizing panel and recycling settings are present. This checks the configuration without requiring a desktop STA session in preflight.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~XamlContractTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` compiles the XAML successfully.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 20: Add a loopback-only network-chat mode
- Owner: builder
- Files: Models/AppSettings.cs (edit), Services/WebChatServer.cs (edit), LocalAiServer.Tests/WebChatLoopbackTests.cs (create)
- Requirements:
  - Add `public bool WebChatLoopbackOnly { get; set; }` to `AppSettings`, default **false** so existing LAN behavior and existing JSON are backwards compatible. Document the property next to `WebChatUseHttps`.
  - Track the active bind mode in `WebChatServer`. The running no-op check must include this mode; changing it through Settings must restart the listener just like an HTTPS/port change.
  - Add `internal static IPAddress GetBindAddress(bool loopbackOnly)` returning `IPAddress.Loopback` or `IPAddress.Any`, and use it for `TcpListener`. In loopback mode set `LanAddress` to `127.0.0.1`; otherwise retain `GetLanAddress`. URL scheme/port formatting and HTTPS SAN generation remain unchanged.
  - Add `loopbackOnly` to `StatusPayload` using the active mode. `Stop` resets runtime bind state but must not mutate the persisted setting.
  - Tests verify the default is false, pure bind-address selection, and a real loopback-only `TryStart` reports `http://127.0.0.1:<port>` and stops cleanly; use a free ephemeral test port, no external connection, and HTTPS off.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~WebChatLoopbackTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` succeeds.
- Verify: reviewer + preflight
- Pause for user: no

## [ ] Slice 21: Expose loopback mode in Settings and docs
- Owner: frontend
- Files: MainWindow.xaml (edit), MainWindow.xaml.cs (edit), LocalAiServer.Tests/NetworkSettingsUiTests.cs (create), README.md (edit)
- Requirements:
  - In the Network Chat card after `WebChatEnabledCheck` (`MainWindow.xaml:693-717`), add `WebChatLoopbackCheck` using the same `BehaviorCheck_Changed` handlers. Label it `Allow browser chat on this PC only (127.0.0.1; no LAN access)` and explain that it is off by default.
  - Name the firewall button `AllowFirewallBtn`; set `IsEnabled = !settings.WebChatLoopbackOnly` before any early return in `UpdateWebChatUi`, and make `AllowFirewall_Click` log and return without elevation if loopback mode is active. In `LoadSettingsIntoPanel`, load the new checkbox; in `BehaviorCheck_Changed`, persist `settings.WebChatLoopbackOnly` before calling `UpdateWebChatServer`; in `RestoreDefaults_Click`, copy the default like the other network flags.
  - `UpdateWebChatUi` must show `Local browser chat: <url>` in loopback mode and retain `Network chat: <url>` otherwise. Firewall/port validation remains unchanged.
  - Add a XAML/source contract test proving the checkbox and named firewall button exist and are wired, and README Network Chat/settings-table text explains loopback-only mode, its 127.0.0.1 URL, off default, and that no firewall rule is needed.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~NetworkSettingsUiTests"` passes and `dotnet build LocalAiServer.slnx --configuration Debug` compiles all event/control references.
- Verify: reviewer + preflight + docs
- Pause for user: no

## [ ] Slice 22: Make chat history retention configurable
- Owner: builder
- Files: Models/AppSettings.cs (edit), Services/SettingsService.cs (edit), Services/ChatController.cs (edit), MainWindow.xaml.cs (edit), LocalAiServer.Tests/ChatHistorySettingsTests.cs (create), README.md (edit)
- Requirements:
  - Add `public int ChatHistoryMessageLimit { get; set; } = 120` to `AppSettings`, preserving the current `MaxChatMessages` default. Accept 20-500; values outside that range normalize to 120 through `NormalizeNumericSettings`, with `changed=true` only when corrected.
  - Replace `PruneOldMessages`’ hardcoded count (`ChatController.cs:34,852-870`) with the live setting while retaining the 500,000-character and 12-image caps, newest-two protection, and oldest-first removal. A lower setting applies on the next added message; no timer/background prune is added.
  - Copy the default in `MainWindow.RestoreDefaults_Click` alongside ContextSize/MaxTokens. This is intentionally a JSON-only advanced option, following the existing `BasaltResidentBudgetGb` convention; no new Settings control is required.
  - Tests verify 19/501/valid normalization and construct a controller with limit 20, add 25 short public `AddSystemMessage` entries, and assert exactly 20 remain with the newest two preserved. Test 500,000-char pruning still wins when it is stricter.
  - README Notes documents `"ChatHistoryMessageLimit": 120`, the 20-500 range, oldest-first pruning, and that the existing text/image caps still apply.
- Acceptance: `dotnet test LocalAiServer.slnx --configuration Debug --filter "FullyQualifiedName~ChatHistorySettingsTests"` passes, followed by `dotnet test LocalAiServer.slnx --configuration Debug` for the full suite and `dotnet build LocalAiServer.slnx --configuration Debug`.
- Verify: reviewer + preflight + docs
- Pause for user: yes
