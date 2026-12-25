using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class WindowToolsStateTests
{
    [Fact]
    public void IsFullscreenRect_ExactMonitorBounds_IsFullscreen()
    {
        Assert.True(WindowTools.IsFullscreenRect(new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1920, 1080)));
    }

    [Fact]
    public void IsFullscreenRect_ExtendsPastMonitorBounds_IsFullscreen()
    {
        Assert.True(WindowTools.IsFullscreenRect(new Rectangle(-8, -8, 1936, 1096), new Rectangle(0, 0, 1920, 1080)));
    }

    [Fact]
    public void IsFullscreenRect_TaskbarReducedRect_IsNotFullscreen()
    {
        Assert.False(WindowTools.IsFullscreenRect(new Rectangle(0, 0, 1920, 1040), new Rectangle(0, 0, 1920, 1080)));
    }

    [Fact]
    public void IsFullscreenRect_NormalWindow_IsNotFullscreen()
    {
        Assert.False(WindowTools.IsFullscreenRect(new Rectangle(100, 100, 800, 600), new Rectangle(0, 0, 1920, 1080)));
    }

    [Fact]
    public void SnapshotAll_ReturnsNonNullList_AndDoesNotThrow()
    {
        var windows = WindowTools.SnapshotAll();
        Assert.NotNull(windows);
        foreach (var window in windows)
        {
            Assert.NotNull(window.Title);
            Assert.NotNull(window.ProcessName);
            Assert.True(window.WorkingSetBytes >= 0);
        }
    }
}
