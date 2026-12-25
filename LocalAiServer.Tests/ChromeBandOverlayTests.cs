using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class ChromeBandOverlayTests
{
    [Fact]
    public void ComputeChromeBandImageRect_FullWindow_DefaultBand()
    {
        var rect = PcTools.ComputeChromeBandImageRect(
            new Rectangle(0, 0, 1280, 720), new Rectangle(0, 0, 1280, 720), 1280, 720, null);
        Assert.Equal(new Rectangle(0, 0, 1280, 129), rect);
    }

    [Fact]
    public void ComputeChromeBandImageRect_ContentTop_UsesContentTop()
    {
        var rect = PcTools.ComputeChromeBandImageRect(
            new Rectangle(0, 0, 1280, 720), new Rectangle(0, 0, 1280, 720), 1280, 720, 96);
        Assert.Equal(new Rectangle(0, 0, 1280, 96), rect);
    }

    [Fact]
    public void ComputeChromeBandImageRect_CropBelowContentTop_IsEmpty()
    {
        var rect = PcTools.ComputeChromeBandImageRect(
            new Rectangle(0, 0, 1280, 720), new Rectangle(100, 200, 640, 360), 640, 360, 96);
        Assert.Equal(Rectangle.Empty, rect);
    }

    [Fact]
    public void ComputeChromeBandImageRect_CropOverlappingBand_MapsHeight()
    {
        var rect = PcTools.ComputeChromeBandImageRect(
            new Rectangle(0, 0, 1280, 720), new Rectangle(0, 40, 640, 360), 640, 360, 96);
        Assert.Equal(new Rectangle(0, 0, 640, 56), rect);
    }

    [Fact]
    public void ComputeChromeBandImageRect_TinyContentTop_IsEmpty()
    {
        var rect = PcTools.ComputeChromeBandImageRect(
            new Rectangle(0, 0, 1280, 720), new Rectangle(0, 0, 1280, 720), 1280, 720, 1);
        Assert.Equal(Rectangle.Empty, rect);
    }

    [Fact]
    public void ComputeChromeBandImageRect_DefaultBandUnder6Px_IsEmpty()
    {
        var rect = PcTools.ComputeChromeBandImageRect(
            new Rectangle(0, 0, 100, 10), new Rectangle(0, 0, 100, 10), 100, 10, null);
        Assert.Equal(Rectangle.Empty, rect);
    }

    [Fact]
    public void DrawChromeBand_ChangesBandPixelsOnly()
    {
        using var bmp = new Bitmap(120, 60);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.White);
        var before = bmp.GetPixel(10, 10);

        PcTools.DrawChromeBand(bmp, new Rectangle(0, 0, 120, 20));

        Assert.NotEqual(before, bmp.GetPixel(10, 10));
        Assert.Equal(Color.White.ToArgb(), bmp.GetPixel(10, 40).ToArgb());

        var bandPixel = bmp.GetPixel(10, 10);
        PcTools.DrawChromeBand(bmp, Rectangle.Empty);
        Assert.Equal(bandPixel.ToArgb(), bmp.GetPixel(10, 10).ToArgb());
    }
}
