using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness;
using LocalAiServer.Services.Harness.Tools;
using ToolResult = LocalAiServer.Services.Harness.ToolResult;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Covers the task candidate loop state (active/failed/blocked/skipped/success/exhausted,
/// reset/continuation, caps) and the task-provenance guards used by web_fetch.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class TaskCandidateLoopTests : IDisposable
{
    public TaskCandidateLoopTests()
    {
        ResetState();
    }

    public void Dispose()
    {
        ResetState();
    }

    private static void ResetState()
    {
        PcTools.ResetTaskCandidateLoop();
        PcTools.ForgetTaskTab();
        PcTools.ResetTaskObservedUrls();
    }

    [Fact]
    public void CandidateLoop_FailedBlockedSkipped_AdvanceAndExhaust()
    {
        PcTools.SetTaskCandidates(new[] { "siteA", "siteB", "siteC" });

        Assert.True(PcTools.HasTaskCandidates);
        Assert.Equal(0, PcTools.ActiveTaskCandidateIndex);
        Assert.Equal("siteA", PcTools.GetActiveTaskCandidate()!.Label);
        Assert.Equal((0, 3, 0), PcTools.GetTaskCandidateProgress());
        Assert.False(PcTools.IsTaskCandidateLoopExhausted);
        Assert.False(PcTools.IsTaskCandidateLoopComplete);
        var initialLedger = PcTools.DescribeTaskCandidateLedger();
        Assert.Contains("Candidate #1/3 (active): siteA", initialLedger);
        Assert.Contains("#2 siteB pending", initialLedger);
        Assert.Contains("#3 siteC pending", initialLedger);

        var next = PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Failed, "no result");
        Assert.Equal("siteB", next!.Label);
        Assert.Equal(1, PcTools.ActiveTaskCandidateIndex);
        var entries = PcTools.SnapshotTaskCandidates();
        Assert.Equal(PcTools.TaskCandidateStatus.Failed, entries[0].Status);
        Assert.Equal("no result", entries[0].Note);
        Assert.Equal(1, entries[0].Attempts);
        Assert.Equal(PcTools.TaskCandidateStatus.Active, entries[1].Status);
        Assert.Equal((1, 3, 1), PcTools.GetTaskCandidateProgress());
        Assert.Equal(1, PcTools.GetTaskCandidateTotalAttempts());

        next = PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Blocked, "login wall");
        Assert.Equal("siteC", next!.Label);
        Assert.Equal(2, PcTools.ActiveTaskCandidateIndex);
        var ledger = PcTools.DescribeTaskCandidateLedger();
        Assert.Contains("Candidate #3/3 (active): siteC", ledger);
        Assert.Contains("#1 siteA failed: no result", ledger);
        Assert.Contains("#2 siteB blocked: login wall", ledger);
        Assert.Equal((2, 3, 2), PcTools.GetTaskCandidateProgress());

        next = PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Skipped, "skip");
        Assert.Null(next);
        Assert.Equal(-1, PcTools.ActiveTaskCandidateIndex);
        Assert.Null(PcTools.GetActiveTaskCandidate());
        Assert.True(PcTools.IsTaskCandidateLoopExhausted);
        Assert.False(PcTools.IsTaskCandidateLoopComplete);
        Assert.Equal((3, 3, 3), PcTools.GetTaskCandidateProgress());
        Assert.Equal(3, PcTools.GetTaskCandidateTotalAttempts());
        Assert.Contains("Task candidates exhausted (3/3)", PcTools.DescribeTaskCandidateLedger());
        Assert.False(PcTools.MarkActiveTaskCandidateSucceeded("late"));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Active));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Pending));
    }

    [Fact]
    public void CandidateLoop_Success_CompletesWithoutActivatingNext()
    {
        PcTools.SetTaskCandidates(new[] { "siteA", "siteB" });

        var next = PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Succeeded, "played");
        Assert.Null(next);
        Assert.Equal(-1, PcTools.ActiveTaskCandidateIndex);
        Assert.Null(PcTools.GetActiveTaskCandidate());
        Assert.True(PcTools.IsTaskCandidateLoopComplete);
        Assert.False(PcTools.IsTaskCandidateLoopExhausted);
        var entries = PcTools.SnapshotTaskCandidates();
        Assert.Equal(PcTools.TaskCandidateStatus.Succeeded, entries[0].Status);
        Assert.Equal("played", entries[0].Note);
        Assert.Equal(1, entries[0].Attempts);
        Assert.Equal(PcTools.TaskCandidateStatus.Pending, entries[1].Status);
        var ledger = PcTools.DescribeTaskCandidateLedger();
        Assert.Contains("Task candidates complete (2/2)", ledger);
        Assert.Contains("#1 siteA succeeded: played", ledger);
        Assert.False(PcTools.MarkActiveTaskCandidateSucceeded("again"));

        PcTools.SetTaskCandidates(new[] { "x", "y" });
        Assert.True(PcTools.MarkActiveTaskCandidateSucceeded("ok"));
        Assert.True(PcTools.IsTaskCandidateLoopComplete);
        Assert.False(PcTools.IsTaskCandidateLoopExhausted);
        Assert.Equal("ok", PcTools.SnapshotTaskCandidates()[0].Note);
    }

    [Fact]
    public void CandidateLoop_ContinuationPreservesState_NewTaskAndResetClearIt()
    {
        PcTools.SetTaskCandidates(new[] { "a", "b" });
        PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Failed, "try b");

        PcTools.BeginAgentTask(continuing: true);
        Assert.True(PcTools.HasTaskCandidates);
        Assert.Equal(1, PcTools.ActiveTaskCandidateIndex);
        Assert.Equal("b", PcTools.GetActiveTaskCandidate()!.Label);

        PcTools.BeginAgentTask(continuing: false);
        Assert.False(PcTools.HasTaskCandidates);
        Assert.Equal(-1, PcTools.ActiveTaskCandidateIndex);
        Assert.Empty(PcTools.SnapshotTaskCandidates());
        Assert.Equal("", PcTools.DescribeTaskCandidateLedger());

        PcTools.SetTaskCandidates(new[] { "c" });
        PcTools.ResetTaskCandidateLoop();
        Assert.False(PcTools.HasTaskCandidates);
        Assert.Null(PcTools.GetActiveTaskCandidate());
    }

    [Fact]
    public void CandidateLoop_CapsSizeLabelHintTargetNoteAndLedger()
    {
        var labels = new List<string> { "  ", "Site A", "site a", new string('x', 100) };
        labels.AddRange(Enumerable.Range(1, 20).Select(i => $"site{i}"));

        PcTools.SetTaskCandidates(labels);
        var entries = PcTools.SnapshotTaskCandidates();
        Assert.Equal(12, entries.Length);
        Assert.Equal("Site A", entries[0].Label);
        Assert.Equal(60, entries[1].Label.Length);
        Assert.EndsWith("...", entries[1].Label);
        Assert.Single(entries, e => string.Equals(e.Label, "Site A", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(entries, e => string.IsNullOrWhiteSpace(e.Label));

        PcTools.SetTaskCandidates(new[]
        {
            new PcTools.TaskCandidateItem(
                "long text candidate",
                new string('h', 300),
                new string('t', 400))
        });
        var item = PcTools.GetActiveTaskCandidate()!;
        Assert.Equal(120, item.Hint!.Length);
        Assert.EndsWith("...", item.Hint);
        Assert.Equal(200, item.Target!.Length);
        Assert.EndsWith("...", item.Target);

        PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Failed, new string('n', 300));
        Assert.Equal(80, PcTools.SnapshotTaskCandidates()[0].Note.Length);
        Assert.EndsWith("...", PcTools.SnapshotTaskCandidates()[0].Note);

        // A full 12-candidate ledger with long labels/notes stays bounded.
        ResetState();
        PcTools.SetTaskCandidates(Enumerable.Range(1, 12).Select(i => $"candidate-{i}-" + new string('q', 80)));
        for (var i = 0; i < 11; i++)
        {
            PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Failed, new string('z', 100));
        }

        var ledger = PcTools.DescribeTaskCandidateLedger();
        Assert.True(ledger.Length <= 560, $"ledger length {ledger.Length} exceeds 560");
        Assert.Contains("Candidate #12/12 (active)", ledger);
    }

    [Fact]
    public async Task GuessedSearchAndFilterRoutes_AreRefusedByWebFetch()
    {
        VisitedHosts().Add("aniwave.si");

        Assert.True(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://aniwave.si/search?keyword=konosuba")));
        Assert.True(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://aniwave.si/filter?keyword=konosuba")));

        var searchConflict = PcTools.GuessedSearchUrlConflict("https://aniwave.si/search?keyword=konosuba");
        Assert.NotNull(searchConflict);
        Assert.Contains("Refused: do not open or invent a search/filter URL", searchConflict);
        Assert.Contains("visible search box", searchConflict);

        var filterConflict = PcTools.GuessedSearchUrlConflict("https://aniwave.si/filter?keyword=konosuba");
        Assert.NotNull(filterConflict);
        Assert.Contains("Refused: do not open or invent a search/filter URL", filterConflict);

        Assert.Null(PcTools.GuessedSearchUrlConflict("https://aniwave.si/watch/konosuba-episode-1"));

        var tool = WebFetchTool();
        var refused = await InvokeWebFetchAsync(tool, "https://aniwave.si/search?keyword=konosuba");
        Assert.False(refused.Ok);
        Assert.Contains("Refused: do not open or invent a search/filter URL", refused.Error ?? refused.Summary);
    }

    [Fact]
    public async Task ObservedUrlProvenance_RefusesInventedSlug_AndAllowsObservedUrlFetch()
    {
        var hwnd = CreateWindowEx(
            0, "STATIC", "LocalAiServer Task Tab Test", 0x10CF0000,
            0, 0, 320, 200, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, hwnd);

        try
        {
            const string host = "93.184.216.34";
            var observedUrl = $"https://{host}/watch/konosuba-episode-1";
            var inventedUrl = $"https://{host}/watch/invented-episode-9";

            SetStaticField("_taskTabOwned", true);
            SetStaticField("_taskBrowserHandle", hwnd);
            SetStaticField("_taskTabUri", new Uri($"https://{host}/"));
            VisitedHosts().Add(host);
            VisitedHosts().Add("127.0.0.1");
            PcTools.ResetTaskObservedUrls();

            var inventedConflict = PcTools.ObservedTaskUrlConflict(inventedUrl);
            Assert.NotNull(inventedConflict);
            Assert.Contains("Refused: do not guess or invent the page URL", inventedConflict);
            Assert.Contains("visible result link", inventedConflict);

            var tool = WebFetchTool();
            var refused = await InvokeWebFetchAsync(tool, inventedUrl);
            Assert.False(refused.Ok);
            Assert.Contains("Refused: do not guess or invent the page URL", refused.Error ?? refused.Summary);

            // Observing the URL (e.g. from web_search results or the user's message) allows it.
            var loopbackObservedUrl = "http://127.0.0.1/watch/observed-episode-1";
            PcTools.NoteTaskObservedText($"Result link: {observedUrl} - watch now. {loopbackObservedUrl}");
            Assert.Null(PcTools.ObservedTaskUrlConflict(observedUrl));
            Assert.Null(PcTools.GuessedSearchUrlConflict(observedUrl));
            Assert.Null(PcTools.ObservedTaskUrlConflict(loopbackObservedUrl));

            // The tool's provenance guard no longer refuses an observed URL; it fails later
            // on the private-address validation without touching the network.
            var allowedByGuard = await InvokeWebFetchAsync(tool, loopbackObservedUrl);
            var guardResult = string.Join("\n", allowedByGuard.Summary, allowedByGuard.Error);
            Assert.DoesNotContain("Refused: do not guess or invent", guardResult);
            Assert.NotEmpty(guardResult);

            using var fakeClient = new HttpClient(new StaticHtmlHandler("<html><body>Observed page body</body></html>"));
            var fetched = await WebTools.FetchAsync(
                observedUrl,
                fakeClient,
                (name, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse(name) }),
                CancellationToken.None);
            Assert.Contains("Observed page body", fetched);
        }
        finally
        {
            ResetState();
            DestroyWindow(hwnd);
        }
    }

    private static ITool WebFetchTool() => WebResourceTools.All().Single(t => t.Name == "web_fetch");

    private static async Task<ToolResult> InvokeWebFetchAsync(ITool tool, string url)
    {
        using var args = JsonDocument.Parse(JsonSerializer.Serialize(new { url }));
        var context = new ToolContext(
            (_, _, _, _) => Task.FromResult(true),
            _ => { },
            allowedFolders: null,
            networkReadOnly: false,
            artifacts: null!,
            settings: new AppSettings());
        return await tool.ExecuteAsync(args.RootElement.Clone(), context, CancellationToken.None);
    }

    private static void SetStaticField(string name, object? value)
    {
        var field = typeof(PcTools).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(null, value);
    }

    private static HashSet<string> VisitedHosts()
    {
        var field = typeof(PcTools).GetField("TaskVisitedHosts", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (HashSet<string>)field!.GetValue(null)!;
    }

    private sealed class StaticHtmlHandler : HttpMessageHandler
    {
        private readonly string _html;

        public StaticHtmlHandler(string html)
        {
            _html = html;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_html, Encoding.UTF8, "text/html")
            });
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
