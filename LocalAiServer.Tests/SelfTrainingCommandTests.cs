using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class SelfTrainingCommandTests
{
    private static ChatController CreateController(SettingsService settings, EngineServerManager server, List<string> logs) =>
        new(
            settings,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            logs.Add);

    private static SettingsService CreateSettingsWithTempLog() =>
        new() { Settings = { LogFolder = Path.Combine(Path.GetTempPath(), "las-train-" + Guid.NewGuid().ToString("N")) } };

    [Fact]
    public void TrainCommand_IsDesktopOnly()
    {
        Assert.Equal("train", ChatCommands.Resolve("train"));
        Assert.Contains("/train [status|start|stop]", ChatCommands.HelpText(false));
        Assert.DoesNotContain("/train", ChatCommands.HelpText(true));
        Assert.False(ChatCommands.All.Single(c => c.Name == "train").NetworkChat);
    }

    [Fact]
    public async Task SlashTrain_RaisesEventWithNormalizedArgument()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var controller = CreateController(CreateSettingsWithTempLog(), server, logs);
        var received = new List<string>();
        controller.SelfTrainingCommand += a => received.Add(a);

        controller.DraftText = "/train START";
        await controller.SendAsync();
        controller.DraftText = "/train";
        await controller.SendAsync();
        controller.DraftText = "/train stop";
        await controller.SendAsync();

        Assert.Equal(new[] { "start", "status", "stop" }, received);
        Assert.Contains(logs, line => line.Contains("[app] command /train start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlashTrain_WithoutSubscriber_ShowsInfoMessage()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(CreateSettingsWithTempLog(), server, new List<string>());

        controller.DraftText = "/train start";
        await controller.SendAsync();

        Assert.Contains(controller.Messages, m => !m.IsError && m.Text.Contains("only available in the desktop chat window", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlashTrain_InvalidArgument_ShowsUsage_AndDoesNotRaise()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var controller = CreateController(CreateSettingsWithTempLog(), server, logs);
        var received = new List<string>();
        controller.SelfTrainingCommand += a => received.Add(a);

        controller.DraftText = "/train bogus";
        await controller.SendAsync();

        Assert.Contains(controller.Messages, m => m.IsError && m.Text.Contains("Usage: /train [status|start|stop]", StringComparison.Ordinal));
        Assert.Empty(received);
        Assert.DoesNotContain(logs, line => line.Contains("[app] command /train", StringComparison.Ordinal));
    }
}
