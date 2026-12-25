using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace LocalAiServer.Services;

/// <summary>Per-drill outcome counters persisted under the Training root (Slice 9).</summary>
public sealed class TrainingDrillProgress
{
    public string DrillId { get; set; } = "";
    public int Attempts { get; set; }
    public int Successes { get; set; }
    public int Failures { get; set; }
    public string LastOutcome { get; set; } = "";
    public DateTime? LastRunUtc { get; set; }
}

/// <summary>
/// Durable store of self-training drill progress. Entries are loaded lazily once and
/// written atomically (temp file + move) to SelfTraining/progress.json. IO failures are
/// logged and never thrown so training can always continue.
/// </summary>
public sealed class SelfTrainingProgressStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private sealed class ProgressFile
    {
        public List<TrainingDrillProgress> Drills { get; set; } = new();
    }

    private readonly Action<string>? _log;
    private readonly List<TrainingDrillProgress> _entries = new();
    private bool _loaded;

    internal string FilePath { get; }

    public SelfTrainingProgressStore(string trainingRoot, Action<string>? log = null)
    {
        FilePath = Path.Combine(trainingRoot, "SelfTraining", "progress.json");
        _log = log;
    }

    public IReadOnlyList<TrainingDrillProgress> Load()
    {
        EnsureLoaded();
        return _entries;
    }

    public void Record(string drillId, bool succeeded, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(drillId)) return;
        EnsureLoaded();
        var entry = _entries.Find(e => string.Equals(e.DrillId, drillId, StringComparison.Ordinal));
        if (entry is null)
        {
            entry = new TrainingDrillProgress { DrillId = drillId };
            _entries.Add(entry);
        }

        entry.Attempts++;
        if (succeeded) entry.Successes++;
        else entry.Failures++;
        entry.LastOutcome = succeeded ? "succeeded" : "failed";
        entry.LastRunUtc = utcNow;
        Save();
    }

    public void Reset()
    {
        _entries.Clear();
        _loaded = true;
        Save();
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _entries.Clear();
        try
        {
            if (!File.Exists(FilePath)) return;
            var json = File.ReadAllText(FilePath);
            var file = JsonSerializer.Deserialize<ProgressFile>(json, JsonOptions);
            if (file?.Drills is null) return;
            foreach (var entry in file.Drills)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.DrillId)) continue;
                _entries.Add(entry);
            }
        }
        catch (Exception ex)
        {
            _entries.Clear();
            _log?.Invoke("[app] self-training: progress file unreadable, starting fresh");
            _ = ex;
        }
    }

    private void Save()
    {
        var tmp = FilePath + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(new ProgressFile { Drills = _entries }, JsonOptions);
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[app] self-training: progress save failed: {ex.Message}");
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch
            {
                // Best effort cleanup: a leftover temp file must never surface as a failure.
            }
        }
    }
}
