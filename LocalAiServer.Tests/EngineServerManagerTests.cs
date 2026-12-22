using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for EngineServerManager's launch-ownership model: process
/// callbacks and the readiness monitor capture the generation (and, for the
/// monitor, the port) of the launch that created them and must prove via
/// ShouldApplyProcessUpdate that they still belong to the active launch before
/// touching shared state — a stale process must not fail a newer launch or mark
/// it ready. Every ownership change of the tracked process and the
/// kill-on-close job handle — StartAsync's install (fresh launch or adopted
/// Ollama), Stop/Dispose's capture-and-clear, AssignToJob's rotation, the
/// monitor's timeout failure/kill and final cleanup — runs under one narrow
/// handoff lock, and every job cleanup is generation-qualified, so a stale
/// callback can never dispose a newer launch's process or close its job handle,
/// and two cleanups can never double-close a handle being rotated. The shared
/// launch generation is only ever bumped through Interlocked.Increment — never
/// a non-atomic ++ that two concurrent starts could lose between them, capturing
/// one generation whose cleanup could then close the wrong launch's job. Stop
/// cleanup relies on the tracked process tree and the kill-on-close job handle
/// instead of sweeping the port with netstat.exe.
///
/// No test starts or kills a real process: the manager is exercised through its
/// pure generation predicate, a never-started (then disposed) Process object,
/// and its source code.
/// </summary>
public sealed class EngineServerManagerTests
{
    /// <summary>The manager's source, loaded once and shared by every source test.</summary>
    private static readonly string Source = ReadSource();

