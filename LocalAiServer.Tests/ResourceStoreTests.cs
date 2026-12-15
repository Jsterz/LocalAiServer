using System;
using System.IO;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for the single-scan resource indexing in <see cref="ResourceStore"/>:
/// the 500-document cap must count eligible files (supported type and at most 20 MiB),
/// not raw filesystem entries, so unsupported or oversized names can never hide later
/// valid documents, and EnsureLoadedAsync must keep the published snapshot unless the
/// folder actually changed. The extraction cache tests prove repeated reads with
/// different chunk sizes parse once (search and prompt injection share that parse),
/// that an edit plus EnsureLoadedAsync invalidates stale cached text, and that a fifth
/// document evicts the least recently used entry. All tests use temp directories only.
/// </summary>
public sealed class ResourceStoreTests
{
    private const long MaxFileBytes = 20L * 1024 * 1024;

    [Fact]
    public async Task ReloadAsync_FiveHundredUnsupportedFilesDoNotHideLaterValidFile()
    {
        using var dir = new TestDirectory();
        for (var i = 0; i < 500; i++)
        {
            File.WriteAllText(Path.Combine(dir.Path, $"b{i:000}.bin"), "x");
        }

        File.WriteAllText(Path.Combine(dir.Path, "z.txt"), "manual text");

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        Assert.True(store.IsLoadedFor(dir.Path));
        var document = Assert.Single(store.Documents);
        Assert.Equal("z.txt", document.RelativePath);
    }

    [Fact]
    public async Task ReloadAsync_OversizedEarlierFileDoesNotHideLaterValidFile()
    {
        using var dir = new TestDirectory();
        using (var oversized = new FileStream(
                   Path.Combine(dir.Path, "a_big.txt"), FileMode.CreateNew))
        {
            // One byte over the 20 MiB limit, without writing 20 MiB of data.
            oversized.SetLength(MaxFileBytes + 1);
        }

        File.WriteAllText(Path.Combine(dir.Path, "c_small.txt"), "small");

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var document = Assert.Single(store.Documents);
        Assert.Equal("c_small.txt", document.RelativePath);
        Assert.True(document.SizeBytes <= MaxFileBytes);
    }

