using System;
using System.Drawing;
using System.Drawing.Imaging;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class PointerMarkerTests
{
    [Fact]
    public void MapScreenPointToImage_NegativeOriginMonitor()
    {
        var mapped = PcTools.MapScreenPointToImage(
            new Rectangle(-3840, 0, 3840, 2160), 1280, 720, -1920, 1080);

        Assert.NotNull(mapped);
        Assert.InRange(mapped!.Value.X, 639, 641);
        Assert.InRange(mapped.Value.Y, 359, 361);
    }

    [Fact]
    public void MapScreenPointToImage_PointOutsideBounds_ReturnsNull()
    {
        var mapped = PcTools.MapScreenPointToImage(
            new Rectangle(-3840, 0, 3840, 2160), 1280, 720, 100, 1080);

        Assert.Null(mapped);
    }

    [Fact]
    public void MapScreenPointToImage_PortraitBounds()
    {
        var mapped = PcTools.MapScreenPointToImage(
            new Rectangle(0, 0, 1080, 1920), 405, 720, 540, 960);

        Assert.NotNull(mapped);
        Assert.InRange(mapped!.Value.X, 201, 203);
        Assert.InRange(mapped.Value.Y, 359, 361);
    }

    [Fact]
    public void DrawPointerMarker_KeepsCenterWhiteAndChangesRing()
    {
        using var bitmap = new Bitmap(100, 100, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.White);

        PcTools.DrawPointerMarker(bitmap, 50, 50);

        Assert.Equal(Color.White.ToArgb(), bitmap.GetPixel(50, 50).ToArgb());
        Assert.NotEqual(Color.White.ToArgb(), bitmap.GetPixel(59, 50).ToArgb());
        Assert.Equal(100, bitmap.Width);
        Assert.Equal(100, bitmap.Height);
    }

    [Fact]
    public void DrawPointerMarker_ClippedAtEdgeAndSmallBitmapDoesNotThrow()
    {
        using var bitmap = new Bitmap(100, 100, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.White);

        PcTools.DrawPointerMarker(bitmap, 0, 0);

        using var tiny = new Bitmap(10, 10, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(tiny)) g.Clear(Color.White);
        PcTools.DrawPointerMarker(tiny, 5, 5);
    }
}
