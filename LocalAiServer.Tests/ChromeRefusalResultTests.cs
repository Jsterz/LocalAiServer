using System;
using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class ChromeRefusalResultTests
{
    private const string Conflict = "refused: browser chrome at page point";

    private static PcTools.WindowCapture Shot(string? imageDataUri, string? viewId, int width, int height) =>
        new(
            Text: "window capture",
            ImageDataUri: imageDataUri,
            Width: width,
            Height: height,
            ViewId: viewId,
            Region: "primary",
            Bounds: new Rectangle(0, 0, width, height),
            WindowHandle: new IntPtr(1234),
            Title: "Task window",
            Monitor: "\\\\.\\DISPLAY1",
            Minimized: false,
            NativeWidth: width,
            NativeHeight: height,
            EncodeMs: 12);

    [Fact]
    public void AttachChromeRefusalView_WithImage_AttachesWindowViewAndText()
    {
        var shot = Shot("data:image/jpeg;base64,AAA", "v42", 1280, 718);

        var result = ChatController.AttachChromeRefusalView(Conflict, shot);

        Assert.StartsWith(Conflict, result.Text);
        Assert.Contains("The input was NOT sent.", result.Text);
        Assert.Contains("view_id=\"v42\"", result.Text);
        Assert.Equal("data:image/jpeg;base64,AAA", result.ImageDataUri);
        Assert.Equal("v42", result.ViewId);
        Assert.Equal(1280, result.ImageWidth);
        Assert.Equal(718, result.ImageHeight);
    }

    [Fact]
    public void AttachChromeRefusalView_WithoutImage_IsTextOnly()
    {
        var shot = Shot(null, null, 0, 0);

        var result = ChatController.AttachChromeRefusalView(Conflict, shot);

        Assert.Equal(Conflict, result.Text);
        Assert.Null(result.ImageDataUri);
        Assert.Null(result.ViewId);
    }
}
