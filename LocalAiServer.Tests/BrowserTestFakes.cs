using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;

namespace LocalAiServer.Tests;

/// <summary>Fake UIA/input/frame/tab providers: pure browser safety tests without desktop input.</summary>
internal sealed class FakeBrowserUiBackend : IBrowserUiBackend
{
    public IntPtr Foreground { get; set; }
    public bool ActivateSucceeds { get; set; } = true;
    public Dictionary<IntPtr, string?> AddressByHwnd { get; } = new();
    public Dictionary<IntPtr, string> TitleByHwnd { get; } = new();

    public BrowserPageInfo.BrowserFocus? CurrentFocus { get; set; }
    public bool FieldReadable { get; set; } = true;

    public bool SetValueCanSet { get; set; }
    public bool SetValueReadOnly { get; set; }
    public bool SetValueApplied { get; set; } = true;
    public bool SetValueUpdatesField { get; set; } = true;
    public string? SetValueReadbackOverride { get; set; }

    public Func<string, FakeBrowserUiBackend, BrowserTextInputResult>? TypeHandler { get; set; }
    public Func<string, FakeBrowserUiBackend, BrowserKeyInputResult>? KeyHandler { get; set; }

    public List<string> Events { get; } = new();
    public List<string> TypedChunks { get; } = new();
    public List<string> Keys { get; } = new();
    public List<IntPtr> ForegroundDuringType { get; } = new();
    public List<IntPtr> ForegroundDuringKey { get; } = new();
    public int EnterPressed { get; private set; }
    public int SetValueCalls { get; private set; }

    public Dictionary<IntPtr, IReadOnlyList<BrowserPageInfo.BrowserTab>?> TabsByHwnd { get; } = new();
    public BrowserPointClassification PointClassification { get; set; } =
        new(BrowserPointClass.Unknown, "fake");
    public BrowserPageInfo.PageContentBounds? PageBounds { get; set; }

    public BrowserCursorPlacement CursorPlacement { get; set; } = new(true, 0, 0, null);
    public int PlaceCursorCalls { get; private set; }
    public int ClicksSent { get; private set; }
    public int ScrollsSent { get; private set; }
    public bool ClickSucceeds { get; set; } = true;
    public bool ScrollSucceeds { get; set; } = true;
    public string? LastButton { get; private set; }
    public bool LastDoubleClick { get; private set; }

    private BrowserPageInfo.BrowserFocus? ReadFocus() =>
        CurrentFocus is { } focus
            ? new BrowserPageInfo.BrowserFocus(focus.Kind, FieldReadable ? focus.Value : null)
            : null;

    private void SetFieldValue(string? value)
    {
        if (CurrentFocus is { } focus)
        {
            CurrentFocus = new BrowserPageInfo.BrowserFocus(focus.Kind, value);
        }
    }

