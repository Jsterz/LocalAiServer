using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>Update status for one installed local engine.</summary>
public sealed record EngineUpdateStatus(
    EngineKind Engine,
    string DisplayName,
    string InstalledVersion,
    string LatestVersion,
    bool UpdateAvailable,
    string? Error = null);

/// <summary>Result of checking every installed local engine for newer releases.</summary>
public sealed record EngineUpdateReport(IReadOnlyList<EngineUpdateStatus> Engines)
{
    public bool AnyUpdateAvailable => Engines.Any(status => status.UpdateAvailable);
    public bool AnyError => Engines.Any(status => status.Error is not null);

    public string Summary
    {
        get
        {
            if (Engines.Count == 0) return "No local AI engines are installed to check.";

            var updates = Engines.Where(status => status.UpdateAvailable).ToList();
            var errors = Engines.Where(status => status.Error is not null).ToList();
            var current = Engines.Where(status => status.Error is null && !status.UpdateAvailable).ToList();

            var parts = new List<string>();
            if (updates.Count > 0)
            {
                parts.Add("Update available: " + string.Join("; ", updates.Select(status =>
                    $"{status.DisplayName} {status.InstalledVersion} -> {status.LatestVersion}")) + ".");
            }
            if (errors.Count > 0)
            {
                parts.Add("Could not check: " + string.Join("; ", errors.Select(status =>
                    $"{status.DisplayName} ({status.Error})")) + ".");
            }
            if (parts.Count == 0)
            {
                return "All installed engines are up to date: " +
                       string.Join(", ", current.Select(status => $"{status.DisplayName} {status.LatestVersion}")) + ".";
            }
            if (current.Count > 0)
            {
                parts.Add("Up to date: " +
                          string.Join(", ", current.Select(status => $"{status.DisplayName} {status.LatestVersion}")) + ".");
            }

            return string.Join(" ", parts);
        }
    }
}

/// <summary>
/// Checks the installed local AI engines against their latest published GitHub
/// releases: Basalt, llama.cpp and Strata. Pure version parsers are exposed for
/// tests; network failures are reported per engine rather than thrown.
/// </summary>
public sealed class EngineUpdateService
{
    private const string BasaltLatestUrl = "https://api.github.com/repos/jesdga95/basalt/releases/latest";
    private const string LlamaReleasesUrl = "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10";
    private const string StrataLatestUrl = "https://api.github.com/repos/Niko1221/Strata/releases/latest";

    private static readonly Regex VersionRegex = new(@"v?(\d+(?:\.\d+)+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BuildRegex = new(@"build\s+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly HttpClient _http;

    public EngineUpdateService() : this(SharedHttp) { }

    internal EngineUpdateService(HttpClient http)
    {
        _http = http;
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LocalAiServer");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<EngineUpdateReport> CheckInstalledAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report("Checking installed engines for updates…");
        var detected = EngineCatalog.Detect(settings);
        var choices = EngineCatalog.SelectableEngines(detected);
        var statuses = new List<EngineUpdateStatus>();

        foreach (var kind in choices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptor = EngineCatalog.Get(kind);
            progress?.Report($"Checking {descriptor.DisplayName} for updates…");

            string? exe;
            try { exe = descriptor.FindExecutable(settings); }
            catch { exe = null; }
            if (string.IsNullOrWhiteSpace(exe)) continue;

            try
            {
                var status = kind switch
                {
                    EngineKind.Basalt => await CheckBasaltAsync(exe, descriptor.DisplayName, cancellationToken).ConfigureAwait(false),
                    EngineKind.LlamaCpp => await CheckLlamaCppAsync(exe, descriptor.DisplayName, cancellationToken).ConfigureAwait(false),
                    EngineKind.Strata => await CheckStrataAsync(exe, descriptor.DisplayName, cancellationToken).ConfigureAwait(false),
                    _ => new EngineUpdateStatus(kind, descriptor.DisplayName, "", "", false, "updates not supported")
                };
                statuses.Add(status);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                statuses.Add(new EngineUpdateStatus(kind, descriptor.DisplayName, "", "", false, ex.Message));
            }
        }

        var report = new EngineUpdateReport(statuses);
        progress?.Report(report.Summary);
        return report;
    }

    private async Task<EngineUpdateStatus> CheckBasaltAsync(string exe, string displayName, CancellationToken ct)
    {
        var output = await ReadVersionAsync(exe, "--version", ct).ConfigureAwait(false);
        var installed = ParseSemanticVersion(output) ?? "unknown";
        var latestTag = await GetLatestTagAsync(BasaltLatestUrl, ct).ConfigureAwait(false);
        var latest = ParseSemanticVersion(latestTag) ?? latestTag.TrimStart('v', 'V');
        var newer = IsNewerVersion(latest, installed);
        return new EngineUpdateStatus(EngineKind.Basalt, displayName,
            installed == "unknown" ? "unknown" : "v" + installed,
            "v" + latest,
            newer);
    }

    private async Task<EngineUpdateStatus> CheckStrataAsync(string exe, string displayName, CancellationToken ct)
    {
        var output = await ReadVersionAsync(exe, "--version", ct).ConfigureAwait(false);
        var installed = ParseSemanticVersion(output) ?? "unknown";
        var latestTag = await GetLatestTagAsync(StrataLatestUrl, ct).ConfigureAwait(false);
        var latest = ParseSemanticVersion(latestTag) ?? latestTag.TrimStart('v', 'V');
        var newer = IsNewerVersion(latest, installed);
        return new EngineUpdateStatus(EngineKind.Strata, displayName,
            installed == "unknown" ? "unknown" : "v" + installed,
            "v" + latest,
            newer);
    }

    private async Task<EngineUpdateStatus> CheckLlamaCppAsync(string exe, string displayName, CancellationToken ct)
    {
        var output = await ReadVersionAsync(exe, "--version", ct).ConfigureAwait(false);
        var installedBuild = ParseLlamaBuild(output);
        var latestBuild = await GetLatestLlamaBuildAsync(ct).ConfigureAwait(false);
        if (latestBuild <= 0)
        {
            return new EngineUpdateStatus(EngineKind.LlamaCpp, displayName,
                installedBuild > 0 ? $"build {installedBuild}" : "unknown", "unknown", false,
                "no Windows x64 release asset found");
        }

        var newer = installedBuild > 0 && latestBuild > installedBuild;
        return new EngineUpdateStatus(EngineKind.LlamaCpp, displayName,
            installedBuild > 0 ? $"build {installedBuild}" : "unknown",
            $"build {latestBuild}",
            newer);
    }

    private async Task<string> GetLatestTagAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub returned HTTP {(int)response.StatusCode}.");
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return document.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
            ? tag.GetString() ?? ""
            : throw new InvalidOperationException("Release response had no tag_name.");
    }

    private async Task<int> GetLatestLlamaBuildAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync(LlamaReleasesUrl, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub returned HTTP {(int)response.StatusCode}.");
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return 0;

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (!release.TryGetProperty("tag_name", out var tagElement)) continue;
            var tag = tagElement.GetString() ?? "";
            if (!TryParseLlamaTag(tag, out var build)) continue;

            var hasWindowsAsset = false;
            if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? "" : "";
                    if (!name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                        !name.Contains("-bin-win-", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Contains("-vulkan-x64", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("-cpu-x64", StringComparison.OrdinalIgnoreCase))
                    {
                        hasWindowsAsset = true;
                        break;
                    }
                }
            }

            if (hasWindowsAsset) return build;
        }

        return 0;
    }

    private static async Task<string> ReadVersionAsync(string exe, string argument, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(exe);
            startInfo.ArgumentList.Add(argument);
        }
        else
        {
            startInfo.FileName = exe;
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the installed engine to read its version.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw new InvalidOperationException("Reading the engine version timed out.");
        }

        try
        {
            return ((await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false))).Trim();
        }
        catch
        {
            return "";
        }
    }

    internal static string? ParseSemanticVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = VersionRegex.Match(text);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static bool IsNewerVersion(string latest, string installed)
    {
        if (string.IsNullOrWhiteSpace(latest) || string.IsNullOrWhiteSpace(installed) ||
            string.Equals(installed, "unknown", StringComparison.OrdinalIgnoreCase)) return false;
        return Version.TryParse(NormalizeVersion(latest), out var latestVersion) &&
               Version.TryParse(NormalizeVersion(installed), out var installedVersion) &&
               latestVersion > installedVersion;
    }

    internal static int ParseLlamaBuild(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var match = BuildRegex.Match(text);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var build))
            return build;

        // Also accept "b13645" / "13645" forms if the binary prints just the build.
        var bMatch = Regex.Match(text, @"\bb(\d{3,})\b", RegexOptions.IgnoreCase);
        return bMatch.Success && int.TryParse(bMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out build)
            ? build
            : 0;
    }

    internal static bool TryParseLlamaTag(string? tag, out int build)
    {
        build = 0;
        if (string.IsNullOrWhiteSpace(tag)) return false;
        var trimmed = tag.Trim();
        if (trimmed.StartsWith('b')) trimmed = trimmed[1..];
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out build);
    }

    private static string NormalizeVersion(string version)
    {
        var value = version.Trim().TrimStart('v', 'V');
        var dash = value.IndexOfAny(['-', '+']);
        if (dash >= 0) value = value[..dash];
        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return parts[0] + ".0";
        return value;
    }
}
