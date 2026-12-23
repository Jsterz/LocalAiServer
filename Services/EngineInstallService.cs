using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

/// <summary>Engines offered in the AI panel for automatic installation.</summary>
public enum InstallableEngine
{
    Basalt,
    LlamaCpp,
    Strata
}

/// <summary>Names and target folders used by the engine install list.</summary>
public static class EngineInstallCatalog
{
    public static string DisplayName(InstallableEngine engine) => engine switch
    {
        InstallableEngine.LlamaCpp => "Llama.cpp",
        InstallableEngine.Strata => "Strata",
        _ => "Basalt"
    };

    public static string Badge(InstallableEngine engine) => engine switch
    {
        InstallableEngine.LlamaCpp => "Vulkan / CPU",
        InstallableEngine.Strata => "NVIDIA / AMD",
        _ => "NVIDIA RTX 30/40/50 + CUDA 13"
    };

    /// <summary>
    /// Badge text for this PC: Basalt names the detected RTX series when compatible,
    /// or states the requirement when the card is not an NVIDIA RTX 30/40/50 GPU.
    /// </summary>
    public static string BadgeFor(InstallableEngine engine, PcHardwareProfile hardware)
    {
        if (engine != InstallableEngine.Basalt) return Badge(engine);
        if (!hardware.IsNvidia || !hardware.HasDiscreteGpu)
            return "Requires NVIDIA RTX 30/40/50 + CUDA 13";

        return hardware.NvidiaSeries switch
        {
            NvidiaGpuSeries.Rtx30 => $"{ShortGpuName(hardware)} (Ampere) + CUDA 13",
            NvidiaGpuSeries.Rtx40 => $"{ShortGpuName(hardware)} (Ada) + CUDA 13",
            NvidiaGpuSeries.Rtx50 => $"{ShortGpuName(hardware)} (Blackwell) + CUDA 13",
            _ => "Requires NVIDIA RTX 30/40/50 + CUDA 13"
        };
    }

    private static string ShortGpuName(PcHardwareProfile hardware)
    {
        var name = (hardware.GpuName ?? "").Trim();
        foreach (var prefix in new[] { "NVIDIA GeForce ", "NVIDIA ", "GeForce " })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[prefix.Length..];
                break;
            }
        }

        return string.IsNullOrWhiteSpace(name) ? "RTX GPU" : name;
    }

    public static string TargetFolderName(InstallableEngine engine) => engine switch
    {
        InstallableEngine.LlamaCpp => "LlamaCpp",
        InstallableEngine.Strata => "Strata",
        _ => "Basalt"
    };
}

