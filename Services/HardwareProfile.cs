using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>NVIDIA consumer GPU generation relevant to Basalt support.</summary>
public enum NvidiaGpuSeries
{
    Unknown,
    Other,
    Rtx20,
    Rtx30,
    Rtx40,
    Rtx50
}

/// <summary>
/// Hardware facts used to pick the engine and launch parameters that suit this PC.
/// RamGb is total physical RAM; VramGb is discrete-GPU VRAM (0 for integrated/CPU).
/// </summary>
public sealed record PcHardwareProfile(
    double RamGb,
    double VramGb,
    bool HasGpu,
    bool HasDiscreteGpu,
    bool IsNvidia,
    string GpuName,
    int ComputeCapabilityMajor = 0,
    int ComputeCapabilityMinor = 0,
    string DriverVersion = "")
{
    public static PcHardwareProfile Unknown { get; } = new(0, 0, false, false, false, "");

    /// <summary>True when the probe found usable memory or GPU facts.</summary>
    public bool IsKnown => RamGb > 0 || HasGpu;

    /// <summary>NVIDIA RTX generation inferred from the card name / compute capability.</summary>
    public NvidiaGpuSeries NvidiaSeries
    {
        get
        {
            if (!IsNvidia) return NvidiaGpuSeries.Unknown;
            var fromName = PcHardware.SeriesFromName(GpuName);
            if (fromName != NvidiaGpuSeries.Other) return fromName;
            var capability = ComputeCapabilityMajor + ComputeCapabilityMinor / 10.0;
            if (capability >= 12.0) return NvidiaGpuSeries.Rtx50;
            if (capability >= 8.9) return NvidiaGpuSeries.Rtx40;
            if (capability >= 8.6) return NvidiaGpuSeries.Rtx30;
            if (capability >= 7.5) return NvidiaGpuSeries.Rtx20;
            return NvidiaGpuSeries.Other;
        }
    }

    /// <summary>True on NVIDIA RTX 30/40/50 series cards supported by Basalt.</summary>
    public bool SupportsBasaltArchitecture =>
        IsNvidia &&
        HasDiscreteGpu &&
        NvidiaSeries is NvidiaGpuSeries.Rtx30 or NvidiaGpuSeries.Rtx40 or NvidiaGpuSeries.Rtx50;

    /// <summary>
    /// Basalt runs on NVIDIA RTX 30/40/50 series cards (with experts offloaded to
    /// system RAM when the model exceeds VRAM); other PCs use llama.cpp instead.
    /// </summary>
    public bool CanRunBasalt =>
        SupportsBasaltArchitecture &&
        VramGb >= EngineLaunchTuning.MinBasaltVramGb &&
        RamGb >= EngineLaunchTuning.MinBasaltRamGb;

    public string Describe()
    {
        var ram = RamGb > 0 ? $"{RamGb.ToString("0.#", CultureInfo.InvariantCulture)} GB RAM" : "RAM unknown";
        string gpu;
        if (HasDiscreteGpu && VramGb > 0)
        {
            var name = string.IsNullOrWhiteSpace(GpuName) ? "discrete GPU" : GpuName;
            gpu = $"{name}, {VramGb.ToString("0.#", CultureInfo.InvariantCulture)} GB VRAM";
        }
        else if (HasGpu)
        {
            gpu = string.IsNullOrWhiteSpace(GpuName) ? "integrated GPU (shared RAM)" : $"{GpuName} (shared RAM)";
        }
        else
        {
            gpu = "no discrete GPU";
        }

        return $"{ram}, {gpu}";
    }
}

/// <summary>
/// Best-effort, cached hardware probe. RAM comes from GlobalMemoryStatusEx; discrete
/// GPU VRAM prefers nvidia-smi (accurate on NVIDIA), then falls back to the Windows
/// video-controller list for AMD/Intel/unknown adapters.
/// </summary>
public static class PcHardware
{
    private static readonly object Gate = new();
    private static PcHardwareProfile? _cached;

    public static PcHardwareProfile Detect()
    {
        lock (Gate)
        {
            return _cached ??= Probe();
        }
    }

    /// <summary>Test hook: replaces the cached profile; pass null to force a re-probe.</summary>
    internal static void OverrideForTests(PcHardwareProfile? profile)
    {
        lock (Gate)
        {
            _cached = profile;
        }
    }

    private static PcHardwareProfile Probe()
    {
        var ramGb = TotalPhysicalGiB();

        var nvidia = ProbeNvidia();
        if (nvidia is not null)
        {
            return new PcHardwareProfile(
                ramGb,
                nvidia.Value.MemoryGb,
                HasGpu: true,
                HasDiscreteGpu: true,
                IsNvidia: true,
                GpuName: nvidia.Value.Name,
                ComputeCapabilityMajor: nvidia.Value.CcMajor,
                ComputeCapabilityMinor: nvidia.Value.CcMinor,
                DriverVersion: nvidia.Value.DriverVersion);
        }

        var other = ProbeVideoControllers();
        if (other is not null)
        {
            return new PcHardwareProfile(
                ramGb,
                other.Value.MemoryGb,
                HasGpu: true,
                HasDiscreteGpu: other.Value.Discrete,
                IsNvidia: other.Value.IsNvidia,
                GpuName: other.Value.Name,
                DriverVersion: other.Value.DriverVersion);
        }

        return new PcHardwareProfile(ramGb, 0, false, false, false, "");
    }

