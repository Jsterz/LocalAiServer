using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Contracts for the load-aware wait/click gate and for closing only the exact
/// assistant-opened browser tab (never every tab/window or a PowerShell script).
/// </summary>
public sealed class BrowserWaitAndCloseTests
{
    [Fact]
    public void LoadPollInterval_IsAboutOneSecond()
    {
        Assert.InRange(PcTools.LoadPollInterval.TotalMilliseconds, 900, 1200);
        Assert.Equal(TimeSpan.FromSeconds(1), PcTools.LoadExtensionStep);
        Assert.True(PcTools.WaitMaxExtensionSeconds > 0);
        Assert.Equal(TimeSpan.FromSeconds(1), PcTools.SettleMinWait);
        Assert.True(PcTools.SettleMotionWindow > TimeSpan.Zero && PcTools.SettleMotionWindow <= TimeSpan.FromSeconds(3));
        Assert.True(PcTools.SettleFallbackCeilingSeconds >= 120);
        Assert.Equal(TimeSpan.FromSeconds(PcTools.SettleFallbackCeilingSeconds), PcTools.SettleMaxExtension);
    }

    [Fact]
    public void LoadWaitBudget_ExtendsByOneSecondWhileLoading_UntilHardCap()
    {
        var budget = new PcTools.LoadWaitBudget(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));

