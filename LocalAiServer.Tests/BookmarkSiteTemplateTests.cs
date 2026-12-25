using System;
using System.Collections.Generic;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BookmarkSiteTemplateTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private static List<TrainingActionTraceStep> BookmarkTrace()
    {
        var trace = new List<TrainingActionTraceStep>();
        TrainingIntegration.RecordActionTrace(trace, "list_bookmarks", "{\"query\":\"\"}", new ToolResult("Bookmarks (5)"));
        TrainingIntegration.RecordActionTrace(trace, "set_candidates", "{\"candidates\":[\"9anime\",\"aniwave\"]}", new ToolResult("Candidates set"));
        TrainingIntegration.RecordActionTrace(trace, "open_url", "{\"url\":\"https://9anime.mov/\"}",
            new ToolResult("Opened", AddressClass: "Exact", AddressMatch: true));
        TrainingIntegration.RecordActionTrace(trace, "type_text",
            "{\"text\":\"mushoku tensei\",\"target\":\"page_field\",\"submit\":true}",
            new ToolResult("Typed", InputApplied: true, SubmitAttempted: true, SubmitBlocked: false));
        TrainingIntegration.RecordActionTrace(trace, "click_at", "{}",
            new ToolResult("Clicked", InputApplied: true, Dispatched: true, NavigationVerified: true));
        TrainingIntegration.RecordActionTrace(trace, "candidate_result",
            "{\"status\":\"success\",\"note\":\"playing\"}", new ToolResult("Candidate #1/2 (9anime) succeeded"));
        return trace;
    }

    private static TrainingTaskEvidence BookmarkEvidence(string goal, string userText)
    {
        return new TrainingTaskEvidence
        {
            Goal = goal,
            UserText = userText,
            Host = "9anime.mov",
            UsedTools = true,
            PlanSteps = new List<string> { "Find bookmark sites", "Search site", "Open episode", "Verify playback" },
            PlanStatuses = new Dictionary<int, string> { [1] = "done", [2] = "done", [3] = "done", [4] = "done" },
            VerifiedActionCount = 3,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string>
            {
                "open_url: address verified (Exact)",
                "candidate_result: success"
            },
            ActionTrace = BookmarkTrace()
        };
    }

    [Fact]
    public void HasBookmarkSiteCues_DetectsBookmarkSitePhrases()
    {
        Assert.True(TrainingStore.HasBookmarkSiteCues("from my list of bookmark sites, search and play mushoku tensei episode 1"));
        Assert.True(TrainingStore.HasBookmarkSiteCues("search my bookmark sites for one piece"));
        Assert.True(TrainingStore.HasBookmarkSiteCues("From my bookmark list, find naruto"));
        Assert.False(TrainingStore.HasBookmarkSiteCues("play my disney playlist"));
        Assert.False(TrainingStore.HasBookmarkSiteCues("search and play konosuba episode 1"));
        Assert.False(TrainingStore.HasBookmarkSiteCues("what is the weather tomorrow"));
    }

    [Fact]
    public void BookmarkSiteSuccess_PromotesGenericSkill_AndNextRequestRetrievesIt()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        var logs = new List<string>();

        var first = CourseEvidence(
            "Search bookmark sites and play Mushoku Tensei episode 1",
            "from my list of bookmark sites, search and play mushoku tensei episode 1");
        var firstResult = TrainingIntegration.RecordTaskOutcome(store, first, logs.Add);
        Assert.True(firstResult.Recorded);

        var skill = Assert.Single(store.ReadSkills());
        Assert.Equal("bookmark_sites.play_episode", skill.TemplateKey);
        Assert.Equal(1, skill.SuccessCount);
        var slot = Assert.Single(skill.Slots, s => s.Name == "episode_name");
        Assert.Equal("mushoku tensei", slot.Example);

        var inj = store.Retrieve("search and play konosuba episode 1");
        Assert.Equal("bookmark_sites.play_episode", inj.PrimarySkill?.TemplateKey);
        Assert.True(inj.HasInjection);
        Assert.Contains("episode_name=konosuba", inj.Text);
        Assert.Contains("set_candidates", inj.Text);
        Assert.Contains("candidate_result", inj.Text);

        var second = CourseEvidence(
            "Search bookmark sites and play KonoSuba episode 1",
            "from my list of bookmark sites, search and play konosuba episode 1");
        var secondResult = TrainingIntegration.RecordTaskOutcome(store, second, logs.Add);
        Assert.True(secondResult.Recorded);

        var updated = Assert.Single(store.ReadSkills());
        Assert.Equal("bookmark_sites.play_episode", updated.TemplateKey);
        Assert.Equal(2, updated.SuccessCount);
        var mergedSlot = Assert.Single(updated.Slots, s => s.Name == "episode_name");
        Assert.Contains("mushoku tensei", mergedSlot.Example);
        Assert.Contains("konosuba", mergedSlot.Example);
    }

    private static TrainingTaskEvidence CourseEvidence(string goal, string userText) =>
        BookmarkEvidence(goal, userText);

    [Fact]
    public void BookmarkSiteRequest_WithoutTitleToken_IsNotReusable()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0, logs => { });
        var logs = new List<string>();
        var trace = new List<TrainingActionTraceStep>();
        TrainingIntegration.RecordActionTrace(trace, "list_bookmarks", "{\"query\":\"\"}", new ToolResult("Bookmarks (5)"));

        var evidence = new TrainingTaskEvidence
        {
            Goal = "search my bookmark sites",
            UserText = "search my bookmark sites",
            Host = "9anime.mov",
            UsedTools = true,
            PlanSteps = new List<string> { "Find bookmark sites" },
            PlanStatuses = new Dictionary<int, string> { [1] = "done" },
            VerifiedActionCount = 1,
            FinalVerificationPassed = true,
            ActionTrace = trace
        };

        var result = TrainingIntegration.RecordTaskOutcome(store, evidence, logs.Add);
        Assert.Null(result.Outcome?.Skill);
        Assert.Empty(store.ReadSkills());
        Assert.Contains(logs, line => line.Contains("[app] training: skipped non-reusable", StringComparison.Ordinal));
    }
}
