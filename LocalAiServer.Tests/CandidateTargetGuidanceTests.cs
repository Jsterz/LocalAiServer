using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness;
using ToolResult = LocalAiServer.Services.ToolResult;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Covers candidate target URL extraction from labels and the explicit open_url
/// guidance emitted by set_candidates and candidate_result.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class CandidateTargetGuidanceTests : IDisposable
{
    public CandidateTargetGuidanceTests()
    {
        PcTools.ResetTaskCandidateLoop();
    }

    public void Dispose()
    {
        PcTools.ResetTaskCandidateLoop();
    }

    private static ChatController CreateController(EngineServerManager server) =>
        new(new SettingsService(), server, new ResourceStore(), () => "test-model", () => null, _ => { });

    private static Task<ToolResult> SetCandidatesAsync(ChatController controller, params string[] candidates) =>
        controller.ExecuteToolAsync(
            new ToolCall("set", "set_candidates", JsonSerializer.Serialize(new { candidates })),
            CancellationToken.None);

    private static Task<ToolResult> CandidateResultAsync(ChatController controller, string status, string note) =>
        controller.ExecuteToolAsync(
            new ToolCall("result", "candidate_result", JsonSerializer.Serialize(new { status, note })),
            CancellationToken.None);

    [Fact]
    public async Task SetCandidates_ParsesTargetUrlsFromLabels()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);

        var result = await SetCandidatesAsync(
            controller,
            "9anime - https://9anime.mov/",
            "Aniwave - https://aniwave.si/",
            "HiAnime (https://hianime.to/)",
            "KickAssAnime");

        var targets = PcTools.SnapshotTaskCandidates().Select(e => e.Target).ToArray();
        Assert.Equal(
            new string?[] { "https://9anime.mov/", "https://aniwave.si/", "https://hianime.to/", null },
            targets);
        Assert.Contains(
            "First action: call open_url with {\"url\":\"https://9anime.mov/\"}",
            result.Text);
    }

    [Fact]
    public async Task CandidateResult_Failed_PrintsNextOpenUrlAction()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);

        await SetCandidatesAsync(
            controller,
            "9anime - https://9anime.mov/",
            "Aniwave - https://aniwave.si/",
            "HiAnime (https://hianime.to/)",
            "KickAssAnime");

        var result = await CandidateResultAsync(controller, "failed", "0 results");

        Assert.Contains("Candidate #1/4 (9anime - https://9anime.mov/) marked failed", result.Text);
        Assert.Contains("Active candidate #2/4", result.Text);
        Assert.Contains(
            "Next required action: call open_url with {\"url\":\"https://aniwave.si/\"} now",
            result.Text);
    }

    [Fact]
    public async Task CandidateResult_NextWithoutUrl_OmitsNextActionLine()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);

        await SetCandidatesAsync(
            controller,
            "9anime - https://9anime.mov/",
            "Aniwave - https://aniwave.si/",
            "KickAssAnime");

        await CandidateResultAsync(controller, "failed", "first");
        var result = await CandidateResultAsync(controller, "failed", "second");

        Assert.Contains("Active candidate #3/3: KickAssAnime", result.Text);
        Assert.DoesNotContain("Next required action:", result.Text);
    }

    [Fact]
    public void ExtractCandidateTarget_TrimsPunctuation()
    {
        Assert.Equal(
            "https://x.test/path",
            ChatController.ExtractCandidateTarget("site - https://x.test/path, more"));
        Assert.Equal(
            "https://y.test/",
            ChatController.ExtractCandidateTarget("site - (https://y.test/)."));
        Assert.Equal("", ChatController.ExtractCandidateTarget("no url"));
    }
}
