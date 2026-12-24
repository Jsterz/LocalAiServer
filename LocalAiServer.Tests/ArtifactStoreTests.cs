using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services.Harness;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>Covers the artifact store: on-disk saves, collision suffixes, traversal containment, UTF-8 text.</summary>
public sealed class ArtifactStoreTests
{
    [Fact]
    public async Task SaveAsync_WritesFileUnderRoot_AndReturnsExistingRelativePath()
    {
        using var dir = new TestDirectory();
        var root = Path.Combine(dir.Path, "Artifacts");
        var store = new ArtifactStore(root);
        var content = new byte[] { 1, 2, 3, 4, 5 };

        var artifact = await store.SaveAsync("image", "result.png", content, CancellationToken.None);

        Assert.Equal(8, artifact.Id.Length);
        Assert.All(artifact.Id, ch => Assert.True(Uri.IsHexDigit(ch)));
        Assert.Equal("image", artifact.Kind);
        Assert.Equal("image/result.png", artifact.RelativePath);
        Assert.Equal(content.Length, artifact.Bytes);
        var fullPath = Path.Combine(root, artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath));
        Assert.Equal(content, File.ReadAllBytes(fullPath));
    }

    [Fact]
    public async Task SaveAsync_SameFileNameTwice_AddsMinusOneSuffix_AndKeepsFirstFile()
    {
        using var dir = new TestDirectory();
        var store = new ArtifactStore(Path.Combine(dir.Path, "Artifacts"));

        var first = await store.SaveAsync("image", "result.png", new byte[] { 1 }, CancellationToken.None);
        var second = await store.SaveAsync("image", "result.png", new byte[] { 2, 2 }, CancellationToken.None);
        var third = await store.SaveAsync("image", "result.png", new byte[] { 3 }, CancellationToken.None);

        Assert.Equal("image/result.png", first.RelativePath);
        Assert.Equal("image/result-1.png", second.RelativePath);
        Assert.Equal("image/result-2.png", third.RelativePath);
        Assert.True(File.Exists(Path.Combine(store.RootFolder, "image", "result.png")));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(store.RootFolder, "image", "result.png")));
        Assert.Equal(new byte[] { 2, 2 }, File.ReadAllBytes(Path.Combine(store.RootFolder, "image", "result-1.png")));
    }

    [Theory]
    [InlineData("..\\evil.png")]
    [InlineData("../evil.png")]
    [InlineData("..\\..\\evil.png")]
    [InlineData("sub/dir/evil.png")]
    public async Task SaveAsync_PathTraversal_IsContainedInsideRoot(string fileName)
    {
        using var dir = new TestDirectory();
        var root = Path.Combine(dir.Path, "Artifacts");
        var store = new ArtifactStore(root);

        var artifact = await store.SaveAsync("image", fileName, new byte[] { 9 }, CancellationToken.None);

        Assert.Equal("image/evil.png", artifact.RelativePath);
        Assert.DoesNotContain("..", artifact.RelativePath);
        var full = Path.GetFullPath(Path.Combine(root, artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var insideRoot = full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
        Assert.True(insideRoot);
        Assert.True(File.Exists(full));
        Assert.Empty(Directory.GetFiles(dir.Path, "evil.png"));
    }

    [Fact]
    public async Task SaveTextAsync_WritesUtf8Text()
    {
        using var dir = new TestDirectory();
        var store = new ArtifactStore(Path.Combine(dir.Path, "Artifacts"));
        const string text = "h\u00e9llo \u2713 \u4e16\u754c";

        var artifact = await store.SaveTextAsync("notes", "hello.txt", text, CancellationToken.None);

        var full = Path.Combine(store.RootFolder, "notes", "hello.txt");
        Assert.Equal("notes/hello.txt", artifact.RelativePath);
        Assert.Equal("notes", artifact.Kind);
        Assert.Equal(Encoding.UTF8.GetByteCount(text), artifact.Bytes);
        Assert.Equal(text, File.ReadAllText(full, Encoding.UTF8));
        Assert.Equal(Encoding.UTF8.GetBytes(text), File.ReadAllBytes(full));
    }
}
