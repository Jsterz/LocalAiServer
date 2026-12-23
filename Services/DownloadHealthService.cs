using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>One static download link checked by the health check.</summary>
public sealed record DownloadLink(
    string Name,
    string Url,
    EngineKind Engine = EngineKind.Basalt,
    string ModelId = "",
    string FileName = "");

/// <summary>Outcome of checking one download link.</summary>
public sealed record HealthCheckItem(string Name, string Url, bool Ok, int StatusCode, string? Error);

/// <summary>Overall health check report for the current download links.</summary>
public sealed record HealthCheckReport(int Total, int Healthy, int Broken, IReadOnlyList<HealthCheckItem> Items)
{
    public string Summary => Broken == 0
        ? (Total == 0 ? "No download links to check." : $"All {Total} download links are available.")
        : $"{Healthy} of {Total} download links available; {Broken} unavailable.";

    public IReadOnlyList<HealthCheckItem> BrokenItems => Items.Where(item => !item.Ok).ToList();
}

/// <summary>What the health check did with one broken link: replaced it or removed the model entry.</summary>
public sealed record DownloadLinkRepair(DownloadLink Link, string? ReplacementUrl, bool Removed);

/// <summary>Result of a health check that also repairs or removes broken download links.</summary>
public sealed record HealthMaintenanceReport(HealthCheckReport Check, IReadOnlyList<DownloadLinkRepair> Repairs)
{
    public IReadOnlyList<DownloadLinkRepair> Repaired =>
        Repairs.Where(repair => !repair.Removed && repair.ReplacementUrl is not null).ToList();

    public IReadOnlyList<DownloadLinkRepair> Removed =>
        Repairs.Where(repair => repair.Removed).ToList();

    public bool Changed => Repairs.Count > 0;

    public string Summary
    {
        get
        {
            if (Repairs.Count == 0) return Check.Summary;

            var parts = new List<string>();
            if (Repaired.Count > 0)
                parts.Add($"repaired {Repaired.Count} broken download link{(Repaired.Count == 1 ? "" : "s")}");
            if (Removed.Count > 0)
                parts.Add($"removed {Removed.Count} broken download entr{(Removed.Count == 1 ? "y" : "ies")}");
            return $"Download links checked: {Check.Summary} Automatically {string.Join(" and ", parts)}.";
        }
    }
}

/// <summary>
/// Checks that the model download links in the catalog are still reachable. Engine
/// install links are fetched live from GitHub on every install (always current), so
/// only the static catalog file URLs are probed. HEAD is used first and a tiny ranged
/// GET as a fallback for servers that reject HEAD; redirects are followed by the
/// HTTP handler.
///
/// <para>When a link is broken, the maintenance check searches Hugging Face for a
/// replacement (same repository first, then a repository search by name), verifies it
/// and persists the repaired URL. When no working replacement exists the broken model
/// entry is removed from the catalog automatically.</para>
/// </summary>
public sealed class DownloadHealthService
{
    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly HttpClient _http;
    private readonly DownloadLinkOverrideStore _overrides;

    public DownloadHealthService() : this(SharedHttp, new DownloadLinkOverrideStore()) { }

    public DownloadHealthService(DownloadLinkOverrideStore overrides) : this(SharedHttp, overrides) { }

    internal DownloadHealthService(HttpClient http) : this(http, new DownloadLinkOverrideStore()) { }

    internal DownloadHealthService(HttpClient http, DownloadLinkOverrideStore? overrides)
    {
        _http = http;
        _overrides = overrides ?? new DownloadLinkOverrideStore();
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LocalAiServer");
        return client;
    }

    /// <summary>All static download links currently used by the app (unique by URL).</summary>
    public static IReadOnlyList<DownloadLink> GetCurrentLinks() =>
        BuildCurrentLinks(ModelCatalog.ActiveLinkOverrides);

    private IReadOnlyList<DownloadLink> CurrentLinks() => BuildCurrentLinks(_overrides);

