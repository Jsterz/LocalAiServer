using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness.Tools;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class VisionClickRegressionTests
{
    [Fact]
    public async Task SearchSubmit_OnVerifiedSelectedTab_StillAllowsNextClick()
    {
        var hwnd = (IntPtr)0x123;
        var backend = new FakeBrowserUiBackend();
        var runtimeId = new[] { 42, 2885100, 4, -61 };
        var address = "https://9anime.mov/search?q=mushoku";
        backend.TabsByHwnd[hwnd] = new List<BrowserPageInfo.BrowserTab>
        {
            new("Search", runtimeId, true, 0, 0)
        };
        backend.AddressByHwnd[hwnd] = address;

        var result = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, runtimeId, address, "Search", new Uri("https://9anime.mov/"),
            true, (_, _) => false, _ => false, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(result.SelectedTabVerified);
    }

    [Fact]
    public void CrossHostSearch_ReanchorsTaskUri_WhenTabVerified()
    {
        var current = new Uri("https://9anime.mov/");
        const string observed = "https://results.other-host.test/?q=mushoku";

        var trusted = BrowserTaskAddressPolicy.Apply(
            current, observed, "Search", (_, _) => false, _ => false, trustSelectedTab: true);
        Assert.True(trusted.AcceptedAsTaskPage);
        Assert.Equal(observed, trusted.UpdatedUri!.AbsoluteUri);

        var untrusted = BrowserTaskAddressPolicy.Apply(
            current, observed, "Search", (_, _) => false, _ => false, trustSelectedTab: false);
        Assert.False(untrusted.AcceptedAsTaskPage);
    }

    [Fact]
    public async Task PostConfirmRevalidation_ReturnsNullWhenFocusIsAlreadyIntended()
    {
        var backend = new FakeBrowserUiBackend { Foreground = (IntPtr)0x123 };

        var error = await BrowserTargetRevalidation.RestoreIntendedTargetAsync(
            backend, (IntPtr)0x123, CancellationToken.None);

        Assert.Null(error);
        Assert.DoesNotContain(backend.Events, e => e.StartsWith("activate:", StringComparison.Ordinal));
    }

    [Fact]
    public void WindowView_MapsNormallyAndDetectsMovedOrMinimizedWindow()
    {
        var virtualScreen = new Rectangle(0, 0, 3840, 1080);
        var windowRect = new Rectangle(1920, 0, 1920, 1080);

        Assert.True(PcTools.TryPlanWindowView(windowRect, virtualScreen, null, null,
            out _, out var bounds, out var error), error);
        Assert.Equal(new Rectangle(1920, 0, 1920, 1080), bounds);
        Assert.Equal((1920, 0), PcTools.MapNormalizedToScreen(0, 0, bounds));
        Assert.Equal((3839, 1079), PcTools.MapNormalizedToScreen(1000, 1000, bounds));

        var view = new BrowserViewRecord("v1", "2", null, bounds, (IntPtr)0x123, 1, null, 1)
        {
            WindowScoped = true,
            WindowAnchorBounds = bounds
        };

        Assert.True(PcTools.WindowGeometryMatches(view, bounds, false, virtualScreen));
        Assert.False(PcTools.WindowGeometryMatches(view, new Rectangle(1921, 0, 1920, 1080), false, virtualScreen));
        Assert.False(PcTools.WindowGeometryMatches(view, bounds, true, virtualScreen));
    }

    [Fact]
    public void WindowScopedChange_IsMoreSensitiveThanMonitor()
    {
        Assert.True(PcTools.IsSignificantChange(0.003, true));
        Assert.False(PcTools.IsSignificantChange(0.003, false));

        const int width = 10;
        const int height = 10;
        const int stride = 40;
        var first = new byte[stride * height];
        var second = new byte[stride * height];
        for (var i = 0; i < first.Length; i++) first[i] = 100;
        Array.Copy(first, second, first.Length);
        for (var pixel = 0; pixel < 2; pixel++)
        {
            var offset = pixel * 4;
            second[offset] = 255;
            second[offset + 1] = 255;
            second[offset + 2] = 255;
        }

        var a = new PcTools.ScreenFingerprint(first, stride, width, height);
        var b = new PcTools.ScreenFingerprint(second, stride, width, height);
        Assert.Equal(0.02, a.ChangeFraction(b), 9);
    }

    [Fact]
    public void ClickWithVerifiedVisibleChange_CountsAsProgress()
    {
        var call = new ToolCall("1", "click_at", "{\"x\":10,\"y\":10,\"view_id\":\"v9\"}");
        var changed = new ToolResult(
            "Clicked left at screen (10,10).",
            ScreenChanged: true, Settled: true, InputApplied: true, Dispatched: true);
        var unchanged = new ToolResult(
            "Clicked left at screen (10,10).",
            ScreenChanged: false, Settled: true, InputApplied: true, Dispatched: true);

        Assert.True(ChatClient.IsProgressCall(call, changed, new Dictionary<int, string>()));
        Assert.False(ChatClient.IsProgressCall(call, unchanged, new Dictionary<int, string>()));
    }

    [Fact]
    public void ScreenshotWindow_DefaultsToTaskWindowOnlyDuringTask()
    {
        using var empty = JsonDocument.Parse("{}");
        using var firefox = JsonDocument.Parse("{\"window\":\"Firefox\"}");

        Assert.Equal("task", SystemTools.ResolveScreenshotWindow(empty.RootElement, true));
        Assert.Null(SystemTools.ResolveScreenshotWindow(empty.RootElement, false));
        Assert.Equal("Firefox", SystemTools.ResolveScreenshotWindow(firefox.RootElement, true));
    }
}
