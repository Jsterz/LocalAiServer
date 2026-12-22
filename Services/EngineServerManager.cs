using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

public enum ServerState
{
    Stopped,
    Starting,
    Running,
    Failed
}

/// <summary>
/// Starts, stops and monitors whichever local AI engine is selected in settings
/// (Basalt, llama.cpp or Ollama). Engines manage their own VRAM/RAM split, so the
/// manager only launches the process and watches its health endpoint.
/// </summary>
public sealed class EngineServerManager : IDisposable
{
    private static readonly Regex AnsiRegex = new(
        @"\x1B\[[0-9;?]*[ -/]*[@-~]",
        RegexOptions.Compiled);

    private static readonly Regex LoadPercentRegex = new(
        "\"percent\"\\s*:\\s*(\\d+(?:\\.\\d+)?)",
        RegexOptions.Compiled);

    private readonly HttpClient _healthClient = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly HttpClient _unloadClient;
    private readonly HashSet<string> _loadedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _loadedModelsLock = new();
    private Process? _process;
    private Process? _setupProcess;
    private volatile bool _stopRequested;
    // Bumped only via Interlocked.Increment and read only via Volatile.Read
    // (or inside the Interlocked call itself): a non-atomic ++ could be lost
    // to a concurrent bump, letting two launches capture one generation so
    // one launch's cleanup could close the other's kill-on-close job.
    private int _startGeneration;
    private CancellationTokenSource? _monitorCts;
    private bool _disposed;
    // Volatile: browser/status callers read it off the UI thread through
    // EffectiveContextTokens while a launch on the UI thread may flip it.
    private volatile bool _adoptedServer;
    private IntPtr _jobHandle = IntPtr.Zero;
    // Generation of the launch that owns _jobHandle (0 = no job assigned).
    private int _jobHandleGeneration;
    private string _displayName = "Server";

    /// <summary>
    /// Serializes every ownership change of the tracked process and the
    /// kill-on-close job handle: StartAsync's install (fresh launch or adopted
    /// Ollama), Stop/Dispose's process capture-and-clear, AssignToJob's
    /// generation-qualified job rotation, CloseJobHandleForLaunch's take, and
    /// the readiness monitor's timeout failure/kill plus its final cleanup.
    /// Every section is short and fully synchronous — none ever awaits — so a
    /// stale callback can never dispose a newer launch's process or close its
    /// job handle, two cleanups can never double-close a handle being rotated,
    /// and two launches can never race through the same swap.
    /// </summary>
    private readonly object _launchHandoffLock = new();

