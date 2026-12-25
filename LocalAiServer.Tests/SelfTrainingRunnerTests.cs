using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class SelfTrainingRunnerTests
{
    private static TrainingDrill Drill(string id) => TrainingCurriculum.DefaultDrills.Single(d => d.Id == id);

    [Fact]
    public async Task Run_SkipsMasteredAndChangeDrills_ExecutesOnlyEligible()
    {
        using var dir = new TestDirectory();
        var progress = new SelfTrainingProgressStore(dir.Path);
        var drills = new[] { Drill("web.search_info"), Drill("files.write_note"), Drill("web.weather") };
        var executed = new List<string>();
        var logs = new List<string>();
        var runner = new SelfTrainingRunner(
            null,
            progress,
            (drill, ct) => { executed.Add(drill.Id); return Task.FromResult(true); },
            log: logs.Add,
            isMastered: d => d.Id == "web.search_info");

        var summary = await runner.RunAsync(drills, skipMastered: true, allowChangeDrills: false);

        Assert.Equal(new[] { "web.weather" }, executed);
        Assert.Equal(3, summary.Total);
        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(2, summary.Skipped);
        Assert.False(summary.Cancelled);
        var entry = Assert.Single(progress.Load(), e => e.DrillId == "web.weather");
        Assert.Equal(1, entry.Attempts);
        Assert.Equal(1, entry.Successes);
        Assert.Contains(logs, l => l.Contains("skipped web.search_info (mastered)"));
        Assert.Contains(logs, l => l.Contains("skipped files.write_note (change-making drill not enabled)"));
    }

    [Fact]
    public async Task Run_AllowChangeDrills_ExecutesChangeDrill()
    {
        using var dir = new TestDirectory();
        var progress = new SelfTrainingProgressStore(dir.Path);
        var drills = new[] { Drill("web.search_info"), Drill("files.write_note"), Drill("web.weather") };
        var executed = new List<string>();
        var runner = new SelfTrainingRunner(
            null,
            progress,
            (drill, ct) => { executed.Add(drill.Id); return Task.FromResult(true); },
            isMastered: d => d.Id == "web.search_info");

        var summary = await runner.RunAsync(drills, skipMastered: false, allowChangeDrills: true);

        Assert.Contains("files.write_note", executed);
        Assert.Equal(3, summary.Succeeded);
        Assert.Equal(0, summary.Skipped);
        Assert.False(summary.Cancelled);
    }

    [Fact]
    public async Task Run_StopsAfterTwoConsecutiveFailures()
    {
        using var dir = new TestDirectory();
        var progress = new SelfTrainingProgressStore(dir.Path);
        var drills = new[] { Drill("web.search_info"), Drill("web.weather"), Drill("web.news_brief"), Drill("web.directions") };
        var executed = new List<string>();
        var logs = new List<string>();
        var runner = new SelfTrainingRunner(
            null,
            progress,
            (drill, ct) => { executed.Add(drill.Id); return Task.FromResult(false); },
            log: logs.Add);

        var summary = await runner.RunAsync(drills, skipMastered: false, allowChangeDrills: false);

        Assert.Equal(2, executed.Count);
        Assert.Equal(2, summary.Failed);
        Assert.True(summary.Cancelled);
        Assert.Contains(logs, l => l.Contains("stopping after 2 consecutive failures"));
        var entries = progress.Load();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal(1, e.Failures));
    }

    [Fact]
    public async Task Run_DrillException_CountsAsFailureAndContinues()
    {
        using var dir = new TestDirectory();
        var progress = new SelfTrainingProgressStore(dir.Path);
        var drills = new[] { Drill("web.search_info"), Drill("web.weather") };
        var logs = new List<string>();
        var runner = new SelfTrainingRunner(
            null,
            progress,
            (drill, ct) =>
            {
                if (drill.Id == "web.search_info") throw new InvalidOperationException("boom");
                return Task.FromResult(true);
            },
            log: logs.Add);

        var summary = await runner.RunAsync(drills, skipMastered: false, allowChangeDrills: false);

        Assert.Equal(1, summary.Failed);
        Assert.Equal(1, summary.Succeeded);
        Assert.False(summary.Cancelled);
        Assert.Contains(logs, l => l.Contains("drill web.search_info error:"));
    }

    [Fact]
    public async Task Run_PreCancelled_ExecutesNothing()
    {
        using var dir = new TestDirectory();
        var progress = new SelfTrainingProgressStore(dir.Path);
        var drills = new[] { Drill("web.search_info"), Drill("web.weather"), Drill("web.news_brief") };
        var executed = new List<string>();
        var runner = new SelfTrainingRunner(
            null,
            progress,
            (drill, ct) => { executed.Add(drill.Id); return Task.FromResult(true); });

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var summary = await runner.RunAsync(drills, skipMastered: false, allowChangeDrills: true, cts.Token);

        Assert.Empty(executed);
        Assert.True(summary.Cancelled);
        Assert.Equal(drills.Length, summary.Total);
    }

    [Fact]
    public async Task Run_SetsIsRunningDuringDrill_AndClearsAfter()
    {
        using var dir = new TestDirectory();
        var progress = new SelfTrainingProgressStore(dir.Path);
        var drills = new[] { Drill("web.search_info"), Drill("web.weather") };
        SelfTrainingRunner? runner = null;
        var sawRunning = false;
        var sawCurrentId = false;
        runner = new SelfTrainingRunner(
            null,
            progress,
            (drill, ct) =>
            {
                sawRunning = runner!.IsRunning;
                sawCurrentId = runner.CurrentDrillId == drill.Id;
                return Task.FromResult(true);
            });

        var summary = await runner.RunAsync(drills, skipMastered: false, allowChangeDrills: false);

        Assert.True(sawRunning);
        Assert.True(sawCurrentId);
        Assert.False(runner.IsRunning);
        Assert.Equal(summary.Describe(), runner.StatusText);
    }
}
