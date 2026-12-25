using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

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
    public List<TrainingActionTraceStep> ActionTrace { get; set; } = new();
}

/// <summary>
/// One bounded, in-memory action recorded from the current task (never persisted raw):
/// tool or macro name, normalized semantic arguments (no secrets/typed text), result
/// class and structured verification flags.
/// </summary>
public sealed class TrainingActionTraceStep
{
    public string Tool { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string ResultClass { get; set; } = "";
    public List<string> VerificationFlags { get; set; } = new();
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
            if (!injection.HasInjection)
            {
                log?.Invoke("[app] training: no skill matched for request");
            }

            if (injection.PrimarySkill is { } skill)
            {
                log?.Invoke($"[app] training: matched skill {skill.IntentKey} (success x{skill.SuccessCount})");
            }

            if (injection.PlaybookSkill is { } playbook)
            {
                log?.Invoke($"[app] training: matched generic playbook {playbook.IntentKey} (success x{playbook.SuccessCount})");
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

    public const int MaxActionTraceSteps = 48;
    private const int MaxTraceArgumentsChars = 240;

    private static readonly HashSet<string> TraceStepExcludedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "set_plan", "update_plan", "screenshot", "screenshot_blocks", "wait", "mouse_move"
    };

    /// <summary>Records one bounded per-task action (macro name preferred over run_macro).</summary>
    public static void RecordActionTrace(
        List<TrainingActionTraceStep>? trace, string? tool, string? argumentsJson, ToolResult? result)
    {
        if (trace is null || result is null) return;
        if (trace.Count >= MaxActionTraceSteps) return;
        var (effectiveTool, effectiveArgs) = DescribeTraceAction(tool, argumentsJson);
        if (effectiveTool.Length == 0) effectiveTool = "action";
        trace.Add(new TrainingActionTraceStep
        {
            Tool = effectiveTool,
            Arguments = NormalizeActionArguments(effectiveArgs),
            ResultClass = ClassifyTraceResult(result),
            VerificationFlags = BuildVerificationFlags(result)
        });
    }

    public static (string Tool, string ArgumentsJson) DescribeTraceAction(string? tool, string? argumentsJson)
    {
        var name = (tool ?? "").Trim();
        var args = argumentsJson ?? "";
        if (!name.Equals("run_macro", StringComparison.OrdinalIgnoreCase)) return (name, args);
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(args) ? "{}" : args);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var macroName = "";
                if (doc.RootElement.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                    macroName = (nameProp.GetString() ?? "").Trim();
                var inner = "";
                if (doc.RootElement.TryGetProperty("arguments", out var argsProp))
                {
                    inner = argsProp.ValueKind switch
                    {
                        JsonValueKind.String => argsProp.GetString() ?? "",
                        JsonValueKind.Null or JsonValueKind.Undefined => "",
                        _ => argsProp.GetRawText()
                    };
                }
                if (macroName.Length > 0 && ToolMacros.TryGet(macroName, out var macro)) macroName = macro.Name;
                return (macroName.Length > 0 ? macroName : "run_macro", inner);
            }
        }
        catch
        {
            // Malformed wrapper arguments: keep the raw tool name.
        }

