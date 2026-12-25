using System.Drawing;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class WindowViewDispatchTests
{
    [Fact]
    public void WindowScopedStoredBoundsAreAcceptedEvenWhenTheyDifferFromTheMonitorRect()
    {
        var stored = new Rectangle(100, 80, 1280, 718);
        var region = new Rectangle(0, 0, 3840, 2160);

        var ok = BrowserViewGeometry.TryResolveDispatchBounds(stored, region, windowScoped: true, out var bounds, out var error);

        Assert.True(ok);
        Assert.Equal(stored, bounds);
        Assert.Equal("", error);
    }

    [Fact]
    public void MonitorScopedMismatchIsRefusedWithGeometryChangedError()
    {
        var stored = new Rectangle(100, 80, 1280, 718);
        var region = new Rectangle(0, 0, 3840, 2160);

        var ok = BrowserViewGeometry.TryResolveDispatchBounds(stored, region, windowScoped: false, out var bounds, out var error);

        Assert.False(ok);
        Assert.Equal(region, bounds);
        Assert.Contains("geometry changed", error);
        Assert.Contains("fresh screenshot", error);
    }

    [Fact]
    public void MonitorScopedMatchResolvesStoredBounds()
    {
        var stored = new Rectangle(0, 0, 1920, 1080);

        var ok = BrowserViewGeometry.TryResolveDispatchBounds(stored, stored, windowScoped: false, out var bounds, out var error);

        Assert.True(ok);
        Assert.Equal(stored, bounds);
        Assert.Equal("", error);
    }

    [Fact]
    public void NullStoredBoundsResolveToRegionBounds()
    {
        var region = new Rectangle(0, 0, 3840, 2160);

        var ok = BrowserViewGeometry.TryResolveDispatchBounds(null, region, windowScoped: false, out var bounds, out var error);

        Assert.True(ok);
        Assert.Equal(region, bounds);
        Assert.Equal("", error);
    }
}
