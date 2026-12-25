using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness;
using ToolResult = LocalAiServer.Services.ToolResult;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// A failed plan step is terminal: update_plan refuses to reopen it, and a failed step never
/// counts as progress again for the no-progress deadline.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class PlanStepTerminalTests : IDisposable
{
    public PlanStepTerminalTests()
    {
        PcTools.ResetTaskCandidateLoop();
    }

    public void Dispose()
    {
        PcTools.ResetTaskCandidateLoop();
    }

    private static ChatController CreateController(EngineServerManager server, List<string> logs) =>
        new(new SettingsService(), server, new ResourceStore(), () => "test-model", () => null, logs.Add);

    private static Task<ToolResult> CallAsync(ChatController controller, string tool, object args) =>
        controller.ExecuteToolAsync(
            new ToolCall("t", tool, JsonSerializer.Serialize(args)),
            CancellationToken.None);

    private static Task<ToolResult> SetPlanAsync(ChatController controller, params string[] steps) =>
        CallAsync(controller, "set_plan", new { steps });

    private static Task<ToolResult> UpdatePlanAsync(ChatController controller, int step, string status, string? note = null)
    {
        object args = note is null
            ? new { step, status }
            : new { step, status, note };
        return CallAsync(controller, "update_plan", args);
    }

    private static Task<ToolResult> SetCandidatesAsync(ChatController controller, params string[] candidates) =>
        CallAsync(controller, "set_candidates", new { candidates });

    [Fact]
    public async Task FailedStep_CannotBeReopened_AndStaysTerminal()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var controller = CreateController(server, logs);

        await SetPlanAsync(controller, "a", "b", "c");
        var failed = await UpdatePlanAsync(controller, 3, "failed", "no result");
        Assert.StartsWith("Step 3 marked failed.", failed.Text);

        var reopen = await UpdatePlanAsync(controller, 3, "in_progress", "retry");
        Assert.StartsWith("Error: step 3 is already failed and cannot be reopened", reopen.Text);
        Assert.Contains(logs, line => line.Contains("[app] update_plan refused: step 3 is already failed", StringComparison.Ordinal));

        var failedAgain = await UpdatePlanAsync(controller, 3, "failed");
        Assert.StartsWith("Step 3 marked failed.", failedAgain.Text);

        var done = await UpdatePlanAsync(controller, 1, "done");
        Assert.Equal("Step 1 marked done. Continue with the next step.", done.Text);
    }

    [Fact]
    public async Task FailedStepReply_PointsAtNextOpenStep()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server, new List<string>());

        await SetPlanAsync(controller, "a", "b", "c");
        await UpdatePlanAsync(controller, 1, "done");
        var failed = await UpdatePlanAsync(controller, 2, "failed", "no result");

        Assert.Contains("Continue with step 3: c", failed.Text);
    }

    [Fact]
    public async Task FailedStepReply_AllPlanStepsFinished_WithoutCandidates_ReportsOutcome()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server, new List<string>());

        await SetPlanAsync(controller, "a", "b");
        await UpdatePlanAsync(controller, 1, "done");
        var failed = await UpdatePlanAsync(controller, 2, "failed", "no result");

        Assert.Contains("All plan steps are finished: report the verified outcome", failed.Text);
    }

    [Fact]
    public async Task FailedStepReply_AllPlanStepsFinished_WithCandidate_PointsAtCandidate()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server, new List<string>());

        await SetCandidatesAsync(controller, "siteA - https://a.test/");
        await SetPlanAsync(controller, "a", "b");
        await UpdatePlanAsync(controller, 1, "done");
        var failed = await UpdatePlanAsync(controller, 2, "failed", "no result");

        Assert.Contains(
            "All plan steps are finished; continue with the active candidate: siteA - https://a.test/ (open_url {\"url\":\"https://a.test/\"} first)",
            failed.Text);
    }

    [Fact]
    public void IsProgressCall_FailedStepNeverCountsAsProgressAgain()
    {
        var statuses = new Dictionary<int, string> { { 3, "failed" } };
        var result = new ToolResult("Step 3 marked in_progress. Continue with the next step.");

        Assert.False(ChatClient.IsProgressCall(
            new ToolCall("1", "update_plan", "{\"step\":3,\"status\":\"in_progress\"}"), result, statuses));
        Assert.Equal("failed", statuses[3]);

        Assert.True(ChatClient.IsProgressCall(
            new ToolCall("2", "update_plan", "{\"step\":4,\"status\":\"in_progress\"}"), result, statuses));
        Assert.Equal("in_progress", statuses[4]);

        Assert.False(ChatClient.IsProgressCall(
            new ToolCall("3", "update_plan", "{\"step\":4,\"status\":\"in_progress\"}"), result, statuses));
    }
}