        // Still before the deadline: no extension needed yet.
        Assert.False(budget.ExtendWhileLoading(TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(2), budget.Deadline);

        // At the deadline while still loading: grants one more second.
        Assert.True(budget.ExtendWhileLoading(TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.FromSeconds(3), budget.Deadline);
        Assert.Equal(1, budget.LoadingExtensions);

        Assert.True(budget.ExtendWhileLoading(TimeSpan.FromSeconds(3)));
        Assert.Equal(TimeSpan.FromSeconds(4), budget.Deadline);
        Assert.True(budget.ExtendWhileLoading(TimeSpan.FromSeconds(4)));
        Assert.Equal(TimeSpan.FromSeconds(5), budget.Deadline);

        // Hard cap (requested + max extension) is never exceeded.
        Assert.False(budget.ExtendWhileLoading(TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.FromSeconds(5), budget.Deadline);
        Assert.True(budget.AtHardCap(TimeSpan.FromSeconds(5)));
        Assert.True(budget.Expired(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, budget.LoadingExtensions);
    }

    [Fact]
    public void LoadWaitBudget_ConfirmationAndPollDelay_StayBounded()
    {
        var budget = new PcTools.LoadWaitBudget(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        Assert.True(budget.ExtendForConfirmation(TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(2), budget.Deadline);
        Assert.Equal(1, budget.ConfirmationExtensions);

        var capped = new PcTools.LoadWaitBudget(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        Assert.True(capped.ExtendWhileLoading(TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(2), capped.Deadline);
        Assert.True(capped.ExtendWhileLoading(TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.FromSeconds(3), capped.Deadline);
        Assert.False(capped.ExtendWhileLoading(TimeSpan.FromSeconds(3)));
        Assert.Equal(TimeSpan.FromSeconds(3), capped.Deadline);
        Assert.False(capped.ExtendForConfirmation(TimeSpan.FromSeconds(3)));

        var poll = new PcTools.LoadWaitBudget(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(1), poll.DelayUntilNextPoll(TimeSpan.Zero, PcTools.LoadPollInterval));
        Assert.Equal(TimeSpan.FromMilliseconds(400), poll.DelayUntilNextPoll(TimeSpan.FromSeconds(2.6), PcTools.LoadPollInterval));
        Assert.Equal(TimeSpan.Zero, poll.DelayUntilNextPoll(TimeSpan.FromSeconds(3), PcTools.LoadPollInterval));
    }

    [Fact]
    public void FindTabByRuntimeId_RequiresExactIdentity_NoNameOrIndexFallback()
    {
        var tabs = new List<BrowserPageInfo.BrowserTab>
        {
            new("Season 1", new[] { 42, 1, 7 }, true, 0, 0),
            new("Season 2", new[] { 42, 1, 8 }, false, 1, 120)
        };

        Assert.Equal(1, PcTools.FindTabByRuntimeId(tabs, new[] { 42, 1, 8 }));
        Assert.Equal(0, PcTools.FindTabByRuntimeId(tabs, new[] { 42, 1, 7 }));
        Assert.Equal(-1, PcTools.FindTabByRuntimeId(tabs, new[] { 42, 1, 9 }));
        Assert.Equal(-1, PcTools.FindTabByRuntimeId(tabs, new[] { 42, 1 }));
        Assert.Equal(-1, PcTools.FindTabByRuntimeId(tabs, Array.Empty<int>()));
    }

    [Fact]
    public void TabCloseShortcut_AndLoadGateKeys_AreClassifiedCorrectly()
    {
        Assert.True(PcTools.IsTabCloseShortcut("ctrl+w"));
        Assert.True(PcTools.IsTabCloseShortcut("Control + W"));
        Assert.False(PcTools.IsTabCloseShortcut("ctrl+shift+w"));
        Assert.False(PcTools.IsTabCloseShortcut("ctrl+t"));
        Assert.False(PcTools.IsTabCloseShortcut(""));

        Assert.True(PcTools.NeedsBrowserLoadGateForKeys("enter"));
        Assert.True(PcTools.NeedsBrowserLoadGateForKeys("Return"));
        Assert.True(PcTools.NeedsBrowserLoadGateForKeys("F5"));
        Assert.True(PcTools.NeedsBrowserLoadGateForKeys("control + r"));
        Assert.True(PcTools.NeedsBrowserLoadGateForKeys("alt+left"));
        Assert.True(PcTools.NeedsBrowserLoadGateForKeys("alt+right"));
        Assert.True(PcTools.NeedsBrowserLoadGateForKeys("space"));

        // Tab management keys and address-bar focus do not act on page content.
        Assert.False(PcTools.NeedsBrowserLoadGateForKeys("ctrl+w"));
        Assert.False(PcTools.NeedsBrowserLoadGateForKeys("ctrl+t"));
        Assert.False(PcTools.NeedsBrowserLoadGateForKeys("ctrl+l"));
        Assert.False(PcTools.NeedsBrowserLoadGateForKeys("escape"));
        Assert.False(PcTools.NeedsBrowserLoadGateForKeys(null));
    }

    [Fact]
    public void BrowserCloseCommandConflict_AllowsNonClosingCommands_AndRefusesDestructiveScripts()
    {
        Assert.Null(PcTools.BrowserCloseCommandConflict(null));
        Assert.Null(PcTools.BrowserCloseCommandConflict("   "));
        Assert.Null(PcTools.BrowserCloseCommandConflict("Get-ChildItem C:\\temp"));
        Assert.Null(PcTools.BrowserCloseCommandConflict("Stop-Process -Name notepad -Force"));
        Assert.Null(PcTools.BrowserCloseCommandConflict("Get-Process chrome | Select-Object Name, Id"));
        Assert.Null(PcTools.BrowserCloseCommandConflict("Start-Process https://example.test"));

        var destructive = new[]
        {
            "Stop-Process -Name chrome -Force",
            "taskkill /IM msedge.exe /F",
            "Get-Process firefox | ForEach-Object { $_.CloseMainWindow() }",
            "$wshell = New-Object -ComObject WScript.Shell; $wshell.SendKeys('^w') # chrome",
            "$wshell.SendKeys('%{F4}') # chrome",
            "Add-Type $sig; [Win32]::PostMessage($hwnd, 0x0010, 0, 0) # chrome window",
            "Add-Type; [Win32]::SendMessage($hwnd, 0x0010, 0, 0) # firefox window",
            "Add-Type; [Win32]::DestroyWindow($hwnd) # msedge",
            "Add-Type; [Win32]::keybd_event(0x11, 0, 0, 0) # chrome",
            "Add-Type; [Win32]::SendInput(...) # chrome",
            "Add-Type; [System.Windows.Automation]::AutomationElement; $tab.GetCurrentPattern(InvokePattern) # chrome tabitem",
            "[Win32]::EnumWindows(...) { CloseWindow } # chrome",
            "Get-Process chrome | Stop-Process -Force"
        };
        foreach (var command in destructive)
        {
            var conflict = PcTools.BrowserCloseCommandConflict(command);
            Assert.NotNull(conflict);
            Assert.StartsWith("Refused", conflict, StringComparison.Ordinal);
            Assert.Contains("key_press 'ctrl+w'", conflict);
        }
    }

    [Fact]
    public void WaitGuidance_PollsAboutEverySecond_ExtendsWhileLoading_AndNeverPollsQuarterSecond()
    {
        var hint = ChatClient.BuildToolHint(new AppSettings(), hasResources: true);
        var tools = ChatClient.ToolContractsJsonForTests();

        Assert.Contains("about once per second", hint);
        Assert.Contains("extends by another second while the browser still reports loading", hint);
        Assert.Contains("STILL reports loading", hint);
        Assert.Contains("do not click or press yet", hint);

        Assert.Contains("about once per second", tools);
        Assert.Contains("extends the wait by another second", tools);
        Assert.Contains("STILL reports loading", tools);
        Assert.Contains("the click is NOT sent", tools);
        Assert.Contains("are NOT sent", tools);

        Assert.DoesNotContain("every quarter second", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("every quarter second", tools, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExactTabCloseGuidance_ClosesOnlyRememberedTab_AndForbidsCloseScripts()
    {
        var hint = ChatClient.BuildToolHint(new AppSettings(), hasResources: true);
        var tools = ChatClient.ToolContractsJsonForTests();

        Assert.Contains("closes ONLY that exact assistant-opened tab", hint);
        Assert.Contains("never the user's other tabs or windows", hint);
        Assert.Contains("never close browser tabs or windows with run_command", hint);
        Assert.Contains("closes ONLY that exact tab by identity", tools);
        Assert.Contains("never all tabs/windows", tools);
        Assert.Contains("Do not use PowerShell/UIA scripts to close browser tabs or windows", tools);
    }

    [Fact]
    public async Task ActionSettle_EnforcesMinimumOneSecond_EvenWhenScreenIsStableAndLoaded()
    {
        var poll = await PcTools.PollPageAsync(
            region: null, baseWait: PcTools.SettleMotionWindow, maxExtension: PcTools.SettleMaxExtension,
            minWait: PcTools.SettleMinWait, unchangedExitAfter: PcTools.SettleMotionWindow,
            baseline: null, watchTitle: false, titleBefore: null, targetHandle: IntPtr.Zero,
            cancellationToken: CancellationToken.None,
            loadProbe: _ => Task.FromResult(BrowserPageInfo.BrowserLoadState.Loaded),
            changeProbe: _ => Task.FromResult<double?>(0),
            pollInterval: TimeSpan.FromMilliseconds(50));

        Assert.True(poll.SettledEarly);
        Assert.True(poll.Elapsed >= TimeSpan.FromMilliseconds(950), $"settle returned after {poll.Elapsed.TotalMilliseconds}ms");
        Assert.True(poll.Elapsed < PcTools.SettleMotionWindow);
    }

    [Fact]
    public async Task ActionSettle_ExtendsWhileLoading_AndHasNoArbitraryShortCap()
    {
        // The budget keeps extending while loading without a short fixed cap; only the
        // generous fallback ceiling (for the no-timeout=0 setting) bounds it.
        var budget = new PcTools.LoadWaitBudget(PcTools.SettleMotionWindow, PcTools.SettleMaxExtension);
        var hardCap = PcTools.SettleMotionWindow + PcTools.SettleMaxExtension;
        Assert.True(budget.ExtendWhileLoading(TimeSpan.FromSeconds(14)));
        Assert.True(budget.ExtendWhileLoading(TimeSpan.FromSeconds(60)));
        Assert.True(budget.ExtendWhileLoading(TimeSpan.FromSeconds(PcTools.SettleFallbackCeilingSeconds)));
        Assert.False(budget.ExtendWhileLoading(hardCap + TimeSpan.FromSeconds(5)));
        Assert.Equal(hardCap, budget.Deadline);
        Assert.True(budget.Expired(hardCap));

        var sw = Stopwatch.StartNew();
        var poll = await PcTools.PollPageAsync(
            region: null, baseWait: PcTools.SettleMinWait, maxExtension: PcTools.SettleMaxExtension,
            minWait: PcTools.SettleMinWait, unchangedExitAfter: null,
            baseline: null, watchTitle: false, titleBefore: null, targetHandle: IntPtr.Zero,
            cancellationToken: CancellationToken.None,
            loadProbe: _ => Task.FromResult(sw.Elapsed < TimeSpan.FromMilliseconds(1500)
                ? BrowserPageInfo.BrowserLoadState.Loading
                : BrowserPageInfo.BrowserLoadState.Loaded),
            changeProbe: _ => Task.FromResult<double?>(0),
            pollInterval: TimeSpan.FromMilliseconds(100));

        Assert.True(poll.SettledEarly);
        Assert.True(poll.Elapsed >= TimeSpan.FromMilliseconds(1500));
        Assert.True(poll.LoadingExtensions >= 3);
        Assert.Equal(BrowserPageInfo.BrowserLoadState.Loaded, poll.LoadState);
    }

    [Fact]
    public async Task ActionSettle_DoesNotExtendForever_OnContinuouslyMovingScreen()
    {
        var poll = await PcTools.PollPageAsync(
            region: null, baseWait: PcTools.SettleMotionWindow, maxExtension: PcTools.SettleMaxExtension,
            minWait: PcTools.SettleMinWait, unchangedExitAfter: PcTools.SettleMotionWindow,
            baseline: null, watchTitle: false, titleBefore: null, targetHandle: IntPtr.Zero,
            cancellationToken: CancellationToken.None,
            loadProbe: _ => Task.FromResult(BrowserPageInfo.BrowserLoadState.Loaded),
            changeProbe: _ => Task.FromResult<double?>(0.5),
            pollInterval: TimeSpan.FromMilliseconds(100));

        Assert.False(poll.SettledEarly);
        Assert.True(poll.SawChange);
        Assert.Equal(0, poll.LoadingExtensions);
        Assert.True(poll.Elapsed < PcTools.SettleMotionWindow + TimeSpan.FromMilliseconds(700));
    }

    [Fact]
    public async Task ActionSettle_CancelledPromptly_ByAgentDeadlineOrStop_WithoutResettingDeadline()
    {
        using var deadline = new AgentDeadlineTracker(1, CancellationToken.None);
        var deadlineBefore = deadline.DeadlineUtc;
        var lastProgressBefore = deadline.LastProgressUtc;
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PcTools.PollPageAsync(
            region: null, baseWait: PcTools.SettleMinWait, maxExtension: PcTools.SettleMaxExtension,
            minWait: PcTools.SettleMinWait, unchangedExitAfter: null,
            baseline: null, watchTitle: false, titleBefore: null, targetHandle: IntPtr.Zero,
            cancellationToken: deadline.Token,
            loadProbe: _ => Task.FromResult(BrowserPageInfo.BrowserLoadState.Loading),
            changeProbe: _ => Task.FromResult<double?>(0),
            pollInterval: TimeSpan.FromMilliseconds(100)));
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.7, 3.0);
        // The settle wait never counts as progress and never resets the inactivity deadline.
        Assert.Equal(deadlineBefore, deadline.DeadlineUtc);
        Assert.Equal(lastProgressBefore, deadline.LastProgressUtc);

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var stopWatch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PcTools.PollPageAsync(
            region: null, baseWait: PcTools.SettleMinWait, maxExtension: PcTools.SettleMaxExtension,
            minWait: PcTools.SettleMinWait, unchangedExitAfter: null,
            baseline: null, watchTitle: false, titleBefore: null, targetHandle: IntPtr.Zero,
            cancellationToken: stop.Token,
            loadProbe: _ => Task.FromResult(BrowserPageInfo.BrowserLoadState.Loading),
            changeProbe: _ => Task.FromResult<double?>(0),
            pollInterval: TimeSpan.FromMilliseconds(100)));
        Assert.InRange(stopWatch.Elapsed.TotalSeconds, 0.15, 1.5);
    }
}
