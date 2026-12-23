using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice M2: run_macro/list_macros dispatcher behavior, confirmation policy,
/// malformed/unknown argument handling, secret-free logging, and network-chat exclusion.
/// </summary>
public sealed class MacroDispatchTests
{
    private sealed class FakeClipboard : IMacroClipboard
    {
        public string? Stored;
        public string? GetText() => Stored;
        public void SetText(string text) => Stored = text;
    }

    private static ChatController CreateController(out EngineServerManager server, List<string> logs)
    {
        var dir = new TestDirectory();
        var settings = new SettingsService();
        settings.Settings.ModelsFolder = Path.Combine(dir.Path, "Models");
        settings.Settings.ResourcesFolder = Path.Combine(dir.Path, "Resources");
        settings.Settings.TrainingFolder = Path.Combine(dir.Path, "Training");
        settings.Settings.EnginesFolder = Path.Combine(dir.Path, "Engines");
        server = new EngineServerManager();
        return new ChatController(settings, server, new ResourceStore(), () => "test-model", () => null, logs.Add);
    }

    [Fact]
    public async Task ListMacros_ListsEveryRegisteredMacroAndIsBounded()
    {
        var logs = new List<string>();
        var controller = CreateController(out var server, logs);
        using var _ = server;

        var result = await controller.ExecuteToolAsync(
            new ToolCall("1", "list_macros", "{}"), CancellationToken.None, recordDesktopReplyState: false);

        foreach (var macro in ToolMacros.All)
        {
            Assert.Contains(macro.Name, result.Text);
            Assert.Contains(macro.Summary, result.Text);
        }
        Assert.True(result.Text.Length <= 4100);
        Assert.Contains("Next: call run_macro", result.Text);
        Assert.Contains("play_playlist", result.Text);
        Assert.Contains("Do not ask the user for details a macro can look up itself", result.Text);
        Assert.Contains(logs, line => line == "[app] list_macros");
    }

