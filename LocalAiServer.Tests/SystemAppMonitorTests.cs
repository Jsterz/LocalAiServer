using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class SystemAppMonitorTests
{
    private static readonly IReadOnlyList<DisplayInfo> Layout = DisplayLayout.Describe(new[]
    {
        new DisplaySnapshot(1, true, @"\\.\DISPLAY1", new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1920, 1040)),
        new DisplaySnapshot(2, false, @"\\.\DISPLAY2", new Rectangle(1920, 0, 2560, 1440), new Rectangle(1920, 0, 2560, 1400)),
    });

    private static WindowTools.WindowInfo Win(
        int handle,
        string title,
        string process,
        uint pid,
        Rectangle rect,
        bool maximized = false,
        bool minimized = false,
        bool active = false,
        bool fullscreen = false,
        Rectangle? restoreRect = null,
        long workingSetBytes = 0) =>
        new(new IntPtr(handle), title, pid, process, rect, restoreRect ?? rect,
            maximized, minimized, active, fullscreen, workingSetBytes);

    [Fact]
    public void Build_ClassifiesEachStateCorrectly()
    {
        var windows = new[]
        {
            Win(1, "Normal app", "app", 10, new Rectangle(100, 100, 800, 600)),
            Win(2, "Minimized app", "app", 11, new Rectangle(-32000, -32000, 160, 28),
                minimized: true, restoreRect: new Rectangle(100, 100, 800, 600)),
            Win(3, "Maximized app", "app", 12, new Rectangle(0, 0, 1920, 1080), maximized: true),
            Win(4, "Fullscreen app", "app", 13, new Rectangle(1920, 0, 2560, 1440), fullscreen: true),
        };
        var takenAt = new DateTime(2026, 1, 2, 3, 4, 5);

        var snap = SystemAppMonitor.Build(windows, Layout, IntPtr.Zero, takenAt);

        Assert.Equal(takenAt, snap.TakenAt);
        Assert.Equal(4, snap.Windows.Count);
        Assert.Equal(AppWindowState.Normal, snap.Windows.Single(w => w.Handle == new IntPtr(1)).State);
        Assert.Equal(AppWindowState.Minimized, snap.Windows.Single(w => w.Handle == new IntPtr(2)).State);
        Assert.Equal(AppWindowState.Maximized, snap.Windows.Single(w => w.Handle == new IntPtr(3)).State);
        Assert.Equal(AppWindowState.Fullscreen, snap.Windows.Single(w => w.Handle == new IntPtr(4)).State);
    }

    [Fact]
    public void Build_MinimizedWindow_UsesRestoreRectAndRestoreMonitor()
    {
        var restore = new Rectangle(2100, 100, 800, 600);
        var w = Win(5, "Minimized app", "app", 21, new Rectangle(-32000, -32000, 160, 28),
            minimized: true, restoreRect: restore);

        var snap = SystemAppMonitor.Build(new[] { w }, Layout, IntPtr.Zero, DateTime.Now);

        var info = Assert.Single(snap.Windows);
        Assert.Equal(AppWindowState.Minimized, info.State);
        Assert.Equal(restore, info.Bounds);
        Assert.Equal(2, info.MonitorNumber);
        Assert.Equal("monitor 2 (right side, landscape, Windows display 2)", info.MonitorLabel);
    }

    [Fact]
    public void Build_OrdersTaskWindowFirst_ThenActive_ThenProcessAndTitle()
    {
        var taskHandle = new IntPtr(0x2001);
        var windows = new[]
        {
            Win(0x1001, "Alpha", "notepad", 30, new Rectangle(100, 100, 500, 400)),
            Win(0x1002, "Beta", "chrome", 31, new Rectangle(100, 100, 500, 400), active: true),
            Win(0x1003, "Zeta", "explorer", 32, new Rectangle(100, 100, 500, 400), active: true),
            Win(0x2001, "Task", "taskmgr", 33, new Rectangle(100, 100, 500, 400)),
        };

        var snap = SystemAppMonitor.Build(windows, Layout, taskHandle, DateTime.Now);

        Assert.Equal(
            new[] { new IntPtr(0x2001), new IntPtr(0x1002), new IntPtr(0x1003), new IntPtr(0x1001) },
            snap.Windows.Select(w => w.Handle).ToArray());
        Assert.True(snap.Windows[0].IsTaskWindow);
        Assert.True(snap.Windows[1].Active);
        Assert.True(snap.Windows[2].Active);
        Assert.False(snap.Windows[3].Active);
    }

    [Fact]
    public void Format_IncludesTaskActiveMemoryStateMonitorAndRect()
    {
        var window = new AppWindowInfo(
            new IntPtr(0x3001),
            "Firefox \u2014 Watch",
            "firefox",
            4242,
            AppWindowState.Normal,
            new Rectangle(100, 120, 800, 600),
            2,
            "monitor 2 (right side, landscape, Windows display 2)",
            true,
            true,
            (long)(1.4 * 1073741824));
        var snap = new AppMonitorSnapshot(new DateTime(2026, 1, 2, 3, 4, 5), new[] { window });

        var text = SystemAppMonitor.Format(snap);

        Assert.Contains("App monitor (task manager, live): 1 app window(s).", text);
        Assert.Contains("[task] [active] \"Firefox \u2014 Watch\" (firefox, pid 4242, 1.4 GB): normal, monitor 2 (", text);
        Assert.Contains("rect 100,120 800x600", text);
    }

    [Fact]
    public void Format_TruncatesAtMaxWindows_AndAppendsMoreSuffix()
    {
        var windows = new[]
        {
            Win(1, "Alpha", "app", 1, new Rectangle(100, 100, 500, 400)),
            Win(2, "Beta", "app", 2, new Rectangle(200, 100, 500, 400)),
        };
        var snap = SystemAppMonitor.Build(windows, Layout, IntPtr.Zero, DateTime.Now);

        var text = SystemAppMonitor.Format(snap, maxWindows: 1);

        Assert.EndsWith("\u2026 (+1 more; call app_monitor for more)", text);
        Assert.DoesNotContain("\"Beta\"", text);
    }

    [Fact]
    public void Format_ZeroWindows_IsHeaderOnly()
    {
        var snap = SystemAppMonitor.Build(Array.Empty<WindowTools.WindowInfo>(), Layout, IntPtr.Zero, DateTime.Now);

        var text = SystemAppMonitor.Format(snap);

        Assert.Equal("App monitor (task manager, live): 0 app window(s).", text);
    }

    [Fact]
    public void DescribeForTool_Filter_KeepsOnlyMatchingProcessOrTitle()
    {
        var text = SystemAppMonitor.DescribeForTool("firefox", 5);

        if (text.StartsWith("App monitor: no app windows matched \"firefox\".", StringComparison.Ordinal))
        {
            return;
        }

        var lines = text.Split('\n');
        Assert.True(
            lines[0].StartsWith("App monitor (task manager, live): showing ", StringComparison.Ordinal),
            lines[0]);
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("\u2026 (", StringComparison.Ordinal)) continue;
            Assert.True(line.Contains("firefox", StringComparison.OrdinalIgnoreCase), line);
        }
    }

    [Fact]
    public void DescribeForTool_NoMatch_ReportsNoMatch()
    {
        var text = SystemAppMonitor.DescribeForTool("no-such-app-xyz", 5);

        Assert.StartsWith("App monitor: no app windows matched", text);
    }

    [Fact]
    public void Format_NearMaxChars_NeverExceedsLimitAndKeepsSuffixIntact()
    {
        var windows = new[]
        {
            Win(1, "Alpha window with a fairly long title", "app", 1, new Rectangle(100, 100, 500, 400)),
            Win(2, "Beta window with an equally long title", "app", 2, new Rectangle(200, 100, 500, 400)),
        };
        var snap = SystemAppMonitor.Build(windows, Layout, IntPtr.Zero, DateTime.Now);
        var full = SystemAppMonitor.Format(snap, maxWindows: 2, maxChars: 10000);
        var lines = full.Split('\n');
        var oneMore = "\u2026 (+1 more; call app_monitor for more)";
        var exact = lines[0].Length + 1 + lines[1].Length + 1 + oneMore.Length;
        Assert.True(exact >= 200, $"expected tight budget >= 200, was {exact}");

        var atExact = SystemAppMonitor.Format(snap, maxWindows: 2, maxChars: exact);
        Assert.Equal(exact, atExact.Length);
        Assert.EndsWith(oneMore, atExact);

        foreach (var maxChars in new[] { 200, 201, exact - 1, exact, exact + 1, exact + 5, exact + 40 })
        {
            if (maxChars < 200) continue;
            var text = SystemAppMonitor.Format(snap, maxWindows: 2, maxChars: maxChars);
            Assert.True(text.Length <= maxChars, $"maxChars {maxChars} produced {text.Length} chars");
            if (text.Contains('\n'))
            {
                var last = text.Split('\n')[^1];
                Assert.True(last.StartsWith("\u2026 (+", StringComparison.Ordinal), last);
            }
        }
    }

    private static AppMonitorSnapshot Snap(params WindowTools.WindowInfo[] windows) =>
        SystemAppMonitor.Build(windows, Layout, IntPtr.Zero, new DateTime(2026, 1, 2, 3, 4, 5));

    [Fact]
    public void Diff_NoChange_IsEmpty_AndFormatDeltaIsEmpty()
    {
        var before = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)));
        var after = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)));

        Assert.Empty(SystemAppMonitor.Diff(before, after));
        Assert.Equal("", SystemAppMonitor.FormatDelta(before, after));
    }

    [Fact]
    public void Diff_OnePixelJitter_IsEmpty()
    {
        var before = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)));
        var after = Snap(Win(1, "Alpha", "app", 10, new Rectangle(101, 99, 801, 599)));

        Assert.Empty(SystemAppMonitor.Diff(before, after));
    }

    [Fact]
    public void Diff_MovedToOtherMonitorAndMaximized_SingleEntryWithParts()
    {
        var before = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)));
        var after = Snap(Win(1, "Alpha", "app", 10, new Rectangle(1920, 0, 2560, 1440), maximized: true));

        var entry = Assert.Single(SystemAppMonitor.Diff(before, after));

        Assert.Contains("state normal \u2192 maximized", entry);
        Assert.Contains("moved from ", entry);
        Assert.Contains("resized 800x600 \u2192 2560x1440", entry);
    }

    [Fact]
    public void Diff_NewWindow_StartsWithNewWindowEntry()
    {
        var before = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)));
        var after = Snap(
            Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)),
            Win(2, "Beta", "app", 11, new Rectangle(1100, 100, 800, 600)));

        var change = Assert.Single(SystemAppMonitor.Diff(before, after));

        Assert.StartsWith("new window \"", change);
        Assert.Contains("\"Beta\" (app, pid 11): normal on ", change);
    }

    [Fact]
    public void Diff_ClosedWindow_StartsWithClosedEntry()
    {
        var before = Snap(
            Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)),
            Win(2, "Beta", "app", 11, new Rectangle(1100, 100, 800, 600)));
        var after = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)));

        var change = Assert.Single(SystemAppMonitor.Diff(before, after));

        Assert.StartsWith("closed \"", change);
        Assert.Equal("closed \"Beta\" (app)", change);
    }

    [Fact]
    public void Diff_ActiveChange_LastEntryIsActiveWindow()
    {
        var before = Snap(
            Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600), active: true),
            Win(2, "Beta", "app", 11, new Rectangle(1100, 100, 800, 600)));
        var after = Snap(
            Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)),
            Win(2, "Beta", "app", 11, new Rectangle(1100, 100, 800, 600), active: true),
            Win(3, "Gamma", "app", 12, new Rectangle(1200, 100, 500, 400)));

        var changes = SystemAppMonitor.Diff(before, after);

        Assert.True(changes.Count >= 2);
        Assert.StartsWith("new window \"", changes[0]);
        Assert.StartsWith("active window: ", changes[^1]);
        Assert.Equal("active window: \"Beta\" (app)", changes[^1]);
    }

    [Fact]
    public void Diff_TitleOnlyChange_IsEmpty()
    {
        var before = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600), workingSetBytes: 1000));
        var after = Snap(Win(1, "Alpha renamed", "app", 10, new Rectangle(100, 100, 800, 600), workingSetBytes: 5000));

        Assert.Empty(SystemAppMonitor.Diff(before, after));
    }

    [Fact]
    public void FormatDelta_WithChanges_StartsWithPrefix()
    {
        var before = Snap(Win(1, "Alpha", "app", 10, new Rectangle(100, 100, 800, 600)));
        var after = Snap(Win(1, "Alpha", "app", 10, new Rectangle(900, 100, 800, 600)));

        var text = SystemAppMonitor.FormatDelta(before, after);

        Assert.StartsWith("App monitor changes since your last step: ", text);
        Assert.Contains("moved to 900,100", text);
        Assert.EndsWith("still aims at the same relative spot in the window.", text);
    }
}
