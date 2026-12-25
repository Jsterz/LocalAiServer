using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BrowserClickViewTests
{
    [Fact]
    public async Task FailedCursorPlacement_SendsZeroClicks()
    {
        var backend = new FakeBrowserUiBackend
        {
            CursorPlacement = new BrowserCursorPlacement(false, 10, 20, "SetCursorPos failed (Win32 error 5)")
        };

        var result = await BrowserPointerDispatcher.ClickAsync(backend, 300, 400, "left", false, CancellationToken.None);

        Assert.False(result.Dispatched);
        Assert.Contains("SetCursorPos failed", result.Error);
        Assert.Contains("No click was sent", result.Error);
        Assert.Equal(1, backend.PlaceCursorCalls);
        Assert.Equal(0, backend.ClicksSent);
    }

    [Fact]
    public async Task FailedCursorPlacement_SendsZeroScrollEvents()
    {
        var backend = new FakeBrowserUiBackend
        {
            CursorPlacement = new BrowserCursorPlacement(false, 10, 20, "cursor readback mismatch")
        };

        var result = await BrowserPointerDispatcher.ScrollAsync(backend, 300, 400, 3, CancellationToken.None);

        Assert.False(result.Dispatched);
        Assert.Contains("cursor readback mismatch", result.Error);
        Assert.Equal(0, backend.ScrollsSent);
    }

    [Fact]
    public async Task SuccessfulCursorPlacement_DispatchesClickOnce()
    {
        var backend = new FakeBrowserUiBackend
        {
            CursorPlacement = new BrowserCursorPlacement(true, 300, 400, null)
        };

        var result = await BrowserPointerDispatcher.ClickAsync(backend, 300, 400, "right", true, CancellationToken.None);

        Assert.True(result.Dispatched);
        Assert.Equal(1, backend.ClicksSent);
        Assert.Equal("right", backend.LastButton);
        Assert.True(backend.LastDoubleClick);
    }

    [Fact]
    public void OlderCropOrViewIds_AreRejected()
    {
        var registry = new BrowserViewRegistry();
        var crop = new PcTools.ScreenshotCrop(0, 0, 500, 500);
        var first = registry.Register("primary", crop, new Rectangle(0, 0, 500, 500), IntPtr.Zero, 1, "tab-a");
        var second = registry.Register("primary", null, new Rectangle(0, 0, 1000, 1000), IntPtr.Zero, 1, "tab-a");

        Assert.True(registry.TryMapPoint(second.ViewId, null, null, 1, IntPtr.Zero, "tab-a",
            100, 100, out _, out _, out var resolved, out var currentError), currentError);
        Assert.Equal(second.ViewId, resolved.ViewId);

        Assert.False(registry.TryMapPoint(first.ViewId, null, null, 1, IntPtr.Zero, "tab-a",
            100, 100, out _, out _, out _, out var staleError));
        Assert.Contains("stale", staleError);

        Assert.False(registry.TryMapPoint("", null, null, 1, IntPtr.Zero, "tab-a",
            100, 100, out _, out _, out _, out var missingError));
        Assert.Contains("view_id", missingError);
    }

    [Fact]
    public void IdenticalNormalizedCoordinates_InDifferentCrops_AreDistinguished()
    {
        var registry = new BrowserViewRegistry();
        var leftCrop = new PcTools.ScreenshotCrop(0, 0, 500, 500);
        var rightCrop = new PcTools.ScreenshotCrop(500, 0, 500, 500);
        var leftBounds = new Rectangle(0, 0, 500, 1000);
        var rightBounds = new Rectangle(500, 0, 500, 1000);

        var left = registry.Register("primary", leftCrop, leftBounds, IntPtr.Zero, 1, "tab");
        var expectedLeft = PcTools.MapNormalizedToScreen(500, 500, leftBounds);
        var right = registry.Register("primary", rightCrop, rightBounds, IntPtr.Zero, 1, "tab");
        var expectedRight = PcTools.MapNormalizedToScreen(500, 500, rightBounds);

        Assert.NotEqual(expectedLeft, expectedRight);
        Assert.False(registry.TryMapPoint(left.ViewId, null, null, 1, IntPtr.Zero, "tab",
            500, 500, out _, out _, out _, out _));
        Assert.True(registry.TryMapPoint(right.ViewId, null, null, 1, IntPtr.Zero, "tab",
            500, 500, out var px, out var py, out var resolved, out var error), error);
        Assert.Equal(expectedRight, (px, py));
        Assert.Equal(rightCrop, resolved.Crop);
    }

    [Fact]
    public void ViewIdentity_RejectsEpochTabAndCropMismatch()
    {
        var registry = new BrowserViewRegistry();
        var crop = new PcTools.ScreenshotCrop(100, 100, 300, 300);
        var view = registry.Register("primary", crop, new Rectangle(100, 100, 300, 300), (IntPtr)0x123, 7, "1.2");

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
        Assert.Contains("does not match", regionError);

        var otherCrop = new PcTools.ScreenshotCrop(0, 0, 500, 500);
        Assert.False(registry.TryMapPoint(view.ViewId, null, otherCrop, 7, (IntPtr)0x123, "1.2",
            10, 10, out _, out _, out _, out var cropError));
        Assert.Contains("crop_*", cropError);
    }

    [Fact]
    public async Task FailedCursorPlacement_MoveReportsFailureAndPlacesNothingElse()
    {
        var backend = new FakeBrowserUiBackend
        {
            CursorPlacement = new BrowserCursorPlacement(false, 10, 20, "cursor readback mismatch")
        };

        var result = await BrowserPointerDispatcher.MoveAsync(backend, 300, 400, CancellationToken.None);

        Assert.False(result.Dispatched);
        Assert.Contains("cursor readback mismatch", result.Error);
        Assert.Contains("No mouse input was sent", result.Error);
        Assert.Equal(1, backend.PlaceCursorCalls);
        Assert.Equal(0, backend.ClicksSent);
        Assert.Equal(0, backend.ScrollsSent);
    }

    [Fact]
    public async Task SuccessfulCursorPlacement_MovePositionsWithoutClicking()
    {
        var backend = new FakeBrowserUiBackend
        {
            CursorPlacement = new BrowserCursorPlacement(true, 300, 400, null)
        };

        var result = await BrowserPointerDispatcher.MoveAsync(backend, 300, 400, CancellationToken.None);

        Assert.True(result.Dispatched);
        Assert.Equal(1, backend.PlaceCursorCalls);
        Assert.Equal(0, backend.ClicksSent);
        Assert.Equal(0, backend.ScrollsSent);
        Assert.Contains("cursor:300,400", backend.Events);
    }

    [Fact]
    public void BrowserBackForward_AreNavigationActions_MouseMoveRequiresDispatchedInput()
    {
        var back = new ToolCall("1", "browser_back", "{}");
        var forward = new ToolCall("2", "browser_forward", "{}");
        var move = new ToolCall("3", "mouse_move", "{\"x\":10,\"y\":20,\"view_id\":\"v1\"}");

        Assert.True(ChatClient.NavigationCapableResult(back, new ToolResult("ok")));
        Assert.True(ChatClient.NavigationCapableResult(forward, new ToolResult("ok")));
        Assert.True(ChatClient.IsActionSemanticallyVerified(back,
            new ToolResult("ok", NavigationVerified: true)));
        Assert.False(ChatClient.IsActionSemanticallyVerified(back,
            new ToolResult("hint only", NavigationVerified: false, ScreenChanged: true)));
        Assert.True(ChatClient.IsActionSemanticallyVerified(forward,
            new ToolResult("ok", NavigationVerified: true)));

        Assert.True(ChatClient.IsActionSemanticallyVerified(move,
            new ToolResult("moved", InputApplied: true, Dispatched: true)));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(move,
            new ToolResult("failed placement", Dispatched: false, InputApplied: false)));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(back,
            new ToolResult("refused", Dispatched: false, InputApplied: false)));
    }

    [Fact]
    public void RefusedOrDeniedActions_DoNotConsumeDispatchedAttemptBudget()
    {
        var click = new ToolCall("1", "click_at", "{\"x\":10,\"y\":10,\"view_id\":\"v1\"}");
        var type = new ToolCall("2", "type_text", "{\"text\":\"konosuba\",\"submit\":true}");
        var open = new ToolCall("3", "open_url", "{\"url\":\"https://example.test/\"}");

        Assert.False(ChatClient.CountsAsDispatchedAttempt(click, "Refused: browser chrome"));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(click,
            "Error: the user declined the click_at operation in the confirmation dialog."));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(click,
            new ToolResult("Error: could not place the cursor. No click was sent.", Dispatched: false)));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(click,
            new ToolResult("Error: stale view_id", Dispatched: false)));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(click,
            new ToolResult("Tried to navigate the task tab...", Dispatched: false, NavigationVerified: false)));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(open,
            new ToolResult("Tried to navigate the task tab...", Dispatched: false, NavigationVerified: false)));
        // Partial/unapplied input and blocked submits are unverified and do not consume budget.
        Assert.False(ChatClient.CountsAsDispatchedAttempt(type,
            new ToolResult("PARTIAL input: inserted 5 of 16", Dispatched: true, InputApplied: false, SubmitBlocked: true)));
        Assert.False(ChatClient.CountsAsDispatchedAttempt(type,
            new ToolResult("Submit blocked", Dispatched: true, InputApplied: true, SubmitBlocked: true)));

        Assert.True(ChatClient.CountsAsDispatchedAttempt(click,
            new ToolResult("Clicked left at screen (1,2)", Dispatched: true)));
    }

    [Fact]
    public void ViewGeometryChange_IsDetected()
    {
        var stored = new Rectangle(0, 0, 500, 500);
        Assert.True(BrowserViewGeometry.BoundsMatch(stored, new Rectangle(0, 0, 500, 500)));
        Assert.False(BrowserViewGeometry.BoundsMatch(stored, new Rectangle(0, 0, 500, 480)));
        Assert.False(BrowserViewGeometry.BoundsMatch(stored, new Rectangle(10, 0, 500, 500)));
        Assert.Contains("geometry changed", BrowserViewGeometry.GeometryChangedError("v4"));
    }

    [Fact]
    public void ChromePolicy_PermitsPageControls_RefusesAddressBookmarkControls_ConservativeTopBand()
    {
        var window = new Rectangle(0, 0, 1000, 800);
        var bounds = new BrowserPageInfo.PageContentBounds(0, 150, 1000, 800);

        Assert.Null(BrowserChromePolicy.Evaluate(
            new BrowserPointClassification(BrowserPointClass.Page, "page document/content"), bounds, window, 100, 80));
        Assert.NotNull(BrowserChromePolicy.Evaluate(
            new BrowserPointClassification(BrowserPointClass.Chrome, "address bar"), bounds, window, 100, 40));
        Assert.NotNull(BrowserChromePolicy.Evaluate(
            new BrowserPointClassification(BrowserPointClass.Chrome, "bookmarks toolbar"), bounds, window, 100, 90));
        Assert.NotNull(BrowserChromePolicy.Evaluate(
            new BrowserPointClassification(BrowserPointClass.Unknown, "unclassified"), null, window, 100, 100));
        Assert.Null(BrowserChromePolicy.Evaluate(
            new BrowserPointClassification(BrowserPointClass.Unknown, "unclassified"), bounds, window, 100, 500));
        Assert.NotNull(BrowserChromePolicy.Evaluate(
            new BrowserPointClassification(BrowserPointClass.Unknown, "unclassified"), bounds, window, 100, 40));
    }

    [Fact]
    public async Task InputGuard_TrustsVerifiedSelectedTab_AndFallsBackToUriWithoutRuntimeId()
    {
        var hwnd = (IntPtr)0x123;
        var backend = new FakeBrowserUiBackend();
        var taskUri = new Uri("https://example.test/search?q=konosuba");
        var expected = new[] { 1, 2 };

        backend.TabsByHwnd[hwnd] = new List<BrowserPageInfo.BrowserTab>
        {
            new("Search", new[] { 9, 9 }, true, 0, 0)
        };
        var mismatch = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, expected, "https://example.test/search?q=konosuba", "Search", taskUri,
            allowBlockedPage: true, (_, _) => false, _ => true, cancellationToken: CancellationToken.None);
        Assert.False(mismatch.Ok);
        Assert.Contains("different browser tab", mismatch.Error);

        backend.TabsByHwnd[hwnd] = new List<BrowserPageInfo.BrowserTab>
        {
            new("Search", new[] { 1, 2 }, true, 0, 0)
        };
        // A verified selected tab is trusted even when it navigated to a different page.
        var navigated = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, expected, "https://example.test/browse/konosuba", "Browse", taskUri,
            allowBlockedPage: true, (_, _) => false, _ => true, cancellationToken: CancellationToken.None);
        Assert.True(navigated.Ok);
        Assert.True(navigated.SelectedTabVerified);

        // A verified selected tab is trusted even when the address bar cannot be read.
        var unreadableAddressVerified = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, expected, null, "Search", taskUri,
            allowBlockedPage: true, (_, _) => false, _ => true, cancellationToken: CancellationToken.None);
        Assert.True(unreadableAddressVerified.Ok);

        // Without a runtime id the guard falls back to the exact full-URI task page check.
        var noRuntimeId = Array.Empty<int>();
        // Same selected tab, same host, different path: full-URI input guard refuses it.
        var sameHostDifferentPage = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, noRuntimeId, "https://example.test/browse/konosuba", "Browse", taskUri,
            allowBlockedPage: true, (_, _) => false, _ => true, cancellationToken: CancellationToken.None);
        Assert.False(sameHostDifferentPage.Ok);
        Assert.Contains("full URL does not match", sameHostDifferentPage.Error);

        // Unknown/unreadable address never authorizes input.
        var unknownAddress = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, noRuntimeId, null, "Search", taskUri,
            allowBlockedPage: true, (_, _) => false, _ => true, cancellationToken: CancellationToken.None);
        Assert.False(unknownAddress.Ok);
        Assert.Contains("address could not be read", unknownAddress.Error);

        // Exact full URI in the task tab is accepted.
        var exact = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, noRuntimeId, "https://example.test/search?q=konosuba", "Search", taskUri,
            allowBlockedPage: true, (_, _) => false, _ => true, cancellationToken: CancellationToken.None);
        Assert.True(exact.Ok);
        Assert.Null(exact.UpdatedUri);
    }

    [Fact]
    public async Task UnreadableTabStrip_WithKnownSelectedTabId_IsRefused()
    {
        var hwnd = (IntPtr)0x123;
        var backend = new FakeBrowserUiBackend();
        backend.TabsByHwnd[hwnd] = null;

        var result = await BrowserTabGuard.ValidateAsync(
            backend, hwnd, new[] { 1, 2 }, "https://example.test/", "Example",
            new Uri("https://example.test/"), allowBlockedPage: true, (_, _) => false, _ => true,
            cancellationToken: CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("could not verify", result.Error);
    }

    [Fact]
    public async Task RestoreIntendedTarget_AlreadyForeground_ReturnsNullWithoutActivating()
    {
        var browser = (IntPtr)0x123;
        var backend = new FakeBrowserUiBackend { Foreground = browser };

        var error = await BrowserTargetRevalidation.RestoreIntendedTargetAsync(
            backend, browser, CancellationToken.None);

        Assert.Null(error);
        Assert.Empty(backend.Events);
    }

    [Fact]
    public async Task RestoreIntendedTarget_ActivationFails_ReportsTitlesAndRefuses()
    {
        var browser = (IntPtr)0x123;
        var chat = (IntPtr)0x456;
        var backend = new FakeBrowserUiBackend
        {
            Foreground = chat,
            ActivateSucceeds = false
        };
        backend.TitleByHwnd[browser] = "Task Browser";
        backend.TitleByHwnd[chat] = "Chat Owner";

        var error = await BrowserTargetRevalidation.RestoreIntendedTargetAsync(
            backend, browser, CancellationToken.None);

        Assert.NotNull(error);
        Assert.StartsWith("Refused:", error);
        Assert.Contains("could not be restored to the foreground", error);
        Assert.Contains("Task Browser", error);
        Assert.Contains("Chat Owner", error);
        Assert.Equal(chat, backend.Foreground);
    }

    [Fact]
    public async Task RestoreIntendedTarget_ZeroHandle_ReturnsNull()
    {
        var chat = (IntPtr)0x456;
        var backend = new FakeBrowserUiBackend { Foreground = chat };

        var error = await BrowserTargetRevalidation.RestoreIntendedTargetAsync(
            backend, IntPtr.Zero, CancellationToken.None);

        Assert.Null(error);
        Assert.Empty(backend.Events);
    }
}
