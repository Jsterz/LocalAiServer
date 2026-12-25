using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class SelfTrainingExecutorTests
{
    private static TrainingDrill Drill(string id) => TrainingCurriculum.DefaultDrills.Single(d => d.Id == id);

    [Fact]
    public async Task RunDrill_WithEngineStopped_ReturnsFalse_AndConfiguresTrainingController()
    {
        using var server = new EngineServerManager();
        var settings = new SettingsService();
        var logs = new List<string>();
        var drill = Drill("web.search_info");
        var exec = new SelfTrainingExecutor(settings, server, store: null, modelNameForChat: () => "test-model", log: logs.Add);

        var ok = await exec.RunDrillAsync(drill, CancellationToken.None);

        Assert.False(ok);
        Assert.NotNull(exec.Controller);
        Assert.True(exec.Controller!.SelfTrainingAutoApprove);
        Assert.Null(exec.Controller.LastTaskSucceeded);
        Assert.Contains(logs, l => l.Contains("drill web.search_info") && l.Contains("outcome none"));
    }

    [Fact]
    public async Task RunDrill_PreCancelledToken_Throws()
    {
        using var server = new EngineServerManager();
        var settings = new SettingsService();
        var logs = new List<string>();
        var drill = Drill("web.search_info");
        var exec = new SelfTrainingExecutor(settings, server, store: null, modelNameForChat: () => "test-model", log: logs.Add);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exec.RunDrillAsync(drill, cts.Token));
    }

    [Fact]
    public void Stop_WithoutController_DoesNotThrow()
    {
        using var server = new EngineServerManager();
        var settings = new SettingsService();
        var exec = new SelfTrainingExecutor(settings, server, store: null);

        exec.Stop();

        Assert.Null(exec.Controller);
    }
}
