using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>
/// Describes one local AI engine: how to find its executable, launch it, tell when it is
/// ready, and which model files/names it uses. Detection runs on startup so the app works
/// on machines with any of the popular engines installed.
/// </summary>
public sealed class EngineDescriptor
{
    public required EngineKind Kind { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Model file extension without dot (e.g. "basalt", "gguf").</summary>
    public required string ModelExtension { get; init; }

    /// <summary>Listen port when no server is already running (8080).</summary>
    public required int DefaultPort { get; init; }

    public required Func<AppSettings, string?> FindExecutable { get; init; }

    public required Func<string, AppSettings, string, ProcessStartInfo> BuildStartInfo { get; init; }

    public required string HealthPath { get; init; }

    /// <summary>True when a health response (status + body) means the engine can serve chat requests.</summary>
    public required Func<int, string, bool> IsReady { get; init; }

    /// <summary>The model name sent in chat requests for a selected model.</summary>
    public Func<string, string> ModelNameForChat { get; init; } = _ => "local";
}

public static class EngineCatalog
{
    /// <summary>Measured Basalt KV bytes per token on this model class (Qwen4-35B-A3B): int8 / nvfp4.</summary>
    internal const int BasaltKvBytesPerTokenInt8 = 12100;
    internal const int BasaltKvBytesPerTokenNvfp4 = 7300;

    /// <summary>Estimated KV-cache bytes for a full context window in the chosen Basalt KV format.</summary>
    internal static long EstimateKvBytes(int contextTokens, string? kvFormat)
    {
        var bytesPerToken = string.Equals(kvFormat?.Trim(), AppSettings.BasaltKvNvfp4, StringComparison.OrdinalIgnoreCase)
            ? BasaltKvBytesPerTokenNvfp4
            : BasaltKvBytesPerTokenInt8;
        return Math.Max(0, contextTokens) * (long)bytesPerToken;
    }

    private static readonly EngineDescriptor BasaltDescriptor = new()
    {
        Kind = EngineKind.Basalt,
        DisplayName = "Basalt",
        ModelExtension = "basalt",
        DefaultPort = 8080,
        FindExecutable = settings =>
            ValidPath(settings.BasaltExePath) ?? BasaltLocator.FindBasalt(settings.ModelsFolder, settings.LastModelPath, settings.EnginesFolder),
        BuildStartInfo = (exePath, settings, modelPath) =>
        {
            var exeDir = Path.GetDirectoryName(exePath) ?? "";
            var installRoot = Path.GetFileName(exeDir).Equals("bin", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(exeDir) ?? exeDir
                : exeDir;

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = string.IsNullOrWhiteSpace(installRoot) ? Environment.CurrentDirectory : installRoot
            };

            var args = startInfo.ArgumentList;
            args.Add("serve");
            args.Add(modelPath);
            args.Add("--alias");
            args.Add("local");
            args.Add("--host");
            args.Add("127.0.0.1");
            args.Add("--port");
            args.Add(settings.Port.ToString());
            args.Add("--max-context");
            args.Add(settings.ContextSize.ToString());
            args.Add("--kv");
            // int8 is Basalt's default and the recommended format for both MoE packs
            // and dense STQ packs such as Muse Glimmer 1.5 (preserves quality; the
            // automatic budget handles VRAM instead of relying on a manual KV choice).
            args.Add(AppSettings.BasaltKvInt8);
            args.Add("--vision");
            args.Add("dynamic");

            // Dense packs that nearly fill VRAM (e.g. Muse Glimmer 1.5 STQ 2.50 on a
            // 16 GB card) run without the DFlash 2 drafter: --spec 0 frees its 1.74 GiB
            // so max-context/KV fits. MoE packs and roomy cards keep drafting enabled.
            var catalogModel = ModelCatalog.FindCatalogModel(EngineKind.Basalt, modelPath);
            if (catalogModel is not null &&
                EngineLaunchTuning.ShouldDisableBasaltDrafter(
                    catalogModel, PcHardware.DetectAvailability(), PcHardware.Detect()))
            {
                args.Add("--spec");
                args.Add("0");
            }

            // Let the engine shorten max_tokens to the room left instead of rejecting a
            // request whose prompt + output would exceed --max-context. The app also sizes
            // max_tokens per request; this is the last line of defense (and covers requests
            // started with an unlimited Max tokens setting).
            args.Add("--fit-max-tokens");

            // Cap the experts kept resident in system RAM. Basalt's default planner fills RAM
            // (~8 GiB on a 13 GiB-free machine), leaving too little for a browser/video agent
            // task and tripping its 2 GiB low-RAM guard. The auto value leaves ~7.5 GiB free;
            // a user-set BasaltResidentBudgetGb overrides it, and 0 stays automatic.
            var residentBudget = settings.BasaltResidentBudgetGb > 0
                ? settings.BasaltResidentBudgetGb
                : AutoResidentBudgetGiB();
            if (residentBudget > 0)
            {
                args.Add("--resident-budget-gib");
                args.Add(residentBudget.ToString("0.#", CultureInfo.InvariantCulture));
            }

            startInfo.Environment["PATH"] = BuildAugmentedPath(exeDir, installRoot);
            return startInfo;
        },
        HealthPath = "/health",
        IsReady = (status, body) =>
            status == 200 && Regex.Replace(body, @"\s+", "").Contains("\"loaded\":true", StringComparison.OrdinalIgnoreCase)
    };

