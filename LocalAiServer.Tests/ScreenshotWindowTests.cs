using System.Linq;
using System.Text.Json;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness.Tools;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class ScreenshotWindowTests
{
    [Theory]
    [InlineData("{}", true, "task")]
    [InlineData("{}", false, null)]
    [InlineData("{\"window\":\"Firefox\"}", true, "Firefox")]
    [InlineData("{\"window\":\"Firefox\"}", false, "Firefox")]
    [InlineData("{\"monitor\":\"2\"}", true, null)]
    [InlineData("{\"crop_x\":10}", true, null)]
    [InlineData("{\"view_id\":\"v3\",\"crop_x\":10}", true, null)]
    public void ResolveScreenshotWindow_DefaultsToTaskWindowOnlyDuringTask(string json, bool taskWindowAvailable, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, SystemTools.ResolveScreenshotWindow(document.RootElement, taskWindowAvailable));
    }

    [Fact]
    public void ScreenshotToolDefinition_ExposesWindowParameter()
    {
        using var document = JsonDocument.Parse(ChatClient.ToolContractsJsonForTests());
        var screenshot = document.RootElement.EnumerateArray()
            .Select(t => t.GetProperty("function"))
            .Single(f => f.GetProperty("name").GetString() == "screenshot");
        var properties = screenshot.GetProperty("parameters").GetProperty("properties");

        Assert.True(properties.TryGetProperty("window", out var window));
        Assert.Equal("string", window.GetProperty("type").GetString());
    }
}
