using System;
using System.Collections.Generic;
using System.IO;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BrowserPromptContractTests
{
    private static string Hint() => ChatClient.BuildToolHint(new AppSettings(), hasResources: true);
    private static string Tools() => ChatClient.ToolContractsJsonForTests();

    [Fact]
    public void BookmarkWorkflow_RecipesAreRemoved_AndBookmarkSafetyRemains()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.DoesNotContain("call list_bookmarks FIRST", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CANONICAL BOOKMARK-SEARCH WORKFLOW", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("open the chosen bookmark", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("submit ONCE", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("canonical first step ONLY", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BookmarkWorkflow", hint, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("never use the browser's bookmarks sidebar, toolbar or manager", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never click bookmarks in browser chrome", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bookmarks menu", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bookmarks menu", tools, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SiteSearchPlaybookAndResultListRecipes_AreRemoved_WhileSearchSafetyRemains()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.DoesNotContain("SITE SEARCH + RESULT LIST BROWSING", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Run a search ONCE per site", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mouse_move to hover", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("browser_back to return to the results list", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("move to the NEXT bookmarked site", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VERIFIED NO RESULTS", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AUTOMATION/FOCUS FAILURE", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECURITY BLOCK", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visibly playing", hint, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("no key_press 'ctrl+l'", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no type_text with target=\"address_bar\"", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("target=\"page_field\"", hint);
        Assert.Contains("never use the browser address bar", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("changed=false", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("title stability", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never use the address bar", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never use the browser address bar", tools, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CropAndViewWording_MatchesViewIdImplementation()
    {
        var tools = Tools();
        var hint = Hint();

        Assert.Contains("view_id", tools);
        Assert.Contains("REQUIRED view_id", tools);
        Assert.Contains("stale", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("view_id", hint);
        Assert.DoesNotContain("zoom is no longer active", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("omit the crop_* values to aim inside this same zoom", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("omit them to reuse the zoom", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pass the same crop_* values again", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no longer active", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("conflicting crop_* values are rejected", tools, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("older or virtual screenshot", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("over the last screenshot", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("default to that screenshot's monitor when region is omitted", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MUST pass the view_id", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("makes older view_ids stale and they are rejected", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("region alone is not sufficient", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("across the view identified by view_id", hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PcTools_ExposeMouseMoveAndExplicitBrowserHistoryTools()
    {
        var tools = Tools();
        var hint = Hint();

        Assert.Contains("\"name\":\"mouse_move\"", tools);
        Assert.Contains("\"name\":\"browser_back\"", tools);
        Assert.Contains("\"name\":\"browser_forward\"", tools);
        Assert.Contains("REQUIRED view_id", tools);
        Assert.Contains("browser_back", hint);
        Assert.Contains("browser_forward", hint);
        Assert.Contains("mouse_move", hint);
    }

    [Fact]
    public void CandidateListRecipes_AreAbsent()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.DoesNotContain("CANDIDATE LISTS", hint);
        Assert.DoesNotContain("Never assume the list is ordered left-to-right", hint);
        Assert.DoesNotContain("leftmost or first item", hint);
        Assert.DoesNotContain("try the 1st candidate", hint);
        Assert.DoesNotContain("try the 2nd candidate", hint);
        Assert.DoesNotContain("browser_back once to return to the list", hint);
        Assert.DoesNotContain("next untried candidate", hint);
        Assert.DoesNotContain("never assume left-to-right order", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("try the next untried candidate", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALREADY TRIED", tools);
    }

    [Fact]
    public void CandidateSubListScope_IsAdvertised_WithPushAndParentReturn()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("\"scope\"", tools);
        Assert.Contains("push", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("scope='push'", hint);
        Assert.Contains("returns to the parent list", hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TaskPageHistory_ListsTriedPagesInOrderAndMarksRepeats()
    {
        var attempts = new List<PcTools.TaskPageAttempt>
        {
            new(1, "Mushoku Tensei Season 3", "https://hianime.de.com/season-3", 1),
            new(2, "Mushoku Tensei Season 1", "https://hianime.de.com/season-1", 2)
        };

        var text = PcTools.FormatTaskPageAttempts(attempts);

        Assert.StartsWith("Task page history", text);
        Assert.Contains("#1 Mushoku Tensei Season 3", text);
        Assert.Contains("#2 Mushoku Tensei Season 1 (opened 2x - ALREADY TRIED, do not reopen)", text);
        Assert.DoesNotContain("browser_back", text);
        Assert.DoesNotContain("next untried candidate", text);
        Assert.True(text.Length <= 560);

        var many = new List<PcTools.TaskPageAttempt>();
        for (var i = 1; i <= 30; i++)
        {
            many.Add(new PcTools.TaskPageAttempt(i, $"Candidate {i}", $"https://example.test/c/{i}", 1));
        }
        var bounded = PcTools.FormatTaskPageAttempts(many);
        Assert.True(bounded.Length <= 560);
        Assert.Contains("#1 Candidate 1", bounded);
        Assert.Contains("#30 Candidate 30", bounded);

        Assert.Equal("", PcTools.FormatTaskPageAttempts(Array.Empty<PcTools.TaskPageAttempt>()));
    }

    [Fact]
    public void PlaylistRecipes_AndYouTubeDefault_AreAbsent_HistoryToolKeepsMediaSemantics()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("\"name\":\"list_history\"", tools);
        Assert.Contains("media_only", tools);
        Assert.DoesNotContain("YouTube highest", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("playlist sites weighted", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("list_history", hint);
        Assert.DoesNotContain("media_only=true", hint);
        Assert.DoesNotContain("Do not use list_bookmarks for this", hint);
        Assert.DoesNotContain("YouTube are weighted highest", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://www.youtube.com/feed/library", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Default to YouTube", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("default to YouTube", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("play my playlist", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Prefer a direct link", hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WaitCheckLoop_OffersDoNothingOrCheckResult_AndNeverForcesActionOnTimeout()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("WAIT / CHECK LOOP", hint);
        Assert.Contains("DO NOTHING", hint);
        Assert.Contains("CHECK THE TASK RESULT", hint);
        Assert.Contains("timeout is NEVER a reason", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("try a DIFFERENT approach", hint);
        Assert.Contains("EVERY action/pending state", hint);
        Assert.Contains("open_url, click_at, type_text, key_press, mouse_move, scroll_at", hint);
        Assert.Contains("global inactivity timeout", hint);
        Assert.Contains("The DO-NOTHING choice", tools);
        Assert.Contains("click/mouse input, app response", tools);
        Assert.Contains("timeout/timer is running", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("extends by another second", hint, StringComparison.OrdinalIgnoreCase);

        Assert.True(ChatClient.IsDuplicateGuardExempt("wait"));
        var waitCall = new ToolCall("w1", "wait", "{\"seconds\":1}");
        Assert.False(ChatClient.IsProgressCall(waitCall, new ToolResult("Waited 1 seconds."),
            new Dictionary<int, string>()));
    }

    [Fact]
    public void SiteSearchSafety_NeverUsesAddressBar_AndRefusesGuessedRoutes()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("never use the browser address bar", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no key_press 'ctrl+l'", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no type_text with target=\"address_bar\"", hint, StringComparison.OrdinalIgnoreCase);

        Assert.True(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://aniwave.si/search?keyword=konosuba")));
        Assert.True(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://aniwave.si/filter?keyword=konosuba&type=tv&status=all")));
        Assert.True(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://example.test/browse?q=naruto")));
        Assert.False(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://aniwave.si/watch/konosuba-episode-1")));
        Assert.False(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://www.youtube.com/playlist?list=abc")));
        Assert.False(PcTools.LooksLikeSearchOrFilterRoute(new Uri("https://www.youtube.com/watch?v=abc")));
        Assert.Contains("never use the address bar", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never use the browser address bar", tools, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToolLoop_NeverForcesRequiredToolChoice()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "Services", "ChatClient.cs"));

        Assert.DoesNotContain("forceToolNextRound", source);
        Assert.DoesNotContain("\"required\"", source);
        Assert.Contains("tool_choice stays \"auto\"", source);
        Assert.Contains("call wait with 1-2 seconds to extend another second", source);
    }

    [Fact]
    public void AddressBarGuidance_MatchesTypingGuards()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("no key_press 'ctrl+l'", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no type_text with target=\"address_bar\"", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("target=\"page_field\"", hint);
        Assert.Contains("AddressBar focus", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never use the browser address bar", tools, StringComparison.OrdinalIgnoreCase);
        var contractText = tools.Replace("\\u0022", "\"").Replace("\\\"", "\"");
        Assert.Contains("target=\"address_bar\" is refused", contractText);
        Assert.Contains("target=\"page_field\"", contractText);
        Assert.DoesNotContain("for a deliberate web search", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("for a deliberate web search", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("type the query, then press Enter", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("type the query, then press Enter", tools, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MacroGuidance_IsAdvertised_WithListMacrosAndRunMacro()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("\"name\":\"run_macro\"", tools);
        Assert.Contains("\"name\":\"list_macros\"", tools);
        Assert.Contains("list_macros", hint);
        Assert.Contains("run_macro", hint);
        Assert.Contains("open a bookmark or history entry", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("play a playlist", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("news brief", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reminders", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Settings pages", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("play_playlist", hint);
        Assert.Contains("never ask the user for the URL", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("list_history", hint);
    }

    [Fact]
    public void RemovedRecipeStrings_AreAbsentFromPromptAndToolContracts()
    {
        var hint = Hint();
        var tools = Tools();
        var removed = new[]
        {
            "CANONICAL BOOKMARK-SEARCH WORKFLOW",
            "CANDIDATE LISTS",
            "SITE SEARCH + RESULT LIST BROWSING",
            "Default to YouTube",
            "default to YouTube",
            "https://www.youtube.com/feed/library",
            "Prefer a direct link",
            "For requests like 'play my playlist'",
            "call list_bookmarks FIRST",
            "move to the NEXT bookmarked site",
            "next untried candidate",
            "try the 1st candidate",
            "try the 2nd candidate",
            "media_only=true",
            "submit ONCE",
        };
        foreach (var phrase in removed)
        {
            Assert.DoesNotContain(phrase, hint, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(phrase, tools, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void VisionTiers_AreAdvertised_WithOverviewCropAndBlockScanGuidance()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("overview screenshot first", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("screenshot with crop_*", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("chained view_id", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("screenshot_blocks", hint);
        Assert.Contains("own view_id", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never request more blocks than needed", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blocks may be slower", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bounded in pixels/tokens", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"name\":\"screenshot_blocks\"", tools);
        Assert.Contains("overview screenshot first", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"name\":\"screenshot\"", tools);
        Assert.Contains("crop_*", tools);
    }
}