    private static readonly EngineDescriptor LlamaCppDescriptor = new()
    {
        Kind = EngineKind.LlamaCpp,
        DisplayName = "llama.cpp",
        ModelExtension = "gguf",
        DefaultPort = 8080,
        FindExecutable = settings =>
            ValidPath(settings.LlamaExePath) ?? LlamaLocator.FindLlamaServer(settings.EnginesFolder),
        BuildStartInfo = (exePath, settings, modelPath) =>
            BuildLlamaCppStartInfo(
                exePath,
                settings,
                modelPath,
                PcHardware.Detect(),
                FindSiblingMmproj(modelPath)),
        HealthPath = "/health",
        IsReady = (status, _) => status == 200
    };

    private static readonly EngineDescriptor StrataDescriptor = new()
    {
        Kind = EngineKind.Strata,
        DisplayName = "Strata",
        ModelExtension = "gguf",
        DefaultPort = 8080,
        FindExecutable = settings =>
            ValidPath(settings.StrataExePath) ?? StrataLocator.FindStrata(settings.EnginesFolder, settings.StrataExePath),
        BuildStartInfo = (exePath, settings, modelPath) =>
            BuildStrataStartInfo(exePath, settings, modelPath),
        HealthPath = "/health",
        IsReady = (status, _) => status == 200
    };

    /// <summary>
    /// Strata serves a local GGUF through its launch command; the terminal launcher is a
    /// .cmd batch file on Windows, so it is started through cmd.exe with the model path.
    /// </summary>
    private static ProcessStartInfo BuildStrataStartInfo(string exePath, AppSettings settings, string modelPath)
    {
        var exeDir = Path.GetDirectoryName(exePath) ?? "";
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(exeDir) ? Environment.CurrentDirectory : exeDir
        };

        if (exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(exePath);
        }
        else
        {
            startInfo.FileName = exePath;
        }

        var args = startInfo.ArgumentList;
        args.Add("launch");
        args.Add("--model-path");
        args.Add(modelPath);
        args.Add("--context");
        args.Add(settings.ContextSize.ToString());
        args.Add("--port");
        args.Add(settings.Port.ToString());
        args.Add("--access");
        args.Add("local");
        args.Add("--restart");
        args.Add("--yes");
        args.Add("--no-tui");
        return startInfo;
    }

    /// <summary>
    /// Builds llama.cpp's launch arguments from this PC's hardware profile: safe
    /// context cap, --fit margin, CPU-only for integrated/no GPU, and quantized KV
    /// on small GPUs. --fit reduces offloaded layers to fit memory instead of
    /// letting a KV-cache allocation fail with ErrorOutOfDeviceMemory.
    /// </summary>
    internal static ProcessStartInfo BuildLlamaCppStartInfo(
        string exePath,
        AppSettings settings,
        string modelPath,
        PcHardwareProfile hardware,
        string? mmproj)
    {
        var exeDir = Path.GetDirectoryName(exePath) ?? "";
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = string.IsNullOrWhiteSpace(exeDir) ? Environment.CurrentDirectory : exeDir
        };

        var args = startInfo.ArgumentList;
        args.Add("-m");
        args.Add(modelPath);
        args.Add("--host");
        args.Add("127.0.0.1");
        args.Add("--port");
        args.Add(settings.Port.ToString());
        args.Add("-c");
        var context = hardware.IsKnown
            ? Math.Min(settings.ContextSize, EngineLaunchTuning.RecommendContextTokens(hardware).Context)
            : settings.ContextSize;
        args.Add(context.ToString());
        args.Add("--fit");
        args.Add("on");
        args.Add("--fit-target");
        args.Add(EngineLaunchTuning.LlamaFitTargetMiB(hardware).ToString());

