using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class AddressBarFallbackTests
{
    private static readonly IntPtr Hwnd = new(42);
    private static readonly Uri Requested = new("https://aniwave.si/");

    private sealed class AddressBarFakeBackend : IBrowserUiBackend
    {
        public string _bar = "";
        private bool _select;
        public bool HonourSelectAll { get; set; } = true;
        public int SelectAllToIgnore { get; set; }
        public bool SelectAllDispatchFails { get; set; }
        public List<string> Keys { get; } = new();
        public List<string> TypedChunks { get; } = new();
        public int TypeCalls { get; private set; }

        public Task<BrowserKeyInputResult> PressKeyAsync(string keys, CancellationToken cancellationToken)
        {
            Keys.Add(keys);
            if (keys == "ctrl+a")
            {
                if (SelectAllDispatchFails)
                {
                    return Task.FromResult(new BrowserKeyInputResult(false, 0, 2, "failed"));
                }
                if (SelectAllToIgnore > 0)
                {
                    SelectAllToIgnore--;
                }
                else if (HonourSelectAll)
                {
                    _select = true;
                }
                return Task.FromResult(new BrowserKeyInputResult(true, 2, 2, null));
            }
            return Task.FromResult(new BrowserKeyInputResult(true, 2, 2, null));
        }

        public Task<BrowserTextInputResult> TypeTextAsync(string text, CancellationToken cancellationToken)
        {
            TypeCalls++;
            TypedChunks.Add(text);
            _bar = _select ? text : _bar + text;
            _select = false;
            var events = text.Length * 2;
            return Task.FromResult(new BrowserTextInputResult(true, events, events, null));
        }

        public Task<string?> GetAddressBarAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(_bar);

        public Task<IntPtr> GetForegroundAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Hwnd);

        public Task<bool> ActivateWindowAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string> GetTitleAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
            Task.FromResult("");

        public Task<BrowserPageInfo.BrowserFocus?> GetFocusAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPageInfo.BrowserFocus?>(null);

        public Task<BrowserFieldWriteResult> TrySetFocusedValueAsync(
            IntPtr hwnd, string value, CancellationToken cancellationToken) =>
            Task.FromResult(new BrowserFieldWriteResult(false, false, false, null, "not supported"));

        public Task<IReadOnlyList<BrowserPageInfo.BrowserTab>?> GetTabsAsync(
            IntPtr hwnd, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserPageInfo.BrowserTab>?>(null);

        public Task<BrowserPointClassification> ClassifyPointAsync(
            IntPtr hwnd, int x, int y, CancellationToken cancellationToken) =>
            Task.FromResult(new BrowserPointClassification(BrowserPointClass.Unknown, "fake"));

        public Task<BrowserPageInfo.PageContentBounds?> GetPageContentBoundsAsync(
            IntPtr hwnd, CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPageInfo.PageContentBounds?>(null);

        public Task<BrowserCursorPlacement> PlaceCursorAsync(int x, int y, CancellationToken cancellationToken) =>
            Task.FromResult(new BrowserCursorPlacement(true, 0, 0, null));

        public Task<bool> SendClickAsync(string button, bool doubleClick, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<bool> SendScrollAsync(int deltaSteps, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    [Fact]
    public async Task Fallback_SelectsAllBeforeTyping_ReplacesExistingBarText()
    {
        var backend = new AddressBarFakeBackend { _bar = "aniwave.si/" };

        var result = await BrowserAddressBarFallback.TypeUrlAndVerifyAsync(
            backend, Hwnd, Requested, "https://aniwave.si/", CancellationToken.None);

        Assert.Equal(AddressBarFallbackOutcome.Ready, result.Outcome);
        Assert.Equal("https://aniwave.si/", backend._bar);
        Assert.Equal(1, backend.TypeCalls);
    }

    [Fact]
    public async Task Fallback_SecondSelectAll_RepairsFirstMiss()
    {
        var backend = new AddressBarFakeBackend { _bar = "aniwave.si/", SelectAllToIgnore = 1 };

        var result = await BrowserAddressBarFallback.TypeUrlAndVerifyAsync(
            backend, Hwnd, Requested, "https://aniwave.si/", CancellationToken.None);

        Assert.Equal(AddressBarFallbackOutcome.Ready, result.Outcome);
        Assert.Equal(2, backend.TypeCalls);
        Assert.Equal("https://aniwave.si/", backend._bar);
    }

    [Fact]
    public async Task Fallback_StillNotExact_ReturnsNotExactWithShownValue()
    {
        var backend = new AddressBarFakeBackend { _bar = "aniwave.si/", HonourSelectAll = false };

        var result = await BrowserAddressBarFallback.TypeUrlAndVerifyAsync(
            backend, Hwnd, Requested, "https://aniwave.si/", CancellationToken.None);

        Assert.Equal(AddressBarFallbackOutcome.NotExact, result.Outcome);
        Assert.Contains("even after select-all and retyping", result.Message);
        Assert.Contains("instead of the exact requested URL", result.Message);
        Assert.Contains(backend._bar, result.Message);
    }

    [Fact]
    public async Task Fallback_SelectAllFailure_ReturnsKeysFailedWithoutTyping()
    {
        var backend = new AddressBarFakeBackend { _bar = "aniwave.si/", SelectAllDispatchFails = true };

        var result = await BrowserAddressBarFallback.TypeUrlAndVerifyAsync(
            backend, Hwnd, Requested, "https://aniwave.si/", CancellationToken.None);

        Assert.Equal(AddressBarFallbackOutcome.KeysFailed, result.Outcome);
        Assert.Contains("Ctrl+A", result.Message);
        Assert.Equal(0, backend.TypeCalls);
    }
}
