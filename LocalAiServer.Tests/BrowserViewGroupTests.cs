using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BrowserViewGroupTests
{
    private static BrowserViewGroupEntry Entry(Rectangle monitor, Rectangle bounds, string? region = "primary")
    {
        var crop = PcTools.ScreenshotCrop.FromBounds(monitor, bounds);
        return new BrowserViewGroupEntry(region, crop, bounds, monitor);
    }

    [Fact]
    public void Group_AllBlockViewsResolve_AndMapInsideBlockBounds()
    {
        var registry = new BrowserViewRegistry();
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var blocks = new[]
        {
            new Rectangle(0, 0, 960, 540),
            new Rectangle(960, 0, 960, 540),
            new Rectangle(0, 540, 960, 540),
            new Rectangle(960, 540, 960, 540)
        };
        var entries = blocks.Select(b => Entry(monitor, b)).ToArray();

        var views = registry.RegisterGroup(entries, IntPtr.Zero, 3, "tab");

        Assert.Equal(blocks.Length, views.Count);
        Assert.Equal(views.Count, views.Select(v => v.ViewId).Distinct().Count());
        foreach (var view in views)
        {
            Assert.True(registry.TryResolve(view.ViewId, null, null, 3, IntPtr.Zero, "tab",
                out var resolved, out var error), error);
            Assert.Equal(view.ViewId, resolved.ViewId);
            Assert.Equal(view.Bounds, resolved.Bounds);

            Assert.True(registry.TryMapPoint(view.ViewId, "primary", null, 3, IntPtr.Zero, "tab",
                500, 500, out var px, out var py, out var mapped, out var mapError), mapError);
            Assert.Equal(view.ViewId, mapped.ViewId);
            Assert.True(view.Bounds.Contains(px, py));
            Assert.Equal(PcTools.MapNormalizedToScreen(500, 500, view.Bounds), (px, py));

            Assert.True(registry.TryMapPoint(view.ViewId, null, null, 3, IntPtr.Zero, "tab",
                0, 0, out var topLeftX, out var topLeftY, out _, out var topLeftError), topLeftError);
            Assert.Equal((view.Bounds.Left, view.Bounds.Top), (topLeftX, topLeftY));

            Assert.True(registry.TryMapPoint(view.ViewId, null, null, 3, IntPtr.Zero, "tab",
                1000, 1000, out var bottomRightX, out var bottomRightY, out _, out var bottomRightError), bottomRightError);
            Assert.Equal((view.Bounds.Right - 1, view.Bounds.Bottom - 1), (bottomRightX, bottomRightY));
            Assert.True(view.Bounds.Contains(bottomRightX, bottomRightY));
        }
    }

    [Fact]
    public void NewSingleScreenshot_MakesWholeGroupStale_WithExistingErrorStyle()
    {
        var registry = new BrowserViewRegistry();
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var group = registry.RegisterGroup(new[]
        {
            Entry(monitor, new Rectangle(0, 0, 960, 540)),
            Entry(monitor, new Rectangle(960, 540, 960, 540))
        }, IntPtr.Zero, 1, "tab");

        var single = registry.Register("primary", null, monitor, IntPtr.Zero, 1, "tab");

        foreach (var block in group)
        {
            Assert.False(registry.TryMapPoint(block.ViewId, null, null, 1, IntPtr.Zero, "tab",
                100, 100, out _, out _, out _, out var stale));
            Assert.Contains("stale or unknown", stale);
            Assert.Contains($"the current view_id is \"{single.ViewId}\"", stale);
            Assert.Contains("An older crop/view is rejected instead of silently reusing the latest mutable crop", stale);
            Assert.Contains("before clicking/scrolling", stale);

            Assert.False(registry.TryResolveForZoom(block.ViewId, null, 1, IntPtr.Zero, "tab",
                out _, out var zoomStale));
            Assert.Contains("stale or unknown", zoomStale);
            Assert.Contains($"the current view_id is \"{single.ViewId}\"", zoomStale);
            Assert.Contains("before zooming", zoomStale);
        }

        Assert.Null(registry.CurrentGroup);
        Assert.True(registry.TryMapPoint(single.ViewId, null, null, 1, IntPtr.Zero, "tab",
            500, 500, out _, out _, out var resolved, out var error), error);
        Assert.Equal(single.ViewId, resolved.ViewId);
    }

    [Fact]
    public void NewScanGroup_ReplacesPreviousGroup_AndOldIdsAreStale()
    {
        var registry = new BrowserViewRegistry();
        var monitor = new Rectangle(0, 0, 1000, 1000);
        var first = registry.RegisterGroup(new[]
        {
            new BrowserViewGroupEntry("primary", new PcTools.ScreenshotCrop(0, 0, 500, 1000),
                new Rectangle(0, 0, 500, 1000), monitor),
            new BrowserViewGroupEntry("primary", new PcTools.ScreenshotCrop(500, 0, 500, 1000),
                new Rectangle(500, 0, 500, 1000), monitor)
        }, IntPtr.Zero, 1, "tab");

        var second = registry.RegisterGroup(new[]
        {
            new BrowserViewGroupEntry("primary", new PcTools.ScreenshotCrop(0, 0, 1000, 500),
                new Rectangle(0, 0, 1000, 500), monitor)
        }, IntPtr.Zero, 1, "tab");

        foreach (var old in first)
        {
            Assert.False(registry.TryResolve(old.ViewId, null, null, 1, IntPtr.Zero, "tab",
                out _, out var stale));
            Assert.Contains("stale or unknown", stale);
            Assert.Contains("current view_ids are", stale);
            Assert.Contains($"\"{second[0].ViewId}\"", stale);
        }

        Assert.NotNull(registry.CurrentGroup);
        Assert.Equal(second[0].ViewId, registry.CurrentGroup![0].ViewId);
        Assert.True(registry.TryResolve(second[0].ViewId, null, null, 1, IntPtr.Zero, "tab",
            out _, out var error), error);
    }

    [Fact]
    public void Group_RejectsEpochWindowTabRegionAndCropMismatch()
    {
        var registry = new BrowserViewRegistry();
        var monitor = new Rectangle(0, 0, 1000, 1000);
        var view = registry.RegisterGroup(new[]
        {
            Entry(monitor, new Rectangle(0, 0, 500, 500))
        }, (IntPtr)0x123, 7, "1.2")[0];

        Assert.False(registry.TryMapPoint(view.ViewId, null, null, 8, (IntPtr)0x123, "1.2",
            10, 10, out _, out _, out _, out var epochError));
        Assert.Contains("earlier task", epochError);

        Assert.False(registry.TryMapPoint(view.ViewId, null, null, 7, (IntPtr)0x999, "1.2",
            10, 10, out _, out _, out _, out var windowError));
        Assert.Contains("different browser window", windowError);

        Assert.False(registry.TryMapPoint(view.ViewId, null, null, 7, (IntPtr)0x123, "9.9",
            10, 10, out _, out _, out _, out var tabError));
        Assert.Contains("selected task tab changed", tabError);

        Assert.False(registry.TryMapPoint(view.ViewId, "2", null, 7, (IntPtr)0x123, "1.2",
            10, 10, out _, out _, out _, out var regionError));
        Assert.Contains("does not match view_id", regionError);

        var otherCrop = new PcTools.ScreenshotCrop(0, 0, 100, 100);
        Assert.False(registry.TryMapPoint(view.ViewId, null, otherCrop, 7, (IntPtr)0x123, "1.2",
            10, 10, out _, out _, out _, out var cropError));
        Assert.Contains("crop_*", cropError);

        Assert.True(registry.TryMapPoint(view.ViewId, "primary", view.Crop, 7, (IntPtr)0x123, "1.2",
            10, 10, out _, out _, out _, out var okError), okError);
    }

    [Fact]
    public void ZoomParent_AcceptsGroupView_AndRejectsUnknownIds()
    {
        var registry = new BrowserViewRegistry();
        var monitor = new Rectangle(0, 0, 2000, 1000);
        var group = registry.RegisterGroup(new[]
        {
            Entry(monitor, new Rectangle(0, 0, 1000, 1000)),
            Entry(monitor, new Rectangle(1000, 0, 1000, 1000))
        }, IntPtr.Zero, 2, "tab");

        foreach (var view in group)
        {
            Assert.True(registry.TryResolveForZoom(view.ViewId, null, 2, IntPtr.Zero, "tab",
                out var parent, out var error), error);
            Assert.Equal(view.ViewId, parent.ViewId);
        }

        Assert.False(registry.TryResolveForZoom("v999", null, 2, IntPtr.Zero, "tab",
            out _, out var unknown));
        Assert.Contains("stale or unknown", unknown);
    }

    [Fact]
    public void Clear_InvalidatesGroup_AndReportsNoViewAvailable()
    {
        var registry = new BrowserViewRegistry();
        var monitor = new Rectangle(0, 0, 1000, 1000);
        var group = registry.RegisterGroup(new[]
        {
            Entry(monitor, new Rectangle(0, 0, 500, 1000)),
            Entry(monitor, new Rectangle(500, 0, 500, 1000))
        }, IntPtr.Zero, 1, "tab");

        registry.Clear();

        Assert.Null(registry.Current);
        Assert.Null(registry.CurrentGroup);
        foreach (var view in group)
        {
            Assert.False(registry.TryResolve(view.ViewId, null, null, 1, IntPtr.Zero, "tab",
                out _, out var error));
            Assert.Contains("no screenshot/action view is available yet", error);
        }
    }

    [Fact]
    public void SingleView_StillReplacesPreviousSingle_WithExactStaleMessage()
    {
        var registry = new BrowserViewRegistry();
        var first = registry.Register("primary", null, new Rectangle(0, 0, 800, 600), IntPtr.Zero, 1, "tab");
        var second = registry.Register("primary", null, new Rectangle(0, 0, 800, 600), IntPtr.Zero, 1, "tab");

        Assert.Equal("v1", first.ViewId);
        Assert.Equal("v2", second.ViewId);
        Assert.False(registry.TryResolve(first.ViewId, null, null, 1, IntPtr.Zero, "tab",
            out _, out var stale));
        Assert.Equal(
            "Error: view_id \"v1\" is stale or unknown (the current view_id is \"v2\"). " +
            "An older crop/view is rejected instead of silently reusing the latest mutable crop; " +
            "take a fresh screenshot (or use the latest action result's view) before clicking/scrolling.",
            stale);
        Assert.Equal(second.ViewId, registry.Current!.Value.ViewId);
    }

    [Fact]
    public void BlockViewHint_ContainsRequiredPromptWording()
    {
        var hint = PcTools.ScreenshotBlockViewHint("v7");

        Assert.Contains("view_id=\"v7\"", hint);
        Assert.Contains(
            "pass this block's view_id with click_at/scroll_at/mouse_move aimed from that block; " +
            "coordinates are normalized 0-1000 across that block image",
            hint);
    }

    [Fact]
    public void BlockViewGeometry_UsesMonitorBounds_WhileSingleViewKeepsBoundsCheck()
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var blockBounds = new Rectangle(1800, 900, 120, 180);
        var crop = PcTools.ScreenshotCrop.FromBounds(monitor, blockBounds);
        var blockView = new BrowserViewRecord("v9", "primary", crop, blockBounds, IntPtr.Zero, 1, "tab", 9)
        {
            MonitorBounds = monitor
        };

        Assert.True(PcTools.ViewGeometryStillMatches(blockView, monitor, new Rectangle(1799, 899, 120, 180)));
        Assert.False(PcTools.ViewGeometryStillMatches(blockView, new Rectangle(0, 0, 1280, 720), blockBounds));

        var single = new BrowserViewRecord("v10", "primary", null, new Rectangle(0, 0, 500, 500), IntPtr.Zero, 1, "tab", 10);
        Assert.True(PcTools.ViewGeometryStillMatches(single, monitor, new Rectangle(0, 0, 500, 500)));
        Assert.False(PcTools.ViewGeometryStillMatches(single, monitor, new Rectangle(0, 0, 500, 480)));
    }

    [Fact]
    public void AgentGroupRegistration_RegistersAllBlocks_WithDistinctViewIds()
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var entries = new[]
        {
            Entry(monitor, new Rectangle(0, 0, 960, 1080)),
            Entry(monitor, new Rectangle(960, 0, 960, 1080))
        };
        try
        {
            var views = PcTools.RegisterScreenshotViewGroup(entries);

            Assert.Equal(2, views.Count);
            Assert.NotEqual(views[0].ViewId, views[1].ViewId);
            foreach (var view in views)
            {
                Assert.Equal(monitor, view.MonitorBounds);
                Assert.True(PcTools.Views.TryResolve(view.ViewId, null, null, view.TaskEpoch,
                    view.WindowHandle, view.TabIdentity, out var resolved, out var error), error);
                Assert.Equal(view.ViewId, resolved.ViewId);
                Assert.Equal(view.Bounds, resolved.Bounds);
            }
        }
        finally
        {
            PcTools.Views.Clear();
        }
    }
}
