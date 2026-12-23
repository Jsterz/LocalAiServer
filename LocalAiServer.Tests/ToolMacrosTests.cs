using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class ToolMacrosTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeLauncher : IMacroLauncher
    {
        public List<(string Target, string? Arguments)> Calls { get; } = new();
        public string Result { get; set; } = "Launched ok.";

        public string Launch(string target, string? arguments)
        {
            Calls.Add((target, arguments));
            return Result;
        }
    }

    private sealed class FakeClipboard : IMacroClipboard
    {
        public string? Text { get; set; }
        public int SetCalls { get; private set; }

        public string? GetText() => Text;

        public void SetText(string text)
        {
            SetCalls++;
            Text = text;
        }
    }

    private sealed class FakeScheduler : IMacroScheduler
    {
        public List<ReminderRecord> Created { get; } = new();
        public List<ReminderRecord> Deleted { get; } = new();
        public Exception? DeleteError { get; set; }

        public Task CreateReminderTaskAsync(ReminderRecord reminder, CancellationToken cancellationToken)
        {
            Created.Add(reminder);
            return Task.CompletedTask;
        }

        public Task DeleteReminderTaskAsync(ReminderRecord reminder, CancellationToken cancellationToken)
        {
            if (DeleteError is not null) throw DeleteError;
            Deleted.Add(reminder);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeOpener
    {
        public List<string> Urls { get; } = new();
        public ToolResult Result { get; set; } = new("Opened page (address verified).");
        public string? Region { get; set; } = "monitor-1";

        public Task<MacroOpenOutcome> OpenAsync(string url, CancellationToken cancellationToken)
        {
            Urls.Add(url);
            return Task.FromResult(new MacroOpenOutcome(Result, Region));
        }
    }

    private sealed class ContextBuilder
    {
        public List<string> Logs { get; } = new();
        public FakeOpener Opener { get; } = new();
        public FakeLauncher Launcher { get; } = new();
        public FakeClipboard Clipboard { get; } = new();
        public FakeScheduler Scheduler { get; } = new();
        public List<MacroBookmark> Bookmarks { get; } = new();
        public List<MacroHistoryEntry> History { get; } = new();
        public Func<string, CancellationToken, Task<IReadOnlyList<MacroSearchResult>>> Search { get; set; } =
            (_, _) => Task.FromResult<IReadOnlyList<MacroSearchResult>>(Array.Empty<MacroSearchResult>());
        public Func<string, CancellationToken, Task<string>> Fetch { get; set; } =
            (_, _) => Task.FromResult("Content of page:\n\nDefault excerpt.");
        public DateTimeOffset NowLocal { get; set; } = FixedNow;
        public string? ReminderPath { get; set; }
        public string PageHistory { get; set; } = "";
        public Func<string>? NextId { get; set; }
        public string DownloadsFolder { get; set; } = "C:\\Users\\Test\\Downloads";
        public string UserProfileFolder { get; set; } = "C:\\Users\\Test";
        public List<(string? Region, ToolResult Result)> RememberedRegions { get; } = new();

        public MacroContext Build()
        {
            var reminderPath = ReminderPath ?? Path.Combine(Path.GetTempPath(), "LocalAiServerTests", Guid.NewGuid().ToString("N") + ".json");
            var now = NowLocal;
            return new MacroContext
            {
                Log = line => Logs.Add(line),
                NowLocal = () => now,
                OpenUrlAsync = Opener.OpenAsync,
                RememberRegion = (region, result) => RememberedRegions.Add((region, result)),
                PageHistoryNote = () => PageHistory,
                ListBookmarks = () => Bookmarks,
                ReadHistory = () => History,
                SearchAsync = Search,
                FetchAsync = Fetch,
                Launcher = Launcher,
                Clipboard = Clipboard,
                Scheduler = Scheduler,
                ReminderStorePath = reminderPath,
                NewReminderId = NextId ?? (() => "r-test"),
                DownloadsFolder = DownloadsFolder,
                UserProfileFolder = UserProfileFolder
            };
        }
    }

    private static Task<ToolResult> Run(string name, string json, ContextBuilder builder) =>
        ToolMacros.ExecuteJsonAsync(name, json, builder.Build(), CancellationToken.None);

    // ---------------------------------------------------------------------
    // Catalog / metadata
    // ---------------------------------------------------------------------

    [Fact]
    public void Catalog_RegistersRequiredMacros_WithSnakeCaseNamesAndAlias()
    {
        var expected = new[]
        {
            "open_bookmark", "open_history", "play_playlist", "search_and_open", "news_brief",
            "open_settings_page", "reminder_create", "reminder_list", "reminder_delete",
            "clipboard_copy", "clipboard_read", "notification_show"
        };
        var names = ToolMacros.All.Select(m => m.Name).ToList();
        foreach (var name in expected) Assert.Contains(name, names);

        Assert.All(ToolMacros.All, macro =>
        {
            Assert.Matches("^[a-z][a-z0-9_]*$", macro.Name);
            Assert.False(string.IsNullOrWhiteSpace(macro.Summary));
            Assert.False(string.IsNullOrWhiteSpace(macro.ArgumentsSchema));
            Assert.True(macro.ReadOnly != macro.Mutating, macro.Name + " must be either read-only or mutating");
        });

        Assert.True(ToolMacros.TryGet("play_youtube_playlist", out var alias));
        Assert.Equal("play_playlist", alias.Name);
        Assert.Contains("play_youtube_playlist", alias.Aliases);
        Assert.Single(ToolMacros.All, m => m.Name == "play_playlist");

        var catalog = ToolMacros.CatalogText();
        foreach (var macro in ToolMacros.All)
        {
            Assert.Contains(macro.Name, catalog);
            Assert.Contains(macro.Summary, catalog);
            Assert.Contains(macro.ArgumentsSchema, catalog);
        }
    }

    [Fact]
    public void ConfirmationMetadata_MatchesPolicy()
    {
        MacroDefinition Get(string name)
        {
            Assert.True(ToolMacros.TryGet(name, out var macro), "missing " + name);
            return macro;
        }

        foreach (var name in new[] { "open_bookmark", "open_history", "play_playlist", "search_and_open", "open_settings_page", "reminder_create", "clipboard_copy" })
        {
            var macro = Get(name);
            Assert.True(macro.Mutating);
            Assert.False(macro.ReadOnly);
            Assert.False(macro.AlwaysAsk);
            Assert.Equal("first-action", macro.ConfirmationPolicy);
        }

        foreach (var name in new[] { "news_brief", "reminder_list", "notification_show" })
        {
            var macro = Get(name);
            Assert.True(macro.ReadOnly);
            Assert.False(macro.Mutating);
            Assert.False(macro.NeedsConfirmationEveryTime);
            Assert.Equal("none", macro.ConfirmationPolicy);
        }

        var delete = Get("reminder_delete");
        Assert.True(delete.Mutating);
        Assert.True(delete.AlwaysAsk);
        Assert.True(delete.NeedsConfirmationEveryTime);
        Assert.Equal("always", delete.ConfirmationPolicy);

        var clipboardRead = Get("clipboard_read");
        Assert.True(clipboardRead.ReadOnly);
        Assert.True(clipboardRead.RequiresConfirmation);
        Assert.False(clipboardRead.AlwaysAsk);
        Assert.True(clipboardRead.NeedsConfirmationEveryTime);
        Assert.Equal("always", clipboardRead.ConfirmationPolicy);

        var lockMacro = Get("lock_workstation");
        Assert.True(lockMacro.AlwaysAsk);
        Assert.True(lockMacro.Mutating);
        Assert.Equal("always", lockMacro.ConfirmationPolicy);
    }

    // ---------------------------------------------------------------------
    // Bookmarks / history
    // ---------------------------------------------------------------------

    [Fact]
    public async Task OpenBookmark_ExactMatch_OpensBestMatch_RemembersRegion_AndAddsPageHistory()
    {
        var builder = new ContextBuilder
        {
            PageHistory = "Task page history (oldest first): #1 Anime Playlist"
        };
        builder.Bookmarks.Add(new MacroBookmark("Media", "Anime Playlist", "https://www.youtube.com/playlist?list=PLANIME"));
        builder.Bookmarks.Add(new MacroBookmark("Media", "Anime Songs", "https://example.com/anime-songs"));
        builder.Opener.Region = "monitor-2";

        var context = builder.Build();
        var result = await ToolMacros.ExecuteJsonAsync("open_bookmark", "{\"query\":\"Anime Playlist\"}", context, CancellationToken.None);

        Assert.False(result.Text.StartsWith("Error", StringComparison.Ordinal), result.Text);
        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PLANIME" }, builder.Opener.Urls);
        Assert.Contains("https://www.youtube.com/playlist?list=PLANIME", result.Text);
        Assert.Contains("Task page history", result.Text);
        Assert.True(result.Text.IndexOf("Task page history", StringComparison.Ordinal) <
                    result.Text.IndexOf("Opening bookmark", StringComparison.Ordinal));
        Assert.Equal("monitor-2", context.LastRegion);
        Assert.Single(builder.RememberedRegions);
        Assert.Equal("monitor-2", builder.RememberedRegions[0].Region);
    }

    [Fact]
    public async Task OpenBookmark_AmbiguousTokenMatch_ReturnsCandidatesWithoutOpening()
    {
        var builder = new ContextBuilder();
        builder.Bookmarks.Add(new MacroBookmark("Media", "Anime Playlist", "https://www.youtube.com/playlist?list=PL1"));
        builder.Bookmarks.Add(new MacroBookmark("Media", "Anime Songs", "https://example.com/anime-songs"));

        var result = await Run("open_bookmark", "{\"query\":\"anime\"}", builder);

        Assert.Empty(builder.Opener.Urls);
        Assert.Contains("Ambiguous bookmark matches", result.Text);
        Assert.Contains("https://www.youtube.com/playlist?list=PL1", result.Text);
        Assert.Contains("https://example.com/anime-songs", result.Text);
        Assert.Contains("Not opened", result.Text);
        Assert.Contains("anime", result.Text.ToLowerInvariant());
    }

    [Fact]
    public async Task OpenBookmark_OpenFalse_DoesNotOpen_AndNonHttpBookmarksAreIgnored()
    {
        var builder = new ContextBuilder();
        builder.Bookmarks.Add(new MacroBookmark("Media", "Anime Playlist", "https://www.youtube.com/playlist?list=PL1"));

        var listed = await Run("open_bookmark", "{\"query\":\"anime\",\"open\":false}", builder);
        Assert.Empty(builder.Opener.Urls);
        Assert.Contains("Bookmark matches", listed.Text);
        Assert.Contains("open=false", listed.Text);

        var bad = new ContextBuilder();
        bad.Bookmarks.Add(new MacroBookmark("Bad", "Cool Site", "javascript:alert(1)"));
        var none = await Run("open_bookmark", "{\"query\":\"cool\"}", bad);
        Assert.Empty(bad.Opener.Urls);
        Assert.Contains("No bookmarks match", none.Text);
    }

    [Fact]
    public async Task OpenBookmark_MissingQuery_ReturnsActionableErrorWithoutThrow()
    {
        var builder = new ContextBuilder();
        var result = await Run("open_bookmark", "{}", builder);
        Assert.StartsWith("Error:", result.Text);
        Assert.Contains("query", result.Text);
        Assert.Empty(builder.Opener.Urls);
    }

    [Fact]
    public async Task OpenHistory_MediaOnlyFilters_AndAmbiguityDoesNotOpen()
    {
        var builder = new ContextBuilder { NowLocal = FixedNow };
        builder.History.Add(new MacroHistoryEntry("Firefox", "Anime Playlist", "https://www.youtube.com/playlist?list=PL1", FixedNow.AddHours(-2), 4));
        builder.History.Add(new MacroHistoryEntry("Firefox", "Anime forum", "https://example.com/anime", FixedNow.AddHours(-1), 2));

        var ambiguous = await Run("open_history", "{\"query\":\"anime\"}", builder);
        Assert.Empty(builder.Opener.Urls);
        Assert.Contains("Ambiguous history matches", ambiguous.Text);
        Assert.Contains("https://example.com/anime", ambiguous.Text);

        var media = await Run("open_history", "{\"query\":\"anime\",\"media_only\":true}", builder);
        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PL1" }, builder.Opener.Urls);
        Assert.Contains("youtube.com", media.Text);

        var listed = await Run("open_history", "{\"query\":\"anime\",\"open\":false}", builder);
        Assert.Contains("History matches", listed.Text);
        Assert.Contains("open=false", listed.Text);
        Assert.Single(builder.Opener.Urls);
    }

    // ---------------------------------------------------------------------
    // Playlist
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlayPlaylist_ResolvesFromBookmarks_OpensAndVerifies()
    {
        var builder = new ContextBuilder();
        builder.Bookmarks.Add(new MacroBookmark("Music", "Anime Playlist", "https://www.youtube.com/playlist?list=PLANIME"));
        builder.Bookmarks.Add(new MacroBookmark("Music", "Cooking Playlist", "https://www.youtube.com/playlist?list=PLCOOK"));
        builder.Opener.Result = new ToolResult("Opened page.", AddressMatch: false);

        var result = await Run("play_playlist", "{\"name\":\"anime\"}", builder);

        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PLANIME" }, builder.Opener.Urls);
        Assert.Contains("https://www.youtube.com/playlist?list=PLANIME", result.Text);
        Assert.Contains("did not confirm", result.Text);
    }

    [Fact]
    public async Task PlayPlaylist_ResolvesFromHistory_AndAliasUsesCanonicalLogName()
    {
        var builder = new ContextBuilder { NowLocal = FixedNow };
        builder.History.Add(new MacroHistoryEntry("Chrome", "Disney Songs", "https://www.youtube.com/playlist?list=PLDISNEY", FixedNow.AddDays(-1), 7));
        builder.History.Add(new MacroHistoryEntry("Chrome", "Disney video", "https://www.youtube.com/watch?v=xyz", FixedNow.AddDays(-2), 3));

        var result = await Run("play_youtube_playlist", "{\"name\":\"disney\"}", builder);

        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PLDISNEY" }, builder.Opener.Urls);
        Assert.Contains("playlist?list=PLDISNEY", result.Text);
        Assert.Single(builder.Logs);
        Assert.StartsWith("[app] macro play_playlist: ", builder.Logs[0]);
    }

    [Fact]
    public async Task PlayPlaylist_ExplicitUrl_RejectsNonHttpAndNonPlaylist_AndOpensPlaylistShape()
    {
        var nonHttp = new ContextBuilder();
        var bad = await Run("play_playlist", "{\"name\":\"x\",\"url\":\"javascript:alert(1)\"}", nonHttp);
        Assert.StartsWith("Error:", bad.Text);
        Assert.Contains("http", bad.Text);
        Assert.Empty(nonHttp.Opener.Urls);

        var notPlaylist = new ContextBuilder();
        var wrong = await Run("play_playlist", "{\"name\":\"x\",\"url\":\"https://www.youtube.com/watch?v=abc\"}", notPlaylist);
        Assert.StartsWith("Error:", wrong.Text);
        Assert.Contains("playlist", wrong.Text);
        Assert.Empty(notPlaylist.Opener.Urls);

        var ok = new ContextBuilder();
        var opened = await Run("play_playlist", "{\"name\":\"x\",\"url\":\"https://www.youtube.com/playlist?list=PLOK\"}", ok);
        Assert.False(opened.Text.StartsWith("Error", StringComparison.Ordinal), opened.Text);
        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PLOK" }, ok.Opener.Urls);
    }

    [Fact]
    public async Task PlayPlaylist_AmbiguousCandidates_DoesNotOpen()
    {
        var builder = new ContextBuilder();
        builder.Bookmarks.Add(new MacroBookmark("Music", "Anime One", "https://www.youtube.com/playlist?list=PL1"));
        builder.Bookmarks.Add(new MacroBookmark("Music", "Anime Two", "https://www.youtube.com/playlist?list=PL2"));

        var result = await Run("play_playlist", "{\"name\":\"anime\"}", builder);

        Assert.Empty(builder.Opener.Urls);
        Assert.Contains("Ambiguous playlist matches", result.Text);
        Assert.Contains("PL1", result.Text);
        Assert.Contains("PL2", result.Text);
    }

    [Fact]
    public async Task PlayPlaylist_TellsModelToStartPlaybackAndVerify()
    {
        var builder = new ContextBuilder();
        builder.Bookmarks.Add(new MacroBookmark("Music", "Anime", "https://www.youtube.com/playlist?list=PLANIME"));

        var result = await Run("play_playlist", "{\"name\":\"anime\"}", builder);

        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PLANIME" }, builder.Opener.Urls);
        Assert.Contains("playback has not started", result.Text);
        Assert.Contains("Do not stop after opening the page", result.Text);
    }

    [Theory]
    [InlineData("anime playlist")]
    [InlineData("anime")]
    public async Task PlayPlaylist_GenericPlaylistWordIgnored_OpensExactTitleMatch(string requestName)
    {
        var builder = new ContextBuilder { NowLocal = FixedNow };
        builder.History.Add(new MacroHistoryEntry("Chrome", "Cooking - YouTube", "https://www.youtube.com/playlist?list=PLCOOK", FixedNow.AddHours(-1), 9));
        builder.History.Add(new MacroHistoryEntry("Chrome", "Anime - YouTube", "https://www.youtube.com/playlist?list=PLANIME", FixedNow.AddDays(-2), 3));
        builder.History.Add(new MacroHistoryEntry("Chrome", "Anime Openings - YouTube", "https://www.youtube.com/playlist?list=PLOPEN", FixedNow.AddDays(-1), 5));

        var result = await Run("play_playlist", $"{{\"name\":\"{requestName}\",\"site\":\"youtube\"}}", builder);

        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PLANIME" }, builder.Opener.Urls);
        Assert.Contains("PLANIME", result.Text);
    }

    [Fact]
    public async Task PlayPlaylist_SiteWideRequest_OpensMostRecentPlaylist()
    {
        var builder = new ContextBuilder { NowLocal = FixedNow };
        builder.History.Add(new MacroHistoryEntry("Chrome", "Older - YouTube", "https://www.youtube.com/playlist?list=PLOLD", FixedNow.AddDays(-3), 10));
        builder.History.Add(new MacroHistoryEntry("Chrome", "Newer - YouTube", "https://www.youtube.com/playlist?list=PLNEW", FixedNow.AddHours(-2), 1));

        var result = await Run("play_playlist", "{\"name\":\"play my youtube playlist\",\"site\":\"youtube\"}", builder);

        Assert.Equal(new[] { "https://www.youtube.com/playlist?list=PLNEW" }, builder.Opener.Urls);
        Assert.Contains("PLNEW", result.Text);
    }

    [Fact]
    public async Task PlayPlaylist_SiteWideRequest_WithTiedRecency_StaysAmbiguous()
    {
        var builder = new ContextBuilder { NowLocal = FixedNow };
        builder.Bookmarks.Add(new MacroBookmark("Music", "First - YouTube", "https://www.youtube.com/playlist?list=PL1"));
        builder.Bookmarks.Add(new MacroBookmark("Music", "Second - YouTube", "https://www.youtube.com/playlist?list=PL2"));

        var result = await Run("play_playlist", "{\"name\":\"youtube playlist\"}", builder);

        Assert.Empty(builder.Opener.Urls);
        Assert.Contains("Ambiguous playlist matches", result.Text);
    }

    // ---------------------------------------------------------------------
    // Search / news / settings
    // ---------------------------------------------------------------------

    [Fact]
    public void SearchParser_ParsesWebToolsFormat()
    {
        const string text =
            "Web search results for \"test\":\n\n" +
            "1. First Result\n   https://example.com/one\n   First snippet here\n\n" +
            "2. Second Result\n   https://example.org/two\n   Second snippet";
        var parsed = MacroSearch.ParseResults(text);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("First Result", parsed[0].Title);
        Assert.Equal("https://example.com/one", parsed[0].Url);
        Assert.Equal("First snippet here", parsed[0].Snippet);
        Assert.Equal("Second Result", parsed[1].Title);
        Assert.Equal("https://example.org/two", parsed[1].Url);
    }

    [Fact]
    public async Task SearchAndOpen_PicksTopLogicalResult_FiltersSite_AndReturnsCandidates()
    {
        var builder = new ContextBuilder
        {
            Search = (_, _) => Task.FromResult<IReadOnlyList<MacroSearchResult>>(new[]
            {
                new MacroSearchResult("Ad", "https://duckduckgo.com/y.js?ad=1", ""),
                new MacroSearchResult("Bad scheme", "javascript:alert(1)", ""),
                new MacroSearchResult("Random page", "https://example.com/random", ""),
                new MacroSearchResult("Anime - YouTube", "https://www.youtube.com/watch?v=123", "")
            })
        };

        var result = await Run("search_and_open", "{\"query\":\"anime\",\"site\":\"youtube\"}", builder);

        Assert.Equal(new[] { "https://www.youtube.com/watch?v=123" }, builder.Opener.Urls);
        Assert.Contains("https://www.youtube.com/watch?v=123", result.Text);
        Assert.Contains("(chosen)", result.Text);
        Assert.DoesNotContain("y.js", result.Text);
    }

    [Fact]
    public async Task NewsBrief_ReturnsCompactExcerpts_WithoutOpening_AndClampsCount()
    {
        var fetched = new List<string>();
        var builder = new ContextBuilder
        {
            Search = (_, _) => Task.FromResult<IReadOnlyList<MacroSearchResult>>(new[]
            {
                new MacroSearchResult("Story A", "https://news.example/a", "snippet a"),
                new MacroSearchResult("Story B", "https://news.example/b", "snippet b"),
                new MacroSearchResult("Story C", "https://news.example/c", "snippet c"),
                new MacroSearchResult("Ad", "https://duckduckgo.com/y.js?x=1", "ad")
            })
        };
        builder.Fetch = (url, _) =>
        {
            fetched.Add(url);
            if (url.EndsWith("/a", StringComparison.Ordinal))
            {
                return Task.FromResult("Content of https://news.example/a:\n\n  First   line\n  " + new string('x', 900));
            }
            return Task.FromResult("Error: page is not text content.");
        };

        var result = await Run("news_brief", "{\"topic\":\"tech\",\"count\":2}", builder);

        Assert.Empty(builder.Opener.Urls);
        Assert.Equal(new[] { "https://news.example/a", "https://news.example/b" }, fetched);
        Assert.Contains("https://news.example/a", result.Text);
        Assert.Contains("https://news.example/b", result.Text);
        Assert.DoesNotContain("https://news.example/c", result.Text);
        Assert.Contains("First line x", result.Text);
        Assert.DoesNotContain("First   line", result.Text);
        Assert.Contains("…", result.Text);
        Assert.Contains("Fetch unavailable", result.Text);

        var clamped = await Run("news_brief", "{\"topic\":\"tech\",\"count\":99}", builder);
        Assert.Equal(5, fetched.Count);
        Assert.Equal(1, fetched.Count(u => u == "https://news.example/c"));
        Assert.Contains("https://news.example/c", clamped.Text);
    }

    [Fact]
    public async Task OpenSettingsPage_MapsAllSafePages_AndRejectsUnknown()
    {
        var expected = new Dictionary<string, string>
        {
            ["display"] = "ms-settings:display",
            ["sound"] = "ms-settings:sound",
            ["bluetooth"] = "ms-settings:bluetooth",
            ["network"] = "ms-settings:network",
            ["notifications"] = "ms-settings:notifications",
            ["apps"] = "ms-settings:appsfeatures",
            ["about"] = "ms-settings:about",
            ["windows_update"] = "ms-settings:windowsupdate",
            ["privacy"] = "ms-settings:privacy",
            ["time_language"] = "ms-settings:time-language"
        };

        foreach (var pair in expected)
        {
            var builder = new ContextBuilder();
            var result = await Run("open_settings_page", $"{{\"page\":\"{pair.Key}\"}}", builder);
            Assert.False(result.Text.StartsWith("Error", StringComparison.Ordinal), result.Text);
            Assert.Single(builder.Launcher.Calls);
            Assert.Equal(pair.Value, builder.Launcher.Calls[0].Target);
        }

        var bad = new ContextBuilder();
        var rejected = await Run("open_settings_page", "{\"page\":\"registry_editor\"}", bad);
        Assert.StartsWith("Error:", rejected.Text);
        Assert.Contains("Valid pages", rejected.Text);
        Assert.Empty(bad.Launcher.Calls);
    }

    // ---------------------------------------------------------------------
    // Reminders
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ReminderCreate_List_Delete_RoundTrip_WithInjectedClockAndScheduler()
    {
        using var dir = new TestDirectory();
        var path = Path.Combine(dir.Path, "Reminders", "reminders.json");
        var ids = new Queue<string>(new[] { "r-first", "r-second" });
        var builder = new ContextBuilder { NowLocal = FixedNow, ReminderPath = path, NextId = () => ids.Dequeue() };

        var created = await Run("reminder_create", "{\"title\":\"Call mom\",\"in_minutes\":60,\"note\":\"bring cake\"}", builder);
        Assert.False(created.Text.StartsWith("Error", StringComparison.Ordinal), created.Text);
        Assert.Contains("r-first", created.Text);
        Assert.Contains("2026-12-24 13:00", created.Text);
        Assert.Single(builder.Scheduler.Created);
        Assert.Equal(FixedNow.AddMinutes(60), builder.Scheduler.Created[0].AtLocal);
        Assert.Equal("LocalAiServer_Reminder_r-first", builder.Scheduler.Created[0].TaskName);
        Assert.True(File.Exists(path));

        var createdSecond = await Run("reminder_create", "{\"title\":\"Earlier\",\"in_minutes\":30}", builder);
        Assert.False(createdSecond.Text.StartsWith("Error", StringComparison.Ordinal), createdSecond.Text);

        var listed = await Run("reminder_list", "{}", builder);
        Assert.Contains("Pending reminders (2)", listed.Text);
        var firstIndex = listed.Text.IndexOf("r-second", StringComparison.Ordinal);
        var secondIndex = listed.Text.IndexOf("r-first", StringComparison.Ordinal);
        Assert.True(firstIndex >= 0 && secondIndex > firstIndex, listed.Text);
        Assert.Contains("Call mom", listed.Text);
        Assert.DoesNotContain("bring cake", builder.Logs[0]);

        var delete = await Run("reminder_delete", "{\"id\":\"r-first\"}", builder);
        Assert.Contains("Reminder r-first deleted", delete.Text);
        Assert.Single(builder.Scheduler.Deleted);
        Assert.Equal("r-first", builder.Scheduler.Deleted[0].Id);

        var listedAfter = await Run("reminder_list", "{}", builder);
        Assert.Contains("Pending reminders (1)", listedAfter.Text);
        Assert.DoesNotContain("r-first", listedAfter.Text);

        var missing = await Run("reminder_delete", "{\"id\":\"r-first\"}", builder);
        Assert.Contains("No reminder found", missing.Text);

        Assert.All(builder.Logs, line => Assert.StartsWith("[app] macro ", line));
        Assert.Contains(builder.Logs, line => line.StartsWith("[app] macro reminder_create: created r-first", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReminderCreate_At_AcceptsFuture_RejectsPast()
    {
        using var dir = new TestDirectory();
        var builder = new ContextBuilder
        {
            NowLocal = FixedNow,
            ReminderPath = Path.Combine(dir.Path, "reminders.json"),
            NextId = () => "r-at"
        };

        var future = await Run("reminder_create", "{\"title\":\"Future\",\"at\":\"2030-01-01T10:30\"}", builder);
        Assert.False(future.Text.StartsWith("Error", StringComparison.Ordinal), future.Text);
        Assert.Contains("2030-01-01 10:30", future.Text);
        Assert.Contains("r-at", future.Text);

        var past = await Run("reminder_create", "{\"title\":\"Past\",\"at\":\"2020-01-01T10:30\"}", builder);
        Assert.StartsWith("Error:", past.Text);
        Assert.Contains("future", past.Text.ToLowerInvariant());

        var malformed = await Run("reminder_create", "{\"title\":\"Bad\",\"at\":\"not-a-date\"}", builder);
        Assert.StartsWith("Error:", malformed.Text);
        Assert.Contains("ISO local datetime", malformed.Text);
        Assert.Single(builder.Scheduler.Created);
    }

    [Fact]
    public async Task ReminderCreate_At_WithExplicitUtcOffset_NormalizesToLocalWallClock()
    {
        using var dir = new TestDirectory();
        var builder = new ContextBuilder
        {
            NowLocal = FixedNow,
            ReminderPath = Path.Combine(dir.Path, "reminders.json"),
            NextId = () => "r-utc"
        };

        var result = await Run("reminder_create", "{\"title\":\"Utc\",\"at\":\"2030-01-01T10:30:00Z\"}", builder);
        Assert.False(result.Text.StartsWith("Error", StringComparison.Ordinal), result.Text);
        var expected = DateTimeOffset.Parse("2030-01-01T10:30:00Z", System.Globalization.CultureInfo.InvariantCulture).ToLocalTime();
        Assert.Single(builder.Scheduler.Created);
        Assert.Equal(expected, builder.Scheduler.Created[0].AtLocal);
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(expected), builder.Scheduler.Created[0].AtLocal.Offset);
    }

    [Fact]
    public async Task ReminderCreate_Validation_RequiresExactlyOneTimeArgument_AndPositiveMinutes()
    {
        using var dir = new TestDirectory();
        var builder = new ContextBuilder { NowLocal = FixedNow, ReminderPath = Path.Combine(dir.Path, "reminders.json") };

        foreach (var json in new[]
                 {
                     "{\"title\":\"x\"}",
                     "{\"title\":\"x\",\"at\":\"2030-01-01T10:00\",\"in_minutes\":5}",
                     "{\"title\":\"x\",\"in_minutes\":0}",
                     "{\"title\":\"x\",\"in_minutes\":-5}",
                     "{\"title\":\"x\",\"in_minutes\":999999999}",
                     "{\"in_minutes\":5}"
                 })
        {
            var result = await Run("reminder_create", json, builder);
            Assert.StartsWith("Error:", result.Text);
        }
        Assert.Empty(builder.Scheduler.Created);
    }

    [Fact]
    public void Scheduler_Arguments_AreQuotedValidated_AndNeverContainRawContent()
    {
        var record = new ReminderRecord
        {
            Id = "r1",
            TaskName = "LocalAiServer_Reminder_r1",
            Title = "<b>Evil\" & 'calc'</b>",
            Note = "line1\nline2",
            AtLocal = new DateTimeOffset(2026, 12, 24, 9, 5, 0, TimeSpan.Zero)
        };
        var action = WindowsTaskScheduler.BuildActionCommand(record);
        var args = WindowsTaskScheduler.BuildCreateArguments(record.TaskName, record.AtLocal, action);

        Assert.StartsWith("/Create ", args);
        Assert.Contains("/TN \"LocalAiServer_Reminder_r1\"", args);
        Assert.Contains("/SC ONCE", args);
        Assert.Contains("/ST 09:05", args);
        Assert.Contains("/SD 12/24/2026", args);
        Assert.Contains("/TR \"powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand ", args);
        Assert.EndsWith("/F", args);
        Assert.DoesNotContain("Evil", args);
        Assert.DoesNotContain("calc", args);
        Assert.DoesNotContain("\"\"", args);

        var encoded = args.Split("-EncodedCommand ", StringSplitOptions.None)[1].Split(' ')[0].TrimEnd('"');
        var decoded = MacroPowerShell.DecodePowerShell(encoded);
        Assert.Contains("&lt;b&gt;Evil", decoded);
        Assert.DoesNotContain("<b>", decoded);

        var delete = WindowsTaskScheduler.BuildDeleteArguments(record.TaskName);
        Assert.Equal("/Delete /TN \"LocalAiServer_Reminder_r1\" /F", delete);

        Assert.Throws<MacroArgumentException>(() =>
            WindowsTaskScheduler.BuildCreateArguments("LocalAiServer_Reminder_r1\" & calc", record.AtLocal, action));
        Assert.Throws<MacroArgumentException>(() =>
            WindowsTaskScheduler.BuildCreateArguments(record.TaskName, record.AtLocal, "powershell.exe \"quoted\""));
        Assert.Throws<MacroArgumentException>(() => WindowsTaskScheduler.TaskNameFor("bad id; calc"));
        Assert.Throws<MacroArgumentException>(() => WindowsTaskScheduler.TaskNameFor("../escape"));
    }

    [Fact]
    public void NotificationScript_EscapesXmlAndEncodesPowerShellArguments()
    {
        var script = MacroPowerShell.BuildToastScript("<Alert> It's & done", "Line1\nLine2");
        Assert.Contains("&lt;Alert&gt;", script);
        Assert.DoesNotContain("<Alert>", script);
        Assert.Contains("&amp;", script);
        Assert.DoesNotContain("Line1\nLine2", script);

        var args = MacroPowerShell.BuildPowerShellArguments(script);
        Assert.StartsWith("-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand ", args);
        Assert.DoesNotContain("<Alert>", args);
        var encoded = args.Split("-EncodedCommand ")[1];
        Assert.Equal(script, MacroPowerShell.DecodePowerShell(encoded));
    }

    // ---------------------------------------------------------------------
    // Clipboard / notification / optional macros
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ClipboardCopyAndRead_Work_AndNeverLogClipboardContents()
    {
        var builder = new ContextBuilder();
        const string secret = "hunter2-super-secret-copy";

        var copy = await Run("clipboard_copy", "{\"text\":\"hunter2-super-secret-copy\"}", builder);
        Assert.Contains($"Copied {secret.Length} character(s)", copy.Text);
        Assert.Equal(secret, builder.Clipboard.Text);
        Assert.Single(builder.Logs);
        Assert.StartsWith("[app] macro clipboard_copy: copied " + secret.Length + " chars", builder.Logs[0]);
        Assert.DoesNotContain(secret, builder.Logs[0]);
        Assert.DoesNotContain("\n", builder.Logs[0]);

        const string clipboardSecret = "topsecret-token-12345";
        builder.Clipboard.Text = clipboardSecret;
        var read = await Run("clipboard_read", "{}", builder);
        Assert.Contains(clipboardSecret, read.Text);
        Assert.Contains($"Clipboard text ({clipboardSecret.Length} char(s))", read.Text);
        Assert.Equal(2, builder.Logs.Count);
        Assert.StartsWith("[app] macro clipboard_read: read " + clipboardSecret.Length + " chars", builder.Logs[1]);
        Assert.DoesNotContain(clipboardSecret, builder.Logs[1]);

        builder.Clipboard.Text = null;
        var empty = await Run("clipboard_read", "{}", builder);
        Assert.Contains("empty", empty.Text.ToLowerInvariant());
        Assert.Equal("[app] macro clipboard_read: empty", builder.Logs[2]);

        var missing = await Run("clipboard_copy", "{}", builder);
        Assert.StartsWith("Error:", missing.Text);
        Assert.Contains("text", missing.Text);
    }

    [Fact]
    public async Task NotificationShow_UsesEncodedPowerShell_AndLogsConciseSummary()
    {
        var builder = new ContextBuilder();
        var result = await Run("notification_show", "{\"title\":\"<Alert> & ping\",\"message\":\"It's done\"}", builder);

        Assert.False(result.Text.StartsWith("Error", StringComparison.Ordinal), result.Text);
        Assert.Contains("<Alert> & ping", result.Text);
        Assert.Single(builder.Launcher.Calls);
        var call = builder.Launcher.Calls[0];
        Assert.Equal("powershell.exe", call.Target);
        Assert.Contains("-EncodedCommand", call.Arguments);
        Assert.DoesNotContain("<Alert>", call.Arguments);
        var encoded = call.Arguments!.Split("-EncodedCommand ")[1];
        var decoded = MacroPowerShell.DecodePowerShell(encoded);
        Assert.Contains("&lt;Alert&gt; &amp; ping", decoded);
        Assert.Equal("[app] macro notification_show: shown", builder.Logs[0]);
    }

    [Fact]
    public async Task OptionalFolderAndLockMacros_UseLauncher()
    {
        using var dir = new TestDirectory();
        var builder = new ContextBuilder
        {
            DownloadsFolder = dir.Path,
            UserProfileFolder = dir.Path
        };

        var recycle = await Run("open_recycle_bin", "{}", builder);
        Assert.False(recycle.Text.StartsWith("Error", StringComparison.Ordinal));
        Assert.Equal("explorer.exe", builder.Launcher.Calls[0].Target);
        Assert.Equal("shell:RecycleBinFolder", builder.Launcher.Calls[0].Arguments);

        var downloads = await Run("open_downloads_folder", "{}", builder);
        Assert.Contains(dir.Path, downloads.Text);
        Assert.Equal(dir.Path, builder.Launcher.Calls[1].Target);

        var user = await Run("open_user_folder", "{}", builder);
        Assert.Contains(dir.Path, user.Text);
        Assert.Equal(dir.Path, builder.Launcher.Calls[2].Target);

        var lockResult = await Run("lock_workstation", "{}", builder);
        Assert.Contains("lock", lockResult.Text.ToLowerInvariant());
        Assert.Equal("rundll32.exe", builder.Launcher.Calls[3].Target);
        Assert.Equal("user32.dll,LockWorkStation", builder.Launcher.Calls[3].Arguments);
    }

    // ---------------------------------------------------------------------
    // Error handling / logging
    // ---------------------------------------------------------------------

    [Fact]
    public async Task UnknownMacro_AndMalformedJson_ReturnActionableErrorsWithoutThrowing()
    {
        var builder = new ContextBuilder();
        var unknown = await Run("does_not_exist", "{}", builder);
        Assert.StartsWith("Error:", unknown.Text);
        Assert.Contains("unknown macro", unknown.Text);
        Assert.Contains("list_macros", unknown.Text);

        var malformed = await Run("news_brief", "{not-json", builder);
        Assert.StartsWith("Error:", malformed.Text);
        Assert.Contains("valid JSON", malformed.Text);
        Assert.Contains("list_macros", malformed.Text);

        var arrayArgs = await ToolMacros.ExecuteJsonAsync("news_brief", "[1,2]", builder.Build(), CancellationToken.None);
        Assert.StartsWith("Error:", arrayArgs.Text);
        Assert.Contains("JSON object", arrayArgs.Text);

        using var doc = JsonDocument.Parse("[1,2]");
        var nonObject = await ToolMacros.ExecuteAsync("news_brief", doc.RootElement.Clone(), builder.Build(), CancellationToken.None);
        Assert.StartsWith("Error:", nonObject.Text);
        Assert.Contains("JSON object", nonObject.Text);

        Assert.Contains(builder.Logs, line => line == "[app] macro news_brief: error (invalid arguments)");
        Assert.All(builder.Logs, line => Assert.DoesNotContain("\n", line));
    }

    [Fact]
    public async Task MacroLogging_IsOneConciseLinePerExecution_AndExceptionsBecomeErrors()
    {
        var builder = new ContextBuilder();
        builder.Bookmarks.Add(new MacroBookmark("Media", "Anime Playlist", "https://www.youtube.com/playlist?list=PL1"));

        var result = await Run("open_bookmark", "{\"query\":\"Anime Playlist\"}", builder);
        Assert.False(result.Text.StartsWith("Error", StringComparison.Ordinal));
        Assert.Single(builder.Logs);
        Assert.StartsWith("[app] macro open_bookmark: ", builder.Logs[0]);
        Assert.DoesNotContain("\n", builder.Logs[0]);

        var throwing = new ContextBuilder
        {
            Search = (_, _) => throw new InvalidOperationException("search backend exploded")
        };
        var failed = await Run("news_brief", "{\"topic\":\"x\"}", throwing);
        Assert.StartsWith("Error:", failed.Text);
        Assert.Contains("news_brief", failed.Text);
        Assert.Single(throwing.Logs);
        Assert.StartsWith("[app] macro news_brief: failed", throwing.Logs[0]);
    }
}
