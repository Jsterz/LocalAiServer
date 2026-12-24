using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slash-command catalog, desktop/quick-chat command handling (including automatic
/// log-folder exports and direct macros), and the network-chat command page contract.
/// </summary>
public sealed class ChatCommandsTests
{
    private static ChatController CreateController(
        SettingsService settings, EngineServerManager server, List<string> logs, Func<string>? serverLog = null) =>
        new(
            settings,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            logs.Add,
            systemLogExportProvider: serverLog);

    private static SettingsService CreateSettingsWithTempLog(string logFolder, bool bypass = false)
    {
        var settings = new SettingsService();
        settings.Settings.LogFolder = logFolder;
        settings.Settings.BypassToolConfirmations = bypass;
        return settings;
    }

    [Theory]
    [InlineData("/help", "help", "")]
    [InlineData("  /Export   chat  ", "export", "chat")]
    [InlineData("/macro play_playlist {\"name\":\"anime\",\"site\":\"youtube\"}", "macro", "play_playlist {\"name\":\"anime\",\"site\":\"youtube\"}")]
    [InlineData("/new", "new", "")]
    public void TryParse_RecognizesCommandsAndArguments(string text, string expectedName, string expectedArgs)
    {
        Assert.True(ChatCommands.TryParse(text, out var name, out var args));
        Assert.Equal(expectedName, name);
        Assert.Equal(expectedArgs, args);
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("/")]
    [InlineData("/foo/bar")]
    [InlineData(" / ")]
    [InlineData("/?")]
    public void TryParse_LeavesPlainMessagesAndPathsAlone(string text)
    {
        Assert.False(ChatCommands.TryParse(text, out _, out _));
    }

    [Fact]
    public void Resolve_MapsAliasesAndCases_AndReturnsNullForUnknown()
    {
        Assert.Equal("help", ChatCommands.Resolve("HELP"));
        Assert.Equal("clear", ChatCommands.Resolve("new"));
        Assert.Null(ChatCommands.Resolve("nope"));
        Assert.Equal("Unknown command /nope. Type /help for the command list.", ChatCommands.UnknownCommandText("nope"));
    }

    [Fact]
    public void HelpText_ListsDesktopAndNetworkCommands()
    {
        var desktop = ChatCommands.HelpText(networkChat: false);
        foreach (var command in ChatCommands.All)
        {
            Assert.Contains(command.Name, desktop);
            Assert.Contains(command.Usage, desktop);
            // One bulleted line per command ("• /usage — summary") so the list stays
            // readable in the chat bubble's proportional font (no column padding).
            Assert.Contains("• " + command.Usage + " — " + command.Summary, desktop);
        }
        Assert.Contains("/export", desktop);
        Assert.DoesNotContain("  " + ChatCommands.All[0].Usage + " ", desktop);

        var network = ChatCommands.HelpText(networkChat: true);
        Assert.Contains("/help", network);
        Assert.Contains("/export", network);
        Assert.Contains("/clear", network);
        Assert.Contains("/status", network);
        Assert.Contains("only available in desktop chat and quick chat", network);
        Assert.DoesNotContain("/macro ", network);
    }

    [Fact]
    public void TryWriteUniqueFile_WritesTimestampedFilesWithoutOverwriting()
    {
        using var dir = new TestDirectory();
        var now = new DateTime(2026, 12, 24, 9, 45, 12, DateTimeKind.Local);

        Assert.True(ChatCommands.TryWriteUniqueFile(dir.Path, "LocalAiServer-chat", ".txt", "one", now, out var first, out _));
        Assert.True(ChatCommands.TryWriteUniqueFile(dir.Path, "LocalAiServer-chat", ".txt", "two", now, out var second, out _));

        Assert.Equal("LocalAiServer-chat-20261224-094512.txt", Path.GetFileName(first));
        Assert.Equal("LocalAiServer-chat-20261224-094512-2.txt", Path.GetFileName(second));
        Assert.Equal("one", File.ReadAllText(first));
        Assert.Equal("two", File.ReadAllText(second));
    }

    [Fact]
    public async Task SlashHelp_IsDisplayedButNeverSentToModel()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var settings = CreateSettingsWithTempLog(Path.Combine(Path.GetTempPath(), "unused-log-" + Guid.NewGuid().ToString("N")));
        var controller = CreateController(settings, server, logs);

        controller.DraftText = "/help";
        await controller.SendAsync();

        Assert.Equal("", controller.DraftText);
        Assert.Contains(controller.Messages, m => m.Text == "/help" && m.IsNotice);
        Assert.Contains(controller.Messages, m => m.Text.Contains("Chat commands:", StringComparison.Ordinal) && m.IsNotice);
        Assert.DoesNotContain(controller.BuildHistory(null), turn => turn.Text.Contains("/help", StringComparison.Ordinal));
        Assert.False(controller.IsStreaming);
    }

    [Fact]
    public async Task SlashUnknown_ShowsActionableErrorWithHelpHint()
    {
        using var server = new EngineServerManager();
        var settings = CreateSettingsWithTempLog(Path.Combine(Path.GetTempPath(), "unused-log-" + Guid.NewGuid().ToString("N")));
        var controller = CreateController(settings, server, new List<string>());

        controller.DraftText = "/frobnicate";
        await controller.SendAsync();

        Assert.Contains(controller.Messages, m => m.IsError && m.Text.Contains("Unknown command /frobnicate", StringComparison.Ordinal));
        Assert.Contains(controller.Messages, m => m.IsError && m.Text.Contains("/help", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlashExport_All_WritesChatAndServerLogsToConfiguredLogFolder()
    {
        using var dir = new TestDirectory();
        var logFolder = Path.Combine(dir.Path, "Log");
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var settings = CreateSettingsWithTempLog(logFolder);
        var controller = CreateController(settings, server, logs, () => "DIAGNOSTICS HEADER\nserver line");

        controller.Messages.Add(new ChatMessage(ChatRole.User, "hello export secretless"));
        controller.DraftText = "/export all";
        await controller.SendAsync();

        var files = Directory.GetFiles(logFolder);
        var chatFile = files.Single(f => Path.GetFileName(f).StartsWith("LocalAiServer-chat-", StringComparison.Ordinal) && f.EndsWith(".txt", StringComparison.Ordinal));
        var serverFile = files.Single(f => Path.GetFileName(f).StartsWith("LocalAiServer-system-", StringComparison.Ordinal) && f.EndsWith(".log", StringComparison.Ordinal));
        Assert.Contains("hello export secretless", File.ReadAllText(chatFile));
        Assert.Contains("DIAGNOSTICS HEADER", File.ReadAllText(serverFile));
        Assert.Contains(controller.Messages, m => !m.IsError && m.Text.Contains("Chat log exported to:", StringComparison.Ordinal));
        Assert.Contains(controller.Messages, m => !m.IsError && m.Text.Contains("Server log exported to:", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("Exported chat log to", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("Exported server log to", StringComparison.Ordinal));
        Assert.DoesNotContain(controller.BuildHistory(null), turn => turn.Text.Contains("/export all", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlashExport_DefaultIsChat_AndLogOnlyWritesServerLog()
    {
        using var dir = new TestDirectory();
        var logFolder = Path.Combine(dir.Path, "Log");
        using var server = new EngineServerManager();
        var settings = CreateSettingsWithTempLog(logFolder);
        var controller = CreateController(settings, server, new List<string>(), () => "SERVER LOG TEXT");

        controller.Messages.Add(new ChatMessage(ChatRole.User, "hi"));
        controller.DraftText = "/export";
        await controller.SendAsync();
        Assert.Single(Directory.GetFiles(logFolder), f => f.EndsWith(".txt", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(logFolder, "*.log"));

        controller.DraftText = "/export log";
        await controller.SendAsync();
        var logFile = Assert.Single(Directory.GetFiles(logFolder, "*.log"));
        Assert.Contains("SERVER LOG TEXT", File.ReadAllText(logFile));

        controller.DraftText = "/export nonsense";
        await controller.SendAsync();
        Assert.Contains(controller.Messages, m => m.IsError && m.Text.Contains("Usage: /export", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlashStatus_And_Macros_ReturnSummaryWithoutModelCall()
    {
        using var server = new EngineServerManager();
        var settings = CreateSettingsWithTempLog(Path.Combine(Path.GetTempPath(), "las-cmd-" + Guid.NewGuid().ToString("N")));
        var controller = CreateController(settings, server, new List<string>());

        controller.DraftText = "/status";
        await controller.SendAsync();
        controller.DraftText = "/macros";
        await controller.SendAsync();

        Assert.Contains(controller.Messages, m => !m.IsError && m.Text.StartsWith("Status", StringComparison.Ordinal) && m.Text.Contains("Chat log: Log ", StringComparison.Ordinal) && m.Text.Contains("Token:", StringComparison.Ordinal));
        Assert.Contains(controller.Messages, m => !m.IsError && m.Text.Contains("play_playlist", StringComparison.Ordinal));
        Assert.Empty(controller.BuildHistory(null));
    }

    [Fact]
    public async Task SlashClear_ClearsConversationAndDropsDraft()
    {
        using var server = new EngineServerManager();
        var settings = CreateSettingsWithTempLog(Path.Combine(Path.GetTempPath(), "las-cmd-" + Guid.NewGuid().ToString("N")));
        var controller = CreateController(settings, server, new List<string>());
        controller.Messages.Add(new ChatMessage(ChatRole.User, "old message"));

        controller.DraftText = "/clear";
        await controller.SendAsync();

        Assert.DoesNotContain(controller.Messages, m => m.Text == "old message");
        Assert.Contains(controller.Messages, m => m.Text.Contains("Conversation cleared.", StringComparison.Ordinal));
        Assert.Equal("", controller.DraftText);
    }

    [Fact]
    public async Task SlashMacro_UnknownMacro_DoesNotLogRawArguments()
    {
        using var server = new EngineServerManager();
        var logs = new List<string>();
        var settings = CreateSettingsWithTempLog(Path.Combine(Path.GetTempPath(), "las-cmd-" + Guid.NewGuid().ToString("N")));
        var controller = CreateController(settings, server, logs);

        controller.DraftText = "/macro no_such_macro {\"query\":\"supersecretvalue\"}";
        await controller.SendAsync();

        Assert.Contains(controller.Messages, m => m.Text.Contains("unknown macro", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logs, line => line.Contains("[app] command /macro (unknown macro)", StringComparison.Ordinal));
        Assert.DoesNotContain("supersecretvalue", string.Join("\n", logs));
    }

    [Fact]
    public async Task SlashMacro_MissingName_ShowsUsage()
    {
        using var server = new EngineServerManager();
        var settings = CreateSettingsWithTempLog(Path.Combine(Path.GetTempPath(), "las-cmd-" + Guid.NewGuid().ToString("N")));
        var controller = CreateController(settings, server, new List<string>());

        controller.DraftText = "/macro";
        await controller.SendAsync();

        Assert.Contains(controller.Messages, m => m.IsError && m.Text.Contains("Usage: /macro", StringComparison.Ordinal));
    }

    [Fact]
    public void NetworkChatPage_HasSlashCommands_AndNoExportButton()
    {
        var html = WebChatServer.HtmlPageForTests;
        Assert.Contains("/help for commands", html);
        Assert.Contains("function handleCommand text", html.Replace("(", " ").Replace(")", ""));
        Assert.Contains("/export", html);
        Assert.Contains("/clear", html);
        Assert.Contains("/status", html);
        Assert.Contains("/help", html);
        Assert.Contains("Network chat commands:", html);
        Assert.Contains("exportConversationInBrowser", html);
        Assert.Contains("clearConversation", html);
        Assert.Contains("only available in desktop chat", html);
        Assert.DoesNotContain("exportBtn", html);
        Assert.DoesNotContain("/api/export", html);
    }
}
