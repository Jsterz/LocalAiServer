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
/// Current free memory snapshot used for automatic launch budgeting. Free values are
/// what other apps leave available right now; totals are the machine/GPU capacity.
/// </summary>
public sealed record PcMemoryAvailability(
    double FreeRamGb,
    double FreeVramGb,
    double TotalRamGb,
    double TotalVramGb)
{
    public bool IsKnown => FreeRamGb > 0 || FreeVramGb > 0 || TotalRamGb > 0 || TotalVramGb > 0;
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

    private static double AvailablePhysicalGiB()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            return GlobalMemoryStatusEx(ref status) && status.AvailPhys > 0
                ? status.AvailPhys / 1024d / 1024d / 1024d
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Current free system RAM and GPU VRAM (GiB) plus the hardware totals. Read fresh
    /// before choosing an automatic context/max-token budget because other apps may be
    /// holding memory that the engine cannot use.
    /// </summary>
    public static PcMemoryAvailability DetectAvailability()
    {
        var hardware = Detect();
        var freeRam = AvailablePhysicalGiB();
        if (freeRam <= 0) freeRam = hardware.RamGb;

        var totalVram = hardware.VramGb;
        var freeVram = hardware.VramGb;
        var nvidia = ProbeNvidiaFreeMemory();
        if (nvidia is { TotalGb: > 0 })
        {
            totalVram = nvidia.Value.TotalGb;
            freeVram = Math.Clamp(nvidia.Value.FreeGb, 0, nvidia.Value.TotalGb);
        }

        return new PcMemoryAvailability(freeRam, freeVram, hardware.RamGb, totalVram);
    }

    private static (double TotalGb, double FreeGb)? ProbeNvidiaFreeMemory()
    {
        var output = RunCapture(
            "nvidia-smi",
            "--query-gpu=memory.total,memory.free --format=csv,noheader,nounits",
            TimeSpan.FromSeconds(3));
        if (string.IsNullOrWhiteSpace(output)) return null;

        (double TotalGb, double FreeGb)? best = null;
        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Trim().Split(',');
            if (parts.Length < 2) continue;
            if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var totalMiB) ||
                !double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var freeMiB) ||
                totalMiB <= 0)
            {
                continue;
            }

            var candidate = (TotalMb: totalMiB, FreeMb: freeMiB);
            if (best is null || candidate.TotalMb > best.Value.TotalGb * 1024d)
            {
                best = (totalMiB / 1024d, freeMiB / 1024d);
            }
        }

        return best;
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

