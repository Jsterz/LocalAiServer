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
