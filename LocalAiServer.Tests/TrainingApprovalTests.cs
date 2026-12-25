using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class TrainingApprovalTests
{
    private static ChatController CreateController(SettingsService settings, EngineServerManager server, List<string> logs) =>
        new(
            settings,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            logs.Add);

    private static async Task<bool> ConfirmToolAsync(ChatController controller, string action, bool alwaysAsk)
    {
        var method = typeof(ChatController).GetMethod("ConfirmToolAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<bool>)method.Invoke(controller, new object[] { action, "detail", alwaysAsk })!;
        return await task;
    }

    [Fact]
    public async Task TrainingMode_AutoApprovesNormalActions()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var controller = CreateController(new SettingsService(), server, logs);
        controller.SelfTrainingAutoApprove = true;

        Assert.True(await ConfirmToolAsync(controller, "Click screen", false));
        Assert.Contains("[app] Click screen auto-approved (self-training mode)", logs);
        Assert.True(await ConfirmToolAsync(controller, "Write text file", false));
        Assert.True(await ConfirmToolAsync(controller, "Create reminder", false));
    }

    [Fact]
    public async Task TrainingMode_RefusesDestructiveAndAlwaysAskActions()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var controller = CreateController(new SettingsService(), server, logs);
        controller.SelfTrainingAutoApprove = true;

        Assert.False(await ConfirmToolAsync(controller, "Run command", false));
        Assert.Contains("[app] Run command refused (self-training mode: action not allowed)", logs);
        Assert.False(await ConfirmToolAsync(controller, "Delete file", false));
        Assert.False(await ConfirmToolAsync(controller, "Click screen", true));
        Assert.False(await ConfirmToolAsync(controller, "Media control", false));
    }

    [Fact]
    public async Task LastTaskSucceeded_DefaultsToNull_AndForSlashCommand()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var controller = CreateController(new SettingsService(), server, logs);

        Assert.Null(controller.LastTaskSucceeded);
        controller.DraftText = "/help";
        await controller.SendAsync();
        Assert.Null(controller.LastTaskSucceeded);
    }
}
