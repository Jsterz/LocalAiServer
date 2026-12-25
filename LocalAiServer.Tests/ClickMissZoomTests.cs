using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class ClickMissZoomTests
{
    [Fact]
    public void ComputeClickZoomRect_CentersOnPointAndClamps()
    {
        var bounds = new Rectangle(0, 0, 1920, 1080);

        Assert.Equal(new Rectangle(780, 420, 360, 240), PcTools.ComputeClickZoomRect(bounds, 960, 540));
        Assert.Equal(new Rectangle(0, 0, 360, 240), PcTools.ComputeClickZoomRect(bounds, 5, 5));
        Assert.Equal(new Rectangle(1560, 840, 360, 240), PcTools.ComputeClickZoomRect(bounds, 1919, 1079));

        Assert.Equal(new Rectangle(0, 0, 200, 100), PcTools.ComputeClickZoomRect(new Rectangle(0, 0, 200, 100), 50, 50));

        Assert.Equal(new Rectangle(-1180, 180, 360, 240),
            PcTools.ComputeClickZoomRect(new Rectangle(-1920, 0, 1920, 1080), -1000, 300));
    }

    [Fact]
    public void ComputeClickZoomRect_ConvertsToNormalizedCrop()
    {
        var crop = PcTools.ScreenshotCrop.FromBounds(
            new Rectangle(0, 0, 1920, 1080), new Rectangle(780, 420, 360, 240));

        Assert.InRange(crop.X, 406.25 - 1.0, 406.25 + 1.0);
        Assert.InRange(crop.Y, 388.89 - 1.0, 388.89 + 1.0);
        Assert.InRange(crop.Width, 187.5 - 1.0, 187.5 + 1.0);
        Assert.InRange(crop.Height, 222.22 - 1.0, 222.22 + 1.0);
    }
}
