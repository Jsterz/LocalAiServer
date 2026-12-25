using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

public sealed record SelfTrainingSummary(int Total, int Succeeded, int Failed, int Skipped, bool Cancelled)
{
    public string Describe() =>
        $"Self-training finished: {Succeeded} succeeded, {Failed} failed, {Skipped} skipped of {Total} drill(s)" +
        (Cancelled ? " (stopped early)" : "") + ".";
}

public sealed class SelfTrainingRunner
{
    private readonly TrainingStore? _store;
    private readonly SelfTrainingProgressStore _progress;
    private readonly Func<TrainingDrill, CancellationToken, Task<bool>> _runDrill;
    private readonly Action<string> _log;
    private readonly Func<TrainingDrill, bool> _isMastered;
    private readonly int _maxConsecutiveFailures;

    public SelfTrainingRunner(
        TrainingStore? store,
        SelfTrainingProgressStore progress,
        Func<TrainingDrill, CancellationToken, Task<bool>> runDrill,
        Action<string>? log = null,
        Func<TrainingDrill, bool>? isMastered = null,
        int maxConsecutiveFailures = 2)
    {
        _store = store;
        _progress = progress;
        _runDrill = runDrill;
        _log = log ?? (_ => { });
        _isMastered = isMastered ?? (d => IsMastered(store, d));
        _maxConsecutiveFailures = maxConsecutiveFailures;
    }

    public bool IsRunning { get; private set; }
    public string? CurrentDrillId { get; private set; }
    public string StatusText { get; private set; } = "Self-training idle.";
    public SelfTrainingSummary? LastSummary { get; private set; }

    public async Task<SelfTrainingSummary> RunAsync(
        IReadOnlyList<TrainingDrill> drills, bool skipMastered, bool allowChangeDrills, CancellationToken cancellationToken = default)
    {
        if (IsRunning) return LastSummary ?? new SelfTrainingSummary(drills.Count, 0, 0, 0, true);

        IsRunning = true;
        try
        {
            var succeeded = 0;
            var failed = 0;
            var skipped = 0;
            var cancelled = false;
            var consecutiveFailures = 0;

            for (var index = 0; index < drills.Count; index++)
            {
                var drill = drills[index];
                var position = index + 1;
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                if (drill.Tier == TrainingDrillTier.Changes && !allowChangeDrills)
                {
                    skipped++;
                    _log($"[app] self-training: skipped {drill.Id} (change-making drill not enabled)");
                    continue;
                }
                if (skipMastered && _isMastered(drill))
                {
                    skipped++;
                    _log($"[app] self-training: skipped {drill.Id} (mastered)");
                    continue;
                }

                CurrentDrillId = drill.Id;
                StatusText = $"Self-training {position}/{drills.Count}: {drill.Title}";
                _log($"[app] self-training: drill {drill.Id} ({position}/{drills.Count}) start");

                bool ok;
                try
                {
                    ok = await _runDrill(drill, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    ok = false;
                    _log($"[app] self-training: drill {drill.Id} error: {ex.Message}");
                }

                _progress.Record(drill.Id, ok, DateTime.UtcNow);
                if (ok) succeeded++; else failed++;
                _log($"[app] self-training: drill {drill.Id} {(ok ? "succeeded" : "failed")} ({position}/{drills.Count})");

                consecutiveFailures = ok ? 0 : consecutiveFailures + 1;
                if (consecutiveFailures >= _maxConsecutiveFailures)
                {
                    _log($"[app] self-training: stopping after {consecutiveFailures} consecutive failures");
                    cancelled = true;
                    break;
                }
            }

            LastSummary = new SelfTrainingSummary(drills.Count, succeeded, failed, skipped, cancelled);
            StatusText = LastSummary.Describe();
            return LastSummary;
        }
        finally
        {
            IsRunning = false;
            CurrentDrillId = null;
            StatusText = LastSummary?.Describe() ?? StatusText;
        }
    }

    internal static bool IsMastered(TrainingStore? store, TrainingDrill drill)
    {
        if (store is null) return false;
        var injection = TrainingIntegration.RetrieveForRequest(store, drill.BuildRequest());
        return injection.PrimarySkill is { OneShotReady: true };
    }
}