    internal static NvidiaGpuSeries SeriesFromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return NvidiaGpuSeries.Other;
        var match = Regex.Match(name, @"RTX\s*(20|30|40|50)\d{2}", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Groups[1].Value switch
            {
                "20" => NvidiaGpuSeries.Rtx20,
                "30" => NvidiaGpuSeries.Rtx30,
                "40" => NvidiaGpuSeries.Rtx40,
                "50" => NvidiaGpuSeries.Rtx50,
                _ => NvidiaGpuSeries.Other
            };
        }

        return NvidiaGpuSeries.Other;
    }

    /// <summary>NVIDIA driver branch major (nvidia-smi "596.71" -> 596); 0 when unknown.</summary>
    internal static int NvidiaDriverMajor(string? driverVersion)
    {
        if (string.IsNullOrWhiteSpace(driverVersion)) return 0;
        var parts = driverVersion.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return 0;
        return int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major)
            ? major
            : 0;
    }

    private static (string Name, double MemoryGb, string DriverVersion, int CcMajor, int CcMinor)? ProbeNvidia()
    {
        var output = RunCapture(
            "nvidia-smi",
            "--query-gpu=name,memory.total,driver_version,compute_cap --format=csv,noheader,nounits",
            TimeSpan.FromSeconds(3));
        if (string.IsNullOrWhiteSpace(output)) return null;

        (string Name, double MemoryGb, string DriverVersion, int CcMajor, int CcMinor)? best = null;
        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split(',');
            if (parts.Length < 4) continue;

            var name = string.Join(",", parts.Take(parts.Length - 3)).Trim();
            var memoryText = parts[^3].Trim();
            var driver = parts[^2].Trim();
            var ccText = parts[^1].Trim();
            if (!double.TryParse(memoryText, NumberStyles.Float, CultureInfo.InvariantCulture, out var mib) ||
                mib <= 0)
            {
                continue;
            }

            int ccMajor = 0, ccMinor = 0;
            var ccParts = ccText.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (ccParts.Length >= 1) int.TryParse(ccParts[0], out ccMajor);
            if (ccParts.Length >= 2) int.TryParse(ccParts[1], out ccMinor);

            var gb = mib / 1024d;
            if (best is null || gb > best.Value.MemoryGb)
            {
                best = (name, gb, driver, ccMajor, ccMinor);
            }
        }

        return best;
    }

    private static (string Name, double MemoryGb, bool Discrete, bool IsNvidia, string DriverVersion)? ProbeVideoControllers()
    {
        var output = RunCapture(
            "powershell.exe",
            "-NoProfile -NonInteractive -Command \"$ErrorActionPreference='SilentlyContinue'; " +
            "Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name + '|' + $_.AdapterRAM + '|' + $_.DriverVersion }\"",
            TimeSpan.FromSeconds(4));
        if (string.IsNullOrWhiteSpace(output)) return null;

        string? bestName = null;
        double bestMemory = 0;
        var bestDiscrete = false;
        var bestNvidia = false;
        var bestDriver = "";
        var anyGpu = false;

        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var fields = line.Split('|');
            var name = fields.Length > 0 ? fields[0].Trim() : "";
            var memoryText = fields.Length > 1 ? fields[1].Trim() : "";
            var driver = fields.Length > 2 ? fields[2].Trim() : "";
            if (name.Length == 0) continue;

            anyGpu = true;
            var isNvidia = name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            var discrete = IsDiscreteGpuName(name);
            double.TryParse(memoryText, NumberStyles.Float, CultureInfo.InvariantCulture, out var adapterRam);
            var memoryGb = adapterRam > 0 ? adapterRam / (1024d * 1024d * 1024d) : 0;
            if (!discrete) memoryGb = 0;

            if (bestName is null ||
                (discrete && !bestDiscrete) ||
                (discrete == bestDiscrete && memoryGb > bestMemory))
            {
                bestName = name;
                bestMemory = memoryGb;
                bestDiscrete = discrete;
                bestNvidia = isNvidia;
                bestDriver = driver;
            }
        }

        if (!anyGpu || bestName is null) return null;
        return (bestName, bestMemory, bestDiscrete, bestNvidia, bestDriver);
    }

    private static bool IsDiscreteGpuName(string name)
    {
        if (name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Remote Display", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.Contains("Arc", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Quadro", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Intel UHD/Iris/HD Graphics, AMD Radeon Graphics/Vega integrated, etc.
        return false;
    }

    private static double TotalPhysicalGiB()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            return GlobalMemoryStatusEx(ref status) && status.TotalPhys > 0
                ? status.TotalPhys / 1024d / 1024d / 1024d
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string? RunCapture(string fileName, string arguments, TimeSpan timeout)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) return null;

            var outputTask = process.StandardOutput.ReadToEndAsync();
            using var cts = new System.Threading.CancellationTokenSource(timeout);
            try
            {
                process.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return null;
            }

            return outputTask.Wait(timeout) ? outputTask.Result : null;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}

