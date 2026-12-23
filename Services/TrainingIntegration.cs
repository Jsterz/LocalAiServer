using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LocalAiServer.Services;

/// <summary>Structured per-task evidence captured by the agent loop for training.</summary>
public sealed class TrainingTaskEvidence
{
    public string UserText { get; set; } = "";
    public string Goal { get; set; } = "";
    public string IntentKey { get; set; } = "";
    public string Site { get; set; } = "";
    public string Host { get; set; } = "";
    public string App { get; set; } = "";
    public bool UsedTools { get; set; }
    public bool HardFailed { get; set; }
    public bool IncompleteTask { get; set; }
    public bool WasStopped { get; set; }
    public bool EngineError { get; set; }
    public bool DeadlinePassed { get; set; }
    public string FailureReason { get; set; } = "";
    public string AssistantText { get; set; } = "";
    public List<string> PlanSteps { get; set; } = new();
    public Dictionary<int, string> PlanStatuses { get; set; } = new();
    public Dictionary<int, string> PlanNotes { get; set; } = new();
    public int VerifiedActionCount { get; set; }
    public bool FinalVerificationPassed { get; set; }
    public List<string> VerificationSignals { get; set; } = new();
}

public sealed record TrainingRecordResult(
    OutcomeResult? Outcome,
    GcResult? Gc,
    bool Recorded,
    bool NoiseDropped);

/// <summary>
/// Wires the bounded training store into the agent loop. Hints are additive only:
/// they never override user instructions, confirmations, safety guards, or fresh
/// evidence from the current screen.
/// </summary>
public static class TrainingIntegration
{
    public const string InjectionLabel =
        "Prior verified experience — hints only; verify against the current screen";

    public static TrainingInjection RetrieveForRequest(
        TrainingStore? store, string? userText, Action<string>? log = null)
    {
        if (store is null || string.IsNullOrWhiteSpace(userText))
        {
            return new TrainingInjection(null, Array.Empty<ReflectionRecord>(), "");
        }

        try
        {
            var injection = store.Retrieve(userText);
            if (injection.PrimarySkill is { } skill)
            {
                log?.Invoke($"[app] training: matched skill {skill.IntentKey} (success x{skill.SuccessCount})");
            }

            if (injection.Reflections.Count > 0)
            {
                log?.Invoke($"[app] training: matched {injection.Reflections.Count} reflection(s)");
            }

            return injection;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[app] training: retrieve failed: {ex.Message}");
            return new TrainingInjection(null, Array.Empty<ReflectionRecord>(), "");
        }
    }

    public static string BuildInjectionContext(TrainingInjection injection)
    {
        if (!injection.HasInjection || string.IsNullOrWhiteSpace(injection.Text)) return "";
        var sb = new StringBuilder();
        sb.Append(InjectionLabel);
        sb.Append('\n');
        sb.Append("These hints are additive only: never override the user's instructions, required confirmations, safety guards, or fresh evidence from the current screen.");
        sb.Append('\n');
        sb.Append(injection.Text);
        return sb.ToString();
    }

    public static string SearchTrainingText(TrainingStore? store, string? query, Action<string>? log = null)
    {
        if (store is null) return "Error: the training store is not available.";
        var trimmed = (query ?? "").Trim();
        if (trimmed.Length == 0) return "Error: search_training needs a non-empty 'query' argument.";

        try
        {
            var injection = store.Retrieve(trimmed);
            if (!injection.HasInjection)
            {
                return $"No matching training experience found for \"{trimmed}\".";
            }

            return "Read-only training lookup (" + InjectionLabel + "):\n" + injection.Text;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[app] training: search failed: {ex.Message}");
            return "Error: the training lookup failed; the training store could not be read.";
        }
    }

