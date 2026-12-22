using System;
using System.Collections.Generic;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BrowserHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MediaSiteWeight_YouTubeIsHighest_AndGenericSitesAreNotMedia()
    {
        Assert.True(BrowserHistoryReader.MediaSiteWeight("www.youtube.com") > BrowserHistoryReader.MediaSiteWeight("open.spotify.com"));
        Assert.True(BrowserHistoryReader.MediaSiteWeight("open.spotify.com") > BrowserHistoryReader.MediaSiteWeight("example.com"));
        Assert.Equal(1.0, BrowserHistoryReader.MediaSiteWeight("example.com"));
        Assert.True(BrowserHistoryReader.IsMediaHost("music.youtube.com"));
        Assert.False(BrowserHistoryReader.IsMediaHost("example.com"));
    }

    [Fact]
    public void Rank_WeightsYouTubeHigherThanSlightlyNewerGenericSite()
    {
        var entries = new[]
        {
            new BrowserHistoryVisit("Firefox", "Some forum", "https://example.com/thread", Now.AddHours(-1), 20),
            new BrowserHistoryVisit("Firefox", "YouTube", "https://www.youtube.com/watch?v=abc", Now.AddDays(-2), 10)
        };

        var all = BrowserHistoryReader.Rank(entries, "", mediaOnly: false, Now, 10);
        Assert.Equal(2, all.Count);
        Assert.Contains("youtube.com", all[0].Url);

        var media = BrowserHistoryReader.Rank(entries, "", mediaOnly: true, Now, 10);
        Assert.Single(media);
        Assert.Contains("youtube.com", media[0].Url);
    }

    [Fact]
    public void Rank_DeduplicatesUrls_CombinesBrowsersVisitsAndLastVisit()
    {
        var entries = new[]
        {
            new BrowserHistoryVisit("Firefox", "Anime", "https://www.youtube.com/playlist?list=1", Now.AddDays(-3), 2),
            new BrowserHistoryVisit("Chrome", "Anime playlist", "https://www.youtube.com/playlist?list=1", Now.AddDays(-1), 5)
        };

        var ranked = BrowserHistoryReader.Rank(entries, "", mediaOnly: true, Now, 10);

        Assert.Single(ranked);
        Assert.Equal(7, ranked[0].VisitCount);
        Assert.Equal("Chrome/Firefox", ranked[0].Browser);
        Assert.Equal(Now.AddDays(-1), ranked[0].LastVisitedUtc);
        Assert.Equal("Anime playlist", ranked[0].Title);
    }

    [Fact]
    public void Rank_AppliesQueryFilterAcrossTitleUrlAndHost()
    {
        var entries = new[]
        {
            new BrowserHistoryVisit("Firefox", "Anime playlist", "https://www.youtube.com/playlist?list=1", Now.AddDays(-1), 3),
            new BrowserHistoryVisit("Firefox", "Cooking", "https://www.youtube.com/watch?v=cook", Now, 3)
        };

        var anime = BrowserHistoryReader.Rank(entries, "anime", mediaOnly: true, Now, 10);
        Assert.Single(anime);
        Assert.Contains("list=1", anime[0].Url);

        var none = BrowserHistoryReader.Rank(entries, "nonexistent", mediaOnly: true, Now, 10);
        Assert.Empty(none);
    }
}
