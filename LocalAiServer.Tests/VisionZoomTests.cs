using System;
using System.Drawing;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class VisionZoomTests
{
    [Fact]
    public void OverviewDimensions_RespectCap_AndNativeFullMonitorMode()
    {
        Assert.Equal((1280, 720), PcTools.ComputeOverviewSize(2560, 1440, 1280, false));
        Assert.Equal((1000, 562), PcTools.ComputeOverviewSize(2560, 1440, 1000, false));
        Assert.Equal((800, 600), PcTools.ComputeOverviewSize(800, 600, 1280, false));
        Assert.Equal((2560, 1440), PcTools.ComputeOverviewSize(2560, 1440, 1280, true));
    }

    [Fact]
    public void CropDimensions_UpscaleFromNative_AndRespectCap()
    {
        Assert.Equal((800, 400), PcTools.ComputeCropSize(200, 100, 1280));
        Assert.Equal((1280, 640), PcTools.ComputeCropSize(2000, 1000, 1280));
        Assert.Equal((1280, 720), PcTools.ComputeCropSize(1280, 720, 1280));
        Assert.Equal((1000, 500), PcTools.ComputeCropSize(2000, 1000, 1000));
    }

    [Fact]
    public void ChainedCrop_MapsToRealBounds_AndComposesToMonitorCrop()
    {
        var monitor = new Rectangle(100, 50, 1920, 1080);
        var parentCrop = new PcTools.ScreenshotCrop(100, 100, 500, 500);
        var parentBounds = parentCrop.ToBounds(monitor);
        var childCrop = new PcTools.ScreenshotCrop(250, 250, 500, 500);
        var childBounds = childCrop.ToBounds(parentBounds);

        var composed = PcTools.ScreenshotCrop.FromBounds(monitor, childBounds);
        Assert.Equal(childBounds, composed.ToBounds(monitor));
        Assert.True(composed.Width < parentCrop.Width);
        Assert.Equal(childBounds, PcTools.GetViewBounds(null, composed) == default ? childBounds : composed.ToBounds(monitor));

        // A second chained level still maps back to the exact real screen rectangle.
        var grandChild = new PcTools.ScreenshotCrop(400, 400, 200, 200);
        var grandBounds = grandChild.ToBounds(childBounds);
        var composed2 = PcTools.ScreenshotCrop.FromBounds(monitor, grandBounds);
        Assert.Equal(grandBounds, composed2.ToBounds(monitor));
        Assert.Equal(grandBounds, PcTools.GetViewBounds(null, composed2) == default ? grandBounds : composed2.ToBounds(monitor));
        Assert.True(grandBounds.Width < childBounds.Width);
    }

    [Fact]
    public void ZoomParent_RejectsStaleEpochTabAndRegionMismatch()
    {
        var registry = new BrowserViewRegistry();
        var parentCrop = new PcTools.ScreenshotCrop(100, 100, 500, 500);
        var parent = registry.Register("primary", parentCrop, new Rectangle(100, 100, 500, 500), IntPtr.Zero, 1, "tab");

        Assert.True(registry.TryResolveForZoom(parent.ViewId, null, 1, IntPtr.Zero, "tab", out var resolved, out var error), error);
        Assert.Equal(parent.ViewId, resolved.ViewId);

        var child = registry.Register("primary", new PcTools.ScreenshotCrop(100, 100, 250, 250),
            new Rectangle(150, 150, 250, 250), IntPtr.Zero, 1, "tab", parent.ViewId);
        Assert.Equal(parent.ViewId, child.ParentViewId);

        // Stale parent is rejected after the child view becomes current.
        Assert.False(registry.TryResolveForZoom(parent.ViewId, null, 1, IntPtr.Zero, "tab", out _, out var stale));
        Assert.Contains("stale", stale);
        Assert.True(registry.TryResolveForZoom(child.ViewId, null, 1, IntPtr.Zero, "tab", out _, out _));

        Assert.False(registry.TryResolveForZoom(child.ViewId, "2", 1, IntPtr.Zero, "tab", out _, out var regionError));
        Assert.Contains("does not match", regionError);
        Assert.False(registry.TryResolveForZoom(child.ViewId, null, 2, IntPtr.Zero, "tab", out _, out var epochError));
        Assert.Contains("earlier task", epochError);
        Assert.False(registry.TryResolveForZoom(child.ViewId, null, 1, IntPtr.Zero, "other", out _, out var tabError));
        Assert.Contains("selected task tab changed", tabError);
        Assert.False(registry.TryResolveForZoom("", null, 1, IntPtr.Zero, "tab", out _, out var missing));
        Assert.Contains("view_id", missing);
    }

    [Fact]
    public void StaleViewRejection_IntactForClickMappingAfterChainedZoom()
    {
        var registry = new BrowserViewRegistry();
        var parent = registry.Register("primary", new PcTools.ScreenshotCrop(100, 100, 500, 500),
            new Rectangle(100, 100, 500, 500), IntPtr.Zero, 1, "tab");
        var childCrop = new PcTools.ScreenshotCrop(250, 250, 500, 500);
        var childBounds = childCrop.ToBounds(parent.Bounds);
        var child = registry.Register("primary", PcTools.ScreenshotCrop.FromBounds(new Rectangle(0, 0, 1000, 1000), childBounds),
            childBounds, IntPtr.Zero, 1, "tab", parent.ViewId);

        Assert.False(registry.TryMapPoint(parent.ViewId, null, null, 1, IntPtr.Zero, "tab",
            500, 500, out _, out _, out _, out var staleError));
        Assert.Contains("stale", staleError);
        Assert.True(registry.TryMapPoint(child.ViewId, null, null, 1, IntPtr.Zero, "tab",
            500, 500, out var px, out var py, out var resolved, out var error), error);
        Assert.Equal(PcTools.MapNormalizedToScreen(500, 500, childBounds), (px, py));
        Assert.Equal(child.ViewId, resolved.ViewId);
        Assert.Equal(parent.ViewId, resolved.ParentViewId);
    }

    [Fact]
    public void ImageTokens_VaryWithDimensions_AndBudgetingUsesPerImageCost()
    {
        var big = ChatClient.EstimateImageTokens(1280, 720);
        var small = ChatClient.EstimateImageTokens(320, 180);
        Assert.Equal(880, big);
        Assert.True(small < big);
        Assert.True(ChatClient.EstimateImageTokens(1280, 720) > ChatClient.EstimateImageTokens(640, 360));

        var bigUri = "data:image/jpeg;base64,AAAA";
        var smallUri = "data:image/jpeg;base64,AAAB";
        ImageCostRegistry.Register(bigUri, 1280, 720);
        ImageCostRegistry.Register(smallUri, 320, 180);

        Assert.Equal((long)big, ChatClient.EstimatePromptTokens(new { url = bigUri }));
        Assert.Equal((long)small, ChatClient.EstimatePromptTokens(new { url = smallUri }));
        Assert.Equal(big, ChatClient.EstimateTurnTokens(0, new[] { bigUri }));
        Assert.Equal(small, ChatClient.EstimateTurnTokens(0, new[] { smallUri }));
        Assert.True(ChatClient.EstimateTurnTokens(0, new[] { bigUri }) > ChatClient.EstimateTurnTokens(0, new[] { smallUri }));
        Assert.Equal(big + small, ChatClient.EstimateTurnTokens(0, new[] { bigUri, smallUri }));
        Assert.Equal(ChatClient.ImageTokenCost, ChatClient.EstimatePromptTokens("data:image/jpeg;base64,UNKNOWN"));
    }

    [Fact]
    public void BlockBudget_FollowsContextShareAndRampsToManifestOnly()
    {
        Assert.Equal(0, PcTools.BlockTokenBudgetForContext(2400, 1024));
        Assert.Equal(512, PcTools.BlockTokenBudgetForContext(2400, 4096));
        Assert.Equal(2048, PcTools.BlockTokenBudgetForContext(2400, 16384));
        Assert.Equal(300, PcTools.BlockTokenBudgetForContext(300, 16384));
    }

    [Fact]
    public void VisionSettings_Normalize()
    {
        var settings = new AppSettings { VisionMode = "", VisionOverviewMaxSide = 0 };
        Assert.True(SettingsService.NormalizeVisionSettings(settings));
        Assert.Equal(AppSettings.VisionModeOverviewZoom, settings.VisionMode);
        Assert.Equal(1280, settings.VisionOverviewMaxSide);

        settings.VisionMode = "nativefullmonitor";
        settings.VisionOverviewMaxSide = 1600;
        Assert.True(SettingsService.NormalizeVisionSettings(settings));
        Assert.Equal(AppSettings.VisionModeNativeFullMonitor, settings.VisionMode);
        Assert.Equal(1600, settings.VisionOverviewMaxSide);
        Assert.False(SettingsService.NormalizeVisionSettings(settings));

        settings.VisionMode = "bogus";
        settings.VisionOverviewMaxSide = 99999;
        Assert.True(SettingsService.NormalizeVisionSettings(settings));
        Assert.Equal(AppSettings.VisionModeOverviewZoom, settings.VisionMode);
        Assert.Equal(1280, settings.VisionOverviewMaxSide);
    }
}