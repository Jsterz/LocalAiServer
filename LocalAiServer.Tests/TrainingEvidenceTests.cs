using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

[Collection("TaskCandidateState")]
public sealed class TrainingEvidenceTests
{
    private static ChatController CreateController() =>
        new(new SettingsService(), new EngineServerManager(), new ResourceStore(),
            () => "test-model", () => null, _ => { }, trainingStore: null);

    [Fact]
    public void PassiveObservation_DoesNotDemoteFinalVerification_ButUnverifiedActionDoes()
    {
        var controller = CreateController();

        controller.RecordTrainingActionEvidence("open_url",
            new ToolResult("Opened", AddressClass: "Exact", AddressMatch: true));
        Assert.True(controller.TaskFinalVerificationPassedForTest);

        controller.RecordTrainingActionEvidence("wait",
            new ToolResult("Waited 1 seconds.", ScreenChanged: true, Settled: false));
        Assert.True(controller.TaskFinalVerificationPassedForTest);
        Assert.Equal(2, controller.TaskVerifiedActionCountForTest);

        controller.RecordTrainingActionEvidence("click_at",
            new ToolResult("clicked", InputApplied: true, Dispatched: true, ScreenChanged: true, Settled: false));
        Assert.False(controller.TaskFinalVerificationPassedForTest);
    }

    [Fact]
    public async Task CandidateResultSuccess_CountsAsVerifiedFinalEvidence()
    {
        var controller = CreateController();
        try
        {
            PcTools.SetTaskCandidates(new[] { "9anime" });
            var result = await controller.ExecuteToolAsync(
                new ToolCall("1", "candidate_result", "{\"status\":\"success\",\"note\":\"playing\"}"),
                CancellationToken.None);
            Assert.Contains("succeeded", result.Text, StringComparison.Ordinal);
            Assert.True(controller.TaskFinalVerificationPassedForTest);
            Assert.True(controller.TaskVerifiedActionCountForTest >= 1);
        }
        finally
        {
            PcTools.ResetTaskCandidateLoop();
        }
    }

    [Fact]
    public void NoiseDropReasonAndLog_ReportWhyOutcomeWasDropped()
    {
        Assert.Equal("stopped", TrainingIntegration.NoiseDropReason(
            new TrainingTaskEvidence { UsedTools = true, WasStopped = true }));
        Assert.Equal("timeout", TrainingIntegration.NoiseDropReason(
            new TrainingTaskEvidence { UsedTools = true, DeadlinePassed = true }));
        Assert.Equal("engine-error", TrainingIntegration.NoiseDropReason(
            new TrainingTaskEvidence { UsedTools = true, EngineError = true }));
        Assert.Equal("failed-step", TrainingIntegration.NoiseDropReason(new TrainingTaskEvidence
        {
            UsedTools = true,
            PlanSteps = new List<string> { "Play episode" },
            PlanStatuses = new Dictionary<int, string> { [1] = "failed" }
        }));
        var paused = new TrainingTaskEvidence { UsedTools = true, IncompleteTask = true };
        Assert.Equal("paused", TrainingIntegration.NoiseDropReason(paused));
        Assert.Equal("hard-failed", TrainingIntegration.NoiseDropReason(
            new TrainingTaskEvidence { UsedTools = true, HardFailed = true }));
        Assert.Equal("unverified", TrainingIntegration.NoiseDropReason(
            new TrainingTaskEvidence { UsedTools = true }));

        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc));
        var logs = new List<string>();
        TrainingIntegration.RecordTaskOutcome(store, paused, logs.Add);
        Assert.Contains(logs, line => line.Contains("[app] training: dropped noisy failure (paused)", StringComparison.Ordinal));
    }
}
