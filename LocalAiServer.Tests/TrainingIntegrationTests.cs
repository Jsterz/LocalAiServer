using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice 6 tests: training retrieval injection into the prompt/tool-hint context,
/// structured post-task recording (verified success promotes and clears drafts,
/// noisy failures are dropped), search_training tool output, and GC after task writes.
/// </summary>
public sealed class TrainingIntegrationTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private static ChatController CreateController(TrainingStore? store, Action<string>? log = null) =>
        new(
            new SettingsService(),
            new EngineServerManager(),
            new ResourceStore(),
            () => "test-model",
            () => null,
            log ?? (_ => { }),
            trainingStore: store);

    private static TaskOutcome SeedSkillOutcome(string intent = "acme-export-invoices") => new()
    {
        Kind = OutcomeKind.VerifiedSuccess,
        IntentKey = intent,
        Site = "acme.example",
        Host = "acme.example",
        Title = "Export invoices to PDF",
        TaskPattern = "export invoices",
        ExampleRequests = new List<string> { "export invoices to pdf" },
        Steps = new List<SkillStep>
        {
            new() { Tool = "open_url", VisibleLabel = "Invoices page", ExpectedState = "invoices page open" },
            new() { Tool = "click_at", VisibleLabel = "Export", ExpectedState = "export dialog opens" },
            new() { Tool = "click_at", VisibleLabel = "Download", ExpectedState = "PDF downloaded" }
        },
        Verifier = new List<string> { "Downloaded file is a PDF" },
        SourceEvidence = "Saved invoice PDF verified"
    };

    private static TrainingTaskEvidence VerifiedSuccessEvidence(string intent = "acme-export-invoices") => new()
    {
        UserText = "export invoices to PDF on acme.example",
        Goal = "Export invoices to PDF",
        IntentKey = intent,
        Host = "acme.example",
        UsedTools = true,
        PlanSteps = new List<string> { "Open invoices page", "Export as PDF", "Verify download" },
        PlanStatuses = new Dictionary<int, string> { [1] = "done", [2] = "done", [3] = "done" },
        PlanNotes = new Dictionary<int, string> { [1] = "invoices page open", [3] = "PDF downloaded" },
        VerifiedActionCount = 3,
        FinalVerificationPassed = true,
        VerificationSignals = new List<string>
        {
            "open_url: address verified (Exact)",
            "click_at: settled",
            "click_at: screen changed"
        }
    };

    [Fact]
    public void MatchedSkill_InjectedIntoPromptWithLabel_WeakMatchInjectsNothing()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        store.RecordOutcome(SeedSkillOutcome());
        var logs = new List<string>();
        var controller = CreateController(store, logs.Add);

        var injection = controller.RetrieveTrainingContext("export invoices to PDF on acme.example");
        var context = TrainingIntegration.BuildInjectionContext(injection);

        Assert.True(injection.HasInjection);
        Assert.Equal("acme-export-invoices", injection.PrimarySkill!.IntentKey);
        Assert.Contains(TrainingIntegration.InjectionLabel, context);
        Assert.Contains("Export invoices to PDF", context);
        Assert.Contains("Verify: Downloaded file is a PDF", context);
        Assert.Contains(logs, line => line.Contains("[app] training: matched skill acme-export-invoices", StringComparison.Ordinal));
        Assert.Contains(TrainingIntegration.InjectionLabel, context);

        var turns = new List<ChatTurn>
        {
            new("user", "export invoices to PDF on acme.example", new List<string>())
        };
        var messages = ChatClient.BuildMessagesForTests(turns, new AppSettings(), context);
        var system = System.Text.Json.JsonSerializer.Serialize(messages[0]);
        Assert.Contains("Prior verified experience", system);
        Assert.Contains("hints only; verify against the current screen", system);
        Assert.Contains("Export invoices to PDF", system);

        var weakInjection = controller.RetrieveTrainingContext("what is the weather tomorrow");
        var weakContext = TrainingIntegration.BuildInjectionContext(weakInjection);
        Assert.False(weakInjection.HasInjection);
        Assert.Equal("", weakContext);
        var weakMessages = ChatClient.BuildMessagesForTests(turns, new AppSettings(), weakContext);
        var weakSystem = System.Text.Json.JsonSerializer.Serialize(weakMessages[0]);
        Assert.DoesNotContain(TrainingIntegration.InjectionLabel, weakSystem);
    }

    [Fact]
    public void VerifiedSuccessTask_PromotesSkill_DeletesDrafts_AndRunsGc()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = new TrainingStore(dir.Path, () => now);
        var logs = new List<string>();

        // Same-intent draft reflection that promotion must clear, plus an expired reflection
        // for another intent that only GC after the task write removes.
        store.RecordOutcome(new TaskOutcome
        {
            Kind = OutcomeKind.Failure,
            Reason = FailureReason.Actionable,
            IntentKey = "acme-export-invoices",
            Site = "acme.example",
            Lesson = "Wait for the export dialog before clicking Download",
            FailureMessage = "dialog not ready"
        });
        store.RecordOutcome(new TaskOutcome
        {
            Kind = OutcomeKind.Failure,
            Reason = FailureReason.Actionable,
            IntentKey = "other-site-save",
            Site = "other.example",
            Lesson = "Click Save after choosing a format",
            FailureMessage = "format missing"
        });
        Assert.Equal(2, store.ReadReflections().Count);

        now = T0.AddDays(20);
        var result = TrainingIntegration.RecordTaskOutcome(store, VerifiedSuccessEvidence(), logs.Add);

        Assert.True(result.Recorded);
        Assert.NotNull(result.Outcome?.Skill);
        var skill = Assert.Single(store.ReadSkills());
        Assert.Equal("acme-export-invoices", skill.IntentKey);
        Assert.Equal(1, skill.SuccessCount);
        Assert.Empty(store.ReadReflections());
        Assert.Contains(logs, line => line.Contains("[app] training: promoted skill acme-export-invoices", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("[app] training: deleted", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("failures", StringComparison.Ordinal));
        Assert.NotNull(result.Gc);
    }

    [Fact]
    public void NoisyFailure_TimeoutOrUserStop_WritesNothing()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        var logs = new List<string>();

        var stopped = new TrainingTaskEvidence
        {
            UserText = "export invoices to PDF on acme.example",
            Goal = "Export invoices",
            IntentKey = "acme-export-invoices",
            Host = "acme.example",
            UsedTools = true,
            WasStopped = true,
            PlanSteps = new List<string> { "Open page", "Click export" },
            PlanStatuses = new Dictionary<int, string> { [1] = "done", [2] = "in_progress" }
        };
        var stopResult = TrainingIntegration.RecordTaskOutcome(store, stopped, logs.Add);
        Assert.True(stopResult.NoiseDropped);
        Assert.True(stopResult.Outcome?.Ignored);
        Assert.Empty(store.ReadSkills());
        Assert.Empty(store.ReadReflections());
        Assert.Contains(logs, line => line.Contains("[app] training: dropped noisy failure", StringComparison.Ordinal));

        logs.Clear();
        var timeout = new TrainingTaskEvidence
        {
            UserText = "export invoices to PDF on acme.example",
            Goal = "Export invoices",
            IntentKey = "acme-export-invoices",
            Host = "acme.example",
            UsedTools = true,
            HardFailed = true,
            DeadlinePassed = true,
            FailureReason = "no progress before the inactivity timeout",
            PlanSteps = new List<string> { "Open page" },
            PlanStatuses = new Dictionary<int, string> { [1] = "in_progress" }
        };
        var timeoutResult = TrainingIntegration.RecordTaskOutcome(store, timeout, logs.Add);
        Assert.True(timeoutResult.NoiseDropped);
        Assert.Empty(store.ReadSkills());
        Assert.Empty(store.ReadReflections());
        Assert.Contains(logs, line => line.Contains("[app] training: dropped noisy failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchTrainingTool_ReturnsStoreContent_AndIsDeclaredReadOnly()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        store.RecordOutcome(SeedSkillOutcome());
        var controller = CreateController(store);

        var call = new ToolCall("call-1", "search_training", "{\"query\":\"export invoices to PDF on acme.example\"}");
        var result = await controller.ExecuteToolAsync(call, CancellationToken.None);

        Assert.Contains("Export invoices to PDF", result.Text);
        Assert.Contains("Downloaded file is a PDF", result.Text);
        Assert.Contains(TrainingIntegration.InjectionLabel, result.Text);

        var contracts = ChatClient.ToolContractsJsonForTests();
        Assert.Contains("\"search_training\"", contracts);
        Assert.Contains("hints only", contracts, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddActionEvidence_RecordsReadBackFallback_ForEachAction()
    {
        var signals = new List<string>();
        TrainingIntegration.AddActionEvidence("set_mute", new ToolResult("Muted"), signals);
        TrainingIntegration.AddActionEvidence("set_volume", new ToolResult("Volume set"), signals);

        Assert.Contains("set_mute: completed with read-back", signals);
        Assert.Contains("set_volume: completed with read-back", signals);
    }
}