/// <summary>
/// Hardware-aware launch tuning: context/output caps, llama.cpp --fit margin, GPU
/// offload vs CPU mode, and quantized KV for small GPUs. Pure functions so they are
/// testable without touching a real engine.
/// </summary>
public static class EngineLaunchTuning
{
    public const double MinBasaltVramGb = 6;
    public const double MinBasaltRamGb = 16;

    /// <summary>Default --fit-target when a discrete GPU is present; see EngineCatalog.</summary>
    public const int DiscreteGpuFitTargetMiB = 4096;

    /// <summary>Conservative margin when no discrete GPU is offloaded (CPU-only).</summary>
    public const int CpuFitTargetMiB = 1024;

    /// <summary>
    /// Context/output recommendation from total RAM + VRAM. Mirrors the App Status
    /// heuristic: larger models and KV caches need more headroom, so weak PCs get a
    /// much smaller context (and output cap).
    /// </summary>
    public static (int Context, int Tokens) RecommendContextTokens(double ramGb, double vramGb, bool hasGpu)
    {
        _ = hasGpu;
        var effectiveGb = Math.Max(0, vramGb) + Math.Max(0, ramGb) * 0.5;
        var (rawContext, rawTokens) = effectiveGb >= 24 ? (32768, 16384)
            : effectiveGb >= 12 ? (16384, 8192)
            : effectiveGb >= 6 ? (8192, 4096)
            : (4096, 2048);
        return (SettingsService.SnapToSelectableContextOption(rawContext),
                SettingsService.SnapToSelectableMaxTokensOption(rawTokens));
    }

    public static (int Context, int Tokens) RecommendContextTokens(PcHardwareProfile hardware) =>
        RecommendContextTokens(hardware.RamGb, hardware.VramGb, hardware.HasGpu);

    /// <summary>
    /// Applies the context/max-tokens recommendation for this PC when hardware is
    /// known. Used on Start so the engine launches with the recommended setup.
    /// </summary>
    public static bool ApplyRecommendedLaunchSettings(AppSettings settings, PcHardwareProfile hardware)
    {
        if (!hardware.IsKnown) return false;
        var (context, tokens) = RecommendContextTokens(hardware);
        var changed = settings.ContextSize != context || settings.MaxTokens != tokens;
        settings.ContextSize = context;
        settings.MaxTokens = tokens;
        return changed;
    }

    /// <summary>
    /// Lowers configured context/max tokens that exceed what this PC can comfortably
    /// run. Never raises values the user chose, and never changes them when nothing
    /// is known about the machine.
    /// </summary>
    public static bool ClampLaunchSettings(AppSettings settings, PcHardwareProfile hardware)
    {
        if (!hardware.IsKnown) return false;
        var (context, tokens) = RecommendContextTokens(hardware);
        var changed = false;
        if (settings.ContextSize > context)
        {
            settings.ContextSize = context;
            changed = true;
        }
        if (settings.MaxTokens > tokens)
        {
            settings.MaxTokens = tokens;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// llama.cpp --fit margin (MiB). Vulkan on Windows can report shared system memory
    /// as free VRAM (e.g. ~11 GiB reported vs ~7.5 GiB usable on an 8 GiB RTX 3050), so
    /// the default 1 GiB margin overcommits and KV-cache allocation fails with
    /// ErrorOutOfDeviceMemory. A discrete GPU gets 4 GiB headroom; CPU-only runs do
    /// not offload layers and keep the standard margin.
    /// </summary>
    public static int LlamaFitTargetMiB(PcHardwareProfile hardware) =>
        hardware.HasDiscreteGpu ? DiscreteGpuFitTargetMiB : CpuFitTargetMiB;

    /// <summary>
    /// Small-GPU / CPU / integrated machines benefit from q8_0 KV cache (about half
    /// the memory of f16) so more context and layers fit; large discrete GPUs keep
    /// full-precision KV.
    /// </summary>
    public static bool UseQuantizedLlamaKv(PcHardwareProfile hardware) =>
        !hardware.HasDiscreteGpu || hardware.VramGb <= 12;

    /// <summary>
    /// Integrated or no GPU: run llama.cpp on the CPU (-ngl 0) rather than sharing
    /// system RAM through Vulkan; discrete GPUs let --fit choose safe offload layers.
    /// </summary>
    public static bool ForceLlamaCpuOnly(PcHardwareProfile hardware) =>
        !hardware.HasDiscreteGpu;
}
