using System;
using System.Threading;

namespace LocalAiServer.Services;

/// <summary>
/// No-progress (inactivity) deadline for one desktop agent task (one tool-using
/// reply). Unlike the previous wall-clock limit, the countdown measures time
/// since the last reported progress: <see cref="ReportProgress"/> restarts it,
/// so a multi-step task may run far longer than the limit in total while it
/// keeps advancing (e.g. each completed plan step), and is only stopped after
/// the limit passes with nothing completing. A one-shot timer cancels
/// <see cref="Token"/> at the deadline so generation and token-aware tool
/// waits abort promptly; callers also poll <see cref="IsPastDeadline"/> to
/// cover time spent somewhere the token is not observed (confirmations).
/// Created per send by <see cref="ChatController"/> when a limit is set and
/// disposed when the reply ends. Thread-safe: progress is reported from the
/// tool loop, the timer fires on a thread-pool thread, and the chat UI reads
/// <see cref="Remaining"/> while streaming.
/// </summary>
public sealed class AgentDeadlineTracker : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts;
    private readonly Timer? _timer;
    private readonly TimeSpan _limit;
    private long _lastProgressTicksUtc;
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

    /// <summary>Linked token handed to generation/tool waits; cancelled at the deadline (or by the external token).</summary>
    public CancellationToken Token => _cts.Token;

    public DateTime LastProgressUtc =>
        new(Interlocked.Read(ref _lastProgressTicksUtc), DateTimeKind.Utc);

    public DateTime DeadlineUtc => LastProgressUtc + _limit;

    public bool IsPastDeadline =>
        HasLimit && DateTime.UtcNow - LastProgressUtc >= _limit;

    /// <summary>Time left before the deadline; zero when there is no limit or it has passed.</summary>
    public TimeSpan Remaining
    {
        get
        {
            if (!HasLimit) return TimeSpan.Zero;
            var remaining = DeadlineUtc - DateTime.UtcNow;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }
    }

    /// <summary>
    /// Records progress (a plan step changed status, or an action tool
    /// succeeded) and restarts the countdown. A no-op once the deadline has
    /// fired or the reply was stopped: a cancelled token cannot be revived.
    /// </summary>
    public void ReportProgress()
    {
        if (!HasLimit) return;
        lock (_gate)
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            Interlocked.Exchange(ref _lastProgressTicksUtc, DateTime.UtcNow.Ticks);
            _timer?.Change(_limit, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDeadlineReached(object? state)
    {
        lock (_gate)
        {
            if (_disposed) return;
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
