using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>
/// A manual/automatic correction for one model file in the download catalog:
/// either a replacement URL (found by the health check) or a removal marker for
/// a link that is permanently broken and has no replacement.
/// </summary>
public sealed record DownloadLinkOverride(string? ReplacementUrl, long ReplacementSizeBytes, bool Removed);

/// <summary>
/// Persists automatic download-link repairs made by <see cref="DownloadHealthService"/>.
/// Overrides are keyed by engine + catalog file name so they stay valid when the URL
/// changes, and the JSON file lives next to LocalAiServer.json.
/// </summary>
public sealed class DownloadLinkOverrideStore
{
    private sealed class PersistedOverride
    {
        [JsonPropertyName("replacementUrl")]
        public string? ReplacementUrl { get; set; }

        [JsonPropertyName("replacementSizeBytes")]
        public long ReplacementSizeBytes { get; set; }

        [JsonPropertyName("removed")]
        public bool Removed { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, DownloadLinkOverride> _overrides =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>JSON file this store loads from and saves to; null keeps it in memory only.</summary>
    public string? FilePath { get; }

    public DownloadLinkOverrideStore(string? filePath = null)
    {
        FilePath = filePath;
    }

    /// <summary>Default location next to the app's settings file.</summary>
    public static string DefaultFilePath =>
        Path.Combine(SettingsService.SettingsDirectory, "DownloadLinks.json");

    public int Count
    {
        get
        {
            lock (_gate) return _overrides.Count;
        }
    }

    public static DownloadLinkOverrideStore Load(string? filePath = null)
    {
        var path = filePath ?? DefaultFilePath;
        var store = new DownloadLinkOverrideStore(path);
        try
        {
            if (!File.Exists(path)) return store;

            var json = File.ReadAllText(path);
            var saved = JsonSerializer.Deserialize<Dictionary<string, PersistedOverride>>(json);
            if (saved is null) return store;

            foreach (var pair in saved)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                var value = pair.Value;
                store._overrides[pair.Key] = new DownloadLinkOverride(
                    string.IsNullOrWhiteSpace(value.ReplacementUrl) ? null : value.ReplacementUrl,
                    Math.Max(0, value.ReplacementSizeBytes),
                    value.Removed);
            }
        }
        catch
        {
            // A missing/corrupt overrides file must never prevent the app from starting.
        }

        return store;
    }

    public static string KeyFor(EngineKind engine, string fileName) =>
        engine + "|" + fileName.Trim();

    public bool TryGet(EngineKind engine, string fileName, out DownloadLinkOverride overrides)
    {
        lock (_gate)
        {
            return _overrides.TryGetValue(KeyFor(engine, fileName), out overrides!);
        }
    }

    public void SetReplacement(EngineKind engine, string fileName, string replacementUrl, long replacementSizeBytes = 0)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            !Uri.TryCreate(replacementUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        lock (_gate)
        {
            _overrides[KeyFor(engine, fileName)] = new DownloadLinkOverride(
                uri.AbsoluteUri, Math.Max(0, replacementSizeBytes), Removed: false);
        }
        Save();
    }

    public void Remove(EngineKind engine, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;
        lock (_gate)
        {
            _overrides[KeyFor(engine, fileName)] = new DownloadLinkOverride(null, 0, Removed: true);
        }
        Save();
    }

    public IReadOnlyList<KeyValuePair<string, DownloadLinkOverride>> Snapshot()
    {
        lock (_gate)
        {
            return _overrides.ToList();
        }
    }

    public void Save()
    {
        if (string.IsNullOrWhiteSpace(FilePath)) return;

        Dictionary<string, PersistedOverride> snapshot;
        lock (_gate)
        {
            snapshot = _overrides.ToDictionary(
                pair => pair.Key,
                pair => new PersistedOverride
                {
                    ReplacementUrl = pair.Value.ReplacementUrl,
                    ReplacementSizeBytes = pair.Value.ReplacementSizeBytes,
                    Removed = pair.Value.Removed
                },
                StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // Best effort persistence: repairs still apply in memory for this session.
        }
    }
}
