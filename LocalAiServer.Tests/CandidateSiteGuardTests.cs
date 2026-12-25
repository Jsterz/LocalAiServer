using System;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Covers the active-candidate site guard: page actions aimed at the previous
/// candidate's site are refused until the active candidate's target is opened.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class CandidateSiteGuardTests : IDisposable
{
    public CandidateSiteGuardTests()
    {
        PcTools.ResetTaskCandidateLoop();
        PcTools.SetTaskCandidates(new[]
        {
            new PcTools.TaskCandidateItem("9anime - https://9anime.mov/", null, "https://9anime.mov/"),
            new PcTools.TaskCandidateItem("Aniwave - https://aniwave.si/", null, "https://aniwave.si/")
        });
        PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Failed, "0 results");
    }

    public void Dispose()
    {
        PcTools.ResetTaskCandidateLoop();
    }

    [Fact]
    public void TypeText_OnPreviousCandidateSite_IsRefused()
    {
        var conflict = ChatClient.CandidateSiteConflict(
            "type_text", "{\"text\":\"konosuba\",\"target\":\"page_field\"}", "9anime.mov", 1, 2);

        Assert.NotNull(conflict);
        Assert.Contains("active candidate #2/2 (Aniwave - https://aniwave.si/)", conflict);
        Assert.Contains("Call open_url with {\"url\":\"https://aniwave.si/\"}", conflict);
    }

    [Fact]
    public void TypeText_OnActiveCandidateSiteOrWithoutOpenedHost_IsAllowed()
    {
        var args = "{\"text\":\"konosuba\",\"target\":\"page_field\"}";

        Assert.Null(ChatClient.CandidateSiteConflict("type_text", args, "aniwave.si", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("type_text", args, "", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("type_text", args, null, 1, 2));
    }

    [Fact]
    public void ConflictingPageActions_AreRefused()
    {
        Assert.NotNull(ChatClient.CandidateSiteConflict("click_at", "{\"x\":10,\"y\":20}", "9anime.mov", 1, 2));
        Assert.NotNull(ChatClient.CandidateSiteConflict("scroll_at", "{\"x\":10,\"y\":20}", "9anime.mov", 1, 2));
        Assert.NotNull(ChatClient.CandidateSiteConflict("browser_back", "{}", "9anime.mov", 1, 2));
        Assert.NotNull(ChatClient.CandidateSiteConflict("browser_forward", "{}", "9anime.mov", 1, 2));
        Assert.NotNull(ChatClient.CandidateSiteConflict("key_press", "{\"keys\":\"enter\"}", "9anime.mov", 1, 2));
    }

    [Fact]
    public void NonConflictingToolsAndTabKeys_AreAllowed()
    {
        Assert.Null(ChatClient.CandidateSiteConflict("key_press", "{\"keys\":\"ctrl+w\"}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("key_press", "{\"keys\":\"ctrl+t\"}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("open_url", "{\"url\":\"https://9anime.mov/\"}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("screenshot", "{}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("wait", "{\"seconds\":2}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("candidate_result", "{\"status\":\"failed\"}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("set_candidates", "{}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("update_plan", "{}", "9anime.mov", 1, 2));
        Assert.Null(ChatClient.CandidateSiteConflict("web_fetch", "{\"url\":\"https://9anime.mov/\"}", "9anime.mov", 1, 2));
    }

    [Fact]
    public void ActiveCandidateWithoutTarget_IsAllowed()
    {
        PcTools.SetTaskCandidates(new[]
        {
            new PcTools.TaskCandidateItem("Aniwave", null, null)
        });

        Assert.Null(ChatClient.CandidateSiteConflict("type_text", "{\"text\":\"konosuba\"}", "9anime.mov", 0, 1));
    }

    [Fact]
    public void ExhaustedCandidateLoop_IsAllowed()
    {
        PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Failed, "no luck");

        Assert.Null(ChatClient.CandidateSiteConflict("type_text", "{\"text\":\"konosuba\"}", "9anime.mov", 2, 2));
    }
}
