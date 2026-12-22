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
        _ => "Blackwell GPU + CUDA 13"
    };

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

    public async Task<string> InstallAsync(
        InstallableEngine engine,
        string installRoot,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
        {
            throw new InvalidOperationException("The Engines folder is empty. Choose a folder in Settings -> General.");
        }

        var root = Path.GetFullPath(installRoot);
        Directory.CreateDirectory(root);

        return engine switch
        {
            InstallableEngine.Basalt => await InstallBasaltAsync(root, progress, ct).ConfigureAwait(false),
            InstallableEngine.LlamaCpp => await InstallLlamaCppAsync(root, progress, ct).ConfigureAwait(false),
            InstallableEngine.Strata => await InstallStrataAsync(root, progress, ct).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };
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

    private async Task<string> InstallBasaltAsync(
        string installRoot,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        progress?.Report("Finding the latest Basalt release...");
        var release = await GetJsonAsync<GitHubRelease>(
            "https://api.github.com/repos/jesdga95/basalt/releases/latest", ct).ConfigureAwait(false);

        var asset = release.Assets.FirstOrDefault(a =>
            a.Name.StartsWith("basalt-", StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith("-windows-x64.zip", StringComparison.OrdinalIgnoreCase));
        if (asset is null)
        {
            throw new InvalidOperationException("The latest Basalt release has no Windows x64 archive.");
        }

        return await DownloadZipAndInstallAsync(
            asset.BrowserDownloadUrl,
            installRoot,
            EngineInstallCatalog.TargetFolderName(InstallableEngine.Basalt),
            "Basalt",
            progress,
            ct).ConfigureAwait(false);
    }

    private async Task<string> InstallLlamaCppAsync(
        string installRoot,
        IProgress<string>? progress,
        CancellationToken ct)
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
        return await DownloadZipAndInstallAsync(
            asset.BrowserDownloadUrl,
            installRoot,
            EngineInstallCatalog.TargetFolderName(InstallableEngine.LlamaCpp),
            "Llama.cpp",
            progress,
            ct).ConfigureAwait(false);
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

    private async Task<string> DownloadZipAndInstallAsync(
        string url,
        string installRoot,
        string targetFolderName,
        string label,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var target = Path.Combine(installRoot, targetFolderName);
        EnsureTargetCanBeCreated(target);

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

            var payload = FindPayloadRoot(extracted);
            progress?.Report($"Installing {label}...");

            if (Directory.Exists(target))
            {
                if (Directory.EnumerateFileSystemEntries(target).Any())
                {
                    throw new IOException($"\"{target}\" already exists and is not empty. Choose another Engines folder.");
                }

                DeleteDirectoryTree(target);
            }

            Directory.Move(payload, target);
            progress?.Report($"{label} installed.");
            return target;
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    private async Task<string> InstallStrataAsync(
        string installRoot,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var target = Path.Combine(installRoot, EngineInstallCatalog.TargetFolderName(InstallableEngine.Strata));
        EnsureTargetCanBeCreated(target);
        var targetExisted = Directory.Exists(target);
        Directory.CreateDirectory(target);

        var staging = Path.Combine(installRoot, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        try
        {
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

            progress?.Report("Strata installed.");
            return target;
        }
        catch
        {
            if (targetExisted) TryClearDirectory(target);
            else TryDeleteDirectory(target);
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
}
