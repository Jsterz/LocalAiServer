using System;
using System.Collections.Generic;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class SkillImprovementTests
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
    public void ShorterVerifiedRun_ReplacesStoredRoutine_AndLongerRunNeverDegradesIt()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var logs = new List<string>();
        var store = new TrainingStore(dir.Path, () => now, logs.Add);

        TrainingIntegration.RecordTaskOutcome(store, Evidence(9, "open_url", "{\"url\":\"https://old.example/\"}"), logs.Add);
        var first = Assert.Single(store.ReadSkills());
        Assert.Equal("youtube.play_playlist", first.TemplateKey);
        Assert.Equal(10, first.BestExecutionSteps);
        Assert.Equal(0, first.ImprovementCount);
        Assert.Equal(10, first.ActionSteps.Count);
        Assert.Contains(first.ActionSteps, s => s.Tool == "open_url");

        now = T0.AddHours(1);
        TrainingIntegration.RecordTaskOutcome(store, Evidence(9), logs.Add);
        var second = Assert.Single(store.ReadSkills());
        Assert.Equal(9, second.BestExecutionSteps);
        Assert.Equal(1, second.ImprovementCount);
        Assert.Equal(T0.AddHours(1), second.LastImprovedUtc);
        Assert.Equal(9, second.ActionSteps.Count);
        Assert.DoesNotContain(second.ActionSteps, s => s.Tool == "open_url");
        Assert.Equal(2, second.SuccessCount);
        Assert.Contains(logs, l => l.Contains("[app] training: improved skill youtube.play_playlist (steps 10 -> 9)"));

        now = T0.AddHours(2);
        TrainingIntegration.RecordTaskOutcome(
            store,
            Evidence(11, "type_text", "{\"text\":\"hidden\",\"target\":\"page_field\"}"),
            logs.Add);
        var third = Assert.Single(store.ReadSkills());
        Assert.Equal(9, third.BestExecutionSteps);
        Assert.Equal(1, third.ImprovementCount);
        Assert.Equal(9, third.ActionSteps.Count);
        Assert.DoesNotContain(third.ActionSteps, s => s.Tool == "type_text");
        Assert.Equal(3, third.SuccessCount);
        Assert.Equal(1, logs.Count(l => l.Contains("[app] training: improved skill youtube.play_playlist (steps 10 -> 9)")));
    }
}
