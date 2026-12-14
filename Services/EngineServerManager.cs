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
    private Process? _process;
    private Process? _setupProcess;
    private volatile bool _stopRequested;
    private int _startGeneration;
    private CancellationTokenSource? _monitorCts;
    private bool _disposed;
    private bool _adoptedServer;
    private IntPtr _jobHandle = IntPtr.Zero;
    private string _displayName = "Server";

    public ServerState State { get; private set; } = ServerState.Stopped;

    public string? LastError { get; private set; }

    public int Port { get; private set; }

    /// <summary>The executable path resolved for the current/last launch (for persisting in settings).</summary>
    public string? ResolvedExePath { get; private set; }

    /// <summary>Model load progress (0-100) while Starting, when the engine reports it.</summary>
    public int? LoadPercent { get; private set; }

    public bool IsRunning => _process is { HasExited: false };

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

        var generation = ++_startGeneration;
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

            if (generation != _startGeneration || _stopRequested) return;

            if (adoptedPort is not null)
            {
                _adoptedServer = true;
                ResolvedExePath = ollamaExe;

                _process?.Dispose();
                _process = null;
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
        // creating it used to be a manual step (py -3.12 -m venv .venv + pip install);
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
        process.Exited += (_, _) =>
        {
            int? code = null;
            try { code = process.ExitCode; } catch { /* process already disposed */ }

            if (State is ServerState.Starting or ServerState.Running)
            {
                Log($"[app] {_displayName} exited{(code is null ? "" : $" with code {code}")}.");
                LastError = $"{_displayName} exited{(code is null ? "" : $" with code {code}")}.";
                SetState(ServerState.Failed);
            }
        };

        if (generation != _startGeneration || _stopRequested || State == ServerState.Running)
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
            AssignToJob(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            Fail($"Could not start {_displayName}: " + ex.Message);
            process.Dispose();
            _process = null;
            throw;
        }

        Log($"[app] Started \"{ResolvedExePath}\" {string.Join(' ', startInfo.ArgumentList)}");

        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = new CancellationTokenSource();
        var token = _monitorCts.Token;
        _ = MonitorUntilReadyAsync(descriptor, process, token);

        await Task.CompletedTask;
    }

    /// <summary>
    /// Makes sure Basalt's Python environment exists at the install root. The release
    /// archive ships without a .venv: <c>basalt serve</c> uses
    /// <c>.venv\Scripts\python.exe</c> as a child process when it is there, so without
    /// one the server dies at startup. Creating it (venv + pip install of
    /// requirements.txt) was a manual step once per archive; do it here instead on
    /// first start. A healthy venv is left untouched. All output goes to the app log.
    /// </summary>
    private async Task EnsureBasaltPythonAsync(string exePath)
    {
        var exeDir = Path.GetDirectoryName(exePath) ?? "";
        var installRoot = Path.GetFileName(exeDir).Equals("bin", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(exeDir) ?? exeDir
            : exeDir;

        var venvDir = Path.Combine(installRoot, ".venv");
        var venvPython = Path.Combine(venvDir, "Scripts", "python.exe");
        var requirements = Path.Combine(installRoot, "requirements.txt");

        if (File.Exists(venvPython) && await ProbeBasaltPythonAsync(venvPython))
        {
            return;
        }

        ThrowIfStopRequested();

        if (!File.Exists(requirements))
        {
            var message =
                $"Basalt's Python environment is missing under \"{installRoot}\" and no requirements.txt was found there to rebuild it. " +
                "Re-extract the Basalt release archive, then press Start again.";
            Fail(message);
            throw new InvalidOperationException(message);
        }

        Log("[app] Basalt Python environment (.venv) is missing or unhealthy, creating it now (one-time setup, needs network for pip)…");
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
                "Could not create Basalt's Python environment (.venv). Install Python 3.12 with the 'py' launcher " +
                "(see About in the ☰ menu), then press Start again.";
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

        Log("[app] Basalt Python environment ready.");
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

    public async Task StopAsync()
    {
        _startGeneration++;
        _stopRequested = true;
        KillSetupProcess();
        _monitorCts?.Cancel();

        var process = _process;
        _process = null;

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

        CleanupAfterStop();
        _adoptedServer = false;
        LastError = null;
        SetState(ServerState.Stopped);
    }

    public async Task RestartAsync(AppSettings settings, string modelPath)
    {
        await StopAsync();
        await StartAsync(settings, modelPath);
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

    private async Task MonitorUntilReadyAsync(EngineDescriptor descriptor, Process process, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddMinutes(30);
        var healthUrl = $"http://127.0.0.1:{Port}{descriptor.HealthPath}";
        var lastTenth = -1;

        while (!token.IsCancellationRequested)
        {
            try
            {
                if (process.HasExited)
                {
                    // The Exited handler usually fails first; this covers the case where
                    // the process vanished without that event, so the state cannot sit at
                    // Starting forever. (A user stop has already moved state off Starting.)
                    if (State == ServerState.Starting)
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
                    LastError = null;
                    LoadPercent = null;
                    SetState(ServerState.Running);
                    Log($"[app] Server is ready on http://127.0.0.1:{Port}");
                    return;
                }

                var match = LoadPercentRegex.Match(body);
                if (match.Success &&
                    double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
                {
                    var tenth = (int)(percent / 10);
                    if (tenth > lastTenth)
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
                if (State == ServerState.Starting)
                {
                    Fail($"Timed out waiting for {_displayName} to become ready.");
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await process.WaitForExitAsync(cts.Token); } catch { }
                    if (ReferenceEquals(_process, process))
                    {
                        try { _process.Dispose(); } catch { }
                        _process = null;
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
    // Cleanup: job object (children die with us, even on a hard kill) + port sweep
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

    /// <summary>Puts the server in a kill-on-close job so it (and any children) cannot outlive this app.</summary>
    private void AssignToJob(Process process)
    {
        try
        {
            CloseJobHandle();
            _jobHandle = CreateJobObject(IntPtr.Zero, null);
            if (_jobHandle == IntPtr.Zero) return;

            var limits = new ExtendedLimitInformation
            {
                BasicLimitInformation = new BasicLimitInformation { LimitFlags = JobObjectLimitKillOnClose }
            };

            // JobObjectExtendedLimitInformation = 9
            if (!SetInformationJobObject(_jobHandle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>())) return;

            AssignProcessToJobObject(_jobHandle, process.Handle);
        }
        catch
        {
            // Job assignment is best effort; tree-kill on stop still applies.
        }
    }

    private void CleanupAfterStop()
    {
        // An adopted Ollama server belongs to the user (e.g. the desktop app);
        // never sweep its port, that would kill their server.
        if (!_adoptedServer) KillPortListener(Port);
        CloseJobHandle();
    }

    private void CloseJobHandle()
    {
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
    }

    /// <summary>
    /// After stopping, frees our port if a detached engine child is still holding it.
    /// Only processes that look like a known engine are touched.
    /// </summary>
    private static void KillPortListener(int port)
    {
        if (port <= 0) return;

        try
        {
            using var netstat = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "netstat.exe",
                    Arguments = "-ano -p TCP",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                }
            };

            netstat.Start();
            var output = netstat.StandardOutput.ReadToEnd();
            netstat.WaitForExit(5000);

            foreach (var line in output.Split('\n'))
            {
                if (!line.Contains($":{port} ", StringComparison.Ordinal) ||
                    !line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || !int.TryParse(parts[^1], out var pid)) continue;

                try
                {
                    using var owner = Process.GetProcessById(pid);
                    var name = owner.ProcessName;
                    var modulePath = "";
                    try { modulePath = owner.MainModule?.FileName ?? ""; } catch { }

                    var looksOurs =
                        name.Contains("basalt", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("llama", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("ollama", StringComparison.OrdinalIgnoreCase) ||
                        modulePath.Contains("basalt", StringComparison.OrdinalIgnoreCase) ||
                        modulePath.Contains("llama", StringComparison.OrdinalIgnoreCase) ||
                        modulePath.Contains("ollama", StringComparison.OrdinalIgnoreCase);

                    if (looksOurs)
                    {
                        owner.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Process already gone or inaccessible.
                }
            }
        }
        catch
        {
            // Best effort cleanup only.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _stopRequested = true;
        KillSetupProcess();
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = null;

        var process = _process;
        _process = null;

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

        CleanupAfterStop();
        _healthClient.Dispose();
    }
}
