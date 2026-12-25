using System.Collections.Generic;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class ClickProgressTests
{
    private static readonly ToolCall Click =
        new("1", "click_at", "{\"x\":10,\"y\":10,\"view_id\":\"v9\"}");

    private static bool IsProgress(ToolResult result, ToolCall? call = null) =>
        ChatClient.IsProgressCall(call ?? Click, result, new Dictionary<int, string>());

    [Fact]
    public void AppliedSettledVisibleClick_CountsAsProgress()
    {
        var result = new ToolResult(
            "Clicked left at screen (10,10).",
            ScreenChanged: true, Settled: true, InputApplied: true, Dispatched: true);

        Assert.True(IsProgress(result));
    }

    [Fact]
    public void UnsettledVisibleClick_DoesNotCountAsProgress()
    {
        var result = new ToolResult(
            "Clicked left at screen (10,10).",
            ScreenChanged: true, Settled: false, InputApplied: true, Dispatched: true);

        Assert.False(IsProgress(result));
    }

    [Fact]
    public void UnchangedScreenClick_DoesNotCountAsProgress()
    {
        var result = new ToolResult(
            "Clicked left at screen (10,10).",
            ScreenChanged: false, Settled: true, InputApplied: true, Dispatched: true);

        Assert.False(IsProgress(result));
    }

    [Fact]
    public void NavigationVerifiedClick_CountsEvenWithoutScreenChange()
    {
        var result = new ToolResult(
            "Clicked left at screen (10,10).",
            NavigationVerified: true, ScreenChanged: false);

        Assert.True(IsProgress(result));
    }

    [Fact]
    public void UnappliedInputClick_DoesNotCountAsProgress()
    {
        var result = new ToolResult(
            "Clicked left at screen (10,10).",
            InputApplied: false, ScreenChanged: true, Settled: true);

        Assert.False(IsProgress(result));
    }

    [Fact]
    public void RefusedClick_DoesNotCountAsProgress()
    {
        var result = new ToolResult(
            "Refused: stale view",
            ScreenChanged: true, Settled: true, InputApplied: true, Dispatched: true);

        Assert.False(IsProgress(result));
    }
}
