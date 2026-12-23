using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice 2 tests for <see cref="TrainingStore"/>: promotion on verified success,
/// noise filtering, TTL reflections, GC/dedupe/caps, safe malformed handling,
/// atomic writes, folder recovery/clear and conservative budgeted retrieval.
/// </summary>
public sealed class TrainingStoreTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private static TaskOutcome Success(string intent = "acme-export-invoices", string title = "Export invoices to PDF")
        => new()
        {
            Kind = OutcomeKind.VerifiedSuccess,
            IntentKey = intent,
            Site = "acme.example",
            Title = title,
            TaskPattern = "export invoices",
            Tags = new List<string> { "invoices", "export" },
            ExampleRequests = new List<string> { "export invoices to pdf" },
            Preconditions = new List<string> { "Logged in", "Invoices page open" },
            Steps = new List<SkillStep>
            {
                new() { Tool = "click", VisibleLabel = "Export button (120, 240)", ExpectedState = "Export dialog opens" },
                new() { Tool = "type", VisibleLabel = "Format", ExpectedState = "PDF selected" },
                new() { Tool = "click", VisibleLabel = "Download", ExpectedState = "File downloaded" }
            },
            Verifier = new List<string> { "Downloaded file is a PDF" },
            Gotcha = "Wait for the export dialog before clicking Download",
            SourceEvidence = "Verified trace summary"
        };

    private static TaskOutcome Failure(
        FailureReason reason = FailureReason.Actionable,
        string lesson = "Wait for the export dialog before clicking Download",
        string intent = "acme-export-invoices",
        OutcomeKind kind = OutcomeKind.Failure,
        string failureMessage = "")
        => new()
        {
            Kind = kind,
            Reason = reason,
            IntentKey = intent,
            Site = "acme.example",
            Lesson = lesson,
            FailureMessage = failureMessage,
            Evidence = "trace summary"
        };

    private static TrainingStore CreateStore(TestDirectory dir, Func<DateTime>? clock = null, Action<string>? log = null)
        => new(dir.Path, clock ?? (() => T0), log);

    private static string[] AllFiles(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray()
            : Array.Empty<string>();

    [Fact]
    public void PromotesSkillOnVerifiedSuccess_AndRefreshesCounters()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = CreateStore(dir, () => now);

        var first = store.RecordOutcome(Success());

        Assert.False(first.Ignored);
        Assert.NotNull(first.Skill);
        Assert.True(File.Exists(Path.Combine(store.SkillsPath, first.Skill!.Id + ".json")));
        var skills = store.ReadSkills();
        var skill = Assert.Single(skills);
        Assert.Equal("acme-export-invoices", skill.IntentKey);
        Assert.Equal(1, skill.SuccessCount);
        Assert.Equal(T0, skill.CreatedUtc);
        Assert.Equal(T0, skill.LastVerifiedUtc);
        Assert.Equal(T0, skill.LastUsedUtc);
        Assert.Equal(3, skill.Steps.Count);
        Assert.DoesNotContain("(120, 240)", skill.Steps[0].VisibleLabel);
        Assert.Contains("Wait for the export dialog", skill.Gotchas[0]);

        now = T0.AddDays(1);
        var second = store.RecordOutcome(Success());

        skill = Assert.Single(store.ReadSkills());
        Assert.Equal(2, skill.SuccessCount);
        Assert.Equal(T0.AddDays(1), skill.LastVerifiedUtc);
        Assert.Equal(T0.AddDays(1), skill.LastUsedUtc);
        Assert.Equal(T0, skill.CreatedUtc);
        Assert.Equal(first.Skill!.Id, second.Skill!.Id);
    }

    [Fact]
    public void SameIntentReflections_DeletedOnVerifiedSuccess()
    {
        using var dir = new TestDirectory();
        var store = CreateStore(dir);

        store.RecordOutcome(Failure(lesson: "Wait for the dialog", intent: "acme-export-invoices"));
        store.RecordOutcome(Failure(lesson: "Other site lesson", intent: "other-site-save"));
        Assert.Equal(2, store.ReadReflections().Count);

        store.RecordOutcome(Success("acme-export-invoices"));

        var remaining = store.ReadReflections();
        var only = Assert.Single(remaining);
        Assert.Equal("other-site-save", only.IntentKey);
        Assert.Single(store.ReadSkills());
    }

    [Theory]
    [InlineData(FailureReason.Timeout)]
    [InlineData(FailureReason.UserStopped)]
    [InlineData(FailureReason.NetworkError)]
    [InlineData(FailureReason.AdOrPopup)]
    [InlineData(FailureReason.Captcha)]
    [InlineData(FailureReason.RandomGuess)]
    [InlineData(FailureReason.Transient)]
    public void NoisyFailures_AreDropped(FailureReason reason)
    {
        using var dir = new TestDirectory();
        var store = CreateStore(dir);

        var result = store.RecordOutcome(Failure(reason, lesson: "Click the visible Export button"));

        Assert.True(result.Ignored);
        Assert.Empty(store.ReadReflections());
        Assert.Empty(store.ReadSkills());
    }

    [Fact]
    public void NoisyFailureMessages_AndStoppedOrPausedTasks_AreDropped()
    {
        using var dir = new TestDirectory();
        var store = CreateStore(dir);

        Assert.True(store.RecordOutcome(Failure(FailureReason.Unknown, "Use the Export button", failureMessage: "Request timed out after 30s")).Ignored);
        Assert.True(store.RecordOutcome(Failure(FailureReason.Unknown, "Use the Export button", failureMessage: "Blocked by CAPTCHA verification")).Ignored);
        Assert.True(store.RecordOutcome(Failure(FailureReason.Unknown, "Use the Export button", failureMessage: "Connection reset by peer")).Ignored);
        Assert.True(store.RecordOutcome(Failure(FailureReason.Unknown, "Use the Export button", failureMessage: "Ad popup covered the button")).Ignored);
        Assert.True(store.RecordOutcome(Failure(FailureReason.Unknown, "Use the Export button", failureMessage: "Transient error, try again")).Ignored);
        Assert.True(store.RecordOutcome(Failure(FailureReason.UserStopped, "Use the Export button", kind: OutcomeKind.Stopped)).Ignored);
        Assert.True(store.RecordOutcome(Failure(FailureReason.Unknown, "Use the Export button", kind: OutcomeKind.Paused)).Ignored);

        Assert.Empty(store.ReadReflections());
    }

    [Fact]
    public void ActionableFailure_BecomesDraftTtlReflection_ThenSecondOccurrenceBumps()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = CreateStore(dir, () => now);

        var firstResult = store.RecordOutcome(Failure(lesson: "Wait for the export dialog before clicking Download"));
        Assert.False(firstResult.Ignored);
        var first = Assert.Single(store.ReadReflections());
        Assert.Equal(1, first.SeenCount);
        Assert.True(first.Draft);
        Assert.Equal(0.35, first.Confidence, 3);
        Assert.Equal(T0.AddDays(14), first.ExpiresUtc);
        Assert.Equal("acme-export-invoices", first.IntentKey);
        Assert.False(string.IsNullOrWhiteSpace(first.Category));

        now = T0.AddDays(2);
        store.RecordOutcome(Failure(lesson: "Wait for the export dialog before clicking Download"));

        var second = Assert.Single(store.ReadReflections());
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, second.SeenCount);
        Assert.False(second.Draft);
        Assert.True(second.Confidence > first.Confidence);
        Assert.Equal(T0.AddDays(2).AddDays(TrainingStore.EstablishedTtlDays), second.ExpiresUtc);
    }

    [Fact]
    public void Reflection_IsFoldedAwayOnLaterSuccess_AndVerifiedSkillBeatsReflectionInGc()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = CreateStore(dir, () => now);

        store.RecordOutcome(Failure(lesson: "Wait for the export dialog"));
        store.RecordOutcome(Failure(lesson: "Wait for the export dialog"));
        Assert.Single(store.ReadReflections());

        store.RecordOutcome(Success());
        Assert.Empty(store.ReadReflections());
        Assert.Single(store.ReadSkills());

        // Hand-crafted stale reflection alongside a verified skill: GC drops the reflection.
        File.WriteAllText(
            Path.Combine(store.ReflectionsPath, "stale.json"),
            """
            {"id":"stale","intentKey":"acme-export-invoices","lesson":"Old stale lesson","seenCount":3,"confidence":0.8,"expiresUtc":"2026-12-31T00:00:00Z"}
            """);
        Assert.Single(store.ReadReflections());

        var gc = store.RunGc();

        Assert.True(gc.ReflectionsRemoved >= 1);
        Assert.Empty(store.ReadReflections());
        Assert.Single(store.ReadSkills());
    }

    [Fact]
    public void Gc_ExpiresTtlReflections_AndDedupesOverlappingRecords()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = CreateStore(dir, () => now);

        store.RecordOutcome(Failure(lesson: "Click custom date picker first", intent: "acme-booking"));
        now = T0.AddDays(15);

        var expired = store.RunGc();
        Assert.True(expired.ReflectionsRemoved >= 1);
        Assert.Empty(store.ReadReflections());

        // Duplicate/overlapping reflections for the same intent collapse to one.
        File.WriteAllText(Path.Combine(store.ReflectionsPath, "dup1.json"),
            $$"""
            {"id":"dup1","intentKey":"acme-export-invoices","lesson":"Wait for the export dialog before clicking Download","seenCount":2,"confidence":0.6,"expiresUtc":"{{now.AddDays(20):O}}"}
            """);
        File.WriteAllText(Path.Combine(store.ReflectionsPath, "dup2.json"),
            $$"""
            {"id":"dup2","intentKey":"acme-export-invoices","lesson":"Wait for the export dialog before clicking Download now","seenCount":3,"confidence":0.75,"expiresUtc":"{{now.AddDays(25):O}}"}
            """);
        File.WriteAllText(Path.Combine(store.ReflectionsPath, "distinct.json"),
            $$"""
            {"id":"distinct","intentKey":"acme-export-invoices","lesson":"The format dropdown resets after selecting CSV","seenCount":1,"confidence":0.35,"expiresUtc":"{{now.AddDays(10):O}}"}
            """);

        var deduped = store.RunGc();

        Assert.True(deduped.ReflectionsRemoved >= 1);
        var remaining = store.ReadReflections();
        Assert.Equal(2, remaining.Count);
        var merged = remaining.Single(r => r.Lesson.Contains("export dialog", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, merged.SeenCount);
        Assert.True(merged.Confidence >= 0.75);
        Assert.Contains(remaining, r => r.Lesson.Contains("format dropdown", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Gc_CollapsesDuplicateSkillsForSameIntent_KeepingHighestSuccessCount()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = CreateStore(dir, () => now);
        Directory.CreateDirectory(store.SkillsPath);

        File.WriteAllText(Path.Combine(store.SkillsPath, "a.json"),
            $$"""
            {"id":"a","intentKey":"acme-export-invoices","title":"Old export","successCount":1,"lastVerifiedUtc":"{{T0:O}}","lastUsedUtc":"{{T0:O}}"}
            """);
        File.WriteAllText(Path.Combine(store.SkillsPath, "b.json"),
            $$"""
            {"id":"b","intentKey":"acme-export-invoices","title":"Best export","successCount":5,"lastVerifiedUtc":"{{T0:O}}","lastUsedUtc":"{{T0:O}}"}
            """);
        File.WriteAllText(Path.Combine(store.SkillsPath, "c.json"),
            $$"""
            {"id":"c","intentKey":"other-intent","title":"Other","successCount":2,"lastVerifiedUtc":"{{T0:O}}","lastUsedUtc":"{{T0:O}}"}
            """);

        var gc = store.RunGc();

        Assert.Equal(1, gc.SkillsRemoved);
        var skills = store.ReadSkills();
        Assert.Equal(2, skills.Count);
        var kept = skills.Single(s => s.IntentKey == "acme-export-invoices");
        Assert.Equal(5, kept.SuccessCount);
        Assert.Equal("b", kept.Id);
    }

    [Fact]
    public void MissingOrDeletedFolder_IsTreatedAsEmptyAndRecreated_ClearWorks()
    {
        using var dir = new TestDirectory();
        var store = CreateStore(dir);

        store.RecordOutcome(Success());
        store.RecordOutcome(Failure(lesson: "Wait for the export dialog", intent: "acme-other"));
        Assert.NotEmpty(AllFiles(store.RootPath));

        Directory.Delete(store.RootPath, recursive: true);
        Assert.False(Directory.Exists(store.RootPath));

        Assert.Empty(store.ReadSkills());
        Assert.Empty(store.ReadReflections());
        Assert.True(Directory.Exists(store.RootPath));
        Assert.True(Directory.Exists(store.SkillsPath));
        Assert.True(Directory.Exists(store.ReflectionsPath));

        store.RecordOutcome(Success());
        Assert.Single(store.ReadSkills());

        store.Clear();

        Assert.True(Directory.Exists(store.SkillsPath));
        Assert.True(Directory.Exists(store.ReflectionsPath));
        Assert.Empty(store.ReadSkills());
        Assert.Empty(store.ReadReflections());
        Assert.Empty(AllFiles(store.RootPath));
    }

    [Fact]
    public void MalformedAndOversizeFiles_AreIgnoredSafely()
    {
        using var dir = new TestDirectory();
        var logs = new List<string>();
        var store = CreateStore(dir, log: logs.Add);
        store.RecordOutcome(Success());

        File.WriteAllText(Path.Combine(store.SkillsPath, "bad.json"), "{ this is not json");
        File.WriteAllText(Path.Combine(store.SkillsPath, "missing-id.json"), """{"intentKey":"x"}""");
        File.WriteAllText(Path.Combine(store.SkillsPath, "huge.json"), new string('x', TrainingStore.MaxFileBytes + 100));
        File.WriteAllText(Path.Combine(store.ReflectionsPath, "bad-ref.json"), "[not an object");
        File.WriteAllText(Path.Combine(store.ReflectionsPath, "huge-ref.json"), new string('y', TrainingStore.MaxFileBytes + 100));

        var skills = store.ReadSkills();
        Assert.Single(skills);
        Assert.Empty(store.ReadReflections());
        Assert.Contains(logs, l => l.Contains("skipped", StringComparison.OrdinalIgnoreCase));

        // Still usable after malformed files.
        var injection = store.Retrieve("export invoices", "acme.example");
        Assert.True(injection.HasInjection);
    }

    [Fact]
    public void AtomicWrites_LeaveNoTempOrPartialFiles()
    {
        using var dir = new TestDirectory();
        var store = CreateStore(dir);

        store.RecordOutcome(Success());
        store.RecordOutcome(Failure(lesson: "Wait for the export dialog", intent: "acme-booking"));
        store.RunGc();

        var files = AllFiles(store.RootPath);
        Assert.NotEmpty(files);
        Assert.DoesNotContain(files, f => f.Contains(".tmp", StringComparison.OrdinalIgnoreCase));
        foreach (var file in files.Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        }
    }

    [Fact]
    public void Caps_EnforcedForCountsAndBoundedFiles()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = CreateStore(dir, () => now);
        Directory.CreateDirectory(store.SkillsPath);
        Directory.CreateDirectory(store.ReflectionsPath);

        var future = now.AddDays(30).ToString("O");
        for (var i = 0; i < TrainingStore.MaxSkills + 5; i++)
        {
            File.WriteAllText(Path.Combine(store.SkillsPath, $"s{i}.json"),
                $$"""
                {"id":"s{{i}}","intentKey":"intent-{{i}}","title":"Skill {{i}}","successCount":{{i + 1}},"lastVerifiedUtc":"{{T0:O}}","lastUsedUtc":"{{T0:O}}"}
                """);
        }

        for (var i = 0; i < TrainingStore.MaxReflections + 5; i++)
        {
            File.WriteAllText(Path.Combine(store.ReflectionsPath, $"r{i}.json"),
                $$"""
                {"id":"r{{i}}","intentKey":"other-{{i}}","lesson":"Distinct topic marker {{i}} about zebras","seenCount":1,"confidence":0.4,"expiresUtc":"{{future}}"}
                """);
        }

        Assert.Equal(TrainingStore.MaxSkills, store.ReadSkills().Count);
        Assert.Equal(TrainingStore.MaxReflections, store.ReadReflections().Count);

        var gc = store.RunGc();

        Assert.True(gc.SkillsRemoved >= 5);
        Assert.True(gc.ReflectionsRemoved >= 5);
        Assert.Equal(TrainingStore.MaxSkills, store.ReadSkills().Count);
        Assert.Equal(TrainingStore.MaxReflections, store.ReadReflections().Count);
        Assert.Equal(TrainingStore.MaxSkills,
            Directory.EnumerateFiles(store.SkillsPath, "*.json").Count());
        Assert.Equal(TrainingStore.MaxReflections,
            Directory.EnumerateFiles(store.ReflectionsPath, "*.json").Count());

        // The highest-success skills survive the cap.
        Assert.Contains(store.ReadSkills(), s => s.SuccessCount == TrainingStore.MaxSkills + 5);

        // Adding another skill still keeps the on-disk count at the cap and leaves no temp files.
        var added = store.RecordOutcome(Success(intent: "acme-new-skill"));
        Assert.False(added.Ignored);
        Assert.Equal(TrainingStore.MaxSkills,
            Directory.EnumerateFiles(store.SkillsPath, "*.json").Count());
        Assert.All(AllFiles(store.RootPath), f => Assert.DoesNotContain(".tmp", f, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Retrieval_ExactAndKeywordMatchReturnsSkill_WeakMatchReturnsNothing()
    {
        using var dir = new TestDirectory();
        var store = CreateStore(dir);
        store.RecordOutcome(Success());

        var exact = store.Retrieve("export invoices", "acme.example");
        Assert.True(exact.HasInjection);
        Assert.NotNull(exact.PrimarySkill);
        Assert.Equal("acme-export-invoices", exact.PrimarySkill!.IntentKey);
        Assert.Contains("Export invoices", exact.Text);
        Assert.Empty(exact.Reflections);

        var keyword = store.Retrieve("export", "acme.example invoice page");
        Assert.NotNull(keyword.PrimarySkill);
        Assert.Equal("acme-export-invoices", keyword.PrimarySkill!.IntentKey);

        var weak = store.Retrieve("check tomorrow weather forecast");
        Assert.False(weak.HasInjection);
        Assert.Null(weak.PrimarySkill);
        Assert.Empty(weak.Reflections);
        Assert.Equal("", weak.Text);

        var vague = store.Retrieve("please do the thing");
        Assert.False(vague.HasInjection);
        Assert.Equal("", vague.Text);

        var search = store.Search("export invoices");
        Assert.Single(search);
        Assert.Empty(store.Search("unrelated weather query"));
    }

    [Fact]
    public void Retrieval_ReturnsAtMostTwoReflections_AndRespectsInjectionBudget()
    {
        using var dir = new TestDirectory();
        var store = CreateStore(dir);

        store.RecordOutcome(Failure(lesson: "Wait for the custom date picker to load"));
        store.RecordOutcome(Failure(lesson: "Choose CSV before opening advanced options"));
        store.RecordOutcome(Failure(lesson: "The save dialog closes after pressing escape"));

        var reflected = store.Retrieve("export invoices");
        Assert.Null(reflected.PrimarySkill);
        Assert.True(reflected.HasInjection);
        Assert.InRange(reflected.Reflections.Count, 1, 2);
        Assert.True(reflected.Text.Length <= TrainingStore.MaxInjectedChars);

        // Expired reflection injects nothing, even before GC.
        var now = T0;
        var expiryDir = new TestDirectory();
        try
        {
            var expiring = new TrainingStore(Path.Combine(expiryDir.Path, "Training"), () => now);
            expiring.RecordOutcome(Failure(lesson: "Click the export menu item", intent: "acme-export-invoices"));
            now = T0.AddDays(15);
            Assert.False(expiring.Retrieve("export invoices").HasInjection);
        }
        finally
        {
            expiryDir.Dispose();
        }

        // Budget: an oversized injected skill is trimmed to the cap.
        var budgetDir = new TestDirectory();
        try
        {
            var budgetStore = new TrainingStore(budgetDir.Path, () => T0);
            File.WriteAllText(Path.Combine(budgetStore.SkillsPath, "big.json"), BuildBigSkillJson());
            var injection = budgetStore.Retrieve("huge skill workload");
            Assert.NotNull(injection.PrimarySkill);
            Assert.True(injection.Text.Length > 0);
            Assert.True(injection.Text.Length <= TrainingStore.MaxInjectedChars);
        }
        finally
        {
            budgetDir.Dispose();
        }
    }

    private static string BuildBigSkillJson()
    {
        var steps = Enumerable.Range(0, 25)
            .Select(i => new SkillStep
            {
                Tool = "click",
                VisibleLabel = $"Visible control label number {i} " + new string('x', 120),
                ExpectedState = $"Expected state evidence number {i} " + new string('y', 150)
            })
            .ToList();
        var record = new SkillRecord
        {
            Id = "big",
            IntentKey = "acme-huge-skill-workload",
            Title = "Huge skill workload",
            Tags = new List<string> { "huge", "skill", "workload" },
            IntentPattern = "huge skill workload",
            ExampleRequests = new List<string> { "run the huge skill workload" },
            Site = "acme.example",
            Steps = steps,
            CreatedUtc = T0,
            LastVerifiedUtc = T0,
            LastUsedUtc = T0,
            SuccessCount = 1
        };
        return JsonSerializer.Serialize(record, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
    }
}
