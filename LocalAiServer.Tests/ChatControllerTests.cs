using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for cancellation propagation through
/// <see cref="ChatController.ExecuteToolAsync"/>: a Stop must surface as an
/// OperationCanceledException instead of being converted into a tool result
/// whose text starts with "Error:". Only a pre-cancelled token is used, so no
/// tool (and no live network or desktop action) ever runs.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class ChatControllerTests
{
    private static ChatController CreateController(EngineServerManager server) =>
        new(
            new SettingsService(),
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });

    [Fact]
    public async Task MouseMove_MissingViewId_IsRefusedWithoutConfirmation()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        var call = new ToolCall("call-1", "mouse_move", "{\"x\":10,\"y\":20}");

        var result = await controller.ExecuteToolAsync(call, CancellationToken.None);

        Assert.Contains("view_id", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no screenshot/action view", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(true, result.Dispatched);
    }

    [Theory]
    [InlineData("web_search", "{\"query\":\"test\"}")]
    [InlineData("web_fetch", "{\"url\":\"https://example.com\"}")]
    [InlineData("system_info", "{}")]
    [InlineData("download_file", "{\"url\":\"https://example.com/file.bin\",\"destination\":\"file.bin\"}")]
    public async Task ExecuteToolAsync_PreCancelledToken_ThrowsInsteadOfReturningErrorText(
        string toolName, string arguments)
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var call = new ToolCall("call-1", toolName, arguments);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.ExecuteToolAsync(call, cts.Token));
    }

    /// <summary>
    /// A LAN browser read-only tool must not record desktop reply bookkeeping
    /// (it runs off the UI thread), so _hasToolBoundary stays clear after it runs.
    /// </summary>
    [Fact]
    public async Task BrowserReadTool_DirectoryListing_DoesNotRecordDesktopReplyState()
    {
        using var models = new TestDirectory();
        File.WriteAllText(Path.Combine(models.Path, "demo.txt"), "hello");
        var settingsService = new SettingsService();
        settingsService.Settings.ModelsFolder = models.Path;
        using var server = new EngineServerManager();
        var controller = new ChatController(
            settingsService,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });
        var call = new ToolCall("call-1", "list_directory",
            System.Text.Json.JsonSerializer.Serialize(new { path = models.Path }));

        var result = await controller.ExecuteBrowserReadToolAsync(call, CancellationToken.None);

        Assert.False(result.Text.StartsWith("Error:", StringComparison.Ordinal), result.Text);
        Assert.Contains("demo.txt", result.Text);
        Assert.False(controller.HasToolBoundaryForTest);
    }

    /// <summary>
    /// The desktop path still records reply tool-boundary bookkeeping when a tool runs.
    /// </summary>
    [Fact]
    public async Task ExecuteToolAsync_DirectoryListing_RecordsDesktopReplyState()
    {
        var settingsService = new SettingsService();
        settingsService.Settings.AllowBrowserPcRead = true;
        using var server = new EngineServerManager();
        var controller = new ChatController(
            settingsService,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });
        var call = new ToolCall("call-2", "list_directory", "{\"path\":\".\"}");

        var result = await controller.ExecuteToolAsync(call, CancellationToken.None);

        Assert.False(result.Text.StartsWith("Error:", StringComparison.Ordinal), result.Text);
        Assert.True(controller.HasToolBoundaryForTest);
    }

    [Fact]
    public void BuildHistory_CarriesPlainConversationAndRecordsTaskOutcomeOnly()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);

        controller.AddRememberedTask(
            "Task: \"play my anime playlist\" — Result: succeeded — Playing it. (plan 2/2 done)");
        controller.Messages.Add(new ChatMessage(ChatRole.User, "My secret key is abcd1234", epoch: 0));
        controller.Messages.Add(new ChatMessage(ChatRole.Assistant, "Noted.", epoch: 0));
        controller.Messages.Add(new ChatMessage(ChatRole.User, "play my anime playlist", epoch: 0) { IsTaskBubble = true });
        controller.Messages.Add(new ChatMessage(ChatRole.Assistant, "Clicked step 1, step 2...", epoch: 0) { IsTaskBubble = true });
        controller.Messages.Add(new ChatMessage(ChatRole.Assistant, "Task paused notice", epoch: 0) { IsNotice = true });
        controller.Messages.Add(new ChatMessage(ChatRole.Assistant, "Error: boom", epoch: 0) { IsError = true });
        controller.Messages.Add(new ChatMessage(ChatRole.User, "What is my secret key?", epoch: 1));

        var history = controller.BuildHistory(null);

        Assert.Equal(4, history.Count);
        Assert.Equal("user", history[0].Role);
        Assert.Contains("Result: succeeded", history[0].Text);
        Assert.Equal("My secret key is abcd1234", history[1].Text);
        Assert.Equal("Noted.", history[2].Text);
        Assert.Equal("What is my secret key?", history[3].Text);
        Assert.DoesNotContain(history, turn => turn.Text.Contains("Clicked step", StringComparison.Ordinal));
        Assert.DoesNotContain(history, turn => turn.Text.Contains("Task paused notice", StringComparison.Ordinal));
        Assert.DoesNotContain(history, turn => turn.Text.Contains("Error: boom", StringComparison.Ordinal));
        Assert.DoesNotContain(history, turn => turn.Text == "play my anime playlist");
    }

    [Fact]
    public void BuildHistory_SkipsPendingAssistantAndInfoNotices()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        var pending = new ChatMessage(ChatRole.Assistant, "working...", epoch: 1, isThinking: true);
        controller.Messages.Add(new ChatMessage(ChatRole.User, "hello", epoch: 1));
        controller.Messages.Add(pending);
        controller.AddInfoMessage("This task paused with steps unfinished.");

        var history = controller.BuildHistory(pending);

        Assert.Single(history);
        Assert.Equal("hello", history[0].Text);
    }

    [Fact]
    public void FormatTaskOutcomeRecord_CapsGoalAndReplyAndIncludesPlanProgress()
    {
        var goal = new string('g', 300);
        var reply = new string('r', 800);

        var record = ChatController.FormatTaskOutcomeRecord(goal, "failed", reply, 2, 3);

        Assert.StartsWith("Task: \"", record);
        Assert.Contains(new string('g', 200) + "…", record);
        Assert.Contains("Result: failed", record);
        Assert.Contains(new string('r', 500) + "…", record);
        Assert.Contains("(plan 2/3 done)", record);
        Assert.True(record.Length < 800);

        var plain = ChatController.FormatTaskOutcomeRecord("  goal\nline  ", "succeeded", "  ", 0, 0);
        Assert.Equal("Task: \"goal line\" - Result: succeeded - (no reply text)", plain);
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    [InlineData("paused")]
    [InlineData("stopped")]
    public void FormatTaskOutcomeRecord_IncludesOutcome(string outcome)
    {
        var record = ChatController.FormatTaskOutcomeRecord("goal", outcome, "done", 1, 1);

        Assert.Contains("Result: " + outcome, record);
        Assert.Contains("(plan 1/1 done)", record);
    }

    [Fact]
    public void Clear_WipesRememberedTaskOutcomes()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        controller.Messages.Add(new ChatMessage(ChatRole.User, "My secret key is abcd1234"));
        controller.AddRememberedTask("Task: \"play\" — Result: succeeded — Playing.");

        Assert.Single(controller.BuildHistory(null),
            turn => turn.Text.Contains("Task:", StringComparison.Ordinal));
        Assert.Single(controller.Messages);

        controller.Clear();

        Assert.Empty(controller.Messages);
        Assert.Empty(controller.BuildHistory(null));
    }

    [Fact]
    public void Clear_ResetsLastTokenUsageButKeepsRunTotals()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        AppStatusService.RecordChatCompleted(120, 50, 9911, 40, false);
        var promptTotal = AppStatusService.TotalPromptTokens;
        var completionTotal = AppStatusService.TotalCompletionTokens;

        Assert.Equal(9911, AppStatusService.LastPromptTokens);
        Assert.Equal(40, AppStatusService.LastCompletionTokens);

        controller.Clear();

        Assert.Null(AppStatusService.LastPromptTokens);
        Assert.Null(AppStatusService.LastCompletionTokens);
        Assert.Equal(promptTotal, AppStatusService.TotalPromptTokens);
        Assert.Equal(completionTotal, AppStatusService.TotalCompletionTokens);
    }

    [Fact]
    public void RememberedTasks_AreBoundedToNewestFifty()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        for (var i = 0; i < 55; i++)
        {
            controller.AddRememberedTask($"record {i}");
        }

        var history = controller.BuildHistory(null);

        Assert.Equal(50, history.Count);
        Assert.Equal("record 5", history[0].Text);
        Assert.Equal("record 54", history[^1].Text);
    }

    [Fact]
    public void TrimHistory_DropsOldestRememberedRecordsBeforeNewestConversation()
    {
        using var server = new EngineServerManager();
        var settingsService = new SettingsService();
        settingsService.Settings.ContextSize = 8192;
        var controller = CreateController(settingsService, server);
        var filler = new string('x', 650);
        for (var i = 0; i < 20; i++)
        {
            controller.AddRememberedTask($"Task: \"goal {i}\" — Result: succeeded — {filler}");
        }
        controller.Messages.Add(new ChatMessage(ChatRole.User, "latest question"));

        var history = controller.BuildHistory(null);
        Assert.Equal(21, history.Count);

        controller.TrimHistory(history);

        Assert.True(history.Count < 21);
        Assert.DoesNotContain(history, turn => turn.Text.Contains("goal 0\"", StringComparison.Ordinal));
        Assert.Contains(history, turn => turn.Text.Contains("goal 19\"", StringComparison.Ordinal));
        Assert.Equal("latest question", history[^1].Text);
    }

    [Fact]
    public void FormatFinalAssistantText_ShowsFullFinalResultAfterTools()
    {
        const string full = "Let me check the manual.\n\n* First section.\n* Second section.\n* Third section.\n\nDo you want the exact steps?";
        var boundary = "Let me check the manual.".Length;

        var final = ChatController.FormatFinalAssistantText(full, usedTools: true, boundary);

        Assert.Equal("* First section.\n* Second section.\n* Third section.\n\nDo you want the exact steps?", final);
        Assert.Equal(full, ChatController.FormatFinalAssistantText(full, usedTools: false, boundary));
        Assert.Equal(full, ChatController.FormatFinalAssistantText(full, usedTools: true, 0));
        Assert.Equal(full, ChatController.FormatFinalAssistantText(full, usedTools: true, full.Length));
    }

    [Fact]
    public void TrimToLatestSentences_KeepsLastTwoSentencesAndCurrentFragment()
    {
        Assert.Equal("done something.\n\ndoing something...",
            ChatController.TrimToLatestSentences("done something.\n\ndoing something..."));
        Assert.Equal("B. C.", ChatController.TrimToLatestSentences("A. B. C."));
        Assert.Equal("B. C", ChatController.TrimToLatestSentences("A. B. C"));
        Assert.Equal("Second one.\n\nThird one.",
            ChatController.TrimToLatestSentences("First one.\n\nSecond one.\n\nThird one."));
        Assert.Equal("still streaming", ChatController.TrimToLatestSentences("  still streaming  "));
    }

    [Fact]
    public void TrimToLatestCompleteSentences_DropsTrailingIncompleteFragments()
    {
        Assert.Equal("", ChatController.TrimToLatestCompleteSentences("Found the website, will now "));
        Assert.Equal("First done.", ChatController.TrimToLatestCompleteSentences("First done. Found the site, will now "));
        Assert.Equal("A. B.", ChatController.TrimToLatestCompleteSentences("A. B. C"));
        Assert.Equal("B. C.", ChatController.TrimToLatestCompleteSentences("A. B. C."));
        Assert.Equal("B.", ChatController.TrimToLatestCompleteSentences("A. B. C", 1));
        Assert.Equal("Second one.\n\nThird one.",
            ChatController.TrimToLatestCompleteSentences("First one.\n\nSecond one.\n\nThird one."));
        Assert.Equal("First.", ChatController.TrimToLatestCompleteSentences("First.\n\nFound the site, will now "));
        Assert.Equal("done something.\n\ndoing something...",
            ChatController.TrimToLatestCompleteSentences("done something.\n\ndoing something..."));
        Assert.Equal("First.\n\nThird.", ChatController.TrimToLatestCompleteSentences("First.\n\nSecond\n\nThird."));
        Assert.Equal("Third.", ChatController.TrimToLatestCompleteSentences("First.\n\nSecond\n\nThird.", 1));
        Assert.Equal("", ChatController.TrimToLatestCompleteSentences("   "));
        Assert.Equal("", ChatController.TrimToLatestCompleteSentences("no punctuation yet"));
        Assert.Equal("", ChatController.TrimToLatestCompleteSentences(null));
    }

    [Fact]
    public void FormatAssistantDisplayText_ShowsOnlyCompleteSentencesAfterTools()
    {
        // Plain chat streams the raw partial text unchanged.
        Assert.Equal("still streaming", ChatController.FormatAssistantDisplayText(
            "still streaming", usedTools: false, hasToolBoundary: false, lastToolBoundary: 0, previousText: null));

        // A tool task with a complete sentence shows only complete sentences.
        Assert.Equal("Let me check the settings.", ChatController.FormatAssistantDisplayText(
            "Let me check the settings. Opening the panel now",
            usedTools: true, hasToolBoundary: false, lastToolBoundary: 0, previousText: "Earlier."));

        // A post-tool round with only an incomplete fragment keeps the previous display.
        Assert.Equal("Earlier.", ChatController.FormatAssistantDisplayText(
            "Opening the panel now",
            usedTools: true, hasToolBoundary: true, lastToolBoundary: 0, previousText: "Earlier."));

        // With no tool boundary, an empty complete result must not fall back to previousText.
        Assert.Equal("", ChatController.FormatAssistantDisplayText(
            "no punctuation yet", usedTools: true, hasToolBoundary: false, lastToolBoundary: 0,
            previousText: "Old complete."));

        // Full builder text: after the boundary only the current round's complete sentences show.
        const string builder = "Let me check the settings.\u001E I opened the panel. Now checking";
        var boundary = builder.IndexOf('\u001E');
        Assert.Equal("I opened the panel.", ChatController.FormatAssistantDisplayText(
            builder, usedTools: true, hasToolBoundary: true, lastToolBoundary: boundary,
            previousText: "Let me check the settings."));
    }

    [Fact]
    public void NormalizeDashCharacters_ReplacesEmAndEnDashes()
    {
        Assert.Equal("098abc - the key was shared earlier.",
            ChatController.NormalizeDashCharacters("098abc \u2014 the key was shared earlier."));
        Assert.Equal("1-2", ChatController.NormalizeDashCharacters("1\u20132"));
        Assert.Equal("", ChatController.NormalizeDashCharacters(null));
    }

    [Fact]
    public void RememberedTaskTab_SurvivesFreshTaskBoundaries_AndIsClearedByClear()
    {
        try
        {
            PcTools.ForgetLastOpenedTaskTab();
            var reference = new PcTools.TaskTabReference(
                new IntPtr(1234),
                "firefox",
                new[] { 42, 7, 3 },
                new Uri("https://example.test/watch"),
                "Example video");
            PcTools.RememberLastOpenedTaskTabForTests(reference);

            Assert.True(PcTools.HasLastOpenedTaskTab);

            // A fresh task starts without a live task tab, so the remembered earlier tab
            // survives the boundary and stays available for an exact-tab close follow-up.
            PcTools.BeginAgentTask(continuing: false);
            var kept = PcTools.LastOpenedTaskTab;
            Assert.NotNull(kept);
            Assert.Equal(reference.WindowHandle, kept!.WindowHandle);
            Assert.Equal(reference.ProcessName, kept.ProcessName);
            Assert.Equal(reference.RuntimeId, kept.RuntimeId);
            Assert.Equal(reference.Uri, kept.Uri);

            PcTools.BeginAgentTask(continuing: true);
            Assert.Equal(reference.WindowHandle, PcTools.LastOpenedTaskTab!.WindowHandle);

            using var server = new EngineServerManager();
            var controller = CreateController(server);
            controller.Clear();
            Assert.False(PcTools.HasLastOpenedTaskTab);
            Assert.Null(PcTools.LastOpenedTaskTab);
        }
        finally
        {
            PcTools.ForgetLastOpenedTaskTab();
        }
    }

    [Fact]
    public void UnrelatedMessage_ClearsFailedTaskContinuationState()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        var plan = new ChatController.PlanCarry(
            "Play Mushoku Tensei episode 1",
            new List<string> { "Find the bookmark", "Open the site", "Start episode 1" },
            new Dictionary<int, string> { [1] = "done", [2] = "in_progress" },
            new Dictionary<int, string> { [1] = "Bookmark listed" });
        controller.RememberContinuation("Summary of the previous unfinished attempt", plan);

        Assert.True(controller.HasContinuationState);
        Assert.False(controller.PrepareContinuationForSend("what is my secret key?"));
        Assert.False(controller.HasContinuationState);
        Assert.Null(controller.ContinuationSummary);
        Assert.Null(controller.CarriedPlan);

        // Same for a short follow-up unrelated to the failed task ("close the tabs...").
        controller.RememberContinuation("Summary of the previous unfinished attempt", plan);
        Assert.False(controller.PrepareContinuationForSend("close the tabs you opened"));
        Assert.False(controller.HasContinuationState);
        Assert.Null(controller.ContinuationSummary);
        Assert.Null(controller.CarriedPlan);
    }

    [Fact]
    public void ExplicitContinuation_KeepsFailedTaskStateForTheResume()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        var plan = new ChatController.PlanCarry(
            "Play Mushoku Tensei episode 1",
            new List<string> { "Find the bookmark" },
            new Dictionary<int, string> { [1] = "done" },
            new Dictionary<int, string>());
        controller.RememberContinuation("Summary of the previous unfinished attempt", plan);

        Assert.True(controller.PrepareContinuationForSend("continue"));
        Assert.True(controller.HasContinuationState);
        Assert.Equal("Summary of the previous unfinished attempt", controller.ContinuationSummary);
        Assert.NotNull(controller.CarriedPlan);
        Assert.True(ChatController.LooksLikeContinuation("try again"));
        Assert.False(ChatController.LooksLikeContinuation("close the tabs you opened"));
    }

    private static ChatController CreateController(SettingsService settingsService, EngineServerManager server) =>
        new(
            settingsService,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });
}
