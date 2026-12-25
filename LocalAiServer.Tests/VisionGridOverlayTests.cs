using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class VisionGridOverlayTests
{
    private static Bitmap WhiteBitmap(int width, int height)
    {
        var bmp = new Bitmap(width, height);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        return bmp;
    }

    private static bool IsWhite(Color c) => c.A == 255 && c.R == 255 && c.G == 255 && c.B == 255;

    [Fact]
    public void DrawNormalizedGrid_Landscape_MarksGridLinesAndKeepsOtherPixels()
    {
        using var bmp = WhiteBitmap(200, 100);

        PcTools.DrawNormalizedGrid(bmp);

        Assert.Equal(200, bmp.Width);
        Assert.Equal(100, bmp.Height);
        Assert.False(IsWhite(bmp.GetPixel(20, 50)));
        Assert.True(IsWhite(bmp.GetPixel(30, 35)));
    }

    [Fact]
    public void DrawNormalizedGrid_Portrait_MarksGridLines()
    {
        using var bmp = WhiteBitmap(100, 200);

        PcTools.DrawNormalizedGrid(bmp);

        Assert.False(IsWhite(bmp.GetPixel(10, 90)));
    }

    [Fact]
    public void DrawNormalizedGrid_TinyBitmap_IsNoOp()
    {
        using var bmp = WhiteBitmap(6, 6);

        PcTools.DrawNormalizedGrid(bmp);

        for (var y = 0; y < 6; y++)
        {
            for (var x = 0; x < 6; x++)
            {
                Assert.True(IsWhite(bmp.GetPixel(x, y)));
            }
        }
    }
}
