using System;
using System.IO;
using System.Text;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for bounded attachment reads: text files are capped at
/// 100,000 chars and oversized images are rejected from metadata before any
/// file content is allocated. Oversize fixtures are sparse files created with
/// SetLength, and the oversize image is never decoded.
/// </summary>
public sealed class ChatAttachmentTests
{
    private const long MaxImageBytes = 25L * 1024 * 1024;

    private static ChatController CreateController(EngineServerManager server) =>
        new(
            new SettingsService(),
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });

    private static string CreateSparseFile(string directory, string name, long length, string? prefix = null)
    {
        var path = Path.Combine(directory, name);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        if (!string.IsNullOrEmpty(prefix))
        {
            var bytes = Encoding.UTF8.GetBytes(prefix);
            stream.Write(bytes, 0, bytes.Length);
        }
        stream.SetLength(length);
        return path;
    }

    [Fact]
    public void ReadTextAttachment_SparseFileLargerThanLimit_ReturnsCappedPrefix()
    {
        using var dir = new TestDirectory();
        var path = CreateSparseFile(dir.Path, "large.txt", 10_000_000, "hello");

        var content = ChatController.ReadTextAttachment(path);

        Assert.Equal(100_000, content.Length);
        Assert.StartsWith("hello", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadTextAttachment_DetectsBom()
    {
        using var dir = new TestDirectory();
        var path = Path.Combine(dir.Path, "bom.txt");
        File.WriteAllText(path, "héllo", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var content = ChatController.ReadTextAttachment(path);

        Assert.Equal("héllo", content);
    }

    [Fact]
    public void AttachFile_TextAttachment_AppendsWithOneNewlineAndCap()
    {
        using var dir = new TestDirectory();
        var path = CreateSparseFile(dir.Path, "large.txt", 10_000_000, "hello");
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        controller.DraftText = "existing draft";

        var attached = controller.AttachFile(path, showErrors: false);

        Assert.True(attached);
        var expected = "existing draft" + Environment.NewLine + ChatController.ReadTextAttachment(path);
        Assert.Equal(expected, controller.DraftText);
        Assert.Equal(100_000, ChatController.ReadTextAttachment(path).Length);
        Assert.Empty(controller.Attachments);
    }

    [Fact]
    public void AttachFile_UnsupportedExtension_RemainsIgnored()
    {
        using var dir = new TestDirectory();
        var path = Path.Combine(dir.Path, "data.bin");
        File.WriteAllText(path, "binary-ish");
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        controller.DraftText = "keep me";

        var attached = controller.AttachFile(path, showErrors: true);

        Assert.False(attached);
        Assert.Equal("keep me", controller.DraftText);
        Assert.Empty(controller.Attachments);
    }

    [Fact]
    public void TryAddImage_OversizeSparseFile_RejectedBeforeReadWithoutDecode()
    {
        using var dir = new TestDirectory();
        var path = CreateSparseFile(dir.Path, "huge.png", MaxImageBytes + 1);
        using var server = new EngineServerManager();
        var controller = CreateController(server);

        var added = controller.TryAddImage(path);

        Assert.False(added);
        Assert.Empty(controller.Attachments);
        var message = Assert.Single(controller.Messages);
        Assert.Contains("is too large (max 25 MB).", message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAddImage_EmptyFile_Rejected()
    {
        using var dir = new TestDirectory();
        var path = CreateSparseFile(dir.Path, "empty.png", 0);
        using var server = new EngineServerManager();
        var controller = CreateController(server);

        var added = controller.TryAddImage(path);

        Assert.False(added);
        Assert.Empty(controller.Attachments);
        var message = Assert.Single(controller.Messages);
        Assert.Contains("is empty", message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAddImage_MissingFile_Rejected()
    {
        using var dir = new TestDirectory();
        var path = Path.Combine(dir.Path, "missing.png");
        using var server = new EngineServerManager();
        var controller = CreateController(server);

        var added = controller.TryAddImage(path);

        Assert.False(added);
        Assert.Empty(controller.Attachments);
        var message = Assert.Single(controller.Messages);
        Assert.StartsWith("Could not load missing.png:", message.Text, StringComparison.Ordinal);
    }
}
