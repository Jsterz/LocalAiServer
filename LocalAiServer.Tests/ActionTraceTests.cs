using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice T2 tests: bounded per-task action trace feeds generic ActionSteps/templates,
/// refuses to promote failed/refused-only traces, keeps secrets/typed text out of the
/// trace/action template, and records macro names as steps.
/// </summary>
public sealed class ActionTraceTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private static TrainingTaskEvidence PlaylistEvidence(string playlist)
    {
        var trace = new List<TrainingActionTraceStep>();
        var args = JsonSerializer.Serialize(new
        {
            name = "play_playlist",
            arguments = new Dictionary<string, string> { ["name"] = playlist, ["site"] = "youtube" }
        });
        TrainingIntegration.RecordActionTrace(
            trace, "run_macro", args, new ToolResult("Opened playlist", NavigationVerified: true));
        return new TrainingTaskEvidence
        {
            UserText = $"play my {playlist} playlist",
            Goal = $"play my {playlist} playlist",
            Host = "www.youtube.com",
            UsedTools = true,
            VerifiedActionCount = 1,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string> { "play_playlist: navigation verified" },
            ActionTrace = trace
        };
    }

    [Fact]
    public void MacroTrace_TwoSlotValues_YieldsOneGenericTemplateSkill_WithMacroStep()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var logs = new List<string>();
        var store = new TrainingStore(dir.Path, () => now, logs.Add);

        var first = TrainingIntegration.RecordTaskOutcome(store, PlaylistEvidence("anime"), logs.Add);
        now = T0.AddHours(1);
        var second = TrainingIntegration.RecordTaskOutcome(store, PlaylistEvidence("disney"), logs.Add);

        Assert.True(first.Recorded);
        Assert.True(second.Recorded);
        var skill = Assert.Single(store.ReadSkills());
        Assert.Equal("youtube.play_playlist", skill.TemplateKey);
        Assert.Equal("youtube-play-playlist", skill.IntentKey);
        Assert.Equal(2, skill.SuccessCount);
        Assert.Equal(2, skill.ExampleRequests.Count);

        var slot = Assert.Single(skill.Slots);
        Assert.Equal("playlist_name", slot.Name);
        Assert.Contains("anime", slot.Example);
        Assert.Contains("disney", slot.Example);

        var step = Assert.Single(skill.ActionSteps);
        Assert.Equal("play_playlist", step.Tool);
        Assert.Contains("{playlist_name}", step.ArgumentsTemplate);
        Assert.DoesNotContain("anime", step.ArgumentsTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disney", step.ArgumentsTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("navigation verified", step.Verify);

        Assert.Contains(logs, l => l.Contains("[app] training: promoted skill youtube.play_playlist", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Contains("[app] training: merged skill instance youtube.play_playlist", StringComparison.Ordinal));
    }

    [Fact]
    public void FailedAndRefusedTraceOnly_DoesNotPromoteSkill()
    {
        using var dir = new TestDirectory();
        var logs = new List<string>();
        var store = new TrainingStore(dir.Path, () => T0, logs.Add);
        var trace = new List<TrainingActionTraceStep>();
        TrainingIntegration.RecordActionTrace(
            trace, "run_macro",
            """{"name":"open_bookmark","arguments":{"query":"anime"}}""",
            new ToolResult("Error: the user declined the open_bookmark operation in the confirmation dialog."));
        TrainingIntegration.RecordActionTrace(
            trace, "click_at",
            """{"x":10,"y":20,"view_id":"v3"}""",
            new ToolResult("Error: unknown or stale view_id"));

        Assert.Equal(2, trace.Count);
        Assert.Equal("refused", trace[0].ResultClass);
        Assert.Equal("error", trace[1].ResultClass);
        Assert.Equal("open_bookmark", trace[0].Tool);

        var evidence = new TrainingTaskEvidence
        {
            UserText = "play my anime playlist",
            Goal = "play my anime playlist",
            Host = "www.youtube.com",
            UsedTools = true,
            VerifiedActionCount = 1,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string> { "open_bookmark: failed/blocked" },
            ActionTrace = trace
        };
        var outcome = TrainingIntegration.BuildOutcome(evidence);
        Assert.NotNull(outcome);
        Assert.NotEqual(OutcomeKind.VerifiedSuccess, outcome!.Kind);
        Assert.Null(outcome.ActionSteps.SingleOrDefault());

        var result = TrainingIntegration.RecordTaskOutcome(store, evidence, logs.Add);
        Assert.Null(result.Outcome?.Skill);
        Assert.Empty(store.ReadSkills());
    }

    [Fact]
    public void SecretAndTypedText_NotRetainedInTraceOrActionTemplate()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        var trace = new List<TrainingActionTraceStep>();
        TrainingIntegration.RecordActionTrace(
            trace, "type_text",
            """{"text":"my password hunter2","target":"page_field"}""",
            new ToolResult("typed", InputApplied: true));
        TrainingIntegration.RecordActionTrace(
            trace, "run_macro",
            """{"name":"clipboard_copy","arguments":{"text":"topsecret-clip"}}""",
            new ToolResult("Copied 15 characters"));

        Assert.Equal(2, trace.Count);
        Assert.Equal("type_text", trace[0].Tool);
        Assert.Contains("hidden", trace[0].Arguments);
        Assert.DoesNotContain("hunter2", trace[0].Arguments);
        Assert.Equal("clipboard_copy", trace[1].Tool);
        Assert.Contains("hidden", trace[1].Arguments);
        Assert.DoesNotContain("topsecret-clip", trace[1].Arguments);

        var evidence = new TrainingTaskEvidence
        {
            UserText = "export invoices to PDF on acme.example",
            Goal = "Export invoices to PDF",
            Host = "acme.example",
            UsedTools = true,
            VerifiedActionCount = 2,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string> { "type_text: input read-back verified", "clipboard_copy: completed" },
            ActionTrace = trace
        };
        var outcome = TrainingIntegration.BuildOutcome(evidence);
        Assert.NotNull(outcome);
        Assert.Equal(OutcomeKind.VerifiedSuccess, outcome!.Kind);
        Assert.Equal(2, outcome.ActionSteps.Count);
        Assert.Contains(outcome.ActionSteps, s => s.Tool == "type_text");
        Assert.Contains(outcome.ActionSteps, s => s.Tool == "clipboard_copy");

        var json = JsonSerializer.Serialize(outcome.ActionSteps);
        Assert.DoesNotContain("hunter2", json);
        Assert.DoesNotContain("topsecret-clip", json);
        Assert.Contains("hidden", json);

        var result = TrainingIntegration.RecordTaskOutcome(store, evidence, _ => { });
        Assert.NotNull(result.Outcome?.Skill);
        var storedJson = JsonSerializer.Serialize(store.ReadSkills());
        Assert.DoesNotContain("hunter2", storedJson);
        Assert.DoesNotContain("topsecret-clip", storedJson);
    }

    [Fact]
    public void OneOffVerifiedTask_LogsSkippedNonReusable_ThroughIntegration()
    {
        using var dir = new TestDirectory();
        var logs = new List<string>();
        var store = new TrainingStore(dir.Path, () => T0, logs.Add);
        var trace = new List<TrainingActionTraceStep>();
        TrainingIntegration.RecordActionTrace(
            trace, "open_url", """{"url":"https://unknown.example/abc123"}""", new ToolResult("Opened", NavigationVerified: true));
        var evidence = new TrainingTaskEvidence
        {
            UserText = "open https://unknown.example/abc123",
            Goal = "open https://unknown.example/abc123",
            UsedTools = true,
            VerifiedActionCount = 1,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string> { "open_url: navigation verified" },
            ActionTrace = trace
        };

        var result = TrainingIntegration.RecordTaskOutcome(store, evidence, logs.Add);
        Assert.Null(result.Outcome?.Skill);
        Assert.Empty(store.ReadSkills());
        Assert.Contains(logs, l => l.Contains("[app] training: skipped non-reusable", StringComparison.Ordinal));
    }

    [Fact]
    public void LongTrace_KeepsCandidateResult_AndSkipsPlanAndObservationSteps()
    {
        var trace = new List<TrainingActionTraceStep>();
        for (var i = 0; i < 25; i++)
        {
            TrainingIntegration.RecordActionTrace(
                trace, "screenshot", "{\"window\":\"task\"}", new ToolResult("shot"));
        }

        TrainingIntegration.RecordActionTrace(
            trace, "set_candidates", "{\"candidates\":[\"9anime\"]}", new ToolResult("Candidate set"));
        TrainingIntegration.RecordActionTrace(
            trace, "open_url", "{\"url\":\"https://9anime.mov/\"}",
            new ToolResult("Opened", AddressClass: "Exact", AddressMatch: true));
        TrainingIntegration.RecordActionTrace(
            trace, "type_text", "{\"text\":\"mushoku\",\"target\":\"page_field\",\"submit\":true}",
            new ToolResult("typed", InputApplied: true, SubmitAttempted: true, SubmitBlocked: false));
        TrainingIntegration.RecordActionTrace(
            trace, "click_at", "{\"x\":500,\"y\":400,\"view_id\":\"v1\"}",
            new ToolResult("clicked", InputApplied: true, Dispatched: true, NavigationVerified: true));
        TrainingIntegration.RecordActionTrace(
            trace, "candidate_result", "{\"status\":\"success\",\"note\":\"playing\"}",
            new ToolResult("Candidate #1/1 (9anime) succeeded"));
        for (var i = 0; i < 20; i++)
        {
            TrainingIntegration.RecordActionTrace(
                trace, "screenshot", "{\"window\":\"task\"}", new ToolResult("shot"));
        }

        Assert.Equal(48, trace.Count);
        Assert.Contains(trace, s => s.Tool.Equals("candidate_result", StringComparison.OrdinalIgnoreCase));

        var evidence = new TrainingTaskEvidence
        {
            UserText = "play my anime playlist",
            Goal = "play my anime playlist",
            Host = "www.youtube.com",
            UsedTools = true,
            VerifiedActionCount = 1,
            FinalVerificationPassed = true,
            VerificationSignals = new List<string> { "candidate_result: success" },
            ActionTrace = trace
        };
        var outcome = TrainingIntegration.BuildOutcome(evidence);
        Assert.NotNull(outcome);
        Assert.Equal(OutcomeKind.VerifiedSuccess, outcome!.Kind);
        var tools = outcome.ActionSteps.Select(s => s.Tool).ToList();
        Assert.Contains("candidate_result", tools);
        Assert.Contains("set_candidates", tools);
        Assert.Contains("open_url", tools);
        Assert.DoesNotContain("screenshot", tools);
        Assert.DoesNotContain("update_plan", tools);
        Assert.DoesNotContain("set_plan", tools);
        Assert.DoesNotContain("wait", tools);
        Assert.DoesNotContain("mouse_move", tools);
    }
}
