using System;
using System.Diagnostics;
using System.Threading;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Contracts for pausing the inactivity deadline while an agent task waits on
/// the user (for example, an open confirmation dialog): the countdown freezes,
/// the token is not cancelled, and resuming continues from the frozen time.
/// </summary>
public sealed class AgentDeadlinePauseTests
{
    [Fact]
    public void Pause_FreezesCountdownAndNeverCancelsToken()
    {
        using var deadline = new AgentDeadlineTracker(1, CancellationToken.None);
        Thread.Sleep(250);

        deadline.Pause();
        Assert.True(deadline.IsPaused);
        var remainingAtPause = deadline.Remaining;
        var deadlineBeforeWait = deadline.DeadlineUtc;

        Thread.Sleep(1100);

        Assert.False(deadline.IsPastDeadline);
        Assert.False(deadline.Token.IsCancellationRequested);
        var remainingWhilePaused = deadline.Remaining;
        Assert.InRange((remainingWhilePaused - remainingAtPause).TotalMilliseconds, -50, 50);
        // DeadlineUtc includes the paused span, so it moves out while Remaining stays frozen.
        Assert.True(deadline.DeadlineUtc - deadlineBeforeWait >= TimeSpan.FromMilliseconds(900));

        var resumeWatch = Stopwatch.StartNew();
        deadline.Resume();
        Assert.False(deadline.IsPaused);
        Assert.True(deadline.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)));
        var expectedMs = remainingAtPause.TotalMilliseconds;
        Assert.InRange(resumeWatch.Elapsed.TotalMilliseconds, Math.Max(200, expectedMs - 250), expectedMs + 900);
    }

    [Fact]
    public void ReportProgress_WhilePaused_ResetsCountdownOnResume()
    {
        using var deadline = new AgentDeadlineTracker(1, CancellationToken.None);
        Thread.Sleep(650);

        deadline.Pause();
        Assert.True(deadline.IsPaused);
        var frozenRemaining = deadline.Remaining;
        Assert.InRange(frozenRemaining.TotalMilliseconds, 100, 600);

        deadline.ReportProgress();
        Assert.True(deadline.IsPaused);
        Assert.InRange(deadline.Remaining.TotalMilliseconds, 900, 1100);

        Thread.Sleep(200);
        Assert.True(deadline.IsPaused);
        Assert.False(deadline.Token.IsCancellationRequested);
        Assert.InRange(deadline.Remaining.TotalMilliseconds, 900, 1100);

        var resumeWatch = Stopwatch.StartNew();
        deadline.Resume();
        Assert.False(deadline.IsPaused);
        Assert.True(deadline.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)));
        Assert.InRange(resumeWatch.Elapsed.TotalMilliseconds, 700, 1900);
    }

    [Fact]
    public void PauseResume_WithoutLimit_AreNoOps()
    {
        using var deadline = new AgentDeadlineTracker(0, CancellationToken.None);
        Assert.False(deadline.HasLimit);

        deadline.Pause();
        Assert.False(deadline.IsPaused);
        Assert.Equal(TimeSpan.Zero, deadline.Remaining);
        Assert.False(deadline.IsPastDeadline);

        deadline.Resume();
        Assert.False(deadline.IsPaused);
        Assert.False(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public void PauseAndResume_AreIdempotent()
    {
        using var deadline = new AgentDeadlineTracker(1, CancellationToken.None);

        deadline.Pause();
        Assert.True(deadline.IsPaused);
        Thread.Sleep(200);
        var remainingBeforeSecondPause = deadline.Remaining;

        deadline.Pause();
        Assert.True(deadline.IsPaused);
        var remainingAfterSecondPause = deadline.Remaining;
        Assert.InRange((remainingAfterSecondPause - remainingBeforeSecondPause).TotalMilliseconds, -60, 60);

        deadline.Resume();
        Assert.False(deadline.IsPaused);
        var remainingAfterResume = deadline.Remaining;

        deadline.Resume();
        Assert.False(deadline.IsPaused);
        var remainingAfterSecondResume = deadline.Remaining;
        Assert.InRange((remainingAfterResume - remainingAfterSecondResume).TotalMilliseconds, -20, 400);

        Assert.True(deadline.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Dispose_WhilePaused_DoesNotThrow()
    {
        var deadline = new AgentDeadlineTracker(1, CancellationToken.None);
        deadline.Pause();
        Assert.True(deadline.IsPaused);

        Assert.Null(Record.Exception(() => deadline.Dispose()));
        Assert.Null(Record.Exception(() => deadline.Dispose()));
        Assert.Null(Record.Exception(() => deadline.Resume()));
        Assert.Null(Record.Exception(() => deadline.Pause()));
        Assert.Null(Record.Exception(() => deadline.ReportProgress()));
    }
}
