using System;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BookmarkSitesMacroTests
{
    private static MacroContext CreateContext() => new MacroContext
    {
        ListBookmarks = () => new[]
        {
            new MacroBookmark("anime", "9anime - Watch", "https://9anime.mov/"),
            new MacroBookmark("anime", "9anime", "https://www.9anime.mov/"),
            new MacroBookmark("anime", "AniWave", "https://aniwave.si/"),
            new MacroBookmark("music", "YouTube", "https://www.youtube.com/"),
            new MacroBookmark("anime", "JS", "javascript:void(0)")
        }
    };

    [Fact]
    public async Task ListBookmarkSites_GroupsByHost_FiltersFolder_AndFormatsCandidates()
    {
        var result = await ToolMacros.ExecuteJsonAsync("list_bookmark_sites", "{\"folder\":\"anime\"}", CreateContext());
        var text = result.Text;
        Assert.Contains("Bookmark sites (2 site(s), folders: anime)", text);
        Assert.Contains("1. 9anime — https://www.9anime.mov/ — folder: anime", text);
        Assert.Contains("2. AniWave — https://aniwave.si/ — folder: anime", text);
        Assert.Contains("Next: pass these site labels/URLs to set_candidates", text);
        Assert.Contains("candidate_result(status='success'|'failed'", text);
        Assert.DoesNotContain("YouTube", text);
        Assert.DoesNotContain("javascript", text);
        Assert.Contains("list_bookmark_sites", ToolMacros.CatalogText());
    }

    [Fact]
    public async Task ListBookmarkSites_QueryFilter_NoMatch_AndEmptyBookmarks()
    {
        var tube = await ToolMacros.ExecuteJsonAsync("list_bookmark_sites", "{\"query\":\"tube\"}", CreateContext());
        Assert.Contains("Bookmark sites (1 site(s), folders: music)", tube.Text);
        Assert.Contains("YouTube — https://www.youtube.com/ — folder: music", tube.Text);

        var none = await ToolMacros.ExecuteJsonAsync("list_bookmark_sites", "{\"query\":\"zzz\"}", CreateContext());
        Assert.Equal("No bookmark sites match the current folder/query filter. Call list_bookmark_sites with no arguments to list all bookmarked sites.", none.Text);

        var empty = await ToolMacros.ExecuteJsonAsync("list_bookmark_sites", "{}",
            new MacroContext { ListBookmarks = () => Array.Empty<MacroBookmark>() });
        Assert.Equal("No bookmarks were found on this PC. Call list_bookmarks to check bookmark sources.", empty.Text);
    }
}