        if (EngineLaunchTuning.ForceLlamaCpuOnly(hardware))
        {
            // Integrated/no GPU: do not offload into shared system RAM through Vulkan.
            args.Add("-ngl");
            args.Add("0");
        }

        if (EngineLaunchTuning.UseQuantizedLlamaKv(hardware))
        {
            args.Add("-ctk");
            args.Add("q8_0");
            args.Add("-ctv");
            args.Add("q8_0");
        }

        args.Add("--jinja");
        args.Add("-a");
        args.Add("local");

        if (mmproj is not null)
        {
            args.Add("--mmproj");
            args.Add(mmproj);
        }

        return startInfo;
    }

    public static EngineDescriptor Get(EngineKind kind) => kind switch
    {
        EngineKind.LlamaCpp => LlamaCppDescriptor,
        EngineKind.Strata => StrataDescriptor,
        _ => BasaltDescriptor
    };

    /// <summary>
    /// Probes the machine for installed engines (in priority order), recording any
    /// newly discovered executable paths back into settings. Returns the detected kinds.
    /// </summary>
    public static List<EngineKind> Detect(AppSettings settings)
    {
        var found = new List<EngineKind>();

        void Consider(EngineKind kind, string? currentPath, Action<string> assign)
        {
            var descriptor = Get(kind);
            string? exe;
            try
            {
                exe = descriptor.FindExecutable(settings);
            }
            catch
            {
                // A malformed persisted path for one engine must not prevent
                // detection of the other engines.
                return;
            }

            if (exe is null) return;

            found.Add(kind);
            if (!string.Equals(exe, currentPath, StringComparison.OrdinalIgnoreCase))
            {
                assign(exe);
            }
        }

        Consider(EngineKind.Basalt, settings.BasaltExePath, p => settings.BasaltExePath = p);
        Consider(EngineKind.LlamaCpp, settings.LlamaExePath, p => settings.LlamaExePath = p);
        Consider(EngineKind.Strata, settings.StrataExePath, p => settings.StrataExePath = p);

        return found;
    }

    /// <summary>
    /// Engines that can actually be picked in the AI engine dropdown for this PC:
    /// only detected (installed/present) engines, in stable display order. Missing
    /// engines are not offered as stale "(not found)" choices.
    /// </summary>
    internal static IReadOnlyList<EngineKind> SelectableEngines(IEnumerable<EngineKind> detected)
    {
        var available = new HashSet<EngineKind>(detected);
        var choices = new List<EngineKind>();
        foreach (var kind in new[] { EngineKind.Basalt, EngineKind.LlamaCpp, EngineKind.Strata })
        {
            if (available.Contains(kind)) choices.Add(kind);
        }
        return choices;
    }

    /// <summary>
    /// Which engine the dropdown should select from <paramref name="choices"/>:
    /// the current choice when it is still available, otherwise the first available
    /// engine, or null when none are installed.
    /// </summary>
    internal static EngineKind? ResolveSelection(EngineKind current, IReadOnlyList<EngineKind> choices)
    {
        if (choices.Count == 0) return null;
        return choices.Contains(current) ? current : choices[0];
    }

    /// <summary>
    /// Picks the engine to auto-select from the installed choices for this PC:
    /// Basalt on strong NVIDIA machines when available, otherwise llama.cpp (works
    /// on any GPU/CPU), then Basalt as a last resort.
    /// </summary>
    internal static EngineKind? RecommendEngine(IReadOnlyList<EngineKind> choices, PcHardwareProfile hardware)
    {
        if (choices.Count == 0) return null;
        if (hardware.CanRunBasalt && choices.Contains(EngineKind.Basalt)) return EngineKind.Basalt;
        if (choices.Contains(EngineKind.LlamaCpp)) return EngineKind.LlamaCpp;
        if (choices.Contains(EngineKind.Strata)) return EngineKind.Strata;
        if (choices.Contains(EngineKind.Basalt)) return EngineKind.Basalt;
        return choices[0];
    }

    /// <summary>
    /// Auto-discovers installed engines, recording any newly found executable paths
    /// back into settings. Returns the detected kinds.
    /// </summary>
    // (Detect is defined above.)

    /// <summary>
    /// Automatic Basalt resident-RAM budget in GiB: leave about 6.5 GiB free for Windows, the
    /// browser/video and other programs (the engine itself needs 2 GiB free, and agent tasks
    /// grow into the rest). Capped at 7 GiB; a small floor lets low-RAM machines still try
    /// (experts stream from SSD/PCIe rather than staying resident).
    /// </summary>
    private static double AutoResidentBudgetGiB()
    {
        var availableGiB = AvailablePhysicalGiB();
        if (availableGiB <= 0) return 0;
        var budget = Math.Min(7.0, availableGiB - 6.5);
        return budget >= 4.0 ? Math.Round(budget, 1) : 4.0;
    }

    private static double AvailablePhysicalGiB()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            return GlobalMemoryStatusEx(ref status) ? status.AvailPhys / 1024d / 1024d / 1024d : 0;
        }
        catch
        {
            return 0;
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

    private static string? ValidPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && IsUsableExecutableFile(path) ? path : null;

    /// <summary>
    /// True when <paramref name="path"/> is a complete, runnable-looking executable:
    /// a non-empty file, and for .exe files a plausible PE header ("MZ") with a minimum
    /// size, so an interrupted or truncated download is not reported as an installed engine.
    /// </summary>
    public static bool IsUsableExecutableFile(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0) return false;

            if (info.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (info.Length < 64) return false;
                Span<byte> header = stackalloc byte[2];
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return stream.Read(header) == 2 &&
                       header[0] == (byte)'M' && header[1] == (byte)'Z';
            }

            // Script launchers (.cmd/.bat) and other files just need to be non-empty.
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindSiblingMmproj(string modelPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(modelPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

            return Directory.EnumerateFiles(dir, "mmproj*.gguf")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Basalt's native binary needs the CUDA runtime DLLs (cudart/cublas), which ship in the
    /// toolkit's bin\x64 folder - a folder the toolkit installer does not always put on PATH.
    /// </summary>
    private static string BuildAugmentedPath(string exeDir, string installRoot)
    {
        var additions = new List<string>();

        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && !additions.Contains(path))
            {
                additions.Add(path);
            }
        }

        Add(exeDir);
        Add(Path.Combine(installRoot, ".venv", "Scripts"));

        var cudaHome = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cudaHome))
        {
            Add(Path.Combine(cudaHome, "bin", "x64"));
            Add(Path.Combine(cudaHome, "bin"));
        }

        try
        {
            var cudaRoot = @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA";
            if (Directory.Exists(cudaRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(cudaRoot).OrderByDescending(d => d))
                {
                    Add(Path.Combine(dir, "bin", "x64"));
                    Add(Path.Combine(dir, "bin"));
                }
            }
        }
        catch
        {
            // Best effort only; a working PATH may already be enough.
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return additions.Count == 0 ? path : string.Join(';', additions) + ";" + path;
    }
}

