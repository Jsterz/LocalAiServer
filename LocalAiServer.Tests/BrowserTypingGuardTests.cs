using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BrowserTypingGuardTests
{
    private static FakeBrowserUiBackend BackendWithFocus(BrowserPageInfo.BrowserFocusKind kind, string? value = "")
    {
        var backend = new FakeBrowserUiBackend();
        backend.CurrentFocus = new BrowserPageInfo.BrowserFocus(kind, value);
        return backend;
    }

    private static async Task<BrowserTypingResult> RunSubmitAsync(
        FakeBrowserUiBackend backend, BrowserTypingTarget target = BrowserTypingTarget.PageField,
        string text = "konosuba", IntPtr hwnd = default)
    {
        var frames = new FakeFrameProvider(backend.Events);
        return await BrowserTypingFlow.TypeAndMaybeSubmitAsync(
            backend, frames, hwnd, text, "primary", target, submit: true, CancellationToken.None);
    }

    [Fact]
    public void SearchFieldCandidateScoring_PrefersSearchLabelAndTopPageField()
    {
        var window = new System.Windows.Rect(0, 0, 1920, 1080);
        var searchRect = new System.Windows.Rect(500, 120, 600, 40);
        var commentRect = new System.Windows.Rect(1200, 800, 600, 60);

        var namedSearch = BrowserPageInfo.ScoreSearchFieldCandidate(
            "Search", "", "", (int)window.Top, (int)window.Height, searchRect);
        var unlabeledTop = BrowserPageInfo.ScoreSearchFieldCandidate(
            "", "", "", (int)window.Top, (int)window.Height, searchRect);
        var commentBox = BrowserPageInfo.ScoreSearchFieldCandidate(
            "", "", "", (int)window.Top, (int)window.Height, commentRect);

        Assert.True(namedSearch > unlabeledTop);
        Assert.True(unlabeledTop >= 45);
        Assert.True(namedSearch > commentBox);
        Assert.Equal(-1, BrowserPageInfo.ScoreSearchFieldCandidate(
            "Search", "", "", (int)window.Top, (int)window.Height, System.Windows.Rect.Empty));
    }

    [Theory]
    [InlineData("AddressBar")]
    [InlineData("Page")]
    [InlineData("Unknown")]
    public async Task WrongOrUnknownFocus_CannotTypeOrSubmitSiteQuery(string kindName)
    {
        var kind = Enum.Parse<BrowserPageInfo.BrowserFocusKind>(kindName);
        var backend = BackendWithFocus(kind, "something");

        var result = await RunSubmitAsync(backend);

        Assert.True(result.Refused);
        Assert.False(result.InputApplied);
        Assert.False(result.SubmitAttempted);
        Assert.Empty(backend.TypedChunks);
        Assert.Empty(backend.Keys);
        Assert.Equal(0, backend.EnterPressed);
        Assert.False(result.Dispatched);
    }

    [Fact]
    public async Task UnreadablePageField_ReturnsRecoveryResultWithoutInput()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "old");
        backend.FieldReadable = false;

        var result = await RunSubmitAsync(backend);

        Assert.True(result.Refused);
        Assert.False(result.InputApplied);
        Assert.Empty(backend.TypedChunks);
        Assert.Equal(0, backend.EnterPressed);
        Assert.Contains("Refused", result.Message);
    }

    [Fact]
    public async Task EmptyPageFieldAfterTyping_CannotSubmit()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        // Typing returns success events but the field stays empty (nothing landed).
        backend.TypeHandler = (_, _) => new BrowserTextInputResult(true, 16, 16, null);

        var result = await RunSubmitAsync(backend);

        Assert.False(result.InputApplied);
        Assert.True(result.SubmitBlocked);
        Assert.False(result.SubmitAttempted);
        Assert.Equal(0, backend.EnterPressed);
    }

    [Fact]
    public async Task TruncatedFieldText_CannotSubmit_AndStopsAfterOneCorrection()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        backend.TypeHandler = (text, fake) =>
        {
            // Simulate dropped leading characters ("konosuba" -> "uba").
            fake.FakeSetField(text.Length > 3 ? text[^3..] : text);
            var events = text.Length * 2;
            return new BrowserTextInputResult(true, events, events, null);
        };

        var result = await RunSubmitAsync(backend);

        Assert.False(result.InputApplied);
        Assert.True(result.SubmitBlocked);
        Assert.Equal(0, backend.EnterPressed);
        // ctrl+a before first typing + ctrl+a before the single correction attempt.
        Assert.Equal(2, backend.Keys.Count(k => k == "ctrl+a"));
        Assert.DoesNotContain("enter", backend.Keys);
        Assert.Contains("instead of", result.Message);
    }

    [Fact]
    public async Task StalePlusNewFieldText_CannotSubmit()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "old");
        backend.TypeHandler = (text, fake) =>
        {
            // Stale prefix survives despite select-all (Contains would have accepted this).
            fake.FakeSetField("old" + text);
            var events = text.Length * 2;
            return new BrowserTextInputResult(true, events, events, null);
        };

        var result = await RunSubmitAsync(backend);

        Assert.False(result.InputApplied);
        Assert.True(result.SubmitBlocked);
        Assert.Equal(0, backend.EnterPressed);
        Assert.Contains("oldkonosuba", result.Message);
    }

    [Fact]
    public async Task ExactPageFieldViaSetValue_SubmitsOnce()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "stale old query");
        backend.SetValueCanSet = true;
        backend.SetValueApplied = true;
        backend.SetValueUpdatesField = true;

        var result = await RunSubmitAsync(backend);

        Assert.False(result.Refused);
        Assert.True(result.InputApplied);
        Assert.True(result.SubmitAttempted);
        Assert.False(result.SubmitBlocked);
        Assert.Equal(1, backend.SetValueCalls);
        Assert.Empty(backend.TypedChunks);
        Assert.Equal(1, backend.EnterPressed);
        Assert.Contains("SetValue", result.Message);
    }

    [Fact]
    public async Task ExactPageFieldViaKeyboardFallback_SelectsReplacesAndSubmitsOnce()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "stale");
        backend.SetValueCanSet = false;

        var result = await RunSubmitAsync(backend);

        Assert.False(result.Refused);
        Assert.True(result.InputApplied);
        Assert.True(result.SubmitAttempted);
        Assert.False(result.SubmitBlocked);
        Assert.Equal("konosuba", backend.FakeFieldValue);
        Assert.Equal("ctrl+a", backend.Keys[0]);
        Assert.Equal(1, backend.Keys.Count(k => k == "enter"));
        Assert.Equal(1, backend.EnterPressed);
        Assert.Equal(1, backend.Keys.Count(k => k == "ctrl+a"));
    }

    [Fact]
    public async Task PartialInput_IsReportedWithoutBlindRetryOrSubmit()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        backend.TypeHandler = (text, fake) =>
        {
            fake.FakeSetField(text[..Math.Min(3, text.Length)]);
            return new BrowserTextInputResult(true, 5, text.Length * 2, "partial SendInput");
        };

        var result = await RunSubmitAsync(backend);

        Assert.False(result.Refused);
        Assert.False(result.InputApplied);
        Assert.True(result.InputPartial);
        Assert.True(result.SubmitBlocked);
        Assert.Equal(0, backend.EnterPressed);
        Assert.Single(backend.TypedChunks);
        Assert.Equal(1, backend.Keys.Count(k => k == "ctrl+a"));
        Assert.Contains("PARTIAL", result.Message);
        Assert.Contains("5", result.Message);
        Assert.Contains("kon", result.Message); // actual field state preserved for recovery
        Assert.DoesNotContain("enter", backend.Keys);
    }

    [Fact]
    public async Task PostTypePreEnterBaseline_IsCapturedAfterReadbackAndBeforeEnter()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        backend.SetValueCanSet = false;
        var frames = new FakeFrameProvider(backend.Events);

        var result = await BrowserTypingFlow.TypeAndMaybeSubmitAsync(
            backend, frames, IntPtr.Zero, "konosuba", "primary", BrowserTypingTarget.PageField,
            submit: true, CancellationToken.None);

        Assert.True(result.InputApplied);
        Assert.True(result.SubmitAttempted);
        Assert.True(result.PostTypeBaselineCaptured);
        var baselineIndex = backend.Events.FindIndex(e => e.StartsWith("baseline:", StringComparison.Ordinal));
        var enterIndex = backend.Events.IndexOf("key:enter");
        var typeIndex = backend.Events.FindIndex(e => e.StartsWith("type:", StringComparison.Ordinal));
        var lastReadBeforeBaseline = backend.Events.Take(baselineIndex)
            .Select((e, i) => (e, i))
            .Where(x => x.e.StartsWith("focus_read:", StringComparison.Ordinal))
            .Select(x => x.i)
            .DefaultIfEmpty(-1)
            .Max();
        Assert.True(baselineIndex > typeIndex);
        Assert.True(baselineIndex > lastReadBeforeBaseline);
        Assert.True(baselineIndex < enterIndex);
    }

    [Fact]
    public async Task AddressBarIntent_RequiresAddressBarFocus_AndAllowsDeliberateQuery()
    {
        var pageBackend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        var refused = await RunSubmitAsync(pageBackend, BrowserTypingTarget.AddressBar);
        Assert.True(refused.Refused);
        Assert.Equal(0, pageBackend.EnterPressed);

        var addressBackend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.AddressBar, "");
        addressBackend.SetValueCanSet = true;
        var allowed = await RunSubmitAsync(addressBackend, BrowserTypingTarget.AddressBar, "weather today");
        Assert.True(allowed.InputApplied);
        Assert.True(allowed.SubmitAttempted);
        Assert.Equal(1, addressBackend.EnterPressed);
    }

    [Theory]
    [InlineData("AddressBar")]
    [InlineData("Page")]
    [InlineData("Unknown")]
    public async Task TargetAny_IsFailSafe_RefusesUnreadableOrAddressBarFocus(string kindName)
    {
        var kind = Enum.Parse<BrowserPageInfo.BrowserFocusKind>(kindName);
        var backend = BackendWithFocus(kind, "old query");
        var frames = new FakeFrameProvider(backend.Events);

        var result = await BrowserTypingFlow.TypeAndMaybeSubmitAsync(
            backend, frames, IntPtr.Zero, "konosuba", "primary", BrowserTypingTarget.Any,
            submit: true, CancellationToken.None);

        Assert.True(result.Refused);
        Assert.False(result.InputApplied);
        Assert.Empty(backend.TypedChunks);
        Assert.Empty(backend.Keys);
        Assert.Equal(0, backend.EnterPressed);
    }

    [Fact]
    public async Task TargetAny_NullUnreadableFocus_IsRefused()
    {
        var backend = new FakeBrowserUiBackend { CurrentFocus = null };
        var frames = new FakeFrameProvider(backend.Events);

        var result = await BrowserTypingFlow.TypeAndMaybeSubmitAsync(
            backend, frames, IntPtr.Zero, "konosuba", "primary", BrowserTypingTarget.Any,
            submit: true, CancellationToken.None);

        Assert.True(result.Refused);
        Assert.Empty(backend.TypedChunks);
        Assert.Equal(0, backend.EnterPressed);
    }

    [Fact]
    public async Task TargetAny_ReadablePageField_SubmitsOnce()
    {
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        backend.SetValueCanSet = true;

        var result = await RunSubmitAsync(backend, BrowserTypingTarget.Any);

        Assert.False(result.Refused);
        Assert.True(result.InputApplied);
        Assert.True(result.SubmitAttempted);
        Assert.Equal(1, backend.EnterPressed);
    }

    [Fact]
    public void TypingTargetParser_RejectsUnknownTargetStrings()
    {
        Assert.True(BrowserTypingTargets.TryParse("", out var empty, out _));
        Assert.Equal(BrowserTypingTarget.Any, empty);
        Assert.True(BrowserTypingTargets.TryParse("page_field", out var page, out _));
        Assert.Equal(BrowserTypingTarget.PageField, page);
        Assert.True(BrowserTypingTargets.TryParse("address_bar", out var address, out _));
        Assert.Equal(BrowserTypingTarget.AddressBar, address);

        Assert.False(BrowserTypingTargets.TryParse("bogus_target", out _, out var error));
        Assert.Contains("unknown type_text target", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FirstActionConfirmation_RestoresAndRevalidatesIntendedTarget()
    {
        var browser = (IntPtr)0x111;
        var chat = (IntPtr)0x222;
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        backend.Foreground = browser;
        backend.SetValueCanSet = true;

        // The modal confirmation dialog/owner window steals the foreground.
        backend.Foreground = chat;

        var restoreError = await BrowserTargetRevalidation.RestoreIntendedTargetAsync(
            backend, browser, CancellationToken.None);
        Assert.Null(restoreError);
        Assert.Equal(browser, backend.Foreground);

        var validation = await BrowserTypingFlow.ValidateBeforeTypingAsync(
            backend, browser, "konosuba", BrowserTypingTarget.PageField, CancellationToken.None);
        Assert.True(validation.Allowed);

        var result = await RunSubmitAsync(backend, BrowserTypingTarget.PageField, "konosuba", browser);
        Assert.True(result.InputApplied);
        Assert.True(result.SubmitAttempted);
        Assert.All(backend.ForegroundDuringType, h => Assert.Equal(browser, h));
        Assert.All(backend.ForegroundDuringKey, h => Assert.Equal(browser, h));
        Assert.DoesNotContain(backend.ForegroundDuringKey, h => h == chat);
    }

    [Fact]
    public async Task FirstActionConfirmation_WhenTargetCannotBeRestored_SendsNoInput()
    {
        var browser = (IntPtr)0x111;
        var chat = (IntPtr)0x222;
        var backend = BackendWithFocus(BrowserPageInfo.BrowserFocusKind.PageField, "");
        backend.Foreground = chat;
        backend.ActivateSucceeds = false;

        var restoreError = await BrowserTargetRevalidation.RestoreIntendedTargetAsync(
            backend, browser, CancellationToken.None);

        Assert.NotNull(restoreError);
        Assert.StartsWith("Refused", restoreError);
        Assert.Equal(chat, backend.Foreground);
        Assert.Empty(backend.TypedChunks);
        Assert.Equal(0, backend.EnterPressed);
    }
}
