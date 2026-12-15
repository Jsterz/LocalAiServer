using System;
using System.Linq;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for the configurable chat history retention cap
/// (<see cref="AppSettings.ChatHistoryMessageLimit"/>): load-time normalization
/// (20-500 accepted, anything else resets to the 120 default) and
/// <see cref="ChatController"/> pruning - oldest-first removal down to the
/// configured count with the newest two entries always kept, the fixed
/// 500,000-character cap still winning when it is stricter, and a lowered
/// value taking effect only when the next message is added (no background
/// prune). All entries go through the public AddSystemMessage path, so no
/// engine, network or desktop action is ever touched.
/// </summary>
public sealed class ChatHistorySettingsTests
{
    private const int DefaultLimit = 120;

    private static AppSettings ValidSettings() => new()
    {
        ContextSize = 32768,
        Temperature = 0.7,
        MaxTokens = 16384,
        BasaltResidentBudgetGb = 0,
        AgentTaskTimeLimitSeconds = 60,
        ChatHistoryMessageLimit = DefaultLimit,
    };

    private static ChatController CreateController(SettingsService settingsService, EngineServerManager server) =>
        new(
            settingsService,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });

    [Fact]
    public void ChatHistoryMessageLimit_DefaultPreservesFormerFixedCap()
    {
        Assert.Equal(DefaultLimit, new AppSettings().ChatHistoryMessageLimit);
    }

    [Theory]
    [InlineData(19, 120)]
    [InlineData(501, 120)]
    [InlineData(0, 120)]
    [InlineData(-1, 120)]
    [InlineData(10_000, 120)]
    [InlineData(20, 20)]
    [InlineData(21, 21)]
    [InlineData(120, 120)]
    [InlineData(499, 499)]
    [InlineData(500, 500)]
    public void Normalize_ChatHistoryMessageLimit_ResetsOutOfRangeToDefault(int input, int expected)
    {
        var settings = ValidSettings();
        settings.ChatHistoryMessageLimit = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.ChatHistoryMessageLimit);
        Assert.Equal(input != expected, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Fact]
    public void Prune_LowerLimit_KeepsConfiguredCountWithNewestTwoPreserved()
    {
        using var server = new EngineServerManager();
        var settingsService = new SettingsService();
        settingsService.Settings.ChatHistoryMessageLimit = 20;
        var controller = CreateController(settingsService, server);

        for (var i = 0; i < 25; i++)
        {
            controller.AddSystemMessage($"note {i}");
        }

        Assert.Equal(20, controller.Messages.Count);
        // Oldest-first removal: the first five notes are gone, note 5 is now oldest.
        Assert.Equal("note 5", controller.Messages[0].Text);
        // Newest-two protection: the last two added entries always survive.
        Assert.Equal("note 23", controller.Messages[^2].Text);
        Assert.Equal("note 24", controller.Messages[^1].Text);
    }

    [Fact]
    public void Prune_LoweredAfterMessagesExist_AppliesOnNextAddedMessage()
    {
        using var server = new EngineServerManager();
        var settingsService = new SettingsService();
        var controller = CreateController(settingsService, server);

        for (var i = 0; i < 25; i++)
        {
            controller.AddSystemMessage($"note {i}");
        }

        // 25 entries sit under the default limit (120): nothing pruned yet.
        Assert.Equal(25, controller.Messages.Count);

        settingsService.Settings.ChatHistoryMessageLimit = 20;

        // No timer/background prune: the excess stays until the next message arrives.
        Assert.Equal(25, controller.Messages.Count);

        controller.AddSystemMessage("note 25");

        Assert.Equal(20, controller.Messages.Count);
        Assert.Equal("note 6", controller.Messages[0].Text);
        Assert.Equal("note 24", controller.Messages[^2].Text);
        Assert.Equal("note 25", controller.Messages[^1].Text);
    }

    [Fact]
    public void Prune_TextCharCap_WinsWhenStricterThanRaisedMessageLimit()
    {
        using var server = new EngineServerManager();
        var settingsService = new SettingsService();
        settingsService.Settings.ChatHistoryMessageLimit = 500;
        var controller = CreateController(settingsService, server);

        // 100 messages x 6,000 chars = 600,000 chars: the count (100) stays under
        // the raised limit (500), so only the fixed 500,000-character cap prunes.
        // floor(500,000 / 6,000) = 83 messages fit under it.
        const int messageChars = 6_000;
        for (var i = 0; i < 100; i++)
        {
            var prefix = $"msg {i:000} ";
            controller.AddSystemMessage(prefix + new string('x', messageChars - prefix.Length));
        }

        Assert.Equal(500_000 / messageChars, controller.Messages.Count);
        Assert.True(controller.Messages.Sum(m => m.Text.Length) <= 500_000);
        // Oldest-first removal and newest-two protection apply to this cap as well.
        Assert.StartsWith("msg 017 ", controller.Messages[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("msg 098 ", controller.Messages[^2].Text, StringComparison.Ordinal);
        Assert.StartsWith("msg 099 ", controller.Messages[^1].Text, StringComparison.Ordinal);
    }
}
