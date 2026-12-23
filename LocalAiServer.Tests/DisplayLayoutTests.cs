using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class DisplayLayoutTests
{
    private static DisplaySnapshot Snapshot(
        int number, bool primary, string device, int x, int y, int width, int height) =>
        new(number, primary, device,
            new Rectangle(x, y, width, height),
            new Rectangle(x, y, width, Math.Max(1, height - 40)));

    private static IReadOnlyList<DisplaySnapshot> CurrentThreeMonitorSetup() => new[]
    {
        // Screen.AllScreens array order, not physical left-to-right order:
        // app monitor 1 = left primary (Windows display 3 / DISPLAY3)
        Snapshot(1, true, @"\\.\DISPLAY3", 0, 0, 1920, 1080),
        // app monitor 2 = right landscape (Windows display 1 / DISPLAY1)
        Snapshot(2, false, @"\\.\DISPLAY1", 3000, 0, 1920, 1080),
        // app monitor 3 = middle portrait (Windows display 2 / DISPLAY2)
        Snapshot(3, false, @"\\.\DISPLAY2", 1920, -115, 1080, 1920),
    };

    [Fact]
    public void CurrentThreeMonitorLayout_IsDescribedLeftToRight_WithOrientationAndWindowsNumbers()
    {
        var layout = DisplayLayout.Describe(CurrentThreeMonitorSetup());

        Assert.Equal(new[] { 1, 3, 2 }, layout.Select(d => d.MonitorNumber).ToArray());
        Assert.Equal(new[] { "landscape", "portrait", "landscape" }, layout.Select(d => d.Orientation).ToArray());
        Assert.Equal(new[] { "left side", "middle", "right side" }, layout.Select(d => d.Position).ToArray());
        Assert.Equal(new int?[] { 3, 2, 1 }, layout.Select(d => d.WindowsDisplayNumber).ToArray());
        Assert.Equal(new[] { true, false, false }, layout.Select(d => d.IsPrimary).ToArray());

        var chain = DisplayLayout.FormatChain(layout);
        Assert.Contains("3 monitor(s), left to right", chain);
        Assert.Contains("monitor \"1\" primary (left side, landscape, Windows display 3", chain);
        Assert.Contains("monitor \"3\" (middle, portrait, Windows display 2", chain);
        Assert.Contains("monitor \"2\" (right side, landscape, Windows display 1", chain);
    }

    [Fact]
    public void TwoMonitorHomeLayout_HasNoPortraitAssumption()
    {
        var home = new[]
        {
            Snapshot(1, true, @"\\.\DISPLAY1", 0, 0, 1920, 1080),
            Snapshot(2, false, @"\\.\DISPLAY2", 1920, 0, 1920, 1080),
        };

        var layout = DisplayLayout.Describe(home);
        var chain = DisplayLayout.FormatChain(layout);

        Assert.Equal(new[] { 1, 2 }, layout.Select(d => d.MonitorNumber).ToArray());
        Assert.All(layout, d => Assert.Equal("landscape", d.Orientation));
        Assert.Equal(new[] { "left side", "right side" }, layout.Select(d => d.Position).ToArray());
        Assert.DoesNotContain("portrait", chain, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2 monitor(s), left to right", chain);
    }

    [Fact]
    public void StatusDisplaySummary_ShowsCountAndMonitorResolutionsOnly()
    {
        var layout = DisplayLayout.Describe(new[]
        {
            Snapshot(1, true, @"\\.\DISPLAY1", 0, 0, 1024, 1024),
            Snapshot(2, false, @"\\.\DISPLAY2", 1024, 0, 3840, 2160),
        });

        Assert.Equal("1: 1024x1024, 2: 3840x2160", DisplayLayout.FormatStatusResolutions(layout));
    }

    [Fact]
    public void StatusDisplaySummary_UsesWindowsIdsInSpatialOrder_WithoutCountLine()
    {
        // Live PC: active GDI devices are DISPLAY5 (left primary), DISPLAY1 (right),
        // DISPLAY2 (middle portrait) -> Windows Settings IDs are 3, 1, 2 respectively.
        var layout = DisplayLayout.Describe(new[]
        {
            Snapshot(1, true, @"\\.\DISPLAY5", 0, 0, 1920, 1080),
            Snapshot(2, false, @"\\.\DISPLAY1", 3000, 0, 1920, 1080),
            Snapshot(3, false, @"\\.\DISPLAY2", 1920, -115, 1080, 1920),
        });

        Assert.Equal(
            "3: 1920x1080, 2: 1080x1920, 1: 1920x1080",
            DisplayLayout.FormatStatusResolutions(layout));
        Assert.DoesNotContain("Monitors", DisplayLayout.FormatStatusResolutions(layout));
    }

    [Fact]
    public void FindAt_ResolvesWindowCentreToSpatialMonitor()
    {
        var layout = DisplayLayout.Describe(CurrentThreeMonitorSetup());
        var windowOnPortrait = new Rectangle(2100, 100, 800, 900);

        var found = DisplayLayout.FindAt(windowOnPortrait, layout);

        Assert.NotNull(found);
        Assert.Equal(3, found!.MonitorNumber);
        Assert.Equal("middle, portrait, Windows display 2", found.Position + ", " + found.Orientation + ", Windows display " + found.WindowsDisplayNumber);
        Assert.Equal("monitor 3 (middle, portrait, Windows display 2)", DisplayLayout.Label(found));
    }

    [Fact]
    public void VerticallyStackedDisplays_AreDescribedTopToBottom()
    {
        var stacked = new[]
        {
            Snapshot(1, true, @"\\.\DISPLAY1", 0, 0, 1920, 1080),
            Snapshot(2, false, @"\\.\DISPLAY2", 0, 1080, 1920, 1080),
        };

        var layout = DisplayLayout.Describe(stacked);
        var chain = DisplayLayout.FormatChain(layout);

        Assert.Equal(new[] { "top", "bottom" }, layout.Select(d => d.Position).ToArray());
        Assert.Contains("top to bottom", chain);
    }
}