        return (name, "");
    }

    public static string NormalizeActionArguments(string? argumentsJson)
    {
        var json = (argumentsJson ?? "").Trim();
        if (json.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "";
            var parts = new List<string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (parts.Count >= 8) break;
                var key = CleanTraceKey(prop.Name);
                if (key.Length == 0) continue;
                var value = prop.Value;
                if (IsSensitiveArgumentKey(prop.Name))
                {
                    var len = value.ValueKind == JsonValueKind.String
                        ? (value.GetString() ?? "").Length
                        : value.GetRawText().Length;
                    parts.Add($"{key}=({len} chars, hidden)");
                    continue;
                }
                switch (value.ValueKind)
                {
                    case JsonValueKind.String:
                    {
                        var text = NormalizeArgumentText(value.GetString() ?? "");
                        if (text.Length > 80) text = text[..80];
                        parts.Add($"{key}={text}");
                        break;
                    }
                    case JsonValueKind.True: parts.Add($"{key}=true"); break;
                    case JsonValueKind.False: parts.Add($"{key}=false"); break;
                    case JsonValueKind.Number: parts.Add($"{key}={value.GetRawText()}"); break;
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                        break;
                    default:
                        parts.Add($"{key}={{...}}");
                        break;
                }
            }

            var joined = string.Join("; ", parts);
            return joined.Length > MaxTraceArgumentsChars ? joined[..MaxTraceArgumentsChars] : joined;
        }
        catch
        {
            return "";
        }
    }

    public static string ClassifyTraceResult(ToolResult? result)
    {
        if (result is null) return "error";
        var text = result.Text ?? "";
        if (result.SubmitBlocked == true ||
            text.StartsWith("Refused", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("declined the", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("not available in network chat", StringComparison.OrdinalIgnoreCase))
        {
            return "refused";
        }

        return ChatClient.IsErrorText(text) ? "error" : "verified";
    }

    public static bool IsTraceSuccess(TrainingActionTraceStep? step)
    {
        if (step is null) return false;
        return step.ResultClass.Equals("verified", StringComparison.OrdinalIgnoreCase) ||
               step.ResultClass.Equals("success", StringComparison.OrdinalIgnoreCase) ||
               step.ResultClass.Equals("ok", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> BuildVerificationFlags(ToolResult result)
    {
        var flags = new List<string>();
        if (result.AddressClass is "Exact" or "Redirect") flags.Add("address verified");
        if (result.NavigationVerified == true) flags.Add("navigation verified");
        if (result.InputApplied == true) flags.Add("input read-back verified");
        if (result.Settled == true) flags.Add("settled");
        if (result.ScreenChanged == true) flags.Add("screen changed");
        if (result.SubmitBlocked == false && result.SubmitAttempted == true) flags.Add("submit dispatched");
        if (result.Dispatched == true) flags.Add("dispatched");
        return flags.Take(6).ToList();
    }

    private static string CleanTraceKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder();
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
            if (sb.Length >= 32) break;
        }

        return sb.ToString().Trim('_');
    }

    private static bool IsSensitiveArgumentKey(string? name)
    {
        var lower = (name ?? "").Trim().ToLowerInvariant();
        if (lower.Length == 0) return false;
        if (lower is "text" or "content" or "old_text" or "new_text" or "message" or "note" or
            "body" or "password" or "passphrase" or "secret" or "token" or "api_key" or "apikey" or
            "key" or "auth" or "cookie" or "value" or "command" or "title")
        {
            return true;
        }

        return lower.Contains("password", StringComparison.Ordinal) ||
               lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("token", StringComparison.Ordinal) ||
               lower.Contains("apikey", StringComparison.Ordinal) ||
               lower.Contains("api_key", StringComparison.Ordinal);
    }

    private static readonly System.Text.RegularExpressions.Regex TraceSecretRegex = new(
        @"((?:password|passwd|pwd|secret|token|api[_-]?key|apikey)\s*=\s*)[^\s,;]+",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TraceQueryRegex = new(
        @"([?&]([A-Za-z0-9_\-]+)=)[^&#\s]+",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TracePathIdRegex = new(
        @"(?<=/)(?=[A-Za-z0-9_\-]*\d)[A-Za-z0-9_\-]{10,}(?=[/?#]|$)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string NormalizeArgumentText(string? text)
    {
        var cleaned = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (cleaned.Length == 0) return "";
        cleaned = TraceSecretRegex.Replace(cleaned, m => m.Groups[1].Value + "[redacted]");
        if (cleaned.Contains("://", StringComparison.Ordinal))
        {
            cleaned = TraceQueryRegex.Replace(cleaned, m => m.Groups[1].Value + "{" + CleanTraceKey(m.Groups[2].Value) + "}");
            cleaned = TracePathIdRegex.Replace(cleaned, "{id}");
        }

        return cleaned;
    }

    public static string NoiseDropReason(TrainingTaskEvidence evidence)
    {
        if (evidence.WasStopped) return "stopped";
        if (evidence.DeadlinePassed ||
            ContainsAny(evidence.FailureReason, "timeout", "timed out", "inactivity", "no progress"))
        {
            return "timeout";
        }

        if (evidence.EngineError) return "engine-error";
        var steps = evidence.PlanSteps ?? new List<string>();
        var statuses = evidence.PlanStatuses ?? new Dictionary<int, string>();
        for (var i = 0; i < steps.Count; i++)
        {
            if (statuses.TryGetValue(i + 1, out var status) && status is "failed" or "blocked") return "failed-step";
        }

        var doneCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            if (statuses.TryGetValue(i + 1, out var status) && status == "done") doneCount++;
        }

        if (evidence.IncompleteTask || (steps.Count > 0 && doneCount < steps.Count)) return "paused";
        if (evidence.HardFailed) return "hard-failed";
        return "unverified";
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
                var key = !string.IsNullOrWhiteSpace(skill.TemplateKey) ? skill.TemplateKey : skill.IntentKey;
                if (skill.SuccessCount > 1)
                {
                    log?.Invoke($"[app] training: merged skill instance {key} (success x{skill.SuccessCount})");
                }
                else
                {
                    log?.Invoke($"[app] training: promoted skill {key}");
                }
            }

            if (outcome.Kind == OutcomeKind.VerifiedSuccess && result.Skill is { } improvedSkill &&
                result.PreviousBestSteps > 0 && improvedSkill.BestExecutionSteps > 0)
            {
                var improvedKey = !string.IsNullOrWhiteSpace(improvedSkill.TemplateKey)
                    ? improvedSkill.TemplateKey
                    : improvedSkill.IntentKey;
                log?.Invoke($"[app] training: improved skill {improvedKey} (steps {result.PreviousBestSteps} -> {improvedSkill.BestExecutionSteps})");
            }
            else if (result.Ignored && outcome.Kind == OutcomeKind.VerifiedSuccess)
            {
                log?.Invoke("[app] training: skipped non-reusable");
            }

            if (outcome.Kind == OutcomeKind.VerifiedSuccess && result.BecameOneShot && result.Skill is { } oneShotSkill)
            {
                var oneShotKey = !string.IsNullOrWhiteSpace(oneShotSkill.TemplateKey)
                    ? oneShotSkill.TemplateKey
                    : oneShotSkill.IntentKey;
                log?.Invoke($"[app] training: one-shot ready {oneShotKey} (best {oneShotSkill.BestExecutionSteps} step(s), streak {oneShotSkill.BestStreak})");
            }
            else if (noiseDropped)
            {
                log?.Invoke($"[app] training: dropped noisy failure ({NoiseDropReason(evidence)})");
            }
            else if (result.Reflection is not null)
            {
                log?.Invoke($"[app] training: recorded reflection for {result.Reflection.IntentKey}");
            }

            if (outcome.Kind == OutcomeKind.VerifiedSuccess && UsedCandidateBacktracking(evidence))
            {
                var playbookResult = store.RecordOutcome(BuildCandidatePlaybookOutcome());
                if (playbookResult.Skill is { } playbookSkill)
                {
                    if (playbookSkill.SuccessCount > 1)
                    {
                        log?.Invoke($"[app] training: merged generic playbook {TrainingStore.GenericCandidatePlaybookKey} (success x{playbookSkill.SuccessCount})");
                    }
                    else
                    {
                        log?.Invoke($"[app] training: promoted generic playbook {TrainingStore.GenericCandidatePlaybookKey}");
                    }
                }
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

    /// <summary>
    /// True when the trace shows a candidate list started, at least one failed/blocked/skipped
    /// candidate_result, and a later candidate_result success (candidate backtracking).
    /// </summary>
    public static bool UsedCandidateBacktracking(TrainingTaskEvidence? evidence)
    {
        var trace = evidence?.ActionTrace;
        if (trace is null || trace.Count == 0) return false;
        var sawSetCandidates = false;
        var sawFailureTransition = false;
        foreach (var step in trace)
        {
            var tool = (step.Tool ?? "").Trim();
            if (tool.Equals("set_candidates", StringComparison.OrdinalIgnoreCase))
            {
                sawSetCandidates = true;
                continue;
            }

            if (!tool.Equals("candidate_result", StringComparison.OrdinalIgnoreCase)) continue;
            var args = step.Arguments ?? "";
            var failed = args.Contains("status=failed", StringComparison.OrdinalIgnoreCase) ||
                         args.Contains("status=blocked", StringComparison.OrdinalIgnoreCase) ||
                         args.Contains("status=skipped", StringComparison.OrdinalIgnoreCase);
            if (failed)
            {
                sawFailureTransition = true;
                continue;
            }

            if (args.Contains("status=success", StringComparison.OrdinalIgnoreCase) && sawFailureTransition)
            {
                return sawSetCandidates;
            }
        }

        return false;
    }

    /// <summary>
    /// Site-agnostic candidate playbook record: canonical steps and gotchas only, no
    /// site/anime/bookmark entities. Merged under generic.candidate_backtrack on success.
    /// </summary>
    public static TaskOutcome BuildCandidatePlaybookOutcome()
    {
        return new TaskOutcome
        {
            Kind = OutcomeKind.VerifiedSuccess,
            Reason = FailureReason.Actionable,
            TemplateKey = TrainingStore.GenericCandidatePlaybookKey,
            Title = "Candidate backtrack",
            TaskPattern = "",
            Tags = new List<string> { "candidates", "backtrack", "playbook" },
            Preconditions = new List<string>
            {
                "Request involves trying items from an ordered list of sites, with per-site result options (bookmarks, results, options, files, sites)"
            },
            ActionSteps = new List<SkillActionStep>
            {
                new() { Tool = "set_candidates", ArgumentsTemplate = "candidates={candidate_list}; scope=replace|push", Verify = "ordered candidates recorded; first candidate active; scope=replace replaces the current list, scope=push pushes a sub-list without replacing the parent list" },
                new() { Tool = "attempt", ArgumentsTemplate = "active_candidate={active_candidate}", Verify = "candidate result verified from screen/result" },
                new() { Tool = "candidate_result", ArgumentsTemplate = "status=success|failed|blocked|skipped; note={result_note}", Verify = "failed/blocked/skipped advances to returned next candidate; success or exhaustion stops the loop" }
            },
            Verifier = new List<string>
            {
                "Active candidate result verified before reporting",
                "Failed/blocked/skipped candidate never retried",
                "Success or exhaustion ends the candidate loop",
                "Pushed sub-list exhaustion returns to the parent list"
            },
            Gotchas = new List<string>
            {
                "do not invent search/filter URLs; use visible site search",
                "a site's search results or options should be pushed as a sub-list (scope=push) instead of replacing the parent list",
                "an exhausted sub-list returns to the parent list; continue with the remaining site candidates",
                "never retry a failed, blocked, or skipped candidate; move to the returned next candidate",
                "stop on success or exhaustion; report what was tried"
            },
            Evidence = "Structured candidate loop evidence: failed/blocked transition followed by verified success",
            SourceEvidence = "candidate_result failed/blocked followed by verified success"
        };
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
        var traceSteps = evidence.ActionTrace ?? new List<TrainingActionTraceStep>();
        var traceHasSteps = traceSteps.Count > 0;
        var traceHasSuccess = traceSteps.Any(IsTraceSuccess);
        var verifiedSuccess =
            !evidence.HardFailed &&
            !evidence.IncompleteTask &&
            !evidence.WasStopped &&
            !evidence.EngineError &&
            !evidence.DeadlinePassed &&
            evidence.VerifiedActionCount > 0 &&
            evidence.FinalVerificationPassed &&
            failedSteps.Count == 0 &&
            (!traceHasSteps || traceHasSuccess) &&
            (!hasPlan || !planIncomplete);

        var titleSource = goal.Length > 0 ? goal : userText;
        var title = titleSource.Length > 180 ? titleSource[..180].TrimEnd() : titleSource;
        var taskPattern = !string.IsNullOrWhiteSpace(goal) ? goal : userText;
        if (taskPattern.Length > 200) taskPattern = taskPattern[..200].TrimEnd();

        // Leave IntentKey empty unless explicitly supplied so TrainingStore derives the
        // generic template key (site.verb_object) and slots from the request instead of
        // locking the skill to one literal request.
        var intentKey = (evidence.IntentKey ?? "").Trim();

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
            outcome.ExecutionSteps = evidence.ActionTrace?.Count ?? 0;
            outcome.Steps = BuildSkillSteps(steps, statuses, notes);
            var traceActionSteps = BuildTraceActionSteps(traceSteps);
            if (traceActionSteps.Count > 0) outcome.ActionSteps = traceActionSteps;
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

    private static List<SkillActionStep> BuildTraceActionSteps(List<TrainingActionTraceStep> trace)
    {
        var steps = new List<SkillActionStep>();
        foreach (var step in trace)
        {
            if (!IsTraceSuccess(step)) continue;
            var tool = (step.Tool ?? "").Trim();
            if (tool.Length == 0) continue;
            if (TraceStepExcludedTools.Contains(tool)) continue;
            var args = (step.Arguments ?? "").Trim();
            var verify = step.VerificationFlags is { Count: > 0 }
                ? string.Join("; ", step.VerificationFlags.Take(3))
                : "completed";
            if (steps.Any(existing =>
                    existing.Tool.Equals(tool, StringComparison.OrdinalIgnoreCase) &&
                    existing.ArgumentsTemplate.Equals(args, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            steps.Add(new SkillActionStep { Tool = tool, ArgumentsTemplate = args, Verify = verify });
            if (steps.Count >= 16) break;
        }

        return steps;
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
