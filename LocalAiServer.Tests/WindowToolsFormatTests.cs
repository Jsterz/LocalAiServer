using System;
using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class WindowToolsFormatTests
{
    private static WindowTools.WindowInfo Info(
        Rectangle rect,
        bool maximized = false,
        bool minimized = false,
        bool active = false,
        bool fullscreen = false,
        long workingSetBytes = 0,
        IntPtr handle = default) =>
        new(handle == default ? new IntPtr(101) : handle, "Notes", 4321, "notepad",
            rect, new Rectangle(100, 120, 800, 600), maximized, minimized, active, fullscreen, workingSetBytes);

    [Fact]
    public void FormatWindowLine_NormalWindow_ContainsPidStateMonitorRectAndNoTask()
    {
        var w = Info(new Rectangle(100, 120, 800, 600));

        var line = WindowTools.FormatWindowLine(1, w, IntPtr.Zero, "monitor 1 (primary)");

        Assert.Contains("pid 4321", line);
        Assert.Contains("normal", line);
        Assert.Contains("monitor 1 (primary)", line);
        Assert.Contains("rect 100,120 800x600", line);
        Assert.DoesNotContain("[task]", line);
    }

    [Fact]
    public void FormatWindowLine_FullscreenWindow_ShowsFullscreen()
    {
        var w = Info(new Rectangle(0, 0, 1920, 1080), fullscreen: true);

        var line = WindowTools.FormatWindowLine(2, w, IntPtr.Zero, "monitor 1 (primary)");

        Assert.Contains("fullscreen", line);
        Assert.Contains("rect 0,0 1920x1080", line);
    }

    [Fact]
    public void FormatWindowLine_TaskAndActiveWindow_ShowsBothMarkers()
    {
        var handle = new IntPtr(555);
        var w = Info(new Rectangle(100, 120, 800, 600), active: true, handle: handle);

        var line = WindowTools.FormatWindowLine(3, w, handle, "monitor 1 (primary)");

        Assert.Contains("[active]", line);
        Assert.Contains("[task]", line);
    }

    [Fact]
    public void FormatWindowLine_ZeroWorkingSet_OmitsMemory()
    {
        var w = Info(new Rectangle(100, 120, 800, 600), workingSetBytes: 0);

        var line = WindowTools.FormatWindowLine(4, w, IntPtr.Zero, "monitor 1 (primary)");

        Assert.Contains("pid 4321)", line);
        Assert.DoesNotContain("GB", line);
        Assert.DoesNotContain("MB", line);
        Assert.DoesNotContain("KB", line);
    }

    [Fact]
    public void FormatWindowLine_LargeWorkingSet_ShowsGigabytes()
    {
        var w = Info(new Rectangle(100, 120, 800, 600), workingSetBytes: 1_500_000_000);

        var line = WindowTools.FormatWindowLine(5, w, IntPtr.Zero, "monitor 1 (primary)");

        Assert.Contains("1.4 GB", line);
    }

    [Fact]
    public void DescribeTargetForModel_FullscreenTarget_ContainsFullscreen()
    {
        var target = new WindowTools.TargetInfo(
            new IntPtr(700), "Video", "firefox", "monitor 1 (primary)", "1",
            new Rectangle(0, 0, 1920, 1080), new Rectangle(100, 100, 1200, 800),
            Minimized: false, Maximized: false, Fullscreen: true);

        var text = WindowTools.DescribeTargetForModel(target);

        Assert.Contains("fullscreen", text);
        Assert.Contains("window rect 0,0 1920x1080", text);
    }

    [Fact]
    public void FormatWindowLine_SubMegabyteWorkingSet_UsesMegabytesNotKilobytes()
    {
        var w = Info(new Rectangle(100, 120, 800, 600), workingSetBytes: 512_000);

        var line = WindowTools.FormatWindowLine(6, w, IntPtr.Zero, "monitor 1 (primary)");

        Assert.Contains(" MB)", line);
        Assert.DoesNotContain("KB", line);
        Assert.DoesNotContain(" kB", line);
    }
}
