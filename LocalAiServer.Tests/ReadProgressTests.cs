using System;
using System.Collections.Generic;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class ReadProgressTests
{
    private static ToolCall Call(string name, string args = "{}") => new("1", name, args);

    private static HashSet<string> NewSeen() => new(StringComparer.OrdinalIgnoreCase);

    private static bool IsProgress(ToolCall call, ISet<string> seen, string text = "ok") =>
        ChatClient.IsProgressCall(call, new ToolResult(text), new Dictionary<int, string>(), seen);

    [Fact]
    public void ReadResource_NewTargetOrOffset_IsProgress_RepeatIsNot()
    {
        var seen = NewSeen();
        var docA0 = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":0}");
        var docB0 = Call("read_resource", "{\"path\":\"docs/b.md\",\"offset\":0}");
        var docA500 = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":500}");

        Assert.True(IsProgress(docA0, seen));
        Assert.False(IsProgress(docA0, seen));
        Assert.True(IsProgress(docB0, seen));
        Assert.True(IsProgress(docA500, seen));
        Assert.False(IsProgress(docA0, seen));
    }

    [Fact]
    public void ReadResource_MissingOffset_SameAsExplicitZero()
    {
        var seen = NewSeen();
        var missing = Call("read_resource", "{\"path\":\"docs/a.md\"}");
        var zero = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":0}");

        Assert.True(IsProgress(missing, seen));
        Assert.False(IsProgress(zero, seen));
    }

    [Fact]
    public void ReadResource_FractionalNegativeOrInvalidOffset_NormalizesToZero()
    {
        var seen = NewSeen();
        var zero = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":0}");
        var frac = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":2.5}");
        var neg = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":-5}");
        var bad = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":\"abc\"}");

        Assert.True(IsProgress(zero, seen));
        Assert.False(IsProgress(frac, seen));
        Assert.False(IsProgress(neg, seen));
        Assert.False(IsProgress(bad, seen));

        var seen2 = NewSeen();
        Assert.True(IsProgress(frac, seen2));
        Assert.False(IsProgress(zero, seen2));
        Assert.False(IsProgress(neg, seen2));
    }

    [Fact]
    public void SearchResources_SameQueryDifferentCaseOrSpacing_IsRepeat_DifferentQueryIsProgress()
    {
        var seen = NewSeen();

        Assert.True(IsProgress(Call("search_resources", "{\"query\":\"install guide\"}"), seen));
        Assert.False(IsProgress(Call("search_resources", "{\"query\":\"  Install   GUIDE  \"}"), seen));
        Assert.True(IsProgress(Call("search_resources", "{\"query\":\"release notes\"}"), seen));
    }

    [Fact]
    public void SearchTextFiles_SameArgsIsRepeat_ChangedQueryOrPatternIsProgress()
    {
        var seen = NewSeen();
        var baseCall = Call("search_text_files", "{\"folder\":\"src\",\"query\":\"alpha\",\"pattern\":\"*.cs\"}");
        var changedQuery = Call("search_text_files", "{\"folder\":\"src\",\"query\":\"beta\",\"pattern\":\"*.cs\"}");
        var changedPattern = Call("search_text_files", "{\"folder\":\"src\",\"query\":\"alpha\",\"pattern\":\"*.md\"}");

        Assert.True(IsProgress(baseCall, seen));
        Assert.False(IsProgress(baseCall, seen));
        Assert.True(IsProgress(changedQuery, seen));
        Assert.False(IsProgress(changedQuery, seen));
        Assert.True(IsProgress(changedPattern, seen));
    }

    [Fact]
    public void FindFiles_SameArgsIsRepeat_ChangedFolderOrPatternIsProgress()
    {
        var seen = NewSeen();
        var baseCall = Call("find_files", "{\"folder\":\"src\",\"pattern\":\"*.md\"}");
        var changedPattern = Call("find_files", "{\"folder\":\"src\",\"pattern\":\"*.txt\"}");
        var changedFolder = Call("find_files", "{\"folder\":\"docs\",\"pattern\":\"*.md\"}");

        Assert.True(IsProgress(baseCall, seen));
        Assert.False(IsProgress(baseCall, seen));
        Assert.True(IsProgress(changedPattern, seen));
        Assert.True(IsProgress(changedFolder, seen));
    }

    [Fact]
    public void ReadTextFile_AndGetFileInfo_HaveDistinctKeysAndRepeatPerPath()
    {
        var seen = NewSeen();
        var readA = Call("read_text_file", "{\"path\":\"src/a.txt\"}");
        var readARepeat = Call("read_text_file", "{\"path\":\"src/a.txt\"}");
        var infoA = Call("get_file_info", "{\"path\":\"src/a.txt\"}");
        var readB = Call("read_text_file", "{\"path\":\"src/b.txt\"}");

        Assert.True(IsProgress(readA, seen));
        Assert.False(IsProgress(readARepeat, seen));
        Assert.True(IsProgress(infoA, seen));
        Assert.False(IsProgress(infoA, seen));
        Assert.True(IsProgress(readB, seen));
    }

    [Fact]
    public void ListDirectory_SamePathIsRepeat()
    {
        var seen = NewSeen();
        var call = Call("list_directory", "{\"path\":\"src\"}");

        Assert.True(IsProgress(call, seen));
        Assert.False(IsProgress(call, seen));
    }

    [Fact]
    public void WebFetch_TrailingSlashIsSameTarget()
    {
        var seen = NewSeen();

        Assert.True(IsProgress(Call("web_fetch", "{\"url\":\"https://example.com/docs/\"}"), seen));
        Assert.False(IsProgress(Call("web_fetch", "{\"url\":\"https://example.com/docs\"}"), seen));
    }

    [Fact]
    public void FindFiles_AndSearchResources_DoNotCollideInSharedSet()
    {
        var seen = NewSeen();
        var find = Call("find_files", "{\"folder\":\"search_resources\",\"pattern\":\"x\"}");
        var search = Call("search_resources", "{\"query\":\"x\"}");

        Assert.True(IsProgress(find, seen));
        Assert.True(IsProgress(search, seen));
    }

    [Fact]
    public void ErrorResult_OnFreshTarget_IsNotProgress_AndDoesNotConsumeTarget()
    {
        var seen = NewSeen();
        var call = Call("read_resource", "{\"path\":\"docs/missing.md\",\"offset\":0}");

        Assert.False(IsProgress(call, seen, "Error: resource not found"));
        Assert.True(IsProgress(call, seen, "Contents of missing.md"));
        Assert.False(IsProgress(call, seen, "Contents of missing.md"));
    }

    [Fact]
    public void PlainObservations_ScreenshotAndWait_RemainNotProgress()
    {
        var seen = NewSeen();

        Assert.False(IsProgress(Call("screenshot"), seen, "Screenshot captured."));
        Assert.False(IsProgress(Call("wait", "{\"seconds\":1}"), seen, "Waited 1s."));
    }

    [Fact]
    public void SeenTargetsNull_FirstReadResource_IsProgress()
    {
        var call = Call("read_resource", "{\"path\":\"docs/a.md\",\"offset\":0}");

        Assert.True(ChatClient.IsProgressCall(call, new ToolResult("content"), new Dictionary<int, string>(), seenTargets: null));
    }
}
