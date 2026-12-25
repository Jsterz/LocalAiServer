using System;
using System.Collections.Generic;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Covers the generic candidate-backtracking training playbook: promotion only on a
/// verified success that followed a failed/blocked/skipped transition, retrieval only on
/// candidate-loop cues, and no promotion for failed runs or plain single-shot successes.
/// </summary>
public sealed class CandidatePlaybookTrainingTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private static TrainingTaskEvidence CandidateEvidence(params string[] traceStatuses)
    {
        var trace = new List<TrainingActionTraceStep>
        {
            new() { Tool = "set_candidates", Arguments = "candidates=[siteA,siteB]", ResultClass = "verified" }
        };
        trace.AddRange(traceStatuses.Select(status => new TrainingActionTraceStep
        {
            Tool = "candidate_result",
            Arguments = "status=" + status,
            ResultClass = "verified"
        }));

        return new TrainingTaskEvidence
        {
            UserText = "play my anime playlist from my bookmarks",
            Goal = "Play my anime playlist from my bookmarks",
            IntentKey = "play-my-anime-playlist-from-bookmarks",
            Site = "www.youtube.com",
            Host = "www.youtube.com",
            UsedTools = true,
            PlanSteps = new List<string> { "Try candidate sites", "Verify playback" },
            PlanStatuses = new Dictionary<int, string> { [1] = "done", [2] = "done" },
            PlanNotes = new Dictionary<int, string> { [1] = "tried candidates", [2] = "playback verified" },
            VerifiedActionCount = 3,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string>
            {
                "set_candidates: candidates recorded",
                "candidate_result: advanced",
                "screenshot: playback visible"
            },
            ActionTrace = trace
        };
    }

    [Fact]
    public void UsedCandidateBacktracking_RequiresSetCandidates_FailureTransition_ThenSuccess()
    {
        Assert.True(TrainingIntegration.UsedCandidateBacktracking(CandidateEvidence("failed", "success")));
        Assert.True(TrainingIntegration.UsedCandidateBacktracking(CandidateEvidence("blocked", "success")));
        Assert.True(TrainingIntegration.UsedCandidateBacktracking(CandidateEvidence("skipped", "success")));

        Assert.False(TrainingIntegration.UsedCandidateBacktracking(CandidateEvidence("success")));
        Assert.False(TrainingIntegration.UsedCandidateBacktracking(CandidateEvidence("failed")));
        Assert.False(TrainingIntegration.UsedCandidateBacktracking(CandidateEvidence("failed", "blocked")));

        var noSetCandidates = CandidateEvidence("failed", "success");
        noSetCandidates.ActionTrace.RemoveAt(0);
        Assert.False(TrainingIntegration.UsedCandidateBacktracking(noSetCandidates));

        var successFirst = CandidateEvidence("success", "failed");
        Assert.False(TrainingIntegration.UsedCandidateBacktracking(successFirst));
    }

    [Fact]
    public void VerifiedSuccessAfterBacktracking_PromotesPlaybook_AndRetrievesOnCandidateCues()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        var logs = new List<string>();

        var result = TrainingIntegration.RecordTaskOutcome(
            store, CandidateEvidence("failed", "success"), logs.Add);

        Assert.True(result.Recorded);
        var playbook = Assert.Single(store.ReadSkills(), TrainingStore.IsGenericCandidatePlaybook);
        Assert.Equal(TrainingStore.GenericCandidatePlaybookKey, playbook.TemplateKey);
        Assert.True(playbook.SuccessCount >= 1);
        Assert.Contains(logs, line => line.Contains("promoted generic playbook", StringComparison.OrdinalIgnoreCase));

        Assert.True(TrainingStore.HasCandidateLoopCues("play my anime playlist from my bookmarks"));
        Assert.True(TrainingStore.HasCandidateLoopCues("try these options one by one"));
        Assert.False(TrainingStore.HasCandidateLoopCues("what is the weather tomorrow"));

        var withCues = store.Retrieve("play my anime playlist from my bookmarks");
        Assert.True(withCues.HasInjection);
        Assert.NotNull(withCues.PlaybookSkill);
        Assert.Equal(TrainingStore.GenericCandidatePlaybookKey, withCues.PlaybookSkill!.TemplateKey);
        Assert.True(withCues.Text.Length > 0);

        var noCues = store.Retrieve("what is the weather tomorrow");
        Assert.Null(noCues.PlaybookSkill);
    }

    [Fact]
    public void HasCandidateLoopCues_MatchesBookmarkListAndOneAtATimePhrasing()
    {
        Assert.True(TrainingStore.HasCandidateLoopCues("from my bookmark list, search and play one piece episode 1"));
        Assert.True(TrainingStore.HasCandidateLoopCues("From  MY-BOOKMARK_LIST, search-and-play one piece episode 1"));
        Assert.True(TrainingStore.HasCandidateLoopCues("open saved_sites one  at   a time"));
        Assert.True(TrainingStore.HasCandidateLoopCues("try  next-site in the bookmarks list"));
        Assert.True(TrainingStore.HasCandidateLoopCues("from bookmarks each site next sites try next"));
        Assert.False(TrainingStore.HasCandidateLoopCues("what is the weather tomorrow"));
    }

    [Fact]
    public void BookmarkListPhrase_RetrievesGenericPlaybook_WithNestedSubListGuidance()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        TrainingIntegration.RecordTaskOutcome(store, CandidateEvidence("failed", "success"), _ => { });

        var phrase = "from my bookmark list, search and play one piece episode 1";
        var injection = store.Retrieve(phrase);
        Assert.True(injection.HasInjection);
        Assert.NotNull(injection.PlaybookSkill);
        Assert.Equal(TrainingStore.GenericCandidatePlaybookKey, injection.PlaybookSkill!.TemplateKey);
        Assert.Contains("scope", injection.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sub-list", injection.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("parent", injection.Text, StringComparison.OrdinalIgnoreCase);

        var outcome = TrainingIntegration.BuildCandidatePlaybookOutcome();
        var outcomeText = string.Join("\n",
            outcome.Preconditions.Concat(outcome.ActionSteps.Select(s => s.Tool + " " + s.ArgumentsTemplate + " " + s.Verify))
                .Concat(outcome.Gotchas));
        Assert.Contains("scope=replace|push", outcomeText);
        Assert.Contains("per-site", outcomeText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sub-list", outcomeText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("exhausted sub-list returns to the parent", outcomeText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never retry a failed, blocked, or skipped candidate", outcomeText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("siteA", outcomeText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bookmark", outcomeText.Replace("bookmarks,", ""), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VerifiedSuccessWithoutFailureTransition_DoesNotPromotePlaybook()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        var logs = new List<string>();

        var trace = new List<TrainingActionTraceStep>
        {
            new() { Tool = "set_candidates", Arguments = "candidates=[siteA]", ResultClass = "verified" },
            new() { Tool = "candidate_result", Arguments = "status=success", ResultClass = "verified" }
        };

        var result = TrainingIntegration.RecordTaskOutcome(
            store, CandidateEvidence("success"), logs.Add);

        Assert.True(result.Recorded);
        Assert.DoesNotContain(store.ReadSkills(), TrainingStore.IsGenericCandidatePlaybook);
        Assert.DoesNotContain(logs, line => line.Contains("generic playbook", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(trace);
    }

    [Fact]
    public void FailedRun_WithCandidateTransitions_DoesNotPromotePlaybook()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        var logs = new List<string>();

        var failed = CandidateEvidence("failed", "blocked");
        failed.FinalVerificationPassed = false;
        failed.VerifiedActionCount = 0;
        failed.HardFailed = true;
        failed.FailureReason = "all candidate sites blocked by login walls";
        failed.PlanStatuses = new Dictionary<int, string> { [1] = "done", [2] = "blocked" };

        var result = TrainingIntegration.RecordTaskOutcome(store, failed, logs.Add);

        Assert.False(result.Outcome?.Skill is { } skill && TrainingStore.IsGenericCandidatePlaybook(skill));
        Assert.DoesNotContain(store.ReadSkills(), TrainingStore.IsGenericCandidatePlaybook);
        Assert.DoesNotContain(logs, line => line.Contains("promoted generic playbook", StringComparison.OrdinalIgnoreCase));
        Assert.Null(store.Retrieve("play my anime playlist from my bookmarks").PlaybookSkill);
    }
}