    // ---------------------------------------------------------------------
    // Generation predicate
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(42)]
    public void ShouldApplyProcessUpdate_ActiveLaunch_AppliesTheUpdate(int generation)
    {
        Assert.True(EngineServerManager.ShouldApplyProcessUpdate(
            callbackGeneration: generation,
            currentGeneration: generation,
            stopRequested: false,
            isCurrentProcess: true));
    }

    [Theory]
    [InlineData(1, 2, false, true)]   // a newer launch owns the state now
    [InlineData(5, 4, false, true)]     // any generation change rejects the callback
    [InlineData(7, 7, true, true)]      // a stop/restart/dispose was requested after the launch
    [InlineData(7, 7, false, false)]    // the callback's process is no longer tracked
    [InlineData(1, 2, true, false)]     // everything stale at once
    public void ShouldApplyProcessUpdate_StaleCallback_RejectsTheUpdate(
        int callbackGeneration,
        int currentGeneration,
        bool stopRequested,
        bool isCurrentProcess)
    {
        Assert.False(EngineServerManager.ShouldApplyProcessUpdate(
            callbackGeneration,
            currentGeneration,
            stopRequested,
            isCurrentProcess));
    }

    // ---------------------------------------------------------------------
    // IsRunning must not throw when the tracked process is disposed concurrently
    // ---------------------------------------------------------------------

    [Fact]
    public void IsRunning_DisposedProcess_ReturnsFalseInsteadOfThrowing()
    {
        using var manager = new EngineServerManager();

        // Never started, so disposing it cannot kill anything real; reading
        // HasExited afterwards throws, just like a process disposed
        // concurrently by Stop or the monitor's timeout cleanup.
        var process = new Process();
        process.Dispose();

        SetTrackedProcess(manager, process);

        Assert.False(manager.IsRunning);
    }

    // ---------------------------------------------------------------------
    // Stop cleanup never sweeps unrelated processes
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_NoNetstatPortSweepRemains()
    {
        Assert.False(
            Source.Contains("netstat", StringComparison.OrdinalIgnoreCase),
            "Stop cleanup must rely on the tracked process tree and the kill-on-close job handle, not netstat.exe parsing.");

        Assert.False(
            Source.Contains("KillPortListener", StringComparison.Ordinal),
            "The KillPortListener sweep must not come back: matching a process by name could kill an adopted Ollama server or an unrelated user engine.");

        Assert.False(
            Source.Contains("Process.GetProcessById", StringComparison.Ordinal),
            "The manager must never resolve and kill a PID it did not launch and track itself.");
    }

    // ---------------------------------------------------------------------
    // Process callbacks are guarded by their launch generation
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_ProcessCallbacksProveTheyBelongToTheActiveLaunch()
    {
        Assert.Contains("ShouldApplyProcessUpdate", Source);
        Assert.Contains("Volatile.Read(ref _startGeneration)", Source);
        Assert.Contains("ReferenceEquals(_process, process)", Source);
    }

    [Fact]
    public void Source_MonitorUsesItsOwnGenerationAndPort()
    {
        Assert.Contains("int generation, int port", Source);
        Assert.Contains("http://127.0.0.1:{port}", Source);
    }

    // ---------------------------------------------------------------------
    // The launch generation is only ever bumped atomically
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_EveryGenerationBumpIsAtomic()
    {
        // Exactly three bump sites exist — StartAsync's launch, Stop's and
        // Dispose's invalidation — and every one of them must be an
        // Interlocked increment: a non-atomic ++ can be lost to a concurrent
        // bump, which would let two launches capture the same generation so
        // one launch's generation-qualified cleanup closes the other's
        // kill-on-close job.
        Assert.Equal(
            3,
            CountOccurrences(Source, "Interlocked.Increment(ref _startGeneration)"));
        Assert.Contains(
            "var generation = Interlocked.Increment(ref _startGeneration);",
            ExtractMethod("public async Task StartAsync(AppSettings settings, string modelPath)"));

        // No non-atomic mutation of the shared generation is left anywhere.
        Assert.DoesNotContain("++_startGeneration", Source);
        Assert.DoesNotContain("_startGeneration++", Source);
        Assert.DoesNotContain("_startGeneration += ", Source);
        Assert.DoesNotContain("_startGeneration -= ", Source);

        // Every other access keeps atomic/volatile semantics: apart from the
        // field declaration, the name only ever appears inside an
        // Interlocked.Increment or a Volatile.Read.
        Assert.Equal(
            CountOccurrences(Source, "_startGeneration"),
            CountOccurrences(Source, "Interlocked.Increment(ref _startGeneration)") +
            CountOccurrences(Source, "Volatile.Read(ref _startGeneration)") + 1);
    }

    [Fact]
    public void Source_StopAndDisposeInvalidateCallbacksBeforeKilling()
    {
        var stop = ExtractMethod("public async Task StopAsync()");
        var dispose = ExtractMethod("public void Dispose()");

        foreach (var method in new[] { stop, dispose })
        {
            var invalidate = method.IndexOf("Interlocked.Increment(ref _startGeneration)", StringComparison.Ordinal);
            var stopRequest = method.IndexOf("_stopRequested = true", StringComparison.Ordinal);
            var kill = method.IndexOf("Kill(entireProcessTree: true)", StringComparison.Ordinal);

            Assert.True(invalidate >= 0, "Stop/Dispose must bump the launch generation.");
            Assert.True(stopRequest >= 0, "Stop/Dispose must request a stop.");
            Assert.True(kill >= 0, "Stop/Dispose must kill the tracked process tree.");
            Assert.True(
                invalidate < kill && stopRequest < kill,
                "Stop/Dispose must invalidate callbacks (generation bump + stop request) before killing the old process.");
        }
    }

    // ---------------------------------------------------------------------
    // Stop/Dispose: process ownership is taken under the lock, cleanup is
    // generation-qualified
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_StopAndDisposeCaptureProcessOwnershipUnderTheLock()
    {
        var stop = ExtractMethod("public async Task StopAsync()");
        var dispose = ExtractMethod("public void Dispose()");

        foreach (var method in new[] { stop, dispose })
        {
            var block = ExtractHandoffLockBlockContaining(method, "process = _process;");

            // The capture and the clear are one atomic step with a concurrent
            // launch's install under the same handoff lock.
            AssertContainsInOrder(block, "process = _process;", "_process = null;");

            // The kill, the wait and the dispose of the captured process stay
            // outside the critical section — after it, never inside it.
            Assert.DoesNotContain("Kill(", block);
            Assert.DoesNotContain("WaitForExit", block);
            Assert.DoesNotContain("await", block);

            var captureAt = method.IndexOf(block, StringComparison.Ordinal);
            var killAt = method.IndexOf("Kill(entireProcessTree: true)", StringComparison.Ordinal);
            var waitAt = method.IndexOf("WaitForExit", StringComparison.Ordinal);
            Assert.True(
                captureAt >= 0 && killAt > captureAt,
                "The kill must run after the locked capture, outside the lock.");
            Assert.True(
                waitAt > captureAt,
                "The wait for the exit must run after the locked capture, outside the lock.");
        }
    }

    [Fact]
    public void Source_StopAndDisposeCleanupUsesTheirOwnLaunchGeneration()
    {
        var stop = ExtractMethod("public async Task StopAsync()");
        var dispose = ExtractMethod("public void Dispose()");

        foreach (var method in new[] { stop, dispose })
        {
            // The pre-bump generation — captured atomically in the same
            // Interlocked step as the bump itself — is the launch this
            // stop/dispose invalidates, the only one whose job handle it may
            // close; a launch that starts afterwards owns a newer generation
            // and is never touched.
            AssertContainsInOrder(method,
                "var stoppedGeneration = Interlocked.Increment(ref _startGeneration) - 1;",
                "CleanupAfterStop(stoppedGeneration);");
        }

        // The shared helper stays generation-qualified too.
        var cleanup = ExtractMethod("private void CleanupAfterStop(int launchGeneration)");
        Assert.Contains("CloseJobHandleForLaunch(launchGeneration);", cleanup);
    }

    // ---------------------------------------------------------------------
    // Job-handle ownership is generation-qualified
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_JobCleanupIsGenerationQualified()
    {
        // The shared job handle is owned by (handle, generation): a cleanup
        // path must prove which launch's job it holds before closing it.
        Assert.Contains("private int _jobHandleGeneration;", Source);

        var close = ExtractMethod("private void CloseJobHandleForLaunch(int launchGeneration)");
        var block = ExtractHandoffLockBlockContaining(close, "taken = _jobHandle;");

        // The ownership check and the take-and-clear are one atomic step under
        // the lock; the close itself happens outside it.
        AssertContainsInOrder(block,
            "_jobHandleGeneration == launchGeneration",
            "_jobHandle != IntPtr.Zero",
            "taken = _jobHandle;",
            "_jobHandle = IntPtr.Zero;",
            "_jobHandleGeneration = 0;");
        Assert.DoesNotContain("CloseHandle(taken);", block);
        Assert.Contains("CloseHandle(taken);", close);

        // No unconditional close path is left anywhere: every cleanup passes
        // the generation of the launch it cleans up after, so a newer launch's
        // freshly assigned job handle can never be closed by an older
        // launch's stop, failure or timeout.
        Assert.DoesNotContain("CloseJobHandle()", Source);
    }

    [Fact]
    public void Source_AssignToJobRotatesTheJobUnderTheLock()
    {
        var assign = ExtractMethod("private void AssignToJob(Process process, int launchGeneration)");
        var block = ExtractHandoffLockBlockContaining(assign, "obsoleteHandle = _jobHandle;");

        // The rotation is atomic: the obsolete handle is captured and both
        // shared fields cleared before the new job exists, and the new job is
        // stamped with the generation of the launch that owns it.
        AssertContainsInOrder(block,
            "obsoleteHandle = _jobHandle;",
            "_jobHandle = IntPtr.Zero;",
            "_jobHandleGeneration = 0;",
            "_jobHandle = job;",
            "_jobHandleGeneration = launchGeneration;",
            "AssignProcessToJobObject(job, process.Handle);");

        // The captured obsolete handle is closed by capture — outside the
        // rotation's lock — never by generation, so no concurrent cleanup can
        // double-close it and no newer launch's handle can be touched.
        Assert.DoesNotContain("CloseHandle(", block);
        Assert.Contains("CloseHandle(obsoleteHandle);", assign);
    }

    // ---------------------------------------------------------------------
    // StartAsync installs launches (fresh and adopted) under the lock
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_StartAsyncInstallsTheLaunchUnderTheHandoffLock()
    {
        var startAsync = ExtractMethod("public async Task StartAsync(AppSettings settings, string modelPath)");
        var install = ExtractHandoffLockBlockContaining(startAsync, "process.Start();");

        // The guard, the tracked-process swap and the job rotation are one
        // atomic step, so a stale monitor that re-checks under the same lock
        // can never observe (or destroy) a half-installed launch.
        AssertContainsInOrder(install,
            "Volatile.Read(ref _startGeneration)",
            "_process = process;",
            "process.Start();",
            "AssignToJob(process, generation);");

        // The start-failure cleanup also stays inside the lock, and is
        // generation-qualified: only this failing launch's own job closes.
        Assert.Contains("_process = null;", install);
        Assert.Contains("CloseJobHandleForLaunch(generation);", install);
    }

    [Fact]
    public void Source_AdoptedPathChangesProcessOwnershipUnderTheLock()
    {
        var startAsync = ExtractMethod("public async Task StartAsync(AppSettings settings, string modelPath)");
        var blocks = ExtractHandoffLockBlocks(startAsync);

        // Two critical sections in StartAsync: the adopted-Ollama ownership
        // change and the fresh launch install.
        Assert.Equal(2, blocks.Length);

        string? adopted = null;
        foreach (var block in blocks)
        {
            if (block.Contains("process.Start();", StringComparison.Ordinal)) continue;
            adopted = block;
        }

        Assert.True(
            adopted is not null,
            "StartAsync must keep a handoff-lock block for the adopted-Ollama ownership change.");

        // The ownership change itself is inside the lock …
        AssertContainsInOrder(adopted!, "_process?.Dispose();", "_process = null;");

        // … fully synchronous, with the state/log changes left outside it.
        Assert.DoesNotContain("await", adopted!);
        Assert.DoesNotContain("SetState", adopted!);
        Assert.DoesNotContain("Log(", adopted!);
    }

    // ---------------------------------------------------------------------
    // The monitor's timeout branch: fail/kill under the lock, wait outside it
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_MonitorTimeoutFailsAndKillsUnderTheLock()
    {
        var monitor = ExtractMethod(
            "private async Task MonitorUntilReadyAsync(EngineDescriptor descriptor, Process process, int generation, int port, CancellationToken token)");
        var failKill = ExtractHandoffLockBlockContaining(monitor, "Timed out waiting for");

        // The currency check, the stale-launch state failure and the kill
        // request are one atomic step: no StartAsync can install a newer
        // launch between the check passing and the state mutation, so a stale
        // callback can no longer fail a newer launch's state or LastError.
        AssertContainsInOrder(failKill,
            "IsStillCurrentLaunch()",
            "Fail($\"Timed out waiting for {_displayName} to become ready.\");",
            "Kill(entireProcessTree: true);");

        // The critical section never awaits; the wait for the kill stays
        // outside it, between the two locked sections.
        Assert.DoesNotContain("await", failKill);
        Assert.DoesNotContain("WaitForExitAsync", failKill);

        var failKillAt = monitor.IndexOf(failKill, StringComparison.Ordinal);
        var waitAt = monitor.IndexOf("WaitForExitAsync", StringComparison.Ordinal);
        var cleanupAt = monitor.IndexOf(
            ExtractHandoffLockBlockContaining(monitor, "CloseJobHandleForLaunch(generation);"),
            StringComparison.Ordinal);
        Assert.True(
            failKillAt >= 0 && waitAt > failKillAt && cleanupAt > waitAt,
            "The timeout branch must fail+kill under the lock, wait for the exit outside it, then re-check and clean up under the lock again.");
    }

    [Fact]
    public void Source_MonitorTimeoutFinalCleanupClosesOnlyItsOwnGeneration()
    {
        var monitor = ExtractMethod(
            "private async Task MonitorUntilReadyAsync(EngineDescriptor descriptor, Process process, int generation, int port, CancellationToken token)");
        var cleanup = ExtractHandoffLockBlockContaining(monitor, "CloseJobHandleForLaunch(generation);");

        // The post-kill re-check and the cleanup it gates share one lock block
        // with a generation-qualified job close, so this path can only ever
        // dispose the obsolete launch's own process and close its own job —
        // never a newer launch's.
        AssertContainsInOrder(cleanup,
            "IsStillCurrentLaunch()",
            "_process?.Dispose();",
            "_process = null;",
            "CloseJobHandleForLaunch(generation);");
        Assert.DoesNotContain("await", cleanup);
    }

    // ---------------------------------------------------------------------
    // Every critical section stays short, synchronous and accounted for
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_HandoffLockSectionsStayNarrowAndSynchronous()
    {
        Assert.Contains("private readonly object _launchHandoffLock = new();", Source);

        // Exactly eight short critical sections take it: StartAsync's adopted
        // ownership change, StartAsync's launch install, AssignToJob's job
        // rotation, CloseJobHandleForLaunch's take, Stop's and Dispose's
        // process capture, and the monitor's timeout failure/kill plus its
        // final ownership cleanup.
        Assert.Equal(
            8,
            CountOccurrences(Source, "lock (_launchHandoffLock)"));

        // None of them ever awaits — no other thread can be blocked for the
        // duration of an asynchronous operation while a lock is held.
        foreach (var block in ExtractHandoffLockBlocks(Source))
        {
            Assert.DoesNotContain("await", block);
        }
    }

    // ---------------------------------------------------------------------
    // Basalt Python environment: uv projects (current archives) and legacy
    // requirements.txt archives are both supported
    // ---------------------------------------------------------------------

    [Fact]
    public void DetectBasaltPythonSetup_PrefersUvProjectThenLegacyRequirements()
    {
        using var temp = new TestDirectory();
        Assert.Equal(
            EngineServerManager.BasaltPythonSetupKind.None,
            EngineServerManager.DetectBasaltPythonSetup(temp.Path));

        File.WriteAllText(Path.Combine(temp.Path, "requirements.txt"), "numpy\n");
        Assert.Equal(
            EngineServerManager.BasaltPythonSetupKind.Requirements,
            EngineServerManager.DetectBasaltPythonSetup(temp.Path));

        File.WriteAllText(Path.Combine(temp.Path, "pyproject.toml"), "[project]\n");
        File.WriteAllText(Path.Combine(temp.Path, "uv.lock"), "");
        Assert.Equal(
            EngineServerManager.BasaltPythonSetupKind.UvProject,
            EngineServerManager.DetectBasaltPythonSetup(temp.Path));
    }

    [Fact]
    public void Source_BasaltPythonSetupHandlesUvProjects()
    {
        Assert.Contains("SyncBasaltPythonWithUvAsync", Source);
        Assert.Contains("FindUvExecutable", Source);
        Assert.Contains("DetectBasaltPythonSetup", Source);
        Assert.Contains("pyproject.toml", Source);
        Assert.Contains("uv.lock", Source);
        Assert.Contains("--locked", Source);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static void SetTrackedProcess(EngineServerManager manager, Process process)
    {
        var field = typeof(EngineServerManager).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(field is not null, "EngineServerManager must keep the tracked _process field.");
        field!.SetValue(manager, process);
    }

    /// <summary>
    /// Extracts one method from the manager's source, from its signature to its
    /// matching closing brace. String interpolations in the body keep their
    /// braces balanced, so brace counting is safe.
    /// </summary>
    private static string ExtractMethod(string signature)
    {
        var start = Source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"EngineServerManager.cs must keep the method: {signature}");

        var depth = 0;
        var opened = false;
        for (var i = Source.IndexOf('{', start); i >= 0 && i < Source.Length; i++)
        {
            if (Source[i] == '{')
            {
                depth++;
                opened = true;
            }
            else if (Source[i] == '}')
            {
                depth--;
            }

            if (opened && depth == 0)
            {
                return Source.Substring(start, i - start + 1);
            }
        }

        throw new InvalidOperationException($"Could not isolate the method body for: {signature}");
    }

    /// <summary>
    /// Extracts every "lock (_launchHandoffLock) { … }" block from the given
    /// method (or the whole source), failing when a block cannot be isolated.
    /// String interpolations in the body keep their braces balanced, so brace
    /// counting is safe.
    /// </summary>
    private static string[] ExtractHandoffLockBlocks(string text)
    {
        var marker = "lock (_launchHandoffLock)";
        var blocks = new List<string>();
        var searchFrom = 0;
        while (true)
        {
            var start = text.IndexOf(marker, searchFrom, StringComparison.Ordinal);
            if (start < 0)
            {
                return blocks.ToArray();
            }

            var depth = 0;
            var opened = false;
            var end = -1;
            for (var i = text.IndexOf('{', start); i >= 0 && i < text.Length; i++)
            {
                if (text[i] == '{')
                {
                    depth++;
                    opened = true;
                }
                else if (text[i] == '}')
                {
                    depth--;
                }

                if (opened && depth == 0)
                {
                    end = i;
                    break;
                }
            }

            Assert.True(end >= 0, "Every handoff-lock block must have a matching closing brace.");
            blocks.Add(text.Substring(start, end - start + 1));
            searchFrom = end + 1;
        }
    }

    /// <summary>
    /// The unique handoff-lock block containing the snippet, failing when no
    /// block or several blocks match (which would mean the guarded step is no
    /// longer one atomic section).
    /// </summary>
    private static string ExtractHandoffLockBlockContaining(string method, string snippet)
    {
        string? match = null;
        var matches = 0;
        foreach (var block in ExtractHandoffLockBlocks(method))
        {
            if (!block.Contains(snippet, StringComparison.Ordinal)) continue;
            match = block;
            matches++;
        }

        Assert.True(
            matches == 1 && match is not null,
            $"Expected exactly one handoff-lock block containing \"{snippet}\"; found {matches}.");
        return match!;
    }

    /// <summary>Asserts that each snippet appears in the text, in the order given.</summary>
    private static void AssertContainsInOrder(string text, params string[] snippets)
    {
        var searchFrom = 0;
        foreach (var snippet in snippets)
        {
            var found = text.IndexOf(snippet, searchFrom, StringComparison.Ordinal);
            Assert.True(
                found >= 0,
                $"Expected the text to contain, in order: \"{snippet}\".");
            searchFrom = found + snippet.Length;
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string ReadSource()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                $"LocalAiServer.csproj was not found in any parent directory of {AppContext.BaseDirectory}.");
        }

        return File.ReadAllText(Path.Combine(directory.FullName, "Services", "EngineServerManager.cs"));
    }
}
