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
    public void BookmarkWorkflow_IsCanonicalAndHasNoContradictoryBookmarksMenuInstruction()
    {
        var hint = Hint();
        var tools = Tools();

        var list = hint.IndexOf("call list_bookmarks FIRST", StringComparison.Ordinal);
        var open = hint.IndexOf("open the chosen bookmark", StringComparison.Ordinal);
        var freshView = hint.IndexOf("take a fresh screenshot to get a fresh view_id", StringComparison.Ordinal);
        var clickField = hint.IndexOf("click the site's VISIBLE page search field", StringComparison.Ordinal);
        var verifiedFocus = hint.IndexOf("target=\"page_field\"", freshView);
        var submit = hint.IndexOf("submit ONCE", StringComparison.Ordinal);
        var results = hint.IndexOf("verify the site's results state", StringComparison.Ordinal);

        Assert.True(list >= 0 && open > list && freshView > open && clickField > freshView &&
                    verifiedFocus > clickField && submit > verifiedFocus && results > submit,
            $"canonical workflow order missing: {list},{open},{freshView},{clickField},{verifiedFocus},{submit},{results}");

        Assert.DoesNotContain("open the bookmarks menu/folder", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("open the bookmarks menu/folder", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bookmarks menu", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bookmarks menu", tools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FIRST read the whole bookmarks list", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never use the browser's bookmarks sidebar, toolbar or manager", hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SiteSearchUsesVisibleUi_NoInventedFilterRoutes_AndCategoryDistinctions()
    {
        var hint = Hint();

        Assert.Contains("Use the site's visible search UI rather than inventing /filter?keyword=... routes",
            hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("only follow a URL pattern actually observed", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VERIFIED NO RESULTS", hint);
        Assert.Contains("AUTOMATION/FOCUS FAILURE", hint);
        Assert.Contains("SITE ERROR", hint);
        Assert.Contains("SECURITY BLOCK", hint);
        Assert.Contains("search was NOT performed", hint);
        Assert.Contains("in_progress/incomplete", hint);
        Assert.Contains("visibly playing", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("changed=false", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("title stability", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Observations for recovery", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("retained until target-specific evidence exists", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Bound repeated focus/click correction", hint, StringComparison.OrdinalIgnoreCase);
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

        // Prompt coordinate wording matches view_id enforcement (no old "last screenshot" /
        // "older or virtual screenshot" / region-only aiming advice).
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
    public void CandidateLists_AreTriedInOrderWithBackNavigationNotByPosition()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("CANDIDATE LISTS", hint);
        Assert.Contains("Never assume the list is ordered left-to-right", hint);
        Assert.Contains("leftmost or first item", hint);
        Assert.Contains("try the 1st candidate", hint);
        Assert.Contains("try the 2nd candidate", hint);
        Assert.Contains("browser_back once to return to the list", hint);
        Assert.Contains("next untried candidate", hint);
        Assert.Contains("ALREADY TRIED", hint);
        Assert.Contains("never click an already tried candidate again", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never assume left-to-right order", tools, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ALREADY TRIED", tools);
        Assert.Contains("try the next untried candidate", tools, StringComparison.OrdinalIgnoreCase);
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
        Assert.Contains("browser_back", text);
        Assert.Contains("next untried candidate", text);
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
    public void PlaylistRequests_CheckHistoryWithYouTubeWeightedHighest_NotBookmarksFirst()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("\"name\":\"list_history\"", tools);
        Assert.Contains("media_only", tools);
        Assert.Contains("YouTube highest", tools);
        Assert.Contains("list_history", hint);
        Assert.Contains("media_only=true", hint);
        Assert.Contains("Do not use list_bookmarks for this", hint);
        Assert.Contains("YouTube are weighted highest", hint);
        Assert.Contains("https://www.youtube.com/feed/library", hint);
        Assert.Contains("CANONICAL BOOKMARK-SEARCH WORKFLOW (only when the user explicitly asks for a bookmark", hint);
        Assert.Contains("list_history", Tools());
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

        // Repeated waiting is allowed (duplicate guard exempt) and does not reset the task
        // timeout: waiting for the full global timeout stops the whole request.
        Assert.True(ChatClient.IsDuplicateGuardExempt("wait"));
        var waitCall = new ToolCall("w1", "wait", "{\"seconds\":1}");
        Assert.False(ChatClient.IsProgressCall(waitCall, new ToolResult("Waited 1 seconds."),
            new Dictionary<int, string>()));
    }

    [Fact]
    public void SiteSearchLoop_NeverUsesAddressBar_AndRefusesRepeatedSiteSearchesAndGuessedRoutes()
    {
        var hint = Hint();
        var tools = Tools();

        Assert.Contains("SITE SEARCH + RESULT LIST BROWSING", hint);
        Assert.Contains("Never use the browser address bar", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no key_press 'ctrl+l'", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no type_text with target=\"address_bar\"", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Run a search ONCE per site", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mouse_move to hover", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("browser_back to return to the results list", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("move to the NEXT bookmarked site", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("repeating the same search or spamming searches on the same site is refused", hint);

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
}