    public Task<IntPtr> GetForegroundAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Foreground);

    public Task<bool> ActivateWindowAsync(IntPtr hwnd, CancellationToken cancellationToken)
    {
        Events.Add($"activate:{hwnd}");
        if (!ActivateSucceeds) return Task.FromResult(false);
        Foreground = hwnd;
        return Task.FromResult(true);
    }

    public Task<string> GetTitleAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
        Task.FromResult(TitleByHwnd.TryGetValue(hwnd, out var title) ? title : "");

    public Task<string?> GetAddressBarAsync(IntPtr hwnd, CancellationToken cancellationToken) =>
        Task.FromResult(AddressByHwnd.TryGetValue(hwnd, out var address) ? address : null);

    public Task<BrowserPageInfo.BrowserFocus?> GetFocusAsync(IntPtr hwnd, CancellationToken cancellationToken)
    {
        Events.Add($"focus_read:{hwnd}");
        return Task.FromResult(ReadFocus());
    }

    public Task<BrowserFieldWriteResult> TrySetFocusedValueAsync(
        IntPtr hwnd, string value, CancellationToken cancellationToken)
    {
        SetValueCalls++;
        Events.Add($"setvalue:{value}");
        if (!SetValueCanSet)
        {
            return Task.FromResult(new BrowserFieldWriteResult(false, false, false, null, "not supported"));
        }
        if (SetValueReadOnly)
        {
            return Task.FromResult(new BrowserFieldWriteResult(true, true, false, null, "read-only"));
        }
        if (SetValueUpdatesField) SetFieldValue(value);
        var readback = SetValueReadbackOverride ?? (CurrentFocus?.Value ?? value);
        var applied = SetValueApplied && string.Equals(readback, value, StringComparison.Ordinal);
        return Task.FromResult(new BrowserFieldWriteResult(
            true, false, applied, readback, applied ? null : "readback mismatch"));
    }

    public Task<BrowserTextInputResult> TypeTextAsync(string text, CancellationToken cancellationToken)
    {
        TypedChunks.Add(text);
        ForegroundDuringType.Add(Foreground);
        Events.Add($"type:{text}");
        if (TypeHandler is not null) return Task.FromResult(TypeHandler(text, this));
        var current = CurrentFocus?.Value ?? "";
        SetFieldValue(current + text);
        var events = text.Length * 2;
        return Task.FromResult(new BrowserTextInputResult(true, events, events, null));
    }

    public Task<BrowserKeyInputResult> PressKeyAsync(string keys, CancellationToken cancellationToken)
    {
        Keys.Add(keys);
        ForegroundDuringKey.Add(Foreground);
        Events.Add($"key:{keys}");
        if (KeyHandler is not null) return Task.FromResult(KeyHandler(keys, this));
        if (keys == "ctrl+a")
        {
            if (CurrentFocus is { Kind: BrowserPageInfo.BrowserFocusKind.PageField or BrowserPageInfo.BrowserFocusKind.AddressBar })
            {
                SetFieldValue("");
            }
            return Task.FromResult(new BrowserKeyInputResult(true, 2, 2, null));
        }
        if (keys == "enter")
        {
            if (Foreground == IntPtr.Zero)
            {
                // still count for flow tests that do not model windows
            }
            EnterPressed++;
            return Task.FromResult(new BrowserKeyInputResult(true, 2, 2, null));
        }
        return Task.FromResult(new BrowserKeyInputResult(true, 2, 2, null));
    }

    public Task<IReadOnlyList<BrowserPageInfo.BrowserTab>?> GetTabsAsync(
        IntPtr hwnd, CancellationToken cancellationToken) =>
        Task.FromResult(TabsByHwnd.TryGetValue(hwnd, out var tabs) ? tabs : null);

    public Task<BrowserPointClassification> ClassifyPointAsync(
        IntPtr hwnd, int x, int y, CancellationToken cancellationToken) =>
        Task.FromResult(PointClassification);

    public Task<BrowserPageInfo.PageContentBounds?> GetPageContentBoundsAsync(
        IntPtr hwnd, CancellationToken cancellationToken) =>
        Task.FromResult(PageBounds);

    public Task<BrowserCursorPlacement> PlaceCursorAsync(int x, int y, CancellationToken cancellationToken)
    {
        PlaceCursorCalls++;
        Events.Add($"cursor:{x},{y}");
        return Task.FromResult(CursorPlacement);
    }

    public Task<bool> SendClickAsync(string button, bool doubleClick, CancellationToken cancellationToken)
    {
        ClicksSent++;
        LastButton = button;
        LastDoubleClick = doubleClick;
        Events.Add($"click:{button}:{doubleClick}");
        return Task.FromResult(ClickSucceeds);
    }

    public Task<bool> SendScrollAsync(int deltaSteps, CancellationToken cancellationToken)
    {
        ScrollsSent++;
        Events.Add($"scroll:{deltaSteps}");
        return Task.FromResult(ScrollSucceeds);
    }

    // Helpers used by fake handlers.
    public void FakeSetField(string? value) => SetFieldValue(value);
    public string? FakeFieldValue => CurrentFocus?.Value;
    public void FakeClearField() => SetFieldValue("");
    public void FakeTriggerEnter() => EnterPressed++;
}

internal sealed class FakeFrameProvider : IFrameProvider
{
    private readonly List<string> _events;
    public FakeFrameProvider(List<string> events) => _events = events;
    public int CaptureCount { get; private set; }

    public Task<object?> CaptureBaselineAsync(string? region, CancellationToken cancellationToken)
    {
        CaptureCount++;
        _events.Add($"baseline:{region ?? "primary"}:{CaptureCount}");
        return Task.FromResult<object?>(new object());
    }
}
