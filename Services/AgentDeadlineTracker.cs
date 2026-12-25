using System;
using System.Threading;

namespace LocalAiServer.Services;

/// <summary>
/// No-progress (inactivity) deadline for one desktop agent task (one tool-using
/// reply). Unlike the previous wall-clock limit, the countdown measures time
/// since the last reported progress: <see cref="ReportProgress"/> restarts it,
/// so a multi-step task may run far longer than the limit in total while it
/// keeps advancing (e.g. each completed plan step), and is only stopped after
/// the limit passes with nothing completing. The countdown can be paused while
/// the task waits on the user (for example, an open confirmation dialog):
/// <see cref="Pause"/> freezes <see cref="Remaining"/> and stops the timer,
/// and <see cref="Resume"/> continues from the frozen remainder. A one-shot
/// timer cancels <see cref="Token"/> at the deadline so generation and
/// token-aware tool waits abort promptly; callers also poll
/// <see cref="IsPastDeadline"/> to cover time spent somewhere the token is not
/// observed (confirmations). Created per send by <see cref="ChatController"/>
/// when a limit is set and disposed when the reply ends. Thread-safe: progress
/// is reported from the tool loop, pause and resume from the UI thread, the
/// timer fires on a thread-pool thread, and the chat UI reads
/// <see cref="Remaining"/> while streaming.
/// </summary>
public sealed class AgentDeadlineTracker : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts;
    private readonly Timer? _timer;
    private readonly TimeSpan _limit;
    private long _lastProgressTicksUtc;
    private long _pausedSinceTicksUtc;
    private long _pausedTicks;
    private bool _paused;
    private bool _disposed;

    public AgentDeadlineTracker(int limitSeconds, CancellationToken externalToken)
    {
        _limit = TimeSpan.FromSeconds(Math.Max(0, limitSeconds));
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _lastProgressTicksUtc = DateTime.UtcNow.Ticks;
        if (HasLimit)
        {
            _timer = new Timer(OnDeadlineReached, null, _limit, Timeout.InfiniteTimeSpan);
        }
    }

    public bool HasLimit => _limit > TimeSpan.Zero;

    public int LimitSeconds => (int)_limit.TotalSeconds;

    private string _lastProgressReason = "";

    /// <summary>Last reported progress reason (normalized, at most 120 chars); empty until progress is reported.</summary>
    public string LastProgressReason
    {
        get
        {
            lock (_gate) return _lastProgressReason;
        }
    }

    /// <summary>True while the countdown is frozen by <see cref="Pause"/>.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_gate) return _paused;
        }
    }

    /// <summary>Linked token handed to generation/tool waits; cancelled at the deadline (or by the external token).</summary>
    public CancellationToken Token => _cts.Token;

    public DateTime LastProgressUtc
    {
        get
        {
            lock (_gate)
            {
                return new(Interlocked.Read(ref _lastProgressTicksUtc), DateTimeKind.Utc);
            }
        }
    }

    public DateTime DeadlineUtc
    {
        get
        {
            lock (_gate) return ComputeDeadlineUtc(DateTime.UtcNow.Ticks);
        }
    }

    public bool IsPastDeadline
    {
        get
        {
            lock (_gate)
            {
                if (!HasLimit || _paused) return false;
                var elapsedTicks = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastProgressTicksUtc) - Interlocked.Read(ref _pausedTicks);
                return elapsedTicks >= _limit.Ticks;
            }
        }
    }

    /// <summary>Time left before the deadline; zero when there is no limit or it has passed.</summary>
    public TimeSpan Remaining
    {
        get
        {
            lock (_gate)
            {
                if (!HasLimit) return TimeSpan.Zero;
                var nowTicks = DateTime.UtcNow.Ticks;
                var remainingTicks = ComputeDeadlineTicks(nowTicks) - nowTicks;
                return remainingTicks <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(remainingTicks);
            }
        }
    }

    /// <summary>
    /// Freezes the countdown and stops the timer until <see cref="Resume"/>.
    /// No-op without a limit, when already paused, when disposed, or once the
    /// token is cancelled.
    /// </summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (!HasLimit || _paused || _disposed || _cts.IsCancellationRequested) return;
            _paused = true;
            Interlocked.Exchange(ref _pausedSinceTicksUtc, DateTime.UtcNow.Ticks);
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Unfreezes the countdown: adds the paused span to the time already
    /// granted, then cancels the token if the active time is already spent or
    /// re-arms the timer for the remaining time.
    /// </summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (!_paused || _disposed) return;
            var nowTicks = DateTime.UtcNow.Ticks;
            var pausedSpanTicks = nowTicks - Interlocked.Read(ref _pausedSinceTicksUtc);
            if (pausedSpanTicks > 0)
            {
                Interlocked.Add(ref _pausedTicks, pausedSpanTicks);
            }
            _paused = false;
            var remainingTicks = Interlocked.Read(ref _lastProgressTicksUtc) + _limit.Ticks + Interlocked.Read(ref _pausedTicks) - nowTicks;
            if (remainingTicks <= 0)
            {
                if (!_cts.IsCancellationRequested) _cts.Cancel();
            }
            else
            {
                _timer?.Change(TimeSpan.FromTicks(remainingTicks), Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>
    /// Records progress (a plan step changed status, or an action tool
    /// succeeded) and restarts the countdown. A no-op once the deadline has
    /// fired or the reply was stopped: a cancelled token cannot be revived.
    /// While paused the countdown is reset so the full limit is available on
    /// resume, and the tracker stays paused.
    /// </summary>
    public void ReportProgress(string? reason = null)
    {
        if (!HasLimit) return;
        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            var collapsed = string.Join(' ', reason.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            normalized = collapsed.Length > 120 ? collapsed[..120] : collapsed;
        }
        lock (_gate)
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            if (normalized is not null) _lastProgressReason = normalized;
            var nowTicks = DateTime.UtcNow.Ticks;
            Interlocked.Exchange(ref _lastProgressTicksUtc, nowTicks);
            Interlocked.Exchange(ref _pausedTicks, 0);
            if (_paused)
            {
                Interlocked.Exchange(ref _pausedSinceTicksUtc, nowTicks);
            }
            else
            {
                _timer?.Change(_limit, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private long ComputeDeadlineTicks(long nowTicks)
    {
        var pausedTicks = Interlocked.Read(ref _pausedTicks);
        if (_paused)
        {
            var pausedSpanTicks = nowTicks - Interlocked.Read(ref _pausedSinceTicksUtc);
            if (pausedSpanTicks > 0) pausedTicks += pausedSpanTicks;
        }
        return Interlocked.Read(ref _lastProgressTicksUtc) + _limit.Ticks + pausedTicks;
    }

    private DateTime ComputeDeadlineUtc(long nowTicks) =>
        new(ComputeDeadlineTicks(nowTicks), DateTimeKind.Utc);

    private void OnDeadlineReached(object? state)
    {
        lock (_gate)
        {
            if (_disposed || _paused) return;
            var remaining = Remaining;
            if (remaining > TimeSpan.Zero)
            {
                // Progress raced this callback and already moved the deadline:
                // reschedule for the new deadline instead of cancelling.
                _timer?.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }

            _cts.Cancel();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _timer?.Dispose();
        _cts.Dispose();
    }
}