/// <summary>
/// Downloads and installs an engine into the configured Engines folder, and
/// removes engines installed there again. The app only installs into a new (or
/// empty) target folder, so an existing engine/custom build is never overwritten.
/// </summary>
public sealed class EngineInstallService
{
    private const string UserAgent = "LocalAiServer";
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromMinutes(30) };

    private readonly HttpClient _http;

    public EngineInstallService() : this(SharedHttp) { }

    internal EngineInstallService(HttpClient http)
    {
        _http = http;
    }

    public Task<string> InstallAsync(
        InstallableEngine engine,
        string installRoot,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        InstallCoreAsync(engine, installRoot, progress, ct, replaceExisting: false, installedExePath: null);

    /// <summary>
    /// Updates an already-installed engine in place: the new release is downloaded and
    /// extracted while the current install stays untouched, then swapped in. The caller
    /// should stop a running engine before calling. When <paramref name="installedExePath"/>
    /// points inside the Engines folder, its folder is removed after the new install
    /// succeeds (covers release-named folders such as basalt-v0.9.0-windows-x64).
    /// </summary>
    public Task<string> UpdateAsync(
        InstallableEngine engine,
        string installRoot,
        string? installedExePath = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        InstallCoreAsync(engine, installRoot, progress, ct, replaceExisting: true, installedExePath);

    private async Task<string> InstallCoreAsync(
        InstallableEngine engine,
        string installRoot,
        IProgress<string>? progress,
        CancellationToken ct,
        bool replaceExisting,
        string? installedExePath)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
        {
            throw new InvalidOperationException("The Engines folder is empty. Choose a folder in Settings -> General.");
        }

        var root = Path.GetFullPath(installRoot);
        Directory.CreateDirectory(root);

        string? supersededFolder = null;
        if (!replaceExisting)
        {
            CleanupBrokenEngineFiles(engine, root);
        }
        else if (!string.IsNullOrWhiteSpace(installedExePath) &&
                 TryGetManagedFolder(root, installedExePath, out var managedFolder))
        {
            var target = Path.Combine(root, EngineInstallCatalog.TargetFolderName(engine));
            if (!string.Equals(
                    Path.TrimEndingDirectorySeparator(managedFolder),
                    Path.TrimEndingDirectorySeparator(target),
                    StringComparison.OrdinalIgnoreCase))
            {
                supersededFolder = managedFolder;
            }
        }

        var installedPath = engine switch
        {
            InstallableEngine.Basalt => await InstallBasaltAsync(root, progress, ct, replaceExisting).ConfigureAwait(false),
            InstallableEngine.LlamaCpp => await InstallLlamaCppAsync(root, progress, ct, replaceExisting).ConfigureAwait(false),
            InstallableEngine.Strata => await InstallStrataAsync(root, progress, ct, replaceExisting).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };

        if (supersededFolder is not null && Directory.Exists(supersededFolder))
        {
            TryDeleteDirectory(supersededFolder);
        }

        return installedPath;
    }

    /// <summary>
    /// Removes old half-finished/broken engine files before a fresh install: stale
    /// ".install-*" staging folders, the engine's target folder (the caller only installs
    /// when no usable engine was detected), and other folders under the Engines root
    /// that contain only an unusable copy of this engine's executable. Folders holding a
    /// usable executable are left alone.
    /// </summary>
    internal static void CleanupBrokenEngineFiles(InstallableEngine engine, string installRoot)
    {
        var root = Path.GetFullPath(installRoot);
        if (!Directory.Exists(root)) return;

        try
        {
            foreach (var staging in Directory.EnumerateDirectories(root, ".install-*"))
            {
                TryDeleteDirectory(staging);
            }
        }
        catch
        {
            // Best effort stale-staging cleanup.
        }

        var targetName = EngineInstallCatalog.TargetFolderName(engine);
        var target = Path.Combine(root, targetName);
        try
        {
            if (Directory.Exists(target)) DeleteDirectoryTree(target);
            else if (File.Exists(target))
            {
                ClearAttributes(target);
                File.Delete(target);
            }
        }
        catch
        {
            // The install below reports any real access problem on the target folder.
        }

        var exeNames = engine switch
        {
            InstallableEngine.Basalt => new[] { "basalt.exe" },
            InstallableEngine.LlamaCpp => new[] { "llama-server.exe" },
            InstallableEngine.Strata => new[] { "strata.exe", "strata.cmd" },
            _ => Array.Empty<string>()
        };
        if (exeNames.Length == 0) return;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (string.Equals(Path.GetFileName(dir), targetName, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var candidates = exeNames
                        .SelectMany(name => Directory.EnumerateFiles(dir, name, SearchOption.AllDirectories))
                        .ToList();
                    if (candidates.Count == 0) continue;
                    if (candidates.Any(EngineCatalog.IsUsableExecutableFile)) continue;
                    DeleteDirectoryTree(dir);
                }
                catch
                {
                    // Leave anything that cannot be inspected/removed; the fresh install proceeds.
                }
            }
        }
        catch
        {
            // Best effort broken-folder cleanup.
        }
    }

    /// <summary>
    /// Removes an engine installed in its own folder under
    /// <paramref name="installRoot"/>. When <paramref name="installedExePath"/>
    /// is given, that folder is derived from the actual executable location (so
    /// release-named folders such as basalt-v0.9.0-windows-x64 are removed too);
    /// installs found outside the Engines folder are never deleted.
    /// </summary>
    public string Uninstall(InstallableEngine engine, string installRoot, string? installedExePath = null)
    {
        var target = ResolveEngineFolder(engine, installRoot, installedExePath);
        DeleteDirectoryTree(target);
        return target;
    }

    /// <summary>
    /// Returns the top-level folder under <paramref name="installRoot"/> that
    /// holds the engine, using the detected executable path when available.
    /// </summary>
    public string ResolveEngineFolder(
        InstallableEngine engine,
        string installRoot,
        string? installedExePath = null)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
        {
            throw new InvalidOperationException("The Engines folder is empty. Choose a folder in Settings -> General.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        if (!string.IsNullOrWhiteSpace(installedExePath))
        {
            if (TryGetManagedFolder(root, installedExePath, out var managed))
            {
                return managed;
            }

            throw new InvalidOperationException(
                $"\"{installedExePath}\" is not inside the Engines folder \"{root}\". " +
                $"{EngineInstallCatalog.DisplayName(engine)} may have been installed outside the Engines folder; " +
                "remove it from its original location.");
        }

        var target = Path.Combine(root, EngineInstallCatalog.TargetFolderName(engine));
        if (Directory.Exists(target)) return target;

        throw new InvalidOperationException(
            $"\"{target}\" was not found. {EngineInstallCatalog.DisplayName(engine)} may have been installed " +
            "outside the Engines folder; remove it from its original location.");
    }

    private static bool TryGetManagedFolder(string root, string installedPath, out string folder)
    {
        folder = "";
        try
        {
            var fullPath = Path.GetFullPath(installedPath);
            var relative = Path.GetRelativePath(root, fullPath);
            if (relative == "." ||
                relative == ".." ||
                Path.IsPathRooted(relative) ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }

            var parts = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;

            var candidate = Path.Combine(root, parts[0]);
            if (!Directory.Exists(candidate)) return false;

            folder = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private const string DefaultBasaltCudaVersion = "13.0.2";
    private const int DefaultBasaltMinDriverMajor = 580;

    /// <summary>
    /// Checks whether this PC can run Basalt: NVIDIA RTX 30/40/50 series (plus the
    /// VRAM/RAM floor) and, when known, a driver at or above <paramref name="minDriverMajor"/>. Returns null when supported.
    /// </summary>
    internal static string? CheckBasaltCompatibility(PcHardwareProfile hardware, int minDriverMajor = 0)
    {
        if (!hardware.IsNvidia || !hardware.HasDiscreteGpu)
        {
            var detected = string.IsNullOrWhiteSpace(hardware.GpuName) ? "no NVIDIA GPU detected" : hardware.GpuName;
            return $"Basalt requires an NVIDIA RTX 30, 40 or 50 series graphics card ({detected}). " +
                   "Install Basalt on a supported PC, or use llama.cpp on this PC.";
        }

        if (!hardware.SupportsBasaltArchitecture)
        {
            var series = hardware.NvidiaSeries switch
            {
                NvidiaGpuSeries.Rtx20 => "RTX 20 series is not supported",
                NvidiaGpuSeries.Other => "unsupported NVIDIA GPU",
                _ => "unknown NVIDIA GPU"
            };
            return $"Basalt supports NVIDIA RTX 30, 40 and 50 series cards " +
                   $"({hardware.GpuName}: {series}). Use llama.cpp on this PC instead.";
        }

        if (hardware.VramGb > 0 && hardware.VramGb < EngineLaunchTuning.MinBasaltVramGb)
        {
            return $"Basalt needs at least {EngineLaunchTuning.MinBasaltVramGb:0} GB of VRAM; " +
                   $"this GPU has {hardware.VramGb:0.#} GB.";
        }

        if (hardware.RamGb > 0 && hardware.RamGb < EngineLaunchTuning.MinBasaltRamGb)
        {
            return $"Basalt needs at least {EngineLaunchTuning.MinBasaltRamGb:0} GB of system RAM; " +
                   $"this PC has {hardware.RamGb:0.#} GB.";
        }

        if (minDriverMajor > 0)
        {
            var driver = PcHardware.NvidiaDriverMajor(hardware.DriverVersion);
            if (driver > 0 && driver < minDriverMajor)
            {
                return $"The NVIDIA driver ({hardware.DriverVersion}) is too old for this Basalt release; " +
                       $"install R{minDriverMajor} or newer and try again.";
            }
        }

        return null;
    }

    /// <summary>
    /// Picks the Basalt Windows x64 archive that matches this card: architecture-tagged
    /// builds (sm_86/sm_89/sm_120 or ampere/ada/blackwell/rtx30/rtx40/rtx50) are preferred
    /// when the release offers them; otherwise the generic windows-x64 archive is used.
    /// </summary>
    internal static GitHubAsset? SelectBasaltAsset(IEnumerable<GitHubAsset> assets, PcHardwareProfile hardware)
    {
        var candidates = assets
            .Where(a => a.Name.StartsWith("basalt-", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.Contains("windows-x64", StringComparison.OrdinalIgnoreCase) &&
                        !a.Name.Contains("windows-arm64", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return null;

        var tokens = new List<string>();
        switch (hardware.NvidiaSeries)
        {
            case NvidiaGpuSeries.Rtx30:
                tokens.AddRange(["sm_86", "sm86", "ampere", "rtx30"]);
                break;
            case NvidiaGpuSeries.Rtx40:
                tokens.AddRange(["sm_89", "sm89", "ada", "rtx40"]);
                break;
            case NvidiaGpuSeries.Rtx50:
                tokens.AddRange(["sm_120", "sm120", "blackwell", "rtx50"]);
                break;
        }
        if (hardware.ComputeCapabilityMajor > 0)
        {
            var cc = $"{hardware.ComputeCapabilityMajor}{hardware.ComputeCapabilityMinor}";
            tokens.Add($"sm_{cc}");
            tokens.Add($"sm{cc}");
        }

        GitHubAsset? best = null;
        var bestScore = int.MinValue;
        foreach (var asset in candidates)
        {
            var score = 10; // generic windows-x64 archive
            if (tokens.Any(t => asset.Name.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                score += 100;
            }
            else if (asset.Name.Contains("sm_", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("sm8", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("sm9", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("sm12", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("ampere", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("ada", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("blackwell", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("rtx30", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("rtx40", StringComparison.OrdinalIgnoreCase) ||
                     asset.Name.Contains("rtx50", StringComparison.OrdinalIgnoreCase))
            {
                score -= 50; // a build for another architecture
            }

            if (hardware.NvidiaSeries == NvidiaGpuSeries.Rtx50 &&
                asset.Name.Contains("cuda12", StringComparison.OrdinalIgnoreCase))
            {
                score -= 100;
            }
            else if (hardware.NvidiaSeries != NvidiaGpuSeries.Rtx50 &&
                     asset.Name.Contains("cuda12", StringComparison.OrdinalIgnoreCase) &&
                     asset.Name.Contains("cuda13", StringComparison.OrdinalIgnoreCase) == false)
            {
                // CUDA 12 builds still run on RTX 30/40; leave neutral.
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = asset;
            }
        }

        return best;
    }

    internal static string BasaltCudaVersionFor(BasaltReleaseMetadata? metadata, GitHubAsset? selectedAsset)
    {
        if (metadata is not null && selectedAsset is not null)
        {
            var matched = metadata.Assets.FirstOrDefault(a =>
                string.Equals(a.Name, selectedAsset.Name, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(matched?.CudaVersion)) return matched!.CudaVersion!;
        }
        return DefaultBasaltCudaVersion;
    }

    internal static int ParseCudaMajor(string? cudaVersion)
    {
        if (string.IsNullOrWhiteSpace(cudaVersion)) return 0;
        var first = cudaVersion.Split('.', StringSplitOptions.RemoveEmptyEntries)[0];
        return int.TryParse(first, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var major)
            ? major
            : 0;
    }

    internal static string[] CudaCublasDllNames(string? cudaVersion)
    {
        var major = ParseCudaMajor(cudaVersion);
        return major > 0
            ? [$"cublas64_{major}.dll", $"cublasLt64_{major}.dll"]
            : [];
    }

    /// <summary>Reads libcublas.windows-x86_64.relative_path from NVIDIA's CUDA redist JSON.</summary>
    internal static string? ParseCudaCublasZipPath(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("libcublas", out var libcublas) &&
                libcublas.TryGetProperty("windows-x86_64", out var windows) &&
                windows.TryGetProperty("relative_path", out var relative) &&
                relative.ValueKind == JsonValueKind.String)
            {
                return relative.GetString();
            }
        }
        catch
        {
            // Invalid/partial redist metadata is reported as missing.
        }

        return null;
    }

    private async Task<string> InstallBasaltAsync(
        string installRoot,
        IProgress<string>? progress,
        CancellationToken ct,
        bool replaceExisting)
    {
        var hardware = PcHardware.Detect();
        progress?.Report("Checking NVIDIA GPU compatibility for Basalt...");
        var incompatible = CheckBasaltCompatibility(hardware);
        if (incompatible is not null)
        {
            throw new InvalidOperationException(incompatible);
        }

        progress?.Report("Finding the latest Basalt release...");
        var release = await GetJsonAsync<GitHubRelease>(
            "https://api.github.com/repos/jesdga95/basalt/releases/latest", ct).ConfigureAwait(false);

        var metadata = await LoadBasaltMetadataAsync(release, progress, ct).ConfigureAwait(false);
        var minDriver = metadata?.MinDriver > 0 ? metadata.MinDriver : DefaultBasaltMinDriverMajor;
        var driverCheck = CheckBasaltCompatibility(hardware, minDriver);
        if (driverCheck is not null)
        {
            throw new InvalidOperationException(driverCheck);
        }

        var asset = SelectBasaltAsset(release.Assets, hardware);
        if (asset is null)
        {
            throw new InvalidOperationException("The latest Basalt release has no Windows x64 archive.");
        }

        var cudaVersion = BasaltCudaVersionFor(metadata, asset);
        progress?.Report($"Downloading Basalt for {hardware.GpuName} (CUDA {cudaVersion})...");
        string? staging = null;
        try
        {
            var (stagingDir, payload) = await DownloadAndExtractAsync(
                asset.BrowserDownloadUrl, installRoot, "Basalt", progress, ct).ConfigureAwait(false);
            staging = stagingDir;

            // Stage the CUDA runtime next to the extracted basalt.exe BEFORE swapping the
            // target, so a failed update leaves the existing working install intact.
            await EnsureBasaltCudaLibrariesAsync(payload, cudaVersion, progress, ct).ConfigureAwait(false);

            progress?.Report("Installing Basalt...");
            var target = Path.Combine(
                installRoot, EngineInstallCatalog.TargetFolderName(InstallableEngine.Basalt));
            ReplaceTargetWithPayload(payload, target, replaceExisting);
            progress?.Report("Basalt installed.");
            return target;
        }
        finally
        {
            if (staging is not null) TryDeleteDirectory(staging);
        }
    }

    private async Task<BasaltReleaseMetadata?> LoadBasaltMetadataAsync(
        GitHubRelease release,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var metadataAsset = release.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, "release.json", StringComparison.OrdinalIgnoreCase));
        if (metadataAsset is null) return null;

        try
        {
            return await GetJsonAsync<BasaltReleaseMetadata>(metadataAsset.BrowserDownloadUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            progress?.Report("Release metadata unavailable; using default Basalt requirements.");
            return null;
        }
    }

    private async Task EnsureBasaltCudaLibrariesAsync(
        string installTarget,
        string cudaVersion,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var dllNames = CudaCublasDllNames(cudaVersion);
        if (dllNames.Length == 0) return;

        var exe = Directory.EnumerateFiles(installTarget, "basalt.exe", SearchOption.AllDirectories).FirstOrDefault();
        var exeDir = exe is null ? installTarget : Path.GetDirectoryName(exe) ?? installTarget;

        // Already beside basalt.exe (from an earlier install) or available on PATH/CUDA install?
        if (dllNames.All(name => File.Exists(Path.Combine(exeDir, name)))) return;
        if (FindExistingCudaCublasDir(dllNames) is not null) return;

        var major = ParseCudaMajor(cudaVersion);
        progress?.Report($"Downloading CUDA {major} cuBLAS runtime for Basalt...");
        var redistJson = await GetTextAsync(
            $"https://developer.download.nvidia.com/compute/cuda/redist/redistrib_{cudaVersion}.json", ct)
            .ConfigureAwait(false);
        var relativePath = ParseCudaCublasZipPath(redistJson)
            ?? throw new InvalidOperationException(
                $"Could not find the CUDA {major} cuBLAS Windows package for Basalt.");
        var zipUrl = "https://developer.download.nvidia.com/compute/cuda/redist/" + relativePath.TrimStart('/');

        var temp = Path.Combine(Path.GetTempPath(), ".localaiserver-basalt-cuda-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var zip = Path.Combine(temp, "cublas.zip");
            await DownloadAsync(new Uri(zipUrl), zip, $"CUDA {major} cuBLAS", progress, ct).ConfigureAwait(false);
            progress?.Report("Extracting CUDA cuBLAS runtime...");
            var extracted = Path.Combine(temp, "extracted");
            Directory.CreateDirectory(extracted);
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, extracted), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            foreach (var dllName in dllNames)
            {
                var source = Directory.EnumerateFiles(extracted, dllName, SearchOption.AllDirectories)
                    .FirstOrDefault();
                if (source is null)
                {
                    throw new InvalidOperationException(
                        $"The CUDA cuBLAS package did not contain {dllName}.");
                }

                File.Copy(source, Path.Combine(exeDir, dllName), overwrite: true);
            }

            progress?.Report($"Installed CUDA {major} cuBLAS libraries next to basalt.exe.");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    private static string? FindExistingCudaCublasDir(string[] dllNames)
    {
        var candidates = new List<string>();

        void Add(string? dir)
        {
            if (!string.IsNullOrWhiteSpace(dir) && !candidates.Contains(dir, StringComparer.OrdinalIgnoreCase))
                candidates.Add(dir);
        }

        var cudaHome = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cudaHome))
        {
            Add(Path.Combine(cudaHome, "bin", "x64"));
            Add(Path.Combine(cudaHome, "bin"));
        }

        try
        {
            const string cudaRoot = @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA";
            if (Directory.Exists(cudaRoot))
            {
                foreach (var versionDir in Directory.EnumerateDirectories(cudaRoot).OrderByDescending(d => d))
                {
                    Add(Path.Combine(versionDir, "bin", "x64"));
                    Add(Path.Combine(versionDir, "bin"));
                }
            }
        }
        catch
        {
            // Best effort lookup.
        }

        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { Add(raw.Trim().Trim('"')); } catch { /* ignore malformed entry */ }
        }

        foreach (var dir in candidates)
        {
            try
            {
                if (dllNames.All(name => File.Exists(Path.Combine(dir, name)))) return dir;
            }
            catch
            {
                // Ignore inaccessible PATH entries.
            }
        }

        return null;
    }

    private async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"The download service returned {(int)response.StatusCode} for {url}.");
        }

        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> InstallLlamaCppAsync(
        string installRoot,
        IProgress<string>? progress,
        CancellationToken ct,
        bool replaceExisting)
    {
        progress?.Report("Finding the latest Llama.cpp release...");
        var releases = await GetJsonAsync<List<GitHubRelease>>(
            "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10", ct).ConfigureAwait(false);

        var match = SelectLlamaRelease(releases);
        if (match is null)
        {
            throw new InvalidOperationException("The latest Llama.cpp releases have no Windows x64 archive.");
        }

        var (release, asset) = match.Value;
        progress?.Report($"Installing Llama.cpp {release.TagName}...");
        string? staging = null;
        try
        {
            var (stagingDir, payload) = await DownloadAndExtractAsync(
                asset.BrowserDownloadUrl, installRoot, "Llama.cpp", progress, ct).ConfigureAwait(false);
            staging = stagingDir;

            var target = Path.Combine(
                installRoot, EngineInstallCatalog.TargetFolderName(InstallableEngine.LlamaCpp));
            ReplaceTargetWithPayload(payload, target, replaceExisting);
            progress?.Report("Llama.cpp installed.");
            return target;
        }
        finally
        {
            if (staging is not null) TryDeleteDirectory(staging);
        }
    }

    /// <summary>
    /// Picks the newest llama.cpp build that has a Windows x64 binary archive.
    /// Vulkan is preferred because it works on NVIDIA, AMD and Intel GPUs; the
    /// CPU build is the fallback.
    /// </summary>
    internal static (GitHubRelease Release, GitHubAsset Asset)? SelectLlamaRelease(IEnumerable<GitHubRelease> releases)
    {
        foreach (var release in releases)
        {
            if (!release.TagName.StartsWith('b') ||
                !release.TagName.Skip(1).All(char.IsDigit))
            {
                continue;
            }

            var assets = release.Assets
                .Where(a => a.Name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) &&
                            a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                            a.Name.Contains("-bin-win-", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var asset = assets.FirstOrDefault(a =>
                            a.Name.Contains("-vulkan-x64", StringComparison.OrdinalIgnoreCase))
                        ?? assets.FirstOrDefault(a =>
                            a.Name.Contains("-cpu-x64", StringComparison.OrdinalIgnoreCase));
            if (asset is not null) return (release, asset);
        }

        return null;
    }

    private async Task<(string Staging, string Payload)> DownloadAndExtractAsync(
        string url,
        string installRoot,
        string label,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var staging = Path.Combine(installRoot, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var archive = Path.Combine(staging, "engine.zip");
            await DownloadAsync(new Uri(url), archive, label, progress, ct).ConfigureAwait(false);

            progress?.Report($"Extracting {label}...");
            var extracted = Path.Combine(staging, "extracted");
            Directory.CreateDirectory(extracted);
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, extracted), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var payload = FindPayloadRoot(extracted);
            return (staging, payload);
        }
        catch
        {
            TryDeleteDirectory(staging);
            throw;
        }
    }

    /// <summary>
    /// Moves an extracted/staged payload into <paramref name="target"/>. With
    /// <paramref name="replaceExisting"/> the old target is renamed to a temporary backup
    /// first and restored if the move fails, so a failed update never destroys the
    /// working engine.
    /// </summary>
    internal static void ReplaceTargetWithPayload(string payload, string target, bool replaceExisting)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(target)) ?? "";
        Directory.CreateDirectory(parent);

        string? backup = null;
        if (Directory.Exists(target))
        {
            if (!replaceExisting)
            {
                if (HasAnyFile(target))
                {
                    throw new IOException($"\"{target}\" already exists and is not empty. Choose another Engines folder.");
                }

                DeleteDirectoryTree(target);
            }
            else
            {
                backup = Path.Combine(parent, ".install-backup-" + Guid.NewGuid().ToString("N"));
                Directory.Move(target, backup);
            }
        }
        else if (File.Exists(target))
        {
            if (!replaceExisting)
            {
                throw new IOException($"\"{target}\" already exists and is not empty. Choose another Engines folder.");
            }

            backup = Path.Combine(parent, ".install-backup-" + Guid.NewGuid().ToString("N"));
            File.Move(target, backup);
        }

        try
        {
            Directory.Move(payload, target);
        }
        catch
        {
            if (backup is not null)
            {
                try
                {
                    if (Directory.Exists(backup) && !Directory.Exists(target))
                        Directory.Move(backup, target);
                    else if (File.Exists(backup) && !File.Exists(target))
                        File.Move(backup, target);
                }
                catch
                {
                    // Best effort restore; the original move exception is reported.
                }
            }

            throw;
        }

        if (backup is not null)
        {
            try
            {
                if (Directory.Exists(backup)) DeleteDirectoryTree(backup);
                else if (File.Exists(backup)) File.Delete(backup);
            }
            catch
            {
                // A leftover backup is cleaned by the next install's staging cleanup.
            }
        }
    }

    private async Task<string> InstallStrataAsync(
        string installRoot,
        IProgress<string>? progress,
        CancellationToken ct,
        bool replaceExisting)
    {
        var target = Path.Combine(installRoot, EngineInstallCatalog.TargetFolderName(InstallableEngine.Strata));
        var staging = Path.Combine(installRoot, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        // The Strata installer writes absolute paths into its data directory (venv /
        // launcher), so it must run against the final target path. Move an existing
        // install aside first and put it back if the update fails.
        string? backup = null;
        try
        {
            if (replaceExisting && Directory.Exists(target))
            {
                backup = Path.Combine(installRoot, ".install-backup-" + Guid.NewGuid().ToString("N"));
                Directory.Move(target, backup);
            }

            var script = Path.Combine(staging, "install.ps1");
            progress?.Report("Downloading the Strata installer...");
            var bytes = await _http.GetByteArrayAsync(
                "https://github.com/Niko1221/Strata/releases/latest/download/install.ps1", ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(script, bytes, ct).ConfigureAwait(false);

            progress?.Report("Installing Strata...");
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(script);
            startInfo.Environment["STRATA_DATA_DIR"] = target;
            startInfo.Environment["STRATA_NO_PATH"] = "1";

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows could not start the Strata installer.");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(error) ? output : error;
                throw new InvalidOperationException(
                    "The Strata installer failed" +
                    (string.IsNullOrWhiteSpace(detail) ? "." : ": " + LastLines(detail, 4)));
            }

            if (backup is not null)
            {
                try { TryDeleteDirectory(backup); } catch { /* best effort */ }
            }

            progress?.Report("Strata installed.");
            return target;
        }
        catch
        {
            // Fresh target: remove everything a failed/cancelled install created.
            // Update: restore the previous install untouched.
            TryDeleteDirectory(target);
            if (backup is not null && Directory.Exists(backup))
            {
                try { Directory.Move(backup, target); } catch { /* best effort restore */ }
            }
            throw;
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    private async Task DownloadAsync(
        Uri uri,
        string destination,
        string label,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Engine downloads must use HTTPS.");
        }

        progress?.Report($"Downloading {label}...");
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(
            destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long received = 0;
        var lastPercent = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;

            if (total is > 0)
            {
                var percent = (int)(received * 100 / total.Value);
                if (percent != lastPercent && (percent == 100 || percent / 5 != lastPercent / 5))
                {
                    lastPercent = percent;
                    progress?.Report($"Downloading {label}... {percent}%");
                }
            }
        }
    }

    /// <summary>
    /// A release archive may wrap its payload in one top-level folder (Basalt
    /// does); flatten that wrapper so the engine sits directly in its target.
    /// </summary>
    internal static string FindPayloadRoot(string extractedRoot)
    {
        var current = extractedRoot;
        while (true)
        {
            var files = Directory.GetFiles(current);
            var directories = Directory.GetDirectories(current);
            if (files.Length == 0 && directories.Length == 1)
            {
                current = directories[0];
                continue;
            }

            return current;
        }
    }

    private static void EnsureTargetCanBeCreated(string target)
    {
        if (!Directory.Exists(target)) return;

        // A folder left over from a failed/partial uninstall may contain only
        // empty directories; clear that safely. Any actual file means it is an
        // existing engine/user folder and must not be overwritten.
        if (HasAnyFile(target))
        {
            throw new IOException($"\"{target}\" already exists and is not empty. Choose another Engines folder.");
        }

        DeleteDirectoryTree(target);
    }

    private static bool HasAnyFile(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo dir)
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return true;
                if (HasAnyFile(dir.FullName)) return true;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private static string LastLines(string text, int count)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .TakeLast(count);
        return string.Join(" ", lines);
    }

    /// <summary>
    /// Deletes a folder tree, clearing read-only/hidden/system attributes and
    /// removing junctions/symlinks without recursing into their targets.
    /// </summary>
    internal static void DeleteDirectoryTree(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path)) return;
        if (File.Exists(path))
        {
            ClearAttributes(path);
            File.Delete(path);
            return;
        }

        var info = new DirectoryInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path);
            return;
        }

        foreach (var entry in info.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo dir)
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(dir.FullName);
                    continue;
                }

                DeleteDirectoryTree(dir.FullName);
            }
            else
            {
                ClearAttributes(entry.FullName);
                File.Delete(entry.FullName);
            }
        }

        ClearAttributes(path);
        Directory.Delete(path);
    }

    private static void ClearAttributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            var cleared = attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System);
            if (cleared != attributes) File.SetAttributes(path, cleared);
        }
        catch
        {
            // Best effort; deletion below reports any real access problem.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) DeleteDirectoryTree(path);
        }
        catch
        {
            // Best effort cleanup; a stale temp folder must not hide the real result.
        }
    }

    private static void TryClearDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo dir)
                {
                    DeleteDirectoryTree(dir.FullName);
                }
                else
                {
                    ClearAttributes(entry.FullName);
                    File.Delete(entry.FullName);
                }
            }
        }
        catch
        {
            // Best effort cleanup of a failed install.
        }
    }

    private async Task<T> GetJsonAsync<T>(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"The release service returned {(int)response.StatusCode}. Check the internet connection and try again.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var value = await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: ct).ConfigureAwait(false);
        return value ?? throw new InvalidOperationException("The release service returned an empty response.");
    }

    internal sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = "";

        [JsonPropertyName("assets")]
        public List<GitHubAsset> Assets { get; set; } = [];
    }

    internal sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = "";
    }

    internal sealed class BasaltReleaseMetadata
    {
        [JsonPropertyName("min_driver")]
        public int MinDriver { get; set; }

        [JsonPropertyName("assets")]
        public List<BasaltAssetMetadata> Assets { get; set; } = [];
    }

    internal sealed class BasaltAssetMetadata
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("platform")]
        public string Platform { get; set; } = "";

        [JsonPropertyName("cuda_version")]
        public string? CudaVersion { get; set; }
    }
}
