using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace LocalAiServer.Services;

/// <summary>
/// Sandbox record for every process the AI agent starts (apps, browsers, opened
/// files and command shells). Starts are assigned to a kill-on-close Windows job
/// object so child processes die with the app even on a crash; <see cref="KillAll"/>
/// additionally terminates the tracked roots on normal exit.
/// </summary>
public static class AgentProcessTracker
{
    private const int MaxTrackedRecords = 200;
    private const uint JobObjectLimitKillOnClose = 0x00002000;

    private static readonly object Gate = new();
    private static readonly List<TrackedProcess> Tracked = new();
    private static IntPtr _jobHandle;

    internal sealed record TrackedProcess(int Pid, DateTime StartedAt, string Name, string Label);

    /// <summary>Process IDs running right now, used to avoid tracking pre-existing processes.</summary>
    public static HashSet<int> SnapshotProcessIds()
    {
        var ids = new HashSet<int>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try { ids.Add(process.Id); }
                catch { /* process exited */ }
                finally { process.Dispose(); }
            }
        }
        catch
        {
            // Best effort; an empty snapshot still lets the root be tracked.
        }

        return ids;
    }

    /// <summary>
    /// Records a process started by an agent tool and puts it (and its future
    /// children) in the agent job. Returns false when the process had already
    /// exited or was not newly started.
    /// </summary>
    public static bool TrackStarted(Process? process, HashSet<int>? before = null, string? label = null)
    {
        if (process is null) return false;

        int pid;
        try
        {
            pid = process.Id;
            if (process.HasExited) return false;
        }
        catch
        {
            return false;
        }

        if (before is not null && before.Contains(pid)) return false;

        DateTime startedAt;
        try { startedAt = process.StartTime; }
        catch { startedAt = DateTime.Now; }

        var name = "";
        try { name = process.ProcessName; }
        catch { /* process may have exited */ }

        lock (Gate)
        {
            EnsureJob();
            if (_jobHandle != IntPtr.Zero)
            {
                try { AssignProcessToJobObject(_jobHandle, process.Handle); }
                catch { /* fallback kill by PID/tree on exit */ }
            }

            Tracked.RemoveAll(item => item.Pid == pid);
            Tracked.Add(new TrackedProcess(pid, startedAt, name, label ?? name));
            if (Tracked.Count > MaxTrackedRecords)
            {
                Tracked.RemoveRange(0, Tracked.Count - MaxTrackedRecords);
            }
        }

        return true;
    }

    /// <summary>Number of agent-started processes currently tracked (diagnostics/tests).</summary>
    public static int TrackedCount
    {
        get { lock (Gate) return Tracked.Count; }
    }

    /// <summary>PIDs recorded by the agent (diagnostics/tests).</summary>
    public static IReadOnlyList<int> TrackedProcessIds
    {
        get { lock (Gate) return Tracked.Select(item => item.Pid).ToArray(); }
    }

    /// <summary>
    /// Terminates the agent job and every still-matching tracked process tree.
    /// Closing the job handle also kills anything the job acquired as children.
    /// </summary>
    public static void KillAll()
    {
        IntPtr job;
        List<TrackedProcess> tracked;
        lock (Gate)
        {
            job = _jobHandle;
            _jobHandle = IntPtr.Zero;
            tracked = new List<TrackedProcess>(Tracked);
        }

        if (job != IntPtr.Zero)
        {
            try { TerminateJobObject(job, 1); } catch { /* best effort */ }
            try { CloseHandle(job); } catch { /* best effort */ }
        }

        foreach (var item in tracked)
        {
            try
            {
                using var process = Process.GetProcessById(item.Pid);
                if (process.HasExited) continue;
                // Guard against PID reuse: only kill the process the agent started.
                try
                {
                    if (Math.Abs((process.StartTime - item.StartedAt).TotalSeconds) > 2) continue;
                }
                catch
                {
                    continue;
                }

                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already exited or inaccessible.
            }
        }

        lock (Gate)
        {
            Tracked.Clear();
        }
    }

    private static void EnsureJob()
    {
        if (_jobHandle != IntPtr.Zero) return;
        try
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return;

            var limits = new ExtendedLimitInformation
            {
                BasicLimitInformation = new BasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnClose
                }
            };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            {
                CloseHandle(job);
                return;
            }

            _jobHandle = job;
        }
        catch
        {
            // Job assignment is best effort; tracked PIDs are still killed on exit.
        }
    }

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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr processHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
