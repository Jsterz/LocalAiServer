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

    /// <summary>Model file extension without dot (e.g. "basalt", "gguf"); empty for tag-based engines like Ollama.</summary>
    public required string ModelExtension { get; init; }

    /// <summary>Listen port when no server is already running (8080; Ollama uses its default 11434).</summary>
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
    /// <summary>Ollama's default listen port (where the Ollama desktop app's server runs).</summary>
    public const int DefaultOllamaPort = 11434;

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

    /// <summary>Process-lifetime client for Ollama /api/tags probes (reuses connections across refreshes).</summary>
    private static readonly HttpClient OllamaHttp = new() { Timeout = TimeSpan.FromMilliseconds(1500) };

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
            args.Add(string.Equals(settings.BasaltKvFormat, AppSettings.BasaltKvNvfp4, StringComparison.OrdinalIgnoreCase)
                ? AppSettings.BasaltKvNvfp4
                : AppSettings.BasaltKvInt8);
            args.Add("--vision");
            args.Add("dynamic");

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
            args.Add(settings.ContextSize.ToString());
            args.Add("--fit");
            args.Add("on");
            args.Add("--jinja");
            args.Add("-a");
            args.Add("local");

            var mmproj = FindSiblingMmproj(modelPath);
            if (mmproj is not null)
            {
                args.Add("--mmproj");
                args.Add(mmproj);
            }

            return startInfo;
        },
        HealthPath = "/health",
        IsReady = (status, _) => status == 200
    };

    private static readonly EngineDescriptor OllamaDescriptor = new()
    {
        Kind = EngineKind.Ollama,
        DisplayName = "Ollama",
        ModelExtension = "",
        DefaultPort = DefaultOllamaPort,
        FindExecutable = settings =>
            ValidPath(settings.OllamaExePath) ?? FindOllamaExecutable(),
        BuildStartInfo = (exePath, settings, _) =>
        {
            var exeDir = Path.GetDirectoryName(exePath) ?? "";
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = string.IsNullOrWhiteSpace(exeDir) ? Environment.CurrentDirectory : exeDir
            };

            startInfo.ArgumentList.Add("serve");
            startInfo.Environment["OLLAMA_HOST"] = $"127.0.0.1:{settings.Port}";
            // Honour the configured context size for standalone serves (an adopted
            // desktop-app server keeps its own default context).
            startInfo.Environment["OLLAMA_CONTEXT_LENGTH"] = settings.ContextSize.ToString();
            return startInfo;
        },
        HealthPath = "/api/tags",
        IsReady = (status, _) => status == 200,
        ModelNameForChat = modelPath => string.IsNullOrWhiteSpace(modelPath) ? "local" : modelPath
    };

    public static EngineDescriptor Get(EngineKind kind) => kind switch
    {
        EngineKind.LlamaCpp => LlamaCppDescriptor,
        EngineKind.Ollama => OllamaDescriptor,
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
        Consider(EngineKind.Ollama, settings.OllamaExePath, p => settings.OllamaExePath = p);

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
        foreach (var kind in new[] { EngineKind.Basalt, EngineKind.LlamaCpp, EngineKind.Ollama })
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
    /// Installed Ollama models (name + human size). A running server is authoritative;
    /// the Ollama desktop app's server (default port) and a standalone `ollama serve`
    /// can hold different model stores, so /api/tags on the app's port, then the default
    /// port, is preferred; `ollama list` (which talks to the default server) is the fallback.
    /// </summary>
    public static async Task<List<(string Name, string Size)>> ListOllamaModelsAsync(
        string? exePath,
        int preferredPort,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var fromServer = await ListOllamaModelsFromServerAsync(preferredPort, ct);
        if (fromServer is null && preferredPort != DefaultOllamaPort)
        {
            ct.ThrowIfCancellationRequested();
            fromServer = await ListOllamaModelsFromServerAsync(DefaultOllamaPort, ct);
        }
        if (fromServer is not null) return fromServer;

        ct.ThrowIfCancellationRequested();
        return exePath is null
            ? new List<(string Name, string Size)>()
            : await ListOllamaModelsFromCliAsync(exePath, ct);
    }

    /// <summary>Models from a running server's /api/tags on <paramref name="port"/>, or null when unreachable.</summary>
    private static async Task<List<(string Name, string Size)>?> ListOllamaModelsFromServerAsync(int port, CancellationToken ct)
    {
        try
        {
            var json = await OllamaHttp.GetStringAsync($"http://127.0.0.1:{port}/api/tags", ct);
            return ParseOllamaTagsJson(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parses an Ollama /api/tags response body, or returns null when it has no "models" array.</summary>
    internal static List<(string Name, string Size)>? ParseOllamaTagsJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var results = new List<(string Name, string Size)>();
        foreach (var model in models.EnumerateArray())
        {
            var name = model.TryGetProperty("name", out var nameElement) &&
                       nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var size = "";
            if (model.TryGetProperty("size", out var sizeElement) &&
                sizeElement.TryGetInt64(out var bytes) && bytes > 0)
            {
                size = FormatBytes(bytes);
            }

            results.Add((name, size));
        }

        return results;
    }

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

    private static string FormatBytes(long bytes)
    {
        var gb = bytes / 1024d / 1024d / 1024d;
        if (gb >= 1) return $"{gb:0.0} GB";

        var mb = bytes / 1024d / 1024d;
        return $"{mb:0} MB";
    }

    private static async Task<List<(string Name, string Size)>> ListOllamaModelsFromCliAsync(string exePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var results = new List<(string, string)>();

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "list",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var process = Process.Start(startInfo);
            if (process is null) return results;

            var outputTask = process.StandardOutput.ReadToEndAsync(ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return results;
            }

            var standardOutput = await outputTask;
            var lines = standardOutput.Split('\n');
            for (var i = 1; i < lines.Length; i++) // skip header
            {
                var parts = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                var size = "";
                for (var t = 1; t + 1 < parts.Length; t++)
                {
                    if (IsSizeUnit(parts[t + 1]))
                    {
                        size = $"{parts[t]} {parts[t + 1]}";
                        break;
                    }
                }

                results.Add((parts[0], size));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best effort; an empty list just shows the empty-hint.
        }

        return results;
    }

    private static bool IsSizeUnit(string token) =>
        token is "B" or "KB" or "MB" or "GB" or "TB";

    private static string? ValidPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;

    private static string? FindOllamaExecutable()
    {
        var fromPath = FindOnPath("ollama.exe");
        if (fromPath is not null) return fromPath;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidate = Path.Combine(localAppData, "Programs", "Ollama", "ollama.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private static string? FindOnPath(string exeName)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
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
                if (File.Exists(candidate)) return candidate;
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
                        return exe;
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
                    .FirstOrDefault();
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
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}