    private static IReadOnlyList<DownloadLink> BuildCurrentLinks(DownloadLinkOverrideStore? overrides)
    {
        var links = new List<DownloadLink>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kind in new[] { EngineKind.Basalt, EngineKind.LlamaCpp, EngineKind.Strata })
        {
            var engineName = EngineCatalog.Get(kind).DisplayName;
            foreach (var model in ModelCatalog.GetModels(kind, overrides))
            {
                foreach (var file in model.Files)
                {
                    if (!seen.Add(file.Url)) continue;
                    links.Add(new DownloadLink(
                        $"{engineName}: {model.Name} ({file.FileName})",
                        file.Url,
                        kind,
                        model.Id,
                        file.FileName));
                }
            }
        }

        return links;
    }

    /// <summary>Checks every current link and returns a healthy/broken report.</summary>
    public async Task<HealthCheckReport> CheckAllAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var links = CurrentLinks();
        if (links.Count == 0)
        {
            progress?.Report("No download links to check.");
            return new HealthCheckReport(0, 0, 0, []);
        }

        progress?.Report($"Checking {links.Count} download links…");
        var items = new HealthCheckItem[links.Count];
        var gate = new SemaphoreSlim(4, 4);
        var done = 0;

        var tasks = links.Select(async (link, index) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var item = await CheckLinkAsync(link, ct).ConfigureAwait(false);
                items[index] = item;
                var finished = Interlocked.Increment(ref done);
                progress?.Report($"Checking download links… {finished}/{links.Count}");
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }

        var healthy = items.Count(item => item.Ok);
        var report = new HealthCheckReport(links.Count, healthy, links.Count - healthy, items);
        progress?.Report(report.Summary);
        return report;
    }

    /// <summary>
    /// Runs the health check and automatically repairs broken link(s): searches for a
    /// working replacement URL and stores it, or removes the broken model entry when no
    /// replacement can be found. Changes are written to the override store's JSON file.
    /// </summary>
    public async Task<HealthMaintenanceReport> CheckAndRepairAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var links = CurrentLinks();
        var report = await CheckAllAsync(progress, ct).ConfigureAwait(false);
        if (report.Broken == 0) return new HealthMaintenanceReport(report, []);

        var linksByUrl = new Dictionary<string, DownloadLink>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            linksByUrl.TryAdd(link.Url, link);
        }

        var repairs = new List<DownloadLinkRepair>();
        foreach (var broken in report.BrokenItems)
        {
            ct.ThrowIfCancellationRequested();
            if (!linksByUrl.TryGetValue(broken.Url, out var link)) continue;

            progress?.Report($"Searching for a replacement link for {link.Name}…");
            var replacement = await FindReplacementAsync(link, ct).ConfigureAwait(false);
            if (replacement is { } found &&
                await IsHealthyAsync(found.Url, ct).ConfigureAwait(false))
            {
                _overrides.SetReplacement(link.Engine, link.FileName, found.Url, found.SizeBytes);
                repairs.Add(new DownloadLinkRepair(link, found.Url, Removed: false));
                progress?.Report($"Updated broken download link: {link.Name} -> {found.Url}");
            }
            else
            {
                _overrides.Remove(link.Engine, link.FileName);
                repairs.Add(new DownloadLinkRepair(link, null, Removed: true));
                progress?.Report($"Removed broken download entry: {link.Name}");
            }
        }

        if (repairs.Count > 0) _overrides.Save();
        var maintenance = new HealthMaintenanceReport(report, repairs);
        progress?.Report(maintenance.Summary);
        return maintenance;
    }

    private async Task<HealthCheckItem> CheckLinkAsync(DownloadLink link, CancellationToken ct)
    {
        try
        {
            using (var head = new HttpRequestMessage(HttpMethod.Head, link.Url))
            using (var response = await _http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode)
                {
                    return new HealthCheckItem(link.Name, link.Url, true, (int)response.StatusCode, null);
                }

                // Some CDNs reject HEAD; fall back to a tiny ranged GET.
                if (response.StatusCode is not (System.Net.HttpStatusCode.MethodNotAllowed
                    or System.Net.HttpStatusCode.Forbidden
                    or System.Net.HttpStatusCode.NotImplemented
                    or System.Net.HttpStatusCode.BadRequest))
                {
                    return new HealthCheckItem(link.Name, link.Url, false, (int)response.StatusCode, null);
                }
            }

            using var get = new HttpRequestMessage(HttpMethod.Get, link.Url);
            get.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var getResponse = await _http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (getResponse.IsSuccessStatusCode ||
                getResponse.StatusCode == System.Net.HttpStatusCode.PartialContent)
            {
                return new HealthCheckItem(link.Name, link.Url, true, (int)getResponse.StatusCode, null);
            }

            return new HealthCheckItem(link.Name, link.Url, false, (int)getResponse.StatusCode, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new HealthCheckItem(link.Name, link.Url, false, 0, ex.Message);
        }
    }

    private async Task<bool> IsHealthyAsync(string url, CancellationToken ct)
    {
        var item = await CheckLinkAsync(new DownloadLink("replacement", url), ct).ConfigureAwait(false);
        return item.Ok;
    }

    private sealed record ReplacementCandidate(string Url, long SizeBytes);

    /// <summary>
    /// Finds a replacement URL for a broken Hugging Face catalog link. First looks in the
    /// same repository (file renamed/moved or revision changed), then searches Hugging Face
    /// models by the repository/file name and inspects each candidate repository tree.
    /// </summary>
    private async Task<(string Url, long SizeBytes)?> FindReplacementAsync(DownloadLink link, CancellationToken ct)
    {
        if (!TryParseHuggingFaceUrl(link.Url, out var repo, out var revision, out var filePath))
        {
            return null;
        }

        var targetFileName = Path.GetFileName(filePath);
        var searched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Same repository: the file may have been moved to another folder or the pinned
        //    revision may be gone, while the repository itself (and main branch) is alive.
        foreach (var candidateRevision in CandidateRevisions(revision))
        {
            ct.ThrowIfCancellationRequested();
            var tree = await GetTreeAsync(repo, candidateRevision, ct).ConfigureAwait(false);
            var match = MatchTreeEntry(tree, filePath, targetFileName);
            if (match is not null)
            {
                var url = BuildHuggingFaceFileUrl(repo, candidateRevision, match.Path);
                if (await IsHealthyAsync(url, ct).ConfigureAwait(false))
                {
                    return (url, match.SizeBytes);
                }
            }
        }

        // 2. Repository may have been renamed or moved. Search Hugging Face models by the
        //    repository name and by the model file name, then look for the same file in
        //    the candidate repository tree. Generic sidecar files (mmproj/dflash) are not
        //    searched globally because their names repeat across unrelated models.
        if (targetFileName.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase) ||
            targetFileName.StartsWith("dflash", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var queries = new List<string>();
        var repoName = repo.Contains('/') ? repo[(repo.IndexOf('/') + 1)..] : repo;
        if (!string.IsNullOrWhiteSpace(repoName)) queries.Add(repoName);
        var fileQuery = Path.GetFileNameWithoutExtension(targetFileName);
        if (!string.IsNullOrWhiteSpace(fileQuery) &&
            !queries.Contains(fileQuery, StringComparer.OrdinalIgnoreCase))
        {
            queries.Add(fileQuery);
        }

        foreach (var query in queries)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var candidateRepo in await SearchModelReposAsync(query, ct).ConfigureAwait(false))
            {
                if (!searched.Add(candidateRepo) ||
                    string.Equals(candidateRepo, repo, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var tree = await GetTreeAsync(candidateRepo, "main", ct).ConfigureAwait(false);
                var match = MatchTreeEntryByName(tree, targetFileName);
                if (match is null) continue;

                var url = BuildHuggingFaceFileUrl(candidateRepo, "main", match.Path);
                if (await IsHealthyAsync(url, ct).ConfigureAwait(false))
                {
                    return (url, match.SizeBytes);
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidateRevisions(string revision)
    {
        yield return "main";
        if (!string.Equals(revision, "main", StringComparison.OrdinalIgnoreCase))
        {
            yield return revision;
        }
    }

    internal static bool TryParseHuggingFaceUrl(string? url, out string repo, out string revision, out string filePath)
    {
        repo = "";
        revision = "";
        filePath = "";
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 5) return false;
        if (!string.Equals(segments[2], "resolve", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(segments[2], "blob", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        repo = Uri.UnescapeDataString(segments[0]) + "/" + Uri.UnescapeDataString(segments[1]);
        revision = Uri.UnescapeDataString(segments[3]);
        filePath = string.Join('/', segments.Skip(4).Select(Uri.UnescapeDataString));
        return true;
    }

    private sealed record TreeEntry(string Path, long SizeBytes);

    private async Task<IReadOnlyList<TreeEntry>> GetTreeAsync(string repo, string revision, CancellationToken ct)
    {
        var entries = new List<TreeEntry>();
        try
        {
            var url = $"https://huggingface.co/api/models/{repo}/tree/{Uri.EscapeDataString(revision)}?recursive=true";
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return entries;

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return entries;

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;
                if (element.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    !string.Equals(type.GetString(), "file", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!element.TryGetProperty("path", out var pathElement) ||
                    pathElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var path = pathElement.GetString();
                if (string.IsNullOrWhiteSpace(path)) continue;
                long size = 0;
                if (element.TryGetProperty("size", out var sizeElement) &&
                    sizeElement.ValueKind == JsonValueKind.Number &&
                    sizeElement.TryGetInt64(out var parsedSize))
                {
                    size = parsedSize;
                }
                else if (element.TryGetProperty("lfs", out var lfs) &&
                         lfs.ValueKind == JsonValueKind.Object &&
                         lfs.TryGetProperty("size", out var lfsSize) &&
                         lfsSize.ValueKind == JsonValueKind.Number &&
                         lfsSize.TryGetInt64(out var parsedLfsSize))
                {
                    size = parsedLfsSize;
                }

                entries.Add(new TreeEntry(path, Math.Max(0, size)));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A missing/denied repository tree just means this candidate has no match.
        }

        return entries;
    }

    private async Task<IReadOnlyList<string>> SearchModelReposAsync(string query, CancellationToken ct)
    {
        var repos = new List<string>();
        try
        {
            var url = $"https://huggingface.co/api/models?search={Uri.EscapeDataString(query)}&limit=8";
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return repos;

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return repos;

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;
                if (!element.TryGetProperty("id", out var idElement) ||
                    idElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var id = idElement.GetString();
                if (!string.IsNullOrWhiteSpace(id) &&
                    id.Contains('/') &&
                    !repos.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    repos.Add(id);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Search failure is treated as no replacement candidates.
        }

        return repos;
    }

    private static TreeEntry? MatchTreeEntry(IReadOnlyList<TreeEntry> tree, string originalPath, string fileName)
    {
        var exactPath = tree.FirstOrDefault(entry =>
            string.Equals(entry.Path, originalPath, StringComparison.OrdinalIgnoreCase));
        if (exactPath is not null) return exactPath;

        return MatchTreeEntryByName(tree, fileName);
    }

    private static TreeEntry? MatchTreeEntryByName(IReadOnlyList<TreeEntry> tree, string fileName)
    {
        return tree.FirstOrDefault(entry =>
            string.Equals(Path.GetFileName(entry.Path), fileName, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildHuggingFaceFileUrl(string repo, string revision, string path)
    {
        var encodedPath = string.Join('/',
            path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return $"https://huggingface.co/{repo}/resolve/{Uri.EscapeDataString(revision)}/{encodedPath}";
    }
}
