using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>One static download link checked by the health check.</summary>
public sealed record DownloadLink(string Name, string Url);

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

/// <summary>
/// Checks that the model download links in the catalog are still reachable. Engine
/// install links are fetched live from GitHub on every install (always current), so
/// only the static catalog file URLs are probed. HEAD is used first and a tiny ranged
/// GET as a fallback for servers that reject HEAD; redirects are followed by the
/// HTTP handler.
/// </summary>
public sealed class DownloadHealthService
{
    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly HttpClient _http;

    public DownloadHealthService() : this(SharedHttp) { }

    internal DownloadHealthService(HttpClient http)
    {
        _http = http;
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LocalAiServer");
        return client;
    }

    /// <summary>All static download links currently used by the app (unique by URL).</summary>
    public static IReadOnlyList<DownloadLink> GetCurrentLinks()
    {
        var links = new List<DownloadLink>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kind in new[] { EngineKind.Basalt, EngineKind.LlamaCpp })
        {
            var engineName = EngineCatalog.Get(kind).DisplayName;
            foreach (var model in ModelCatalog.GetModels(kind))
            {
                foreach (var file in model.Files)
                {
                    if (!seen.Add(file.Url)) continue;
                    links.Add(new DownloadLink(
                        $"{engineName}: {model.Name} ({file.FileName})",
                        file.Url));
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
        var links = GetCurrentLinks();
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
}