/// <summary>Automatic context / max-tokens budget computed from current free memory and the selected model.</summary>
public sealed record AutoLaunchBudget(int ContextSize, int MaxTokens, bool DisableBasaltDrafter, string Basis);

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

    /// <summary>
    /// Conservative VRAM headroom (GiB) for a dense Basalt model's non-weight buffers:
    /// DFlash drafter, image encoder staging, the engine's VRAM reserve and prompt path.
    /// Dense models keep every weight on the card, so their KV cache must fit after this.
    /// </summary>
    public const double BasaltDenseOverheadGb = 2.0;

    /// <summary>
    /// Conservative KV + prompt-buffer cost per token (bytes) for dense Basalt vision
    /// models. Observed with Muse Glimmer 1.5 STQ: 32768 context needed about 2.4 GiB.
    /// </summary>
    public const double BasaltDenseKvBytesPerToken = 80 * 1024;

    /// <summary>Keep a safety margin below the estimated KV-cache fit point.</summary>
    public const double DenseContextSafetyFactor = 0.85;

    /// <summary>DFlash 2 drafter footprint on the main card for dense Basalt vision packs.</summary>
    public const double BasaltDenseDrafterGb = 1.74;

    /// <summary>Engine reserve/prompt-path overhead for dense Basalt models (GiB).</summary>
    public const double BasaltDensePromptOverheadGb = 2.0;

    /// <summary>Muse Glimmer 1.5 dense KV cache cost per token with int8 (6.9 KiB).</summary>
    public const double BasaltDenseKvKiBPerToken = 6.9;

    /// <summary>Back off from the maximum theoretical context to keep headroom for chat/runtime.</summary>
    public const double AutoBudgetSafetyFactor = 0.5;

    /// <summary>Headroom needed to keep the dense-pack drafter enabled alongside KV/prompt buffers.</summary>
    public const double BasaltDenseDrafterHeadroomGb = 4.5;

    private static readonly Regex ContextFitErrorRegex = new(
        @"--max-context\s+(\d+)\s+needs\s+(\d+)\s+MiB,\s+(\d+)\s+MiB\s+available",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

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
    /// Automatic context / max-token budget for the current model and the machine's
    /// currently available VRAM/RAM. Max context/tokens have no manual settings anymore:
    /// this runs whenever the model changes and again right before Start.
    /// </summary>
    public static AutoLaunchBudget ComputeAutoBudget(
        PcHardwareProfile hardware,
        PcMemoryAvailability availability,
        DownloadableModel? model)
    {
        var freeVram = availability.FreeVramGb > 0 ? availability.FreeVramGb : hardware.VramGb;
        var freeRam = availability.FreeRamGb > 0 ? availability.FreeRamGb : hardware.RamGb;
        var effectiveGb = Math.Max(0, freeVram) + Math.Max(0, freeRam) * 0.5;
        var baseContext = effectiveGb >= 16 ? 32768
            : effectiveGb >= 8 ? 16384
            : AppSettings.SelectableContextOptions[0];

        var disableDrafter = ShouldDisableBasaltDrafter(model, availability, hardware);
        var context = baseContext;
        var basis = $"available {freeVram:0.#} GB VRAM / {freeRam:0.#} GB RAM";

        if (model is { Engine: EngineKind.Basalt, CanOffloadToRam: false } &&
            model.EffectiveVramWeightGb > 0 &&
            freeVram > 0)
        {
            // Dense Basalt weights stay on the GPU. Use the measured VRAM weight
            // footprint when known (e.g. Muse Glimmer STQ 2.50 loads 9.0 GiB of weights,
            // while its file is 12.39 GiB because vision/drafter live in host RAM). The
            // drafter is turned off when the model plus drafter plus reserve will not
            // fit; otherwise its 1.74 GiB is subtracted from the memory left for context.
            var weightVramGb = model.EffectiveVramWeightGb;
            var availableForKv = freeVram -
                                 weightVramGb -
                                 (disableDrafter ? 0 : BasaltDenseDrafterGb) -
                                 BasaltDensePromptOverheadGb;
            if (availableForKv <= 0)
            {
                context = AppSettings.SelectableContextOptions[0];
            }
            else
            {
                var tokensByVram = availableForKv * 1024d * 1024d * 1024d *
                                   AutoBudgetSafetyFactor / (BasaltDenseKvKiBPerToken * 1024d);
                var fitting = SettingsService.SnapDownToSelectableContextOption((int)tokensByVram);
                context = Math.Min(baseContext, fitting);
            }

            basis += $" · dense model {model.Name}" + (disableDrafter ? " (drafter off)" : "");
        }

        var tokens = SettingsService.SnapDownToSelectableMaxTokensOption(
            Math.Max(1024, context / 2));
        return new AutoLaunchBudget(context, tokens, disableDrafter, basis);
    }

    /// <summary>
    /// True when a dense Basalt model is too large to keep the default DFlash 2
    /// drafter on the card alongside the weights and context buffers. Packs such as
    /// Muse Glimmer 1.5 STQ 2.50 on a 16 GB card run with <c>--spec 0</c>.
    /// </summary>
    public static bool ShouldDisableBasaltDrafter(
        DownloadableModel? model,
        PcMemoryAvailability availability,
        PcHardwareProfile hardware)
    {
        if (model is not { Engine: EngineKind.Basalt, CanOffloadToRam: false } ||
            model.EffectiveVramWeightGb <= 0)
        {
            return false;
        }

        var freeVram = availability.FreeVramGb > 0 ? availability.FreeVramGb : hardware.VramGb;
        if (freeVram <= 0) return false;
        return freeVram <
               model.EffectiveVramWeightGb + BasaltDenseDrafterGb + BasaltDenseDrafterHeadroomGb;
    }

    /// <summary>
    /// Model-aware context recommendation. MoE models that can spill experts to system
    /// RAM keep the normal PC-based recommendation; a dense Basalt model keeps all its
    /// weights on the GPU, so its context is lowered to what fits in VRAM after the
    /// weights and the engine's drafter/image/reserve overhead. This prevents launching
    /// a tight dense model (e.g. Muse Glimmer 1.5 STQ on a 16 GB card) at a context the
    /// engine immediately rejects.
    /// </summary>
    public static (int Context, int Tokens) RecommendContextTokens(
        PcHardwareProfile hardware,
        DownloadableModel? model)
    {
        var (context, tokens) = RecommendContextTokens(hardware);
        if (model is null ||
            model.Engine != EngineKind.Basalt ||
            model.CanOffloadToRam ||
            model.SizeGb <= 0 ||
            hardware.VramGb <= 0)
        {
            return (context, tokens);
        }

        var availableForKvGb = hardware.VramGb - model.EffectiveVramWeightGb - BasaltDenseOverheadGb;
        if (availableForKvGb <= 0)
        {
            return (AppSettings.SelectableContextOptions[0],
                SettingsService.SnapDownToSelectableMaxTokensOption(AppSettings.SelectableContextOptions[0] / 2));
        }

        var maxTokensByVram = availableForKvGb * 1024d * 1024d * 1024d *
                              DenseContextSafetyFactor / BasaltDenseKvBytesPerToken;
        if (maxTokensByVram >= context) return (context, tokens);

        var fittingContext = Math.Min(context,
            SettingsService.SnapDownToSelectableContextOption((int)maxTokensByVram));
        var fittingTokens = Math.Min(tokens,
            SettingsService.SnapDownToSelectableMaxTokensOption(Math.Max(1024, fittingContext / 2)));
        return (fittingContext, fittingTokens);
    }

    /// <summary>
    /// Applies the context/max-tokens recommendation for this PC (and selected dense
    /// model, when given) when hardware is known. Used on Start so the engine launches
    /// with a setup that fits.
    /// </summary>
    public static bool ApplyRecommendedLaunchSettings(
        AppSettings settings,
        PcHardwareProfile hardware,
        DownloadableModel? model = null)
    {
        if (!hardware.IsKnown) return false;
        var (context, tokens) = RecommendContextTokens(hardware, model);
        var changed = settings.ContextSize != context || settings.MaxTokens != tokens;
        settings.ContextSize = context;
        settings.MaxTokens = tokens;
        return changed;
    }

    /// <summary>
    /// Lowers configured context/max tokens that exceed what this PC (and selected
    /// dense model, when given) can comfortably run. Never raises values the user
    /// chose, and never changes them when nothing is known about the machine.
    /// </summary>
    public static bool ClampLaunchSettings(
        AppSettings settings,
        PcHardwareProfile hardware,
        DownloadableModel? model = null)
    {
        if (!hardware.IsKnown) return false;
        var (context, tokens) = RecommendContextTokens(hardware, model);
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

    /// <summary>Engine-reported context/VRAM mismatch from Basalt's load planner.</summary>
    public sealed record ContextFitError(int RequestedContext, int NeededMiB, int AvailableMiB);

    internal static bool TryParseContextFitError(string? line, out ContextFitError error)
    {
        error = new ContextFitError(0, 0, 0);
        if (string.IsNullOrWhiteSpace(line)) return false;
        var match = ContextFitErrorRegex.Match(line);
        if (!match.Success) return false;

        if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var requested) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var needed) ||
            !int.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var available) ||
            requested <= 0 || needed <= 0 || available < 0)
        {
            return false;
        }

        error = new ContextFitError(requested, needed, available);
        return true;
    }

    /// <summary>
    /// Next lower dropdown context option that should fit in the available VRAM reported
    /// by the engine, or 0 when no selectable option can fit (close other GPU apps).
    /// </summary>
    internal static int SuggestLowerContext(ContextFitError error)
    {
        if (error.RequestedContext <= 0 || error.NeededMiB <= 0 || error.AvailableMiB <= 0) return 0;

        // The planner reports the total MiB for the requested context; scale linearly
        // with a safety margin, then drop to the largest smaller selectable option.
        var perTokenMiB = (double)error.NeededMiB / error.RequestedContext;
        var fittingTokens = (int)Math.Floor(error.AvailableMiB * 0.9 / perTokenMiB);
        var candidates = AppSettings.SelectableContextOptions
            .Where(option => option < error.RequestedContext && option <= fittingTokens)
            .ToArray();
        return candidates.Length == 0 ? 0 : candidates.Max();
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
