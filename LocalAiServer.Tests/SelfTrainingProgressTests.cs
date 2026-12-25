using System;
using System.Collections.Generic;
using System.IO;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>Slice 9 tests for <see cref="SelfTrainingProgressStore"/>.</summary>
public sealed class SelfTrainingProgressTests
{
    private static readonly DateTime T0 = new(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Record_PersistsAndReloads()
    {
        using var dir = new TestDirectory();
        var store = new SelfTrainingProgressStore(dir.Path);
        var t1 = T0.AddMinutes(5);

        store.Record("web.search_info", true, T0);
        store.Record("web.search_info", false, t1);

        var reloaded = new SelfTrainingProgressStore(dir.Path);
        var entry = Assert.Single(reloaded.Load());
        Assert.Equal("web.search_info", entry.DrillId);
        Assert.Equal(2, entry.Attempts);
        Assert.Equal(1, entry.Successes);
        Assert.Equal(1, entry.Failures);
        Assert.Equal("failed", entry.LastOutcome);
        Assert.Equal(t1, entry.LastRunUtc);
    }

    [Fact]
    public void FilePath_IsUnderSelfTrainingSubfolder()
    {
        using var dir = new TestDirectory();
        var store = new SelfTrainingProgressStore(dir.Path);

        Assert.Equal(Path.Combine(dir.Path, "SelfTraining", "progress.json"), store.FilePath);
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        using var dir = new TestDirectory();
        var store = new SelfTrainingProgressStore(dir.Path);

        Assert.Empty(store.Load());
    }

    [Fact]
    public void Load_CorruptFile_ReturnsEmptyAndLogs()
    {
        using var dir = new TestDirectory();
        var logs = new List<string>();
        var store = new SelfTrainingProgressStore(dir.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, "not json");

        var reloaded = new SelfTrainingProgressStore(dir.Path, logs.Add);
        Assert.Empty(reloaded.Load());
        Assert.Contains(logs, l => l.Contains("progress file unreadable, starting fresh", StringComparison.Ordinal));
    }

    [Fact]
    public void Reset_ClearsEntriesAndFile()
    {
        using var dir = new TestDirectory();
        var store = new SelfTrainingProgressStore(dir.Path);
        store.Record("web.search_info", true, T0);
        Assert.Single(store.Load());

        store.Reset();

        Assert.Empty(store.Load());
        var reloaded = new SelfTrainingProgressStore(dir.Path);
        Assert.Empty(reloaded.Load());
    }
}
