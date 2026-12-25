using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

[Collection("TaskCandidateState")]
public sealed class OneShotSkillTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private static TrainingTaskEvidence Evidence(int clicks, string? extraTool = null, string? extraArgs = null)
    {
        var trace = new List<TrainingActionTraceStep>();
        if (!string.IsNullOrWhiteSpace(extraTool))
        {
            trace.Add(new TrainingActionTraceStep
            {
                Tool = extraTool,
                Arguments = extraArgs ?? "{}",
                ResultClass = "verified"
            });
        }

        for (var i = 0; i < clicks; i++)
        {
            trace.Add(new TrainingActionTraceStep
            {
                Tool = "click_at",
                Arguments = $"x={i}; y=100",
                ResultClass = "verified"
            });
        }

        return new TrainingTaskEvidence
        {
            UserText = "play my disney playlist",
            Goal = "play my disney playlist",
            Host = "www.youtube.com",
            UsedTools = true,
            PlanSteps = new List<string> { "Play playlist" },
            PlanStatuses = new Dictionary<int, string> { [1] = "done" },
            PlanNotes = new Dictionary<int, string> { [1] = "playing" },
            VerifiedActionCount = 1,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string> { "open_url: address verified (Exact)" },
            ActionTrace = trace
        };
    }

    [Fact]
    public void RepeatedBestRuns_MarkOneShot_AndFailureResetsStreakWithoutLosingBestRoutine()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var logs = new List<string>();
        var store = new TrainingStore(dir.Path, () => now, logs.Add);

        TrainingIntegration.RecordTaskOutcome(store, Evidence(9), logs.Add);
        TrainingIntegration.RecordTaskOutcome(store, Evidence(9), logs.Add);

        var skill = Assert.Single(store.ReadSkills());
        Assert.Equal(9, skill.BestExecutionSteps);
        Assert.Equal(2, skill.BestStreak);
        Assert.True(skill.OneShotReady);
        Assert.Equal(2, skill.SuccessCount);
        Assert.Contains(logs, l => l == "[app] training: one-shot ready youtube.play_playlist (best 9 step(s), streak 2)");

        var oneShotText = store.Retrieve("play my disney playlist").Text;
        Assert.Contains("One-shot routine", oneShotText);
        Assert.Contains("without re-planning", oneShotText);

        var failure = new TrainingTaskEvidence
        {
            UserText = "play my disney playlist",
            Goal = "play my disney playlist",
            Host = "www.youtube.com",
            UsedTools = true,
            PlanSteps = new List<string> { "Play playlist" },
            PlanStatuses = new Dictionary<int, string> { [1] = "failed" },
            PlanNotes = new Dictionary<int, string> { [1] = "player did not start" },
            VerifiedActionCount = 0,
            FinalVerificationPassed = false,
            ActionTrace = new List<TrainingActionTraceStep>
            {
                new() { Tool = "click_at", Arguments = "x=1; y=1", ResultClass = "verified" }
            }
        };
        TrainingIntegration.RecordTaskOutcome(store, failure, logs.Add);

        var afterFailure = Assert.Single(store.ReadSkills());
        Assert.Equal(1, afterFailure.FailureCount);
        Assert.Equal(0, afterFailure.BestStreak);
        Assert.False(afterFailure.OneShotReady);
        Assert.Equal(9, afterFailure.BestExecutionSteps);
        Assert.Equal(9, afterFailure.ActionSteps.Count);

        var failureText = store.Retrieve("play my disney playlist").Text;
        Assert.DoesNotContain("One-shot routine", failureText);
        Assert.Contains("Best verified routine", failureText);
    }

    [Fact]
    public async Task RunMacroSuccess_CountsAsVerifiedFinalEvidence_AndErrorDoesNot()
    {
        using var server = new EngineServerManager();
        var controller = new ChatController(
            new SettingsService(), server, new ResourceStore(), () => "test-model", () => null, _ => { }, trainingStore: null);

        var ok = await controller.ExecuteToolAsync(
            new ToolCall("1", "run_macro", "{\"name\":\"reminder_list\",\"arguments\":\"{}\"}"),
            CancellationToken.None);
        Assert.True(controller.TaskFinalVerificationPassedForTest);
        Assert.Equal(1, controller.TaskVerifiedActionCountForTest);

        var bad = await controller.ExecuteToolAsync(
            new ToolCall("2", "run_macro", "{\"name\":\"no_such_macro\",\"arguments\":\"{}\"}"),
            CancellationToken.None);
        Assert.Equal(1, controller.TaskVerifiedActionCountForTest);
        Assert.StartsWith("Error", bad.Text);
        Assert.True(ok.Text.Length > 0);
    }
}