/// <summary>Finds llama-server.exe (llama.cpp) on the PATH, in WinGet packages, or in common build folders.</summary>
public static class LlamaLocator
{
    private const string ExeName = "llama-server.exe";

    public static string? FindLlamaServer(string? enginesFolder = null)
    {
        // 1. PATH
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(dir, ExeName);
                if (EngineCatalog.IsUsableExecutableFile(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        // 2. WinGet package folders (llama.cpp is commonly installed this way)
        try
        {
            var packages = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Packages");

            if (Directory.Exists(packages))
            {
                foreach (var packageDir in Directory.EnumerateDirectories(packages, "ggml.llamacpp*"))
                {
                    foreach (var exe in Directory.EnumerateFiles(packageDir, ExeName, SearchOption.AllDirectories))
                    {
                        if (EngineCatalog.IsUsableExecutableFile(exe)) return exe;
                    }
                }
            }
        }
        catch
        {
            // Ignore access errors.
        }

        // 3. The app's engine-install folder (Settings -> General -> Engines)
        try
        {
            if (!string.IsNullOrWhiteSpace(enginesFolder) && Directory.Exists(enginesFolder))
            {
                var installed = Directory.EnumerateFiles(enginesFolder, ExeName, SearchOption.AllDirectories)
                    .FirstOrDefault(EngineCatalog.IsUsableExecutableFile);
                if (installed is not null) return installed;
            }
        }
        catch
        {
            // Ignore access errors and keep checking the common locations.
        }

        // 4. Common manual install locations
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] common =
        [
            Path.Combine(userProfile, "llama.cpp", "build", "bin", ExeName),
            Path.Combine(userProfile, "llama.cpp", ExeName),
            @"C:\llama.cpp\build\bin\" + ExeName,
            @"C:\llama.cpp\" + ExeName,
            @"C:\Program Files\llama.cpp\" + ExeName
        ];

        foreach (var candidate in common)
        {
            if (EngineCatalog.IsUsableExecutableFile(candidate)) return candidate;
        }

        return null;
    }
}
