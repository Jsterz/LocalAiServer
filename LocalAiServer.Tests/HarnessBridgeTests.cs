using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice 4 bridge tests: every advertised tool is present in the ChatClient registry
/// with the risk/always-ask/network metadata the policy gate relies on.
/// </summary>
public sealed class HarnessBridgeTests
{
    private static IReadOnlyList<string> AdvertisedToolNames()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ChatClient.AllToolDefinitionsForTests()));
        return document.RootElement.EnumerateArray()
            .Select(tool => tool.GetProperty("function").GetProperty("name").GetString())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToArray();
    }

    [Fact]
    public void Registry_ContainsEveryAdvertisedToolName()
    {
        using var chat = new ChatClient();
        var advertised = AdvertisedToolNames();

        Assert.NotEmpty(advertised);
        Assert.True(advertised.Count > 0);

        foreach (var name in advertised)
        {
            var tool = chat.Registry.Get(name);
            Assert.NotNull(tool);
            Assert.Equal(name, tool!.Name);
        }

        Assert.True(chat.Registry.GetAll().Count > 0);
    }

    [Theory]
    [InlineData("move_window")]
    [InlineData("set_window_state")]
    [InlineData("video_fullscreen")]
    [InlineData("set_volume")]
    [InlineData("set_mute")]
    [InlineData("media_control")]
    [InlineData("clipboard_read")]
    public void AlwaysAskTools_RequireApprovalAndAlwaysAsk(string name)
    {
        using var chat = new ChatClient();
        var tool = chat.Registry.Get(name);

        Assert.NotNull(tool);
        Assert.Equal(RiskLevel.RequiresApproval, tool!.Risk);
        Assert.True(tool.AlwaysAsk);
    }

    [Fact]
    public void BrowserReadToolNames_AreAllNetworkAvailable()
    {
        using var chat = new ChatClient();

        Assert.NotEmpty(ChatClient.BrowserReadToolNames);
        foreach (var name in ChatClient.BrowserReadToolNames)
        {
            var tool = chat.Registry.Get(name);
            Assert.NotNull(tool);
            Assert.True(tool!.NetworkAvailable, $"{name} should be network available");
        }
    }
}