    public EngineServerManager() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(3) }) { }

    internal EngineServerManager(HttpClient unloadClient)
    {
        _unloadClient = unloadClient;
    }

    public ServerState State { get; private set; } = ServerState.Stopped;

    public string? LastError { get; private set; }

    public int Port { get; private set; }

    /// <summary>The executable path resolved for the current/last launch (for persisting in settings).</summary>
    public string? ResolvedExePath { get; private set; }

    /// <summary>Model load progress (0-100) while Starting, when the engine reports it.</summary>
    public int? LoadPercent { get; private set; }

    /// <summary>False (never throwing) when no process is tracked or it was disposed concurrently.</summary>
    public bool IsRunning
    {
        get
        {
            try { return _process is { HasExited: false }; }
            catch { return false; }
        }
    }

    /// <summary>PID of the launched engine process, or null when none is running (incl. adopted Ollama).</summary>
    public int? ProcessId
    {
        get
        {
            try { return _process is { HasExited: false } p ? p.Id : null; }
            catch { return null; }
        }
    }

    public event EventHandler<ServerState>? StateChanged;

    public event EventHandler<string>? LogReceived;

    public async Task StartAsync(AppSettings settings, string modelPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (State == ServerState.Running) throw new InvalidOperationException("The AI server is already running.");
        if (State == ServerState.Starting) return;

        // Atomic: two concurrent StartAsync calls must never capture the
        // same generation — a lost bump would let one launch's generation-
        // qualified cleanup close the other's kill-on-close job.
        var generation = Interlocked.Increment(ref _startGeneration);
        SetState(ServerState.Starting);
        _stopRequested = false;
        LastError = null;
        LoadPercent = null;

        var descriptor = EngineCatalog.Get(settings.EngineKindValue);
        _displayName = descriptor.DisplayName;

        if (descriptor.Kind != EngineKind.Ollama &&
            (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath)))
        {
            Fail("The selected model file could not be found.");
            throw new FileNotFoundException("The selected model file could not be found.", modelPath);
        }

        // Ollama: reuse an already-running server (e.g. the desktop app's on the default
        // port) instead of launching a second serve. A second serve uses the on-disk file
        // store (~/.ollama/models), while the desktop server may hold different models;
        // chat then fails with "model ... not found". Adopting keeps list, chat and
        // health checks pointed at the one server that actually has the models.
        if (descriptor.Kind == EngineKind.Ollama)
        {
            // A desktop-app server that is still booting answers /api/tags only after a
            // second or two, so probe a few times before deciding to launch a second serve.
            string? ollamaExe;
            try
            {
                ollamaExe = descriptor.FindExecutable(settings);
            }
            catch (Exception ex)
            {
                if (State == ServerState.Starting) Fail(ex.Message);
                throw;
            }

            var adoptedPort = await ProbeOllamaPortWithRetryAsync(settings.Port, retryWhenUnreachable: ollamaExe is not null);
            if (adoptedPort is null && settings.Port != EngineCatalog.DefaultOllamaPort)
            {
                adoptedPort = await ProbeOllamaPortWithRetryAsync(EngineCatalog.DefaultOllamaPort, retryWhenUnreachable: ollamaExe is not null);
            }

            if (generation != Volatile.Read(ref _startGeneration) || _stopRequested) return;

            if (adoptedPort is not null)
            {
                _adoptedServer = true;
                ResolvedExePath = ollamaExe;

                // The ownership change joins the same serialized handoff as a
                // fresh launch's install: two racing StartAsync calls can no
                // longer interleave their tracked-process swaps (one disposing
                // a process another launch just installed or adopted). Fully
                // synchronous — nothing awaits while the lock is held; state
                // and log changes stay outside it.
                lock (_launchHandoffLock)
                {
                    _process?.Dispose();
                    _process = null;
                }

                Port = adoptedPort.Value;
                LastError = null;
                LoadPercent = null;
                SetState(ServerState.Running);
                Log($"[app] Using the already-running Ollama server on http://127.0.0.1:{Port}, not launching a second one. Stop will leave it running.");
                return;
            }
        }

        _adoptedServer = false;
        try
        {
            ResolvedExePath = descriptor.FindExecutable(settings);
        }
        catch (Exception ex)
        {
            if (State == ServerState.Starting) Fail(ex.Message);
            throw;
        }

        if (ResolvedExePath is null)
        {
            var message =
                $"{descriptor.DisplayName} was not found. Install it so its server command works on this machine " +
                "(PATH or next to your models folder), then reopen this app.";
            Fail(message);
            throw new FileNotFoundException(message);
        }

        // Basalt's serve command runs its Python server as a child process and uses
        // the .venv at the archive root when present. Archives ship without one, and
        // creating it used to be a manual step (`uv sync`, or py -3.12 -m venv + pip);
        // do it automatically here on first start instead. No-op when healthy.
        if (descriptor.Kind == EngineKind.Basalt)
        {
            SetState(ServerState.Starting);
            LastError = null;
            LoadPercent = null;
            Port = settings.Port;
            try
            {
                await EnsureBasaltPythonAsync(ResolvedExePath!);
            }
            catch (Exception ex)
            {
                if (State == ServerState.Starting) Fail(ex.Message);
                throw;
            }
        }

        ProcessStartInfo startInfo;
        try
        {
            startInfo = descriptor.BuildStartInfo(ResolvedExePath!, settings, modelPath);
        }
        catch (Exception ex)
        {
            if (State == ServerState.Starting) Fail(ex.Message);
            throw;
        }

        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardInput = true;
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        // The handler captures this launch's generation so a stale process can
        // never fail a newer launch: it must still be the current generation,
        // no stop may have been requested since, and the process it captured
        // must still be the tracked one.
        process.Exited += (_, _) =>
        {
            int? code = null;
            try { code = process.ExitCode; } catch { /* process already disposed */ }

            if (!ShouldApplyProcessUpdate(generation, Volatile.Read(ref _startGeneration), _stopRequested, ReferenceEquals(_process, process)))
            {
                return;
            }

            if (State is ServerState.Starting or ServerState.Running)
            {
                Log($"[app] {_displayName} exited{(code is null ? "" : $" with code {code}")}.");
                LastError = $"{_displayName} exited{(code is null ? "" : $" with code {code}")}.";
                SetState(ServerState.Failed);
            }
        };

        // Install this launch as one atomic step. The guard, the tracked
        // process swap and the job rotation all run under the same handoff
        // lock the monitor's timeout cleanup re-checks under, so a stale
        // monitor can never dispose this process or close the job handle it
        // just assigned, and a concurrent launch fails the guard inside the
        // lock instead of racing through the same swap.
        lock (_launchHandoffLock)
        {
            if (generation != Volatile.Read(ref _startGeneration) || _stopRequested || State == ServerState.Running)
            {
                process.Dispose();
                return;
            }
            if (_process is { HasExited: false } previous)
            {
                try { previous.Kill(entireProcessTree: true); } catch { }
            }
            _process?.Dispose();
            _process = process;
            Port = settings.Port;
            LastError = null;
            LoadPercent = null;
            SetState(ServerState.Starting);

            try
            {
                process.Start();
                AssignToJob(process, generation);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                Fail($"Could not start {_displayName}: " + ex.Message);
                process.Dispose();
                _process = null;
                // Generation-qualified: only this failing launch's own job
                // closes. A previous launch's handle (when the failure hit
                // before the rotation) stays armed for the next rotation or
                // app exit to close, and a newer launch — which cannot install
                // while this launch holds the handoff lock — is never touched.
                CloseJobHandleForLaunch(generation);
                throw;
            }
        }

        Log($"[app] Started \"{ResolvedExePath}\" {string.Join(' ', startInfo.ArgumentList)}");

        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = new CancellationTokenSource();
        var token = _monitorCts.Token;
        _ = MonitorUntilReadyAsync(descriptor, process, generation, Port, token);

        await Task.CompletedTask;
    }

    /// <summary>How Basalt's Python environment can be rebuilt from an archive's files.</summary>
    internal enum BasaltPythonSetupKind
    {
        None,
        Requirements,
        UvProject
    }

    /// <summary>
    /// Makes sure Basalt's Python environment exists at the install root. The release
    /// archive ships without a .venv: <c>basalt serve</c> uses
    /// <c>.venv\Scripts\python.exe</c> as a child process when it is there, so without
    /// one the server dies at startup. Current archives are uv projects
    /// (<c>pyproject.toml</c> + <c>uv.lock</c>), synced with <c>uv sync</c>; older
    /// archives with <c>requirements.txt</c> keep the venv + pip path. Creating it
    /// was a manual step once per archive; do it here instead on first start. A
    /// healthy venv is left untouched. All output goes to the app log.
    /// </summary>
    private async Task EnsureBasaltPythonAsync(string exePath)
    {
        var exeDir = Path.GetDirectoryName(exePath) ?? "";
        var installRoot = Path.GetFileName(exeDir).Equals("bin", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(exeDir) ?? exeDir
            : exeDir;

        var venvDir = Path.Combine(installRoot, ".venv");
        var venvPython = Path.Combine(venvDir, "Scripts", "python.exe");

        if (File.Exists(venvPython) && await ProbeBasaltPythonAsync(venvPython))
        {
            return;
        }

        ThrowIfStopRequested();

        var setup = DetectBasaltPythonSetup(installRoot);
        if (setup == BasaltPythonSetupKind.None)
        {
            var message =
                $"Basalt's Python environment is missing under \"{installRoot}\" and no pyproject.toml or requirements.txt was found there to rebuild it. " +
                "Re-extract the Basalt release archive, then press Start again.";
            Fail(message);
            throw new InvalidOperationException(message);
        }

        Log("[app] Basalt Python environment (.venv) is missing or unhealthy, creating it now (one-time setup, needs network)…");
        if (Directory.Exists(venvDir))
        {
            try
            {
                Directory.Delete(venvDir, recursive: true);
            }
            catch (Exception ex)
            {
                var message = $"Could not remove the unhealthy Basalt Python environment under \"{installRoot}\" ({ex.Message}). Close anything using it, then press Start again.";
                Fail(message);
                throw new InvalidOperationException(message);
            }
        }

        if (setup == BasaltPythonSetupKind.UvProject)
        {
            await SyncBasaltPythonWithUvAsync(installRoot);
        }
        else
        {
            await CreateBasaltPythonWithPipAsync(installRoot);
        }

        ThrowIfStopRequested();

        if (!File.Exists(venvPython) || !await ProbeBasaltPythonAsync(venvPython))
        {
            var message =
                "Basalt's Python environment (.venv) was created but its dependencies could not be imported. " +
                "Check the log above, then press Start again.";
            Fail(message);
            throw new InvalidOperationException(message);
        }

        Log("[app] Basalt Python environment ready.");
    }

    /// <summary>
    /// Picks how to rebuild Basalt's Python environment: current release archives
    /// are uv projects (pyproject.toml / uv.lock), older ones ship requirements.txt.
    /// </summary>
    internal static BasaltPythonSetupKind DetectBasaltPythonSetup(string installRoot)
    {
        if (File.Exists(Path.Combine(installRoot, "pyproject.toml"))) return BasaltPythonSetupKind.UvProject;
        if (File.Exists(Path.Combine(installRoot, "requirements.txt"))) return BasaltPythonSetupKind.Requirements;
        return BasaltPythonSetupKind.None;
    }

    /// <summary>Creates and syncs .venv from the archive's pyproject.toml / uv.lock with uv.</summary>
    private async Task SyncBasaltPythonWithUvAsync(string installRoot)
    {
        var uv = FindUvExecutable();
        if (uv is null)
        {
            var message =
                "Could not find uv to create Basalt's Python environment (.venv). Install uv " +
                "(https://docs.astral.sh/uv/getting-started/installation/), then press Start again.";
            Fail(message);
            throw new InvalidOperationException(message);
        }

        var args = new List<string> { "sync" };
        if (File.Exists(Path.Combine(installRoot, "uv.lock")))
        {
            args.Add("--locked");
        }
        args.Add("--inexact");

        Log($"[app] Running: \"{uv}\" {string.Join(' ', args)} (in \"{installRoot}\")");
        var exitCode = await RunSetupProcessAsync(uv, args, installRoot, TimeSpan.FromMinutes(10));
        ThrowIfStopRequested();

        if (exitCode != 0)
        {
            var message =
                $"Installing Basalt's Python dependencies failed (uv exited with code {exitCode}). " +
                "Check the log above, then press Start again to retry.";
            Fail(message);
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>Legacy archive path: creates .venv with the Python launcher and runs pip install -r requirements.txt.</summary>
    private async Task CreateBasaltPythonWithPipAsync(string installRoot)
    {
        var venvPython = Path.Combine(installRoot, ".venv", "Scripts", "python.exe");
        var requirements = Path.Combine(installRoot, "requirements.txt");

        // Basalt documents `py -3.12 -m venv .venv` on Windows; fall back to `python`.
        var created = false;
        foreach (var (fileName, versionArg) in new[] { ("py", "-3.12"), ("python", "") })
        {
            ThrowIfStopRequested();

            var args = new List<string>();
            if (versionArg.Length > 0) args.Add(versionArg);
            args.Add("-m");
            args.Add("venv");
            args.Add(".venv");

            Log($"[app] Running: {fileName}{(versionArg.Length > 0 ? " " + versionArg : "")} -m venv .venv (in \"{installRoot}\")");
            var exitCode = await RunSetupProcessAsync(fileName, args, installRoot, TimeSpan.FromMinutes(2));
            if (exitCode == 0)
            {
                created = true;
                break;
            }

            Log($"[app] '{fileName} -m venv' exited with code {exitCode}, trying the next Python launcher.");
        }

        ThrowIfStopRequested();

        if (!created || !File.Exists(venvPython))
        {
            var message =
                "Could not create Basalt's Python environment (.venv). Install Python 3.12 with the 'py' launcher, " +
                "then press Start again.";
            Fail(message);
            throw new InvalidOperationException(message);
        }

        Log("[app] Installing Basalt Python dependencies (pip install -r requirements.txt)…");
        var pipExitCode = await RunSetupProcessAsync(
            venvPython,
            new[] { "-m", "pip", "install", "-r", requirements },
            installRoot,
            TimeSpan.FromMinutes(10));

        ThrowIfStopRequested();

        if (pipExitCode != 0)
        {
            var message = $"Installing Basalt's Python dependencies failed (pip exited with code {pipExitCode}). Check the log above, then press Start again to retry.";
            Fail(message);
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>
    /// Locates uv on PATH or in its usual install folders. Current Basalt release
    /// archives are uv projects and need it to create .venv.
    /// </summary>
    internal static string? FindUvExecutable()
    {
        var fileName = OperatingSystem.IsWindows() ? "uv.exe" : "uv";
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var raw in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var dir = raw.Trim().Trim('"');
                if (dir.Length == 0) continue;
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] common =
        [
            Path.Combine(home, ".local", "bin", fileName),
            Path.Combine(home, ".cargo", "bin", fileName),
            Path.Combine(home, "scoop", "shims", fileName),
            Path.Combine(local, "Programs", "uv", fileName),
            Path.Combine(local, "Microsoft", "WinGet", "Links", fileName)
        ];
        foreach (var candidate in common)
        {
            try
            {
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed profile paths.
            }
        }

        return null;
    }

    /// <summary>True when the venv interpreter runs and can import Basalt's server dependencies.</summary>
    private async Task<bool> ProbeBasaltPythonAsync(string venvPython)
    {
        try
        {
            var exitCode = await RunSetupProcessAsync(
                venvPython,
                new[] { "-c", "import numpy, jinja2, PIL, yaml, regex, tqdm, pypdf, psutil" },
                Path.GetDirectoryName(venvPython) ?? "",
                TimeSpan.FromSeconds(30));
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Runs a one-time setup process, streaming its output into the app log.</summary>
    /// <returns>The exit code, or -1 when the process could not be started or timed out.</returns>
    private async Task<int> RunSetupProcessAsync(string fileName, IEnumerable<string> arguments, string workingDirectory, TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments) startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            Log($"[app] Could not run \"{fileName}\": {ex.Message}");
            return -1;
        }

        _setupProcess = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            Log($"[app] \"{fileName}\" timed out ({timeout}), stopping it.");
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return -1;
        }
        finally
        {
            if (ReferenceEquals(_setupProcess, process)) _setupProcess = null;
        }

        return process.ExitCode;
    }

    private void ThrowIfStopRequested()
    {
        if (_stopRequested)
        {
            throw new OperationCanceledException("Basalt Python setup was stopped.");
        }
    }

    private void KillSetupProcess()
    {
        try { if (_setupProcess is { HasExited: false }) _setupProcess.Kill(entireProcessTree: true); }
        catch { /* already gone or disposed */ }
    }

    public void NoteModelUsed(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return;
        if (string.Equals(modelName, "local", StringComparison.OrdinalIgnoreCase)) return;
        lock (_loadedModelsLock) _loadedModels.Add(modelName!);
    }

    public async Task ReleaseLoadedModelsAsync()
    {
        List<string> models;
        lock (_loadedModelsLock)
        {
            models = _loadedModels.ToList();
            _loadedModels.Clear();
        }
        if (models.Count == 0) return;
        var port = Port;
        if (port <= 0) return;
        foreach (var model in models)
        {
            try
            {
                var payload = new { model = model, keep_alive = 0 };
                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var resp = await _unloadClient.PostAsync($"http://127.0.0.1:{port}/api/generate", content, cts.Token);
                Log($"[app] Unloaded model '{model}': {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                Log($"[app] Failed to unload model '{model}': {ex.Message}");
            }
        }
    }

    public async Task StopAsync()
    {
        // Invalidate every Exited/monitor callback of the running launch before
        // killing its process, so the kill cannot fail a newer launch's state.
        // The generation captured here is the only one whose job handle this
        // stop may close — a launch that starts afterwards owns a newer one.
        // The bump is one atomic step (Interlocked returns the post-bump
        // value, so subtracting one captures the pre-bump generation): a
        // concurrent stop can never lose an increment or share the capture.
        var stoppedGeneration = Interlocked.Increment(ref _startGeneration) - 1;
        _stopRequested = true;
        try { await ReleaseLoadedModelsAsync(); } catch { }
        KillSetupProcess();
        _monitorCts?.Cancel();

        // Capture-and-clear the tracked process under the handoff lock so the
        // take is atomic with a concurrent launch's install: this can neither
        // capture a process a newer launch is mid-swap on nor null the field a
        // newer launch just installed into. The kill and the wait stay outside
        // the lock; an adopted Ollama server was never tracked, so it is never
        // killed or swept here.
        Process? process;
        lock (_launchHandoffLock)
        {
            process = _process;
            _process = null;
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await process.WaitForExitAsync(timeout.Token);
                }
            }
            catch (OperationCanceledException)
            {
                Log($"[app] Timed out waiting for {_displayName} to exit.");
            }
            catch (Exception ex)
            {
                Log($"[app] Error while stopping {_displayName}: " + ex.Message);
            }
            finally
            {
                process.Dispose();
            }

            Log("[app] Server stopped.");
        }
        else if (_adoptedServer)
        {
            Log("[app] Detached from the existing Ollama server (it keeps running).");
        }

        // Generation-qualified cleanup: a launch that installed while we were
        // killing keeps its own freshly assigned job handle.
        CleanupAfterStop(stoppedGeneration);
        _adoptedServer = false;
        LastError = null;
        SetState(ServerState.Stopped);
    }

    public async Task RestartAsync(AppSettings settings, string modelPath)
    {
        await StopAsync();
        await StartAsync(settings, modelPath);
    }

    /// <summary>
    /// Context tokens the engine will actually honor for prompt budgeting, per the
    /// launch this manager owns: Remote mode uses the configured profile size; Basalt/
    /// llama.cpp and a standalone Ollama serve are launched with the configured context
    /// (see EngineCatalog), but an adopted Ollama server keeps its own 4096 default and
    /// the OpenAI endpoint ignores num_ctx — budget prompts for that so nothing is
    /// truncated away.
    /// </summary>
    public int EffectiveContextTokens(AppSettings settings) =>
        ResolveEffectiveContextTokens(settings, _adoptedServer);

    /// <summary>
    /// Pure budgeting rule shared by desktop and network chat: Remote → the configured
    /// profile size; an adopted Ollama server → its own 4096 default, clamped by the
    /// configured size; every other case (Basalt, llama.cpp, standalone Ollama) → the
    /// configured size the engine was launched with.
    /// </summary>
    internal static int ResolveEffectiveContextTokens(AppSettings settings, bool adoptedServer)
    {
        if (settings.IsRemoteMode) return settings.ContextSize;
        return settings.EngineKindValue == EngineKind.Ollama && adoptedServer
            ? Math.Min(settings.ContextSize, 4096)
            : settings.ContextSize;
    }

    /// <summary>Returns <paramref name="port"/> when an Ollama server answers /api/tags there, else null.</summary>
    private async Task<int?> ProbeOllamaPortAsync(int port)
    {
        try
        {
            using var response = await _healthClient.GetAsync($"http://127.0.0.1:{port}/api/tags");
            return response.IsSuccessStatusCode ? port : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Probes an Ollama port up to three times (~700 ms apart) so a server that is still
    /// booting is adopted instead of triggering a second <c>ollama serve</c>. Retries are
    /// skipped when no executable is known and nothing answers, so a machine without
    /// Ollama waits at most the single probe timeout.
    /// </summary>
    private async Task<int?> ProbeOllamaPortWithRetryAsync(int port, bool retryWhenUnreachable)
    {
        var attempts = retryWhenUnreachable ? 3 : 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0)
            {
                try
                {
                    await Task.Delay(700);
                }
                catch
                {
                    return null;
                }
            }

            var found = await ProbeOllamaPortAsync(port);
            if (found is not null) return found;
        }

        return null;
    }

    private async Task MonitorUntilReadyAsync(EngineDescriptor descriptor, Process process, int generation, int port, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddMinutes(30);
        var healthUrl = $"http://127.0.0.1:{port}{descriptor.HealthPath}";
        var lastTenth = -1;

        bool IsStillCurrentLaunch() =>
            ShouldApplyProcessUpdate(generation, Volatile.Read(ref _startGeneration), _stopRequested, ReferenceEquals(_process, process));

        while (!token.IsCancellationRequested)
        {
            try
            {
                if (process.HasExited)
                {
                    // The Exited handler usually fails first; this covers the case where
                    // the process vanished without that event, so the state cannot sit at
                    // Starting forever. A stale monitor must not fail a newer launch, so
                    // prove this launch is still current first.
                    if (State == ServerState.Starting && IsStillCurrentLaunch())
                    {
                        Fail($"{_displayName} exited before it became ready.");
                    }

                    return;
                }
            }
            catch
            {
                return;
            }

            if (State == ServerState.Running) return;

            try
            {
                using var response = await _healthClient.GetAsync(healthUrl, token);
                var body = await response.Content.ReadAsStringAsync(token);

                if (descriptor.IsReady((int)response.StatusCode, body))
                {
                    // A stale monitor must never mark a newer launch ready.
                    if (!IsStillCurrentLaunch()) return;

                    LastError = null;
                    LoadPercent = null;
                    SetState(ServerState.Running);
                    Log($"[app] Server is ready on http://127.0.0.1:{port}");
                    return;
                }

                var match = LoadPercentRegex.Match(body);
                if (match.Success &&
                    double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
                {
                    var tenth = (int)(percent / 10);
                    if (tenth > lastTenth && IsStillCurrentLaunch())
                    {
                        lastTenth = tenth;
                        LoadPercent = (int)percent;
                        StateChanged?.Invoke(this, State);
                        Log($"[app] Loading model… {(int)percent}%");
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Server not listening yet, or still loading - keep waiting.
            }

            if (DateTime.UtcNow > deadline)
            {
                // The currency check, the stale-launch state failure and the
                // kill request are one atomic step: under the handoff lock no
                // StartAsync can install a newer launch between the check
                // passing and the state change, so a stale callback can no
                // longer fail a newer launch's state or overwrite its
                // LastError. StateChanged/Log may fire while the lock is held;
                // the section stays short and never awaits.
                lock (_launchHandoffLock)
                {
                    if (State != ServerState.Starting || !IsStillCurrentLaunch())
                    {
                        // A newer launch (or a stop) owns the state now.
                        return;
                    }

                    Fail($"Timed out waiting for {_displayName} to become ready.");
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                }

                // The wait for the kill stays outside the lock.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await process.WaitForExitAsync(cts.Token); } catch { }

                // A new launch may have started while we waited for the kill.
                // The re-check, the final ownership cleanup and the
                // generation-qualified job close are one atomic step again:
                // this can only ever dispose this launch's own process and
                // close this launch's own job — never a newer launch's.
                lock (_launchHandoffLock)
                {
                    if (IsStillCurrentLaunch())
                    {
                        try { _process?.Dispose(); } catch { }
                        _process = null;
                        CloseJobHandleForLaunch(generation);
                    }
                }

                return;
            }

            try
            {
                await Task.Delay(1500, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// True when a process callback (Exited handler, readiness monitor) still belongs
    /// to the launch that created it: its captured generation is still current, no stop
    /// has been requested since, and the process it captured is still the tracked one.
    /// Stale callbacks from a replaced or stopped launch must not touch shared state —
    /// a newer launch owns it now.
    /// </summary>
    internal static bool ShouldApplyProcessUpdate(
        int callbackGeneration,
        int currentGeneration,
        bool stopRequested,
        bool isCurrentProcess) =>
        callbackGeneration == currentGeneration && !stopRequested && isCurrentProcess;

    private void Fail(string message)
    {
        LastError = message;
        Log("[app] " + message);
        SetState(ServerState.Failed);
    }

    private void SetState(ServerState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, state);
    }

    private void Log(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        LogReceived?.Invoke(this, AnsiRegex.Replace(line, string.Empty));
    }

    // ---------------------------------------------------------------------
    // Cleanup: job object (children die with us, even on a hard kill)
    // ---------------------------------------------------------------------

    private const uint JobObjectLimitKillOnClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr processHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Puts the server in a kill-on-close job so it (and any children) cannot
    /// outlive this app. The rotation runs under the handoff lock and is
    /// generation-qualified: the obsolete handle is captured and both shared
    /// fields cleared before the new job exists, so no concurrent cleanup can
    /// pair the new handle with the old generation or double-close the
    /// captured one — and the captured obsolete handle is closed outside the
    /// lock, never a newer launch's handle.
    /// </summary>
    private void AssignToJob(Process process, int launchGeneration)
    {
        var obsoleteHandle = IntPtr.Zero;
        try
        {
            lock (_launchHandoffLock)
            {
                // Take the superseded launch's handle out of shared ownership
                // first: from here on no cleanup path can close it again or
                // see it paired with the new job.
                obsoleteHandle = _jobHandle;
                _jobHandle = IntPtr.Zero;
                _jobHandleGeneration = 0;

                var job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return;

                // Pair the handle with its owning launch's generation from the
                // moment it exists, so every cleanup path can prove ownership.
                _jobHandle = job;
                _jobHandleGeneration = launchGeneration;

                var limits = new ExtendedLimitInformation
                {
                    BasicLimitInformation = new BasicLimitInformation { LimitFlags = JobObjectLimitKillOnClose }
                };

                // JobObjectExtendedLimitInformation = 9
                if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>())) return;

                AssignProcessToJobObject(job, process.Handle);
            }
        }
        catch
        {
            // Job assignment is best effort; tree-kill on stop still applies.
        }
        finally
        {
            // Close the captured obsolete handle after releasing the lock: it
            // belongs to a superseded launch — never to the one just installed.
            if (obsoleteHandle != IntPtr.Zero)
            {
                try { CloseHandle(obsoleteHandle); } catch { }
            }
        }
    }

    private void CleanupAfterStop(int launchGeneration)
    {
        // Only what this manager launched and tracked is ever stopped: the caller
        // has already killed the process tree, and closing our own kill-on-close
        // job handle below takes any surviving children with it. Nothing sweeps by
        // port, so an adopted Ollama server — or an engine the user started
        // themselves on the same port — is never touched. The close is
        // generation-qualified, so a launch that started while we were killing
        // keeps its own freshly assigned job handle.
        CloseJobHandleForLaunch(launchGeneration);
    }

    /// <summary>
    /// Closes the kill-on-close job handle only while it still belongs to the
    /// given launch generation. The ownership check and the take-and-clear run
    /// under the handoff lock — a concurrent rotation or cleanup can never
    /// double-close the handle — and the taken handle is closed outside it.
    /// A newer launch's job is never touched.
    /// </summary>
    private void CloseJobHandleForLaunch(int launchGeneration)
    {
        IntPtr taken;
        lock (_launchHandoffLock)
        {
            if (_jobHandleGeneration == launchGeneration && _jobHandle != IntPtr.Zero)
            {
                // Atomically take the handle out of shared ownership.
                taken = _jobHandle;
                _jobHandle = IntPtr.Zero;
                _jobHandleGeneration = 0;
            }
            else
            {
                // Not this launch's job: a newer launch installed its own, or
                // nothing is tracked. Never close what another launch owns.
                return;
            }
        }

        // The handle is exclusively ours now; close it outside the lock.
        CloseHandle(taken);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Same rule as StopAsync: no callback of the killed process may touch
        // state afterwards, so invalidate before killing. The captured
        // generation is the only one whose job handle this dispose may close,
        // and the atomic bump means the capture can never be lost or shared
        // with a concurrent stop.
        var stoppedGeneration = Interlocked.Increment(ref _startGeneration) - 1;
        _stopRequested = true;
        KillSetupProcess();
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = null;

        try { ReleaseLoadedModelsAsync().Wait(TimeSpan.FromSeconds(3)); } catch { }

        // Same atomic ownership take as StopAsync; the kill and the wait stay
        // outside the lock.
        Process? process;
        lock (_launchHandoffLock)
        {
            process = _process;
            _process = null;
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(4000);
                }
            }
            catch
            {
                // Nothing useful to do while shutting down.
            }
            finally
            {
                process.Dispose();
            }
        }

        // Generation-qualified cleanup: a launch that installed while we were
        // shutting down keeps its own freshly assigned job handle.
        CleanupAfterStop(stoppedGeneration);
        try { _unloadClient.Dispose(); } catch { }
        _healthClient.Dispose();
    }
}
