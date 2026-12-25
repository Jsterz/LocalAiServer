using System;
using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class WindowViewFollowTests
{
    [Fact]
    public void UnchangedWindow_ReturnsViewBoundsUnchanged()
    {
        var anchor = new Rectangle(100, 100, 800, 600);
        var view = new Rectangle(100, 100, 400, 300);
        var current = new Rectangle(100, 100, 800, 600);

        Assert.Equal(view, BrowserViewGeometry.MapWindowViewBounds(anchor, view, current));
    }

    [Fact]
    public void FullWindowView_OnMovedWindow_MapsExactlyInsteadOfStaleAnchor()
    {
        var anchor = new Rectangle(0, 0, 800, 600);
        var moved = new Rectangle(-1920, 0, 1280, 720);

        Assert.Equal(moved, BrowserViewGeometry.MapWindowViewBounds(anchor, anchor, moved));
    }

    [Fact]
    public void FullWindowView_OnMaximizedWindow_MapsToMaximizedBounds()
    {
        var anchor = new Rectangle(0, 0, 800, 600);
        var maximized = new Rectangle(0, 0, 1920, 1080);

        Assert.Equal(maximized, BrowserViewGeometry.MapWindowViewBounds(anchor, anchor, maximized));
    }

    [Fact]
    public void LeftHalfCrop_OnScaledWindow_MapsToLeftHalf()
    {
        var anchor = new Rectangle(100, 100, 800, 600);
        var view = new Rectangle(100, 100, 400, 600);
        var current = new Rectangle(0, 0, 1920, 1080);

        var mapped = BrowserViewGeometry.MapWindowViewBounds(anchor, view, current);

        Assert.Equal(new Rectangle(0, 0, 960, 1080), mapped);
    }

    [Fact]
    public void RightHalfCrop_OnScaledWindow_MapsToRightHalf()
    {
        var anchor = new Rectangle(100, 100, 800, 600);
        var view = new Rectangle(500, 100, 400, 600);
        var current = new Rectangle(0, 0, 1920, 1080);

        var mapped = BrowserViewGeometry.MapWindowViewBounds(anchor, view, current);

        Assert.Equal(new Rectangle(960, 0, 960, 1080), mapped);
    }

    [Fact]
    public void NormalizedCentre_OnFullWindowViewOfMovedWindow_HitsMovedCentre()
    {
        var anchor = new Rectangle(0, 0, 800, 600);
        var moved = new Rectangle(-1920, 0, 1280, 720);
        var mapped = BrowserViewGeometry.MapWindowViewBounds(anchor, anchor, moved);

        var (px, py) = PcTools.MapNormalizedToScreen(500, 500, mapped);

        var centreX = moved.Left + moved.Width / 2;
        var centreY = moved.Top + moved.Height / 2;
        Assert.InRange(Math.Abs(px - centreX), 0, 1);
        Assert.InRange(Math.Abs(py - centreY), 0, 1);
    }
}
