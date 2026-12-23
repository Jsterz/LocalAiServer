using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for the About-page Health check service: it probes every static model
/// download link (HEAD, with a ranged GET fallback), reports broken links, and
/// honours cancellation. No test touches the network: requests use a fake handler.
/// </summary>
public sealed class DownloadHealthServiceTests
{
    [Fact]
    public void GetCurrentLinks_ReturnsUniqueHttpsCatalogLinks()
    {
        var links = DownloadHealthService.GetCurrentLinks();

        Assert.NotEmpty(links);
        Assert.All(links, link =>
        {
            Assert.StartsWith("https://", link.Url, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(link.Name));
        });
        Assert.Equal(links.Select(l => l.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count(), links.Count);

        var expectedFiles = ModelCatalog.GetModels(Models.EngineKind.Basalt)
                                .SelectMany(m => m.Files).Select(f => f.Url)
                                .Concat(ModelCatalog.GetModels(Models.EngineKind.LlamaCpp)
                                    .SelectMany(m => m.Files).Select(f => f.Url))
                                .Concat(ModelCatalog.GetModels(Models.EngineKind.Strata)
                                    .SelectMany(m => m.Files).Select(f => f.Url))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .Count();
        Assert.Equal(expectedFiles, links.Count);
    }

    [Fact]
    public async Task CheckAllAsync_AllLinksHealthy_ReportsSummaryAndProgress()
    {
        var requests = 0;
        using var client = new HttpClient(new FakeHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var service = new DownloadHealthService(client);
        var messages = new List<string>();

        var report = await service.CheckAllAsync(new SyncProgress<string>(messages.Add));

        Assert.True(report.Total > 0);
        Assert.Equal(report.Total, report.Healthy);
        Assert.Equal(0, report.Broken);
        Assert.Empty(report.BrokenItems);
        Assert.Contains("available", report.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(report.Total, requests);
        Assert.Contains(messages, m => m.Contains("Checking download links", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckAllAsync_FallsBackToRangedGet_WhenHeadIsRejected()
    {
        var headRequests = 0;
        var rangeRequests = 0;
        using var client = new HttpClient(new FakeHandler(request =>
        {
            if (request.Method == HttpMethod.Head)
            {
                Interlocked.Increment(ref headRequests);
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            if (request.Method == HttpMethod.Get &&
                request.Headers.Range?.Ranges.Any(r => r.From == 0 && r.To == 0) == true)
            {
                Interlocked.Increment(ref rangeRequests);
                return new HttpResponseMessage(HttpStatusCode.PartialContent);
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }));
        var service = new DownloadHealthService(client);

        var report = await service.CheckAllAsync();

        Assert.Equal(report.Total, report.Healthy);
        Assert.Equal(0, report.Broken);
        Assert.Equal(report.Total, headRequests);
        Assert.Equal(report.Total, rangeRequests);
    }

    [Fact]
    public async Task CheckAllAsync_UnavailableLink_IsReportedAsBroken()
    {
        var badUrl = DownloadHealthService.GetCurrentLinks()[0].Url;
        using var client = new HttpClient(new FakeHandler(request =>
            request.RequestUri!.AbsoluteUri == badUrl
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)));
        var service = new DownloadHealthService(client);

        var report = await service.CheckAllAsync();

        Assert.Equal(report.Total - 1, report.Healthy);
        var broken = Assert.Single(report.BrokenItems);
        Assert.Equal(badUrl, broken.Url);
        Assert.Equal(404, broken.StatusCode);
        Assert.Contains("unavailable", report.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAllAsync_NetworkError_IsReportedAsBroken()
    {
        var links = DownloadHealthService.GetCurrentLinks();
        var badUrl = links[^1].Url;
        using var client = new HttpClient(new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == badUrl) throw new HttpRequestException("connection failed");
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var service = new DownloadHealthService(client);

        var report = await service.CheckAllAsync();

        var broken = Assert.Single(report.BrokenItems);
        Assert.Equal(badUrl, broken.Url);
        Assert.Equal(0, broken.StatusCode);
        Assert.Contains("connection failed", broken.Error ?? "");
    }

    [Fact]
    public async Task CheckAllAsync_CancelledToken_Throws()
    {
        using var client = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var service = new DownloadHealthService(client);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.CheckAllAsync(ct: cts.Token));
    }

    [Fact]
    public async Task CheckAndRepairAsync_BrokenLink_FindsReplacementInSameRepo_UpdatesCatalogAndPersists()
    {
        var model = ModelCatalog.GetModels(Models.EngineKind.Basalt)[0];
        var file = model.Files[0];
        var brokenUrl = file.Url;
        var originalPath = file.FileName;
        var movedPath = "moved/" + originalPath;
        var replacementUrl = $"https://huggingface.co/jesdga/Gemma-4-Basalt/resolve/main/{movedPath}";

        using var temp = new TestDirectory();
        var storePath = Path.Combine(temp.Path, "DownloadLinks.json");
        var store = new DownloadLinkOverrideStore(storePath);
        var treeRequests = 0;

        using var client = new HttpClient(new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == brokenUrl) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url == replacementUrl) return new HttpResponseMessage(HttpStatusCode.OK);
            if (url.StartsWith("https://huggingface.co/api/models/jesdga/Gemma-4-Basalt/tree/main", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref treeRequests);
                return Json(HttpStatusCode.OK,
                    $$"""[{"type":"file","path":"{{movedPath}}","size":{{file.SizeBytes}}}]""");
            }
            if (url.Contains("/api/models?search=", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, "[]");
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var service = new DownloadHealthService(client, store);

        var report = await service.CheckAndRepairAsync();

        Assert.Equal(1, treeRequests);
        var repair = Assert.Single(report.Repairs);
        Assert.False(repair.Removed);
        Assert.Equal(replacementUrl, repair.ReplacementUrl);
        Assert.Single(report.Repaired);
        Assert.Empty(report.Removed);
        Assert.Contains("repaired", report.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.True(store.TryGet(Models.EngineKind.Basalt, originalPath, out var saved));
        Assert.Equal(replacementUrl, saved.ReplacementUrl);
        Assert.False(saved.Removed);

        var reloaded = DownloadLinkOverrideStore.Load(storePath);
        Assert.True(reloaded.TryGet(Models.EngineKind.Basalt, originalPath, out var persisted));
        Assert.Equal(replacementUrl, persisted.ReplacementUrl);

        var updatedModel = ModelCatalog.GetModels(Models.EngineKind.Basalt, reloaded)
            .Single(m => m.Id == model.Id);
        Assert.Equal(replacementUrl, updatedModel.Files[0].Url);
    }

    [Fact]
    public async Task CheckAndRepairAsync_BrokenLinkWithoutReplacement_IsRemovedAutomatically()
    {
        var model = ModelCatalog.GetModels(Models.EngineKind.LlamaCpp)[0];
        var file = model.Files[0];
        var brokenUrl = file.Url;

        using var temp = new TestDirectory();
        var storePath = Path.Combine(temp.Path, "DownloadLinks.json");
        var store = new DownloadLinkOverrideStore(storePath);
        using var client = new HttpClient(new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == brokenUrl) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.Contains("huggingface.co/api/models", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var service = new DownloadHealthService(client, store);

        var report = await service.CheckAndRepairAsync();

        var repair = Assert.Single(report.Repairs);
        Assert.True(repair.Removed);
        Assert.Null(repair.ReplacementUrl);
        Assert.Empty(report.Repaired);
        Assert.Single(report.Removed);
        Assert.True(store.TryGet(Models.EngineKind.LlamaCpp, file.FileName, out var saved));
        Assert.True(saved.Removed);
        var reloaded = DownloadLinkOverrideStore.Load(storePath);
        Assert.DoesNotContain(ModelCatalog.GetModels(Models.EngineKind.LlamaCpp, reloaded), m => m.Id == model.Id);
    }

    [Fact]
    public async Task CheckAndRepairAsync_BrokenRepo_SearchesModelsForMovedRepository()
    {
        var model = ModelCatalog.GetModels(Models.EngineKind.Basalt)[0];
        var file = model.Files[0];
        var brokenUrl = file.Url;
        var replacementUrl =
            $"https://huggingface.co/other-owner/Gemma-4-Basalt/resolve/main/{file.FileName}";

        using var temp = new TestDirectory();
        var store = new DownloadLinkOverrideStore(Path.Combine(temp.Path, "DownloadLinks.json"));
        using var client = new HttpClient(new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == brokenUrl) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url == replacementUrl) return new HttpResponseMessage(HttpStatusCode.OK);
            if (url.Contains("huggingface.co/api/models/jesdga/Gemma-4-Basalt", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (url.Contains("huggingface.co/api/models?search=", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """[{"id":"other-owner/Gemma-4-Basalt"}]""");
            }
            if (url.StartsWith("https://huggingface.co/api/models/other-owner/Gemma-4-Basalt/tree/main", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK,
                    $$"""[{"type":"file","path":"{{file.FileName}}","size":{{file.SizeBytes}}}]""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var service = new DownloadHealthService(client, store);

        var report = await service.CheckAndRepairAsync();

        var repair = Assert.Single(report.Repairs);
        Assert.False(repair.Removed);
        Assert.Equal(replacementUrl, repair.ReplacementUrl);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _onReport;

        public SyncProgress(Action<T> onReport) => _onReport = onReport;

        public void Report(T value) => _onReport(value);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responder(request));
        }
    }
}
