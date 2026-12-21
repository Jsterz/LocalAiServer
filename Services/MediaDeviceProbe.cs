using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

/// <summary>Availability of the PC's audio-input and camera hardware.</summary>
public readonly record struct MediaDeviceAvailability(bool HasMicrophone, bool HasCamera);

/// <summary>
/// Best-effort detection of whether this PC has a microphone and a camera, used to
/// enable or disable the chat voice/camera buttons. The result is probed once in the
/// background and shared by every chat view (main, quick chat and network chat hosts).
/// </summary>
public static class MediaDeviceProbe
{
    private static readonly object Gate = new();
    private static Task<MediaDeviceAvailability>? _probeTask;

    /// <summary>Returns the cached probe, starting it on a background thread on first use.</summary>
    public static Task<MediaDeviceAvailability> ProbeAsync()
    {
        lock (Gate)
        {
            return _probeTask ??= Task.Run(ProbeCore);
        }
    }

    /// <summary>Synchronous probe (also useful for tests/diagnostics).</summary>
    public static MediaDeviceAvailability Probe() => ProbeCore();

    private static MediaDeviceAvailability ProbeCore()
    {
        return new MediaDeviceAvailability(HasMicrophone(), HasCamera());
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    private static bool HasMicrophone()
    {
        try
        {
            return waveInGetNumDevs() > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Cameras report PNPClass 'Camera' on Windows 10/11 (Image devices are scanners/printers).</summary>
    private static bool HasCamera()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "$d = @(Get-CimInstance Win32_PnPEntity -Filter \"PNPClass='Camera'\" " +
                "-ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'OK' }); " +
                "if ($d.Count -gt 0) { '1' } else { '0' }");

            using var process = Process.Start(psi);
            if (process is null) return false;

            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return false;
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            return output.Contains('1');
        }
        catch
        {
            return false;
        }
    }
}