    [Fact]
    public async Task EnsureLoadedAsync_UnchangedFolder_PreservesDocumentsReference()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "a.txt"), "one");

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);
        var documents = store.Documents;

        await store.EnsureLoadedAsync(dir.Path);

        Assert.Same(documents, store.Documents);
    }

    [Fact]
    public async Task EnsureLoadedAsync_AddModifyDelete_PublishesNewSnapshot()
    {
        using var dir = new TestDirectory();
        var aPath = Path.Combine(dir.Path, "a.txt");
        File.WriteAllText(aPath, "one");
        // Fixed timestamps keep the signature change deterministic whatever the
        // filesystem's write-time granularity is.
        File.SetLastWriteTimeUtc(aPath, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);
        var initial = store.Documents;
        Assert.Single(initial);

        // Added file -> new snapshot that indexes it.
        var bPath = Path.Combine(dir.Path, "b.txt");
        File.WriteAllText(bPath, "two");
        await store.EnsureLoadedAsync(dir.Path);
        Assert.NotSame(initial, store.Documents);
        Assert.Equal(2, store.Documents.Count);
        Assert.Contains(store.Documents, d => d.RelativePath == "b.txt");

        // Modified file (new size and timestamp) -> new snapshot.
        var afterAdd = store.Documents;
        File.WriteAllText(aPath, "one two three");
        File.SetLastWriteTimeUtc(aPath, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        await store.EnsureLoadedAsync(dir.Path);
        Assert.NotSame(afterAdd, store.Documents);
        Assert.Equal(2, store.Documents.Count);
        Assert.Contains(store.Documents, d => d.RelativePath == "a.txt" && d.SizeBytes > 3);

        // Deleted file -> new snapshot without it.
        File.Delete(bPath);
        await store.EnsureLoadedAsync(dir.Path);
        Assert.NotSame(afterAdd, store.Documents);
        var remaining = Assert.Single(store.Documents);
        Assert.Equal("a.txt", remaining.RelativePath);
    }

    [Fact]
    public async Task ReadAsync_RepeatedReadsDifferentChunkSizes_ParseOnce()
    {
        using var dir = new TestDirectory();
        // Long enough to need several chunks, far under the per-file cap.
        File.WriteAllText(
            Path.Combine(dir.Path, "needle.txt"),
            new string('a', 4000) + "needle" + new string('b', 4000));

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var first = await store.ReadAsync("needle.txt", offset: 0, maxChars: 1000);
        var second = await store.ReadAsync("needle.txt", offset: 1000, maxChars: 2500);
        var third = await store.ReadAsync("needle.txt", offset: 3500, maxChars: 8000);

        // One parse serves every window, whatever the chunk size.
        Assert.Equal(1, store.ExtractionCount);
        Assert.Contains("chars 0-1000", first);
        Assert.Contains("chars 1000-3500", second);
        Assert.Contains("chars 3500-8006", third);
        Assert.Contains("needle", third);

        // The search and prompt-injection paths share the same cached extraction.
        var search = await store.SearchAsync("needle");
        Assert.Contains("--- needle.txt ---", search);
        var prompt = await store.BuildPromptContextAsync("needle");
        Assert.NotNull(prompt);
        Assert.Contains("--- needle.txt ---", prompt);
        Assert.Equal(1, store.ExtractionCount);
    }

    [Fact]
    public async Task ReadAsync_AfterEditAndEnsureLoaded_ServesFreshText()
    {
        using var dir = new TestDirectory();
        var path = Path.Combine(dir.Path, "a.txt");
        File.WriteAllText(path, "original content");
        // Fixed timestamps keep the signature change deterministic whatever the
        // filesystem's write-time granularity is.
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var before = await store.ReadAsync("a.txt");
        Assert.Contains("original content", before);
        Assert.Equal(1, store.ExtractionCount);

        // The file changes after it was cached: new text, new size, new timestamp.
        File.WriteAllText(path, "edited content with new words");
        File.SetLastWriteTimeUtc(path, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        await store.EnsureLoadedAsync(dir.Path);

        // The published snapshot empties the cache and the changed metadata misses by
        // key, so the stale text is never served and the file parses again.
        var after = await store.ReadAsync("a.txt");
        Assert.Contains("edited content with new words", after);
        Assert.DoesNotContain("original content", after);
        Assert.Equal(2, store.ExtractionCount);
    }

    [Fact]
    public async Task ReadAsync_FifthDocument_EvictsLeastRecentlyUsedEntry()
    {
        using var dir = new TestDirectory();
        for (var i = 1; i <= 5; i++)
        {
            File.WriteAllText(Path.Combine(dir.Path, $"d{i}.txt"), $"content of document {i}");
        }

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        // Fill the four-entry cache; d1 becomes the least recently used entry.
        for (var i = 1; i <= 4; i++)
        {
            await store.ReadAsync($"d{i}.txt");
        }
        Assert.Equal(4, store.ExtractionCount);

        // The fifth document evicts d1, not the more recently used d2..d4.
        await store.ReadAsync("d5.txt");
        Assert.Equal(5, store.ExtractionCount);

        // d2, d3 and d4 are still cached...
        await store.ReadAsync("d2.txt");
        await store.ReadAsync("d3.txt");
        await store.ReadAsync("d4.txt");
        Assert.Equal(5, store.ExtractionCount);

        // ...while d1 has to parse again, and its text is still served correctly.
        var evicted = await store.ReadAsync("d1.txt");
        Assert.Contains("content of document 1", evicted);
        Assert.Equal(6, store.ExtractionCount);
    }
}