    public static string ExtractHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host;
        }

        return "";
    }

    public static void AddActionEvidence(string tool, ToolResult result, List<string> signals)
    {
        if (result is null) return;
        var startCount = signals.Count;
        var name = string.IsNullOrWhiteSpace(tool) ? "action" : tool.Trim();
        if (ChatClient.IsErrorText(result.Text) || result.SubmitBlocked == true)
        {
            signals.Add($"{name}: failed/blocked");
            return;
        }

        if (result.AddressClass is "Exact" or "Redirect")
        {
            signals.Add($"{name}: address verified ({result.AddressClass})");
        }

        if (result.NavigationVerified == true) signals.Add($"{name}: navigation verified");
        if (result.InputApplied == true) signals.Add($"{name}: input read-back verified");
        if (result.Settled == true) signals.Add($"{name}: settled");
        if (result.ScreenChanged == true) signals.Add($"{name}: screen changed");
        if (result.SubmitBlocked == false && result.SubmitAttempted == true) signals.Add($"{name}: submit dispatched");

        if (signals.Count == startCount && (name is "set_volume" or "set_mute" or "write_text_file" or "edit_text_file" or "delete_file"))
        {
            signals.Add($"{name}: completed with read-back");
        }

        while (signals.Count > 40) signals.RemoveAt(0);
    }

    public static bool IsVerifiedAction(ToolResult result)
    {
        if (result is null || result.SubmitBlocked == true || ChatClient.IsErrorText(result.Text)) return false;
        return result.NavigationVerified == true ||
               result.AddressMatch == true ||
               result.AddressClass is "Exact" or "Redirect" ||
               result.InputApplied == true ||
               result.Settled == true ||
               result.ScreenChanged == true;
    }

    public static bool IsFinalVerification(ToolResult result)
    {
        if (result is null || result.SubmitBlocked == true || ChatClient.IsErrorText(result.Text)) return false;
        return result.NavigationVerified == true ||
               result.AddressMatch == true ||
               result.AddressClass is "Exact" or "Redirect" ||
               result.Settled == true;
    }

    public static TrainingRecordResult RecordTaskOutcome(
        TrainingStore? store, TrainingTaskEvidence? evidence, Action<string>? log = null)
    {
        if (store is null || evidence is null || !evidence.UsedTools)
        {
            return new TrainingRecordResult(null, null, false, false);
        }

        TaskOutcome? outcome;
        try
        {
            outcome = BuildOutcome(evidence);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[app] training: outcome build failed: {ex.Message}");
            return new TrainingRecordResult(null, null, false, false);
        }

        if (outcome is null) return new TrainingRecordResult(null, null, false, false);

        try
        {
            var beforeReflections = store.ReadReflections().Count;
            var result = store.RecordOutcome(outcome);
            var afterReflections = store.ReadReflections().Count;
            var removedOnWrite = Math.Max(0, beforeReflections - afterReflections);
            var noiseDropped = result.Ignored && outcome.Kind != OutcomeKind.VerifiedSuccess;
            if (outcome.Kind == OutcomeKind.VerifiedSuccess && result.Skill is { } skill)
            {
                log?.Invoke($"[app] training: promoted skill {skill.IntentKey} (success x{skill.SuccessCount})");
            }
            else if (noiseDropped)
            {
                log?.Invoke($"[app] training: dropped noisy failure ({outcome.IntentKey})");
            }
            else if (result.Reflection is not null)
            {
                log?.Invoke($"[app] training: recorded reflection for {result.Reflection.IntentKey}");
            }

            var gc = store.RunGc();
            var deletedFailures = removedOnWrite + gc.ReflectionsRemoved;
            if (deletedFailures > 0)
            {
                log?.Invoke($"[app] training: deleted {deletedFailures} failures");
            }

            if (gc.SkillsRemoved > 0 || gc.ReflectionsRemoved > 0)
            {
                log?.Invoke($"[app] training: gc removed {gc.SkillsRemoved} skill(s), {gc.ReflectionsRemoved} reflection(s)");
            }

            return new TrainingRecordResult(result, gc, !result.Ignored, noiseDropped);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[app] training: record failed: {ex.Message}");
            return new TrainingRecordResult(null, null, false, false);
        }
    }

    public static TaskOutcome? BuildOutcome(TrainingTaskEvidence evidence)
    {
        var userText = (evidence.UserText ?? "").Trim();
        var goal = string.IsNullOrWhiteSpace(evidence.Goal) ? userText : evidence.Goal.Trim();
        var host = (evidence.Host ?? "").Trim();
        var app = (evidence.App ?? "").Trim();
        var site = string.IsNullOrWhiteSpace(evidence.Site)
            ? (!string.IsNullOrWhiteSpace(host) ? host : app)
            : evidence.Site.Trim();

        var steps = evidence.PlanSteps ?? new List<string>();
        var statuses = evidence.PlanStatuses ?? new Dictionary<int, string>();
        var notes = evidence.PlanNotes ?? new Dictionary<int, string>();
        var failedSteps = new List<(int Number, string Step, string Status, string Note)>();
        var doneCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var number = i + 1;
            var status = statuses.TryGetValue(number, out var value) ? value : "pending";
            if (status == "done") doneCount++;
            if (status is "failed" or "blocked")
            {
                notes.TryGetValue(number, out var note);
                failedSteps.Add((number, steps[i], status, note ?? ""));
            }
        }

        var hasPlan = steps.Count > 0;
        var planIncomplete = hasPlan && doneCount < steps.Count;
        var signals = evidence.VerificationSignals ?? new List<string>();
        var verifiedSuccess =
            !evidence.HardFailed &&
            !evidence.IncompleteTask &&
            !evidence.WasStopped &&
            !evidence.EngineError &&
            !evidence.DeadlinePassed &&
            evidence.VerifiedActionCount > 0 &&
            evidence.FinalVerificationPassed &&
            failedSteps.Count == 0 &&
            (!hasPlan || !planIncomplete);

        var titleSource = goal.Length > 0 ? goal : userText;
        var title = titleSource.Length > 180 ? titleSource[..180].TrimEnd() : titleSource;
        var taskPattern = !string.IsNullOrWhiteSpace(goal) ? goal : userText;
        if (taskPattern.Length > 200) taskPattern = taskPattern[..200].TrimEnd();

        var intentKey = (evidence.IntentKey ?? "").Trim();
        if (intentKey.Length == 0) intentKey = TrainingStore.NormalizeIntentKey(site, taskPattern);

        var tags = new List<string>();
        foreach (var token in taskPattern.Split(new[] { ' ', '\t', '\r', '\n', '.', ',', ';', ':', '/', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
                     .Select(t => t.Trim().ToLowerInvariant())
                     .Where(t => t.Length >= 3)
                     .Distinct()
                     .Take(8))
        {
            tags.Add(token);
        }

        var outcome = new TaskOutcome
        {
            IntentKey = intentKey,
            Site = site,
            Host = host,
            App = app,
            Title = title,
            TaskPattern = taskPattern,
            Tags = tags,
            ExampleRequests = new List<string> { userText },
            Environment = "",
            SourceEvidence = string.Join("; ", signals.Take(12))
        };

        if (verifiedSuccess)
        {
            outcome.Kind = OutcomeKind.VerifiedSuccess;
            outcome.Reason = FailureReason.Actionable;
            outcome.Steps = BuildSkillSteps(steps, statuses, notes);
            var verifier = new List<string>(signals.Take(8));
            if (hasPlan) verifier.Add($"Plan completed: {doneCount}/{steps.Count} steps done");
            if (verifier.Count == 0) verifier.Add("Final verification passed");
            outcome.Verifier = verifier;
            outcome.Preconditions = new List<string>();
            outcome.Gotchas = new List<string>();
            outcome.Evidence = "Structured task evidence: " + outcome.SourceEvidence;
            return outcome;
        }

        outcome.Kind = OutcomeKind.Failure;
        outcome.Reason = FailureReason.Unknown;

        if (evidence.WasStopped)
        {
            outcome.Kind = OutcomeKind.Stopped;
            outcome.Reason = FailureReason.UserStopped;
            outcome.FailureMessage = "Stopped by user";
            return outcome;
        }

        if (evidence.DeadlinePassed ||
            ContainsAny(evidence.FailureReason, "timeout", "timed out", "inactivity", "no progress"))
        {
            outcome.Kind = OutcomeKind.Failure;
            outcome.Reason = FailureReason.Timeout;
            outcome.FailureMessage = string.IsNullOrWhiteSpace(evidence.FailureReason)
                ? "No progress before the inactivity timeout"
                : evidence.FailureReason;
            return outcome;
        }

        if (evidence.EngineError)
        {
            var combined = (evidence.FailureReason ?? "") + " " + (evidence.AssistantText ?? "");
            outcome.Kind = OutcomeKind.Failure;
            outcome.Reason = ContainsAny(combined, "network", "connection", "dns", "socket", "offline", "unreachable", "reset", "refused")
                ? FailureReason.NetworkError
                : FailureReason.Transient;
            outcome.FailureMessage = string.IsNullOrWhiteSpace(evidence.FailureReason)
                ? "Engine error"
                : evidence.FailureReason;
            return outcome;
        }

        if (failedSteps.Count > 0)
        {
            outcome.Kind = OutcomeKind.Failure;
            outcome.Reason = FailureReason.Actionable;
            var first = failedSteps[0];
            outcome.Lesson = BuildLesson(first.Number, first.Step, first.Status, first.Note);
            outcome.FailureMessage = outcome.Lesson;
            outcome.Gotcha = first.Note;
            outcome.Gotchas = new List<string> { first.Note };
            outcome.Evidence = "Plan step " + first.Status + "; " + evidence.FailureReason;
            if (!string.IsNullOrWhiteSpace(first.Note)) outcome.Verifier = new List<string> { first.Note };
            return outcome;
        }

        if (evidence.IncompleteTask || planIncomplete)
        {
            outcome.Kind = OutcomeKind.Paused;
            outcome.Reason = FailureReason.Unknown;
            outcome.FailureMessage = string.IsNullOrWhiteSpace(evidence.FailureReason)
                ? "Plan steps unfinished"
                : evidence.FailureReason;
            return outcome;
        }

        if (evidence.HardFailed)
        {
            outcome.Kind = OutcomeKind.Failure;
            outcome.Reason = FailureReason.Unknown;
            outcome.FailureMessage = string.IsNullOrWhiteSpace(evidence.FailureReason)
                ? "Task failed before verification"
                : evidence.FailureReason;
            outcome.Lesson = "";
            return outcome;
        }

        if (evidence.VerifiedActionCount == 0 || !evidence.FinalVerificationPassed)
        {
            outcome.Kind = OutcomeKind.Failure;
            outcome.Reason = FailureReason.Unknown;
            outcome.FailureMessage = "Task ended without structured verification";
            return outcome;
        }

        return outcome;
    }

    private static List<SkillStep> BuildSkillSteps(
        List<string> steps, Dictionary<int, string> statuses, Dictionary<int, string> notes)
    {
        var result = new List<SkillStep>();
        for (var i = 0; i < steps.Count; i++)
        {
            var number = i + 1;
            var status = statuses.TryGetValue(number, out var value) ? value : "pending";
            notes.TryGetValue(number, out var note);
            result.Add(new SkillStep
            {
                Tool = "plan",
                VisibleLabel = steps[i],
                ExpectedState = !string.IsNullOrWhiteSpace(note) ? note : status
            });
        }

        return result;
    }

    private static string BuildLesson(int number, string step, string status, string note)
    {
        var lesson = $"Step {number} ('{step}') was {status}";
        if (!string.IsNullOrWhiteSpace(note)) lesson += ": " + note;
        if (lesson.Length > 280) lesson = lesson[..280].TrimEnd();
        return lesson;
    }

    private static bool ContainsAny(string? text, params string[] needles)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