    [Fact]
    public async Task RunMacro_UnknownName_ReturnsActionableErrorHintingListMacros()
    {
        var logs = new List<string>();
        var controller = CreateController(out var server, logs);
        using var _ = server;

        var result = await controller.ExecuteToolAsync(
            new ToolCall("1", "run_macro", "{\"name\":\"no_such_macro\"}"),
            CancellationToken.None, recordDesktopReplyState: false);

        Assert.Contains("unknown macro", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("list_macros", result.Text);
        Assert.Contains(logs, line => line.Contains("macro no_such_macro", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunMacro_MalformedArguments_ReturnsActionableErrorWithoutThrowingOrConfirming()
    {
        var logs = new List<string>();
        var controller = CreateController(out var server, logs);
        using var _ = server;

        var malformedMacroArgs = await controller.ExecuteToolAsync(
            new ToolCall("1", "run_macro", "{\"name\":\"open_bookmark\",\"arguments\":\"{bad json\"}"),
            CancellationToken.None, recordDesktopReplyState: false);
        Assert.Contains("invalid", malformedMacroArgs.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("list_macros", malformedMacroArgs.Text);

        var malformedToolArgs = await controller.ExecuteToolAsync(
            new ToolCall("2", "run_macro", "{not json"),
            CancellationToken.None, recordDesktopReplyState: false);
        Assert.Contains("list_macros", malformedToolArgs.Text);

        var confirmCalls = 0;
        var core = await ChatController.RunMacroCoreAsync(
            "open_bookmark", "{bad", new MacroContext(),
            (_, _) => { confirmCalls++; return Task.FromResult(true); },
            logs.Add, CancellationToken.None);
        Assert.Contains("Error:", core.Text);
        Assert.Contains("list_macros", core.Text);
        Assert.Equal(0, confirmCalls);
        Assert.Contains(logs, line => line.Contains("macro open_bookmark: error (invalid arguments)"));
    }

    [Fact]
    public void ConfirmationPolicy_MatchesMacroMetadata()
    {
        Assert.True(ToolMacros.TryGet("open_bookmark", out var openBookmark));
        Assert.True(ChatController.MacroNeedsConfirmation(openBookmark));
        Assert.False(ChatController.MacroAlwaysAsks(openBookmark));

        Assert.True(ToolMacros.TryGet("news_brief", out var news));
        Assert.False(ChatController.MacroNeedsConfirmation(news));
        Assert.False(ChatController.MacroAlwaysAsks(news));

        Assert.True(ToolMacros.TryGet("clipboard_read", out var clipboardRead));
        Assert.True(ChatController.MacroNeedsConfirmation(clipboardRead));
        Assert.True(ChatController.MacroAlwaysAsks(clipboardRead));

        Assert.True(ToolMacros.TryGet("reminder_delete", out var reminderDelete));
        Assert.True(ChatController.MacroNeedsConfirmation(reminderDelete));
        Assert.True(ChatController.MacroAlwaysAsks(reminderDelete));

        Assert.True(ToolMacros.TryGet("lock_workstation", out var lockMacro));
        Assert.True(ChatController.MacroNeedsConfirmation(lockMacro));
        Assert.True(ChatController.MacroAlwaysAsks(lockMacro));
    }

    [Fact]
    public async Task RunMacroCore_ConfirmsMutatingAndAlwaysAsk_NotReadOnly()
    {
        var logs = new List<string>();
        var search = new Func<string, CancellationToken, Task<IReadOnlyList<MacroSearchResult>>>(
            (_, _) => Task.FromResult<IReadOnlyList<MacroSearchResult>>(Array.Empty<MacroSearchResult>()));

        var mutatingConfirms = 0;
        var mutatingContext = new MacroContext
        {
            Log = logs.Add,
            ListBookmarks = () => new[] { new MacroBookmark("", "Anime Playlist", "https://www.youtube.com/playlist?list=abc") },
            OpenUrlAsync = (_, _) => Task.FromResult(new MacroOpenOutcome(new ToolResult("Opened."), null))
        };
        var opened = await ChatController.RunMacroCoreAsync(
            "open_bookmark", "{\"query\":\"Anime Playlist\"}", mutatingContext,
            (_, _) => { mutatingConfirms++; return Task.FromResult(true); },
            logs.Add, CancellationToken.None);
        Assert.Equal(1, mutatingConfirms);
        Assert.DoesNotContain("declined", opened.Text, StringComparison.OrdinalIgnoreCase);

        var deniedConfirms = 0;
        var denied = await ChatController.RunMacroCoreAsync(
            "open_bookmark", "{\"query\":\"Anime Playlist\"}", mutatingContext,
            (_, _) => { deniedConfirms++; return Task.FromResult(false); },
            logs.Add, CancellationToken.None);
        Assert.Equal(1, deniedConfirms);
        Assert.Contains("declined", denied.Text, StringComparison.OrdinalIgnoreCase);

        var readOnlyConfirms = 0;
        var readOnlyContext = new MacroContext { Log = logs.Add, SearchAsync = search };
        var readOnly = await ChatController.RunMacroCoreAsync(
            "news_brief", "{\"topic\":\"local ai\"}", readOnlyContext,
            (_, _) => { readOnlyConfirms++; return Task.FromResult(true); },
            logs.Add, CancellationToken.None);
        Assert.Equal(0, readOnlyConfirms);
        Assert.Contains("No http/https search results", readOnly.Text);

        var alwaysAskCalls = 0;
        var clipboard = new FakeClipboard { Stored = "some clipboard text" };
        var sensitive = await ChatController.RunMacroCoreAsync(
            "clipboard_read", "{}", new MacroContext { Log = logs.Add, Clipboard = clipboard },
            (_, _) => { alwaysAskCalls++; return Task.FromResult(true); },
            logs.Add, CancellationToken.None);
        Assert.Equal(1, alwaysAskCalls);
        Assert.Contains("Clipboard text", sensitive.Text);
    }

    [Fact]
    public async Task RunMacroCore_OpenBookmark_RoutesThroughContextOpenUrl()
    {
        var logs = new List<string>();
        string? openedUrl = null;
        var expected = "https://www.youtube.com/playlist?list=abc";
        var context = new MacroContext
        {
            Log = logs.Add,
            ListBookmarks = () => new[] { new MacroBookmark("", "Anime Playlist", expected) },
            OpenUrlAsync = (url, _) =>
            {
                openedUrl = url;
                return Task.FromResult(new MacroOpenOutcome(new ToolResult("Opened in task tab."), "primary"));
            }
        };

        var result = await ChatController.RunMacroCoreAsync(
            "open_bookmark", "{\"query\":\"Anime Playlist\"}", context,
            (_, _) => Task.FromResult(true), logs.Add, CancellationToken.None);

        Assert.Equal(expected, openedUrl);
        Assert.Contains(expected, result.Text);
        Assert.Contains(logs, line => line.StartsWith("[app] macro open_bookmark:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunMacroCore_ClipboardCopy_NeverLogsOrConfirmsSecretContents()
    {
        var logs = new List<string>();
        var clipboard = new FakeClipboard();
        var context = new MacroContext { Log = logs.Add, Clipboard = clipboard };
        var secret = "super-secret-clipboard-value";
        string? confirmDetail = null;

        var result = await ChatController.RunMacroCoreAsync(
            "clipboard_copy", JsonSerializer.Serialize(new { text = secret }), context,
            (macro, args) =>
            {
                confirmDetail = ChatController.DescribeMacroAction(macro, args);
                return Task.FromResult(true);
            },
            logs.Add, CancellationToken.None);

        Assert.Equal(secret, clipboard.Stored);
        Assert.DoesNotContain(secret, result.Text);
        Assert.DoesNotContain(secret, confirmDetail);
        Assert.Contains("contents hidden", confirmDetail);
        Assert.Contains(secret.Length.ToString(), confirmDetail);
        Assert.All(logs, line => Assert.DoesNotContain(secret, line));
        Assert.Contains(logs, line => line.Contains("macro clipboard_copy:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NetworkChat_DoesNotOfferOrExecuteMacroTools()
    {
        var names = ChatClient.BrowserToolNamesForTests(new Models.AppSettings(), hasResources: true);
        Assert.DoesNotContain("run_macro", names);
        Assert.DoesNotContain("list_macros", names);
        Assert.DoesNotContain("run_macro", ChatClient.BrowserReadToolNames);
        Assert.DoesNotContain("list_macros", ChatClient.BrowserReadToolNames);

        var logs = new List<string>();
        var controller = CreateController(out var server, logs);
        using var _ = server;

        var run = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("1", "run_macro", "{\"name\":\"open_bookmark\",\"arguments\":\"{\\\"query\\\":\\\"x\\\"}\"}"),
            CancellationToken.None);
        Assert.Contains("not available in network chat", run.Text, StringComparison.OrdinalIgnoreCase);

        var list = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("2", "list_macros", "{}"), CancellationToken.None);
        Assert.Contains("not available in network chat", list.Text, StringComparison.OrdinalIgnoreCase);
    }
}
