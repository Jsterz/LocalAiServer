using System;
using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class WindowTargetTests
{
    [Fact]
    public void ClipToVirtualScreen_NegativeOriginVirtualScreen_KeepsIntersection()
    {
        var virtualScreen = new Rectangle(-1920, 0, 3840, 1080);

        var clipped = WindowTools.ClipToVirtualScreen(new Rectangle(-100, 20, 300, 200), virtualScreen);

        Assert.Equal(new Rectangle(-100, 20, 300, 200), clipped);
    }

    [Fact]
    public void ClipToVirtualScreen_NegativeOriginVirtualScreen_ClipsOverhangOnBothSides()
    {
        var virtualScreen = new Rectangle(-1920, 0, 3840, 1080);

        var clipped = WindowTools.ClipToVirtualScreen(new Rectangle(-2200, -50, 400, 100), virtualScreen);

        Assert.Equal(new Rectangle(-1920, 0, 120, 50), clipped);
    }

    [Fact]
    public void ClipToVirtualScreen_NoOverlap_ReturnsEmpty()
    {
        var virtualScreen = new Rectangle(-1920, 0, 3840, 1080);

        var offRight = WindowTools.ClipToVirtualScreen(new Rectangle(2000, 0, 400, 200), virtualScreen);
        var offLeft = WindowTools.ClipToVirtualScreen(new Rectangle(-2400, 0, 300, 200), virtualScreen);

        Assert.True(offRight.IsEmpty);
        Assert.True(offLeft.IsEmpty);
    }

    [Fact]
    public void ClipToVirtualScreen_CurrentVirtualScreen_KeepsOnScreenRect()
    {
        var rect = new Rectangle(10, 10, 100, 100);
        var virtualScreen = System.Windows.Forms.SystemInformation.VirtualScreen;

        if (!virtualScreen.Contains(rect)) return;

        Assert.Equal(rect, WindowTools.ClipToVirtualScreen(rect));
    }

    [Fact]
    public void DescribeTargetForModel_NormalWindow_DescribesMonitorAndRect()
    {
        var target = new WindowTools.TargetInfo(
            new IntPtr(42), "Notepad", "notepad", "monitor 1 (primary)", "1",
            new Rectangle(100, 120, 800, 600), new Rectangle(100, 120, 800, 600),
            Minimized: false, Maximized: false);

        var text = WindowTools.DescribeTargetForModel(target);

        Assert.Contains("\"Notepad\" (notepad)", text);
        Assert.Contains("on ", text);
        Assert.Contains("window rect 100,120 800x600", text);
        Assert.Contains("normal", text);
    }

    [Fact]
    public void DescribeTargetForModel_MaximizedWindow_ReportsMaximized()
    {
        var target = new WindowTools.TargetInfo(
            new IntPtr(43), "Video", "firefox", "monitor 2 (right side)", "2",
            new Rectangle(0, 0, 1920, 1080), new Rectangle(100, 100, 1200, 800),
            Minimized: false, Maximized: true);

        var text = WindowTools.DescribeTargetForModel(target);

        Assert.Contains("on ", text);
        Assert.Contains("window rect 0,0 1920x1080", text);
        Assert.Contains("maximized", text);
    }

    [Fact]
    public void DescribeTargetForModel_MinimizedWindow_DescribesRestoreLocation()
    {
        var target = new WindowTools.TargetInfo(
            new IntPtr(44), "Music", "spotify", "monitor 2 (right side)", "2",
            new Rectangle(200, 180, 900, 700), new Rectangle(200, 180, 900, 700),
            Minimized: true, Maximized: false);

        var text = WindowTools.DescribeTargetForModel(target);

        Assert.Contains("\"Music\" (spotify)", text);
        Assert.Contains("is minimized", text);
        Assert.Contains("restores on ", text);
        Assert.Contains("200,180 900x700", text);
    }

    [Fact]
    public void WindowScopedView_MapsNormalizedPointAndSkipsTaskWindowMismatch()
    {
        var registry = new BrowserViewRegistry();
        var windowRect = new Rectangle(100, 100, 800, 600);
        var view = registry.Register("primary", null, windowRect, (IntPtr)0x123, 1, "tab", null,
            windowScoped: true, windowAnchorBounds: windowRect);

        Assert.True(registry.TryMapPoint(view.ViewId, null, null, 1, (IntPtr)0x999, "tab",
            500, 500, out var px, out var py, out var resolved, out var error), error);
        Assert.Equal(PcTools.MapNormalizedToScreen(500, 500, windowRect), (px, py));
        Assert.True(resolved.WindowScoped);
        Assert.Equal(windowRect, resolved.WindowAnchorBounds);
    }

    [Fact]
    public void WindowGeometryMatches_RequiresSameClippedRectAndNotMinimized()
    {
        var virtualScreen = new Rectangle(-1920, 0, 3840, 1080);
        var windowRect = new Rectangle(-2000, 20, 800, 600);
        var anchor = WindowTools.ClipToVirtualScreen(windowRect, virtualScreen);
        var view = new BrowserViewRecord(
            "v1", "primary", null, anchor, (IntPtr)0x123, 1, null, 1)
        {
            WindowScoped = true,
            WindowAnchorBounds = anchor
        };

        Assert.True(PcTools.WindowGeometryMatches(view, windowRect, false, virtualScreen));
        Assert.False(PcTools.WindowGeometryMatches(view, new Rectangle(-1900, 20, 800, 600), false, virtualScreen));
        Assert.False(PcTools.WindowGeometryMatches(view, new Rectangle(-2000, 20, 700, 600), false, virtualScreen));
        Assert.False(PcTools.WindowGeometryMatches(view, windowRect, true, virtualScreen));
        Assert.False(PcTools.WindowGeometryMatches(view, null, false, virtualScreen));
    }

    [Fact]
    public void WindowGeometryMatches_CroppedWindowViewMatchesUnchangedWindowRect()
    {
        var virtualScreen = new Rectangle(0, 0, 1920, 1080);
        var windowRect = new Rectangle(100, 100, 800, 600);
        var childRect = new Rectangle(200, 220, 300, 200);
        var view = new BrowserViewRecord(
            "v1", "primary", null, childRect, (IntPtr)0x123, 1, null, 1)
        {
            WindowScoped = true,
            WindowAnchorBounds = windowRect
        };

        Assert.True(PcTools.WindowGeometryMatches(view, windowRect, false, virtualScreen));
        Assert.False(PcTools.WindowGeometryMatches(view, new Rectangle(120, 100, 800, 600), false, virtualScreen));
    }

    [Fact]
    public void TryPlanWindowView_FullWindow_ClippedToVirtualScreen()
    {
        var virtualScreen = new Rectangle(0, 0, 1920, 1080);
        var windowRect = new Rectangle(1800, 900, 400, 400);
        var expected = new Rectangle(1800, 900, 120, 180);

        Assert.True(PcTools.TryPlanWindowView(windowRect, virtualScreen, null, null,
            out var visibleWindow, out var viewBounds, out var error), error);
        Assert.Equal(expected, visibleWindow);
        Assert.Equal(expected, viewBounds);
    }

    [Fact]
    public void TryPlanWindowView_Crop_IsNormalizedOverWindowAndClippedToVirtualScreen()
    {
        var virtualScreen = new Rectangle(0, 0, 1920, 1080);
        var windowRect = new Rectangle(100, 100, 1000, 500);
        var crop = new PcTools.ScreenshotCrop(250, 250, 500, 500);
        var expected = crop.ToBounds(windowRect);
        expected.Intersect(virtualScreen);

        Assert.True(PcTools.TryPlanWindowView(windowRect, virtualScreen, crop, null,
            out var visibleWindow, out var viewBounds, out var error), error);
        Assert.Equal(new Rectangle(100, 100, 1000, 500), visibleWindow);
        Assert.Equal(expected, viewBounds);
    }

    [Fact]
    public void TryPlanWindowView_ChainedCrop_IsNormalizedOverParentBounds()
    {
        var virtualScreen = new Rectangle(0, 0, 1920, 1080);
        var windowRect = new Rectangle(100, 100, 1000, 500);
        var parentBounds = new Rectangle(350, 225, 400, 300);
        var crop = new PcTools.ScreenshotCrop(100, 100, 500, 500);
        var expected = crop.ToBounds(parentBounds);
        expected.Intersect(virtualScreen);

        Assert.True(PcTools.TryPlanWindowView(windowRect, virtualScreen, crop, parentBounds,
            out _, out var viewBounds, out var error), error);
        Assert.Equal(expected, viewBounds);
    }

    [Fact]
    public void TryPlanWindowView_OffScreenWindow_ReturnsFalse()
    {
        var virtualScreen = new Rectangle(0, 0, 1920, 1080);
        var windowRect = new Rectangle(2000, 0, 400, 200);

        Assert.False(PcTools.TryPlanWindowView(windowRect, virtualScreen, null, null,
            out _, out _, out var error));
        Assert.Contains("off-screen", error);
    }

    [Fact]
    public void TryPlanWindowView_CropOutsideVisibleWindow_ReturnsFalse()
    {
        var virtualScreen = new Rectangle(0, 0, 1920, 1080);
        var windowRect = new Rectangle(-500, 100, 1000, 500);
        var crop = new PcTools.ScreenshotCrop(0, 0, 200, 200);

        Assert.False(PcTools.TryPlanWindowView(windowRect, virtualScreen, crop, null,
            out _, out _, out var error));
        Assert.Contains("outside the visible window", error);
    }
}
