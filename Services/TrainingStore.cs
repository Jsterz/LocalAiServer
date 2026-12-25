using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;

namespace LocalAiServer.Services;

/// <summary>Kind of finished agent task reported to the training store.</summary>
public enum OutcomeKind
{
    VerifiedSuccess,
    Failure,
    Paused,
    Stopped
}

/// <summary>
/// Caller-supplied failure classification. Reasons marked noise (timeouts, user stops,
/// network errors, ads/popups, CAPTCHA, guesses, transient faults) are never learned
/// from; only Actionable (or an unknown failure with a repeatable lesson) is stored.
/// </summary>
public enum FailureReason
{
    Unknown,
    Actionable,
    Timeout,
    UserStopped,
    NetworkError,
    AdOrPopup,
    Captcha,
    RandomGuess,
    Transient
}

/// <summary>One ordered semantic step: no authoritative raw screen coordinates.</summary>
public sealed class SkillStep
{
    public string Tool { get; set; } = "";
    public string VisibleLabel { get; set; } = "";
    public string ExpectedState { get; set; } = "";
}

/// <summary>A named template slot; Example holds the unique slot values seen (comma-separated).</summary>
public sealed class SkillSlot
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Example { get; set; } = "";
}

/// <summary>A normalized tool/action step with placeholders instead of concrete entities.</summary>
public sealed class SkillActionStep
{
    public string Tool { get; set; } = "";
    public string ArgumentsTemplate { get; set; } = "";
    public string Verify { get; set; } = "";
}

/// <summary>A verified, reusable procedure for one normalized intent/template key.</summary>
public sealed class SkillRecord
{
    public string Id { get; set; } = "";
    public string IntentKey { get; set; } = "";
    public string TemplateKey { get; set; } = "";
    public int TemplateVersion { get; set; } = 1;
    public string Title { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public string IntentPattern { get; set; } = "";
    public List<string> ExampleRequests { get; set; } = new();
    public string Site { get; set; } = "";
    public string Host { get; set; } = "";
    public string App { get; set; } = "";
    public string Environment { get; set; } = "";
    public List<string> Preconditions { get; set; } = new();
    public List<SkillSlot> Slots { get; set; } = new();
    public List<SkillStep> Steps { get; set; } = new();
    public List<SkillActionStep> ActionSteps { get; set; } = new();
    public List<string> Verifier { get; set; } = new();
    public List<string> Gotchas { get; set; } = new();
    public int SuccessCount { get; set; }
    public int FailureCount { get; set; }
    public int BestExecutionSteps { get; set; }
    public int BestStreak { get; set; }
    public bool OneShotReady { get; set; }
    public int ImprovementCount { get; set; }
    public DateTime LastImprovedUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime LastVerifiedUtc { get; set; }
    public DateTime LastUsedUtc { get; set; }
    public string SourceEvidence { get; set; } = "";
}

/// <summary>A compact lesson learned from a repeatable, actionable failure.</summary>
public sealed class ReflectionRecord
{
    public string Id { get; set; } = "";
    public string IntentKey { get; set; } = "";
    public string Site { get; set; } = "";
    public string App { get; set; } = "";
    public string Host { get; set; } = "";
    public string Lesson { get; set; } = "";
    public int SeenCount { get; set; }
    public double Confidence { get; set; }
    public bool Draft { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public string Evidence { get; set; } = "";
    public string Category { get; set; } = "";
}

/// <summary>Input for <see cref="TrainingStore.RecordOutcome"/>.</summary>
public sealed class TaskOutcome
{
    public OutcomeKind Kind { get; set; }
    public FailureReason Reason { get; set; }
    public string IntentKey { get; set; } = "";
    public string TemplateKey { get; set; } = "";
    public string Site { get; set; } = "";
    public string Host { get; set; } = "";
    public string App { get; set; } = "";
    public string Title { get; set; } = "";
    public string TaskPattern { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public List<string> ExampleRequests { get; set; } = new();
    public List<string> Preconditions { get; set; } = new();
    public List<SkillSlot> Slots { get; set; } = new();
    public List<SkillStep> Steps { get; set; } = new();
    public List<SkillActionStep> ActionSteps { get; set; } = new();
    public List<string> Verifier { get; set; } = new();
    public List<string> Gotchas { get; set; } = new();
    public string Gotcha { get; set; } = "";
    public string Lesson { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string FailureMessage { get; set; } = "";
    public string Category { get; set; } = "";
    public string Environment { get; set; } = "";
    public string SourceEvidence { get; set; } = "";
    public int ExecutionSteps { get; set; }
}

public sealed record OutcomeResult(SkillRecord? Skill, ReflectionRecord? Reflection, bool Ignored, int PreviousBestSteps = 0, bool BecameOneShot = false);

public sealed record TrainingInjection(SkillRecord? PrimarySkill, IReadOnlyList<ReflectionRecord> Reflections, string Text, SkillRecord? PlaybookSkill = null)
{
    public bool HasInjection => PrimarySkill is not null || PlaybookSkill is not null || Reflections.Count > 0;
}

public sealed record GcResult(int SkillsRemoved, int ReflectionsRemoved);

/// <summary>
/// Local training store (Slice 2): bounded, atomic skill/reflection records under the
/// Training root (skills/ and reflections/). Malformed files are skipped, retrieval is
/// conservative and budgeted, and GC expires/dedupes/collapses records.
/// </summary>
public sealed class TrainingStore
{
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxSkills = 200;
    public const int MaxReflections = 300;
    public const int MaxInjectedChars = 1500;
    public const int DraftTtlDays = 14;
    public const int EstablishedTtlDays = 30;
    public const double MinConfidence = 0.2;
    public const string SkillsFolderName = "Skills";
    public const string ReflectionsFolderName = "Reflections";
    public const int CurrentTemplateVersion = 1;
    public const int OneShotStreak = 2;
    public const string GenericCandidatePlaybookKey = "generic.candidate_backtrack";
    private const string GenericCandidatePlaybookCanonical = "generic-candidate-backtrack";
    private const string LegacySkillsFolderName = "skills";
    private const string LegacyReflectionsFolderName = "reflections";
    private const int MaxSkillSteps = 30;
    private const int MaxSkillTags = 20;
    private const int MaxSkillGotchas = 20;
    private const int MaxSkillExamples = 10;
    private const int MaxSkillSlots = 8;
    private const int MaxSkillActionSteps = 20;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex NonSlug = new(@"[^a-z0-9]+", RegexOptions.Compiled);
    private static readonly Regex TokenRegex = new(@"[a-z0-9]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CoordPair = new(@"\(\s*-?\d{1,5}\s*,\s*-?\d{1,5}\s*\)", RegexOptions.Compiled);
    private static readonly Regex CoordAxis = new(@"\b(?:x|y)\s*[=:]\s*-?\d{1,5}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CoordWords = new(@"\b(?:at|coords?|coordinates?)\s*-?\d{1,5}\s*,\s*-?\d{1,5}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NoiseText = new(
        @"timeout|timed out|time limit|stopped by user|user (?:stop|stopped)|cancelled|canceled|aborted|network|connection (?:lost|failed|reset|refused)|dns|socket|offline|no internet|unreachable|popup|pop-up|advert|\bads?\b|overlay|captcha|recaptcha|human verification|verify you are human|robot check|random guess|transient|temporarily unavailable|try again|service unavailable|rate limit|\b429\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UrlRegex = new(@"https?://[^\s""']+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WinPathRegex = new(@"\b[A-Za-z]:\\[^\s""']+", RegexOptions.Compiled);
    private static readonly Regex QueryParamRegex = new(@"([?&])([A-Za-z0-9_\-]+)=([^&\s""']+)", RegexOptions.Compiled);
    private static readonly Regex SecretValueRegex = new(
        @"\b(password|passwd|pwd|passcode|pin|secret|token|api[_-]?key|apikey|authorization|cookie|otp)\b\s*[:=]\s*(""[^""]*""|'[^']*'|\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "but", "not", "you", "all", "can", "was", "one",
        "our", "out", "how", "what", "when", "where", "which", "with", "this", "that",
        "from", "have", "has", "had", "will", "would", "there", "their", "about",
        "into", "does", "did", "please", "then", "than", "them", "they", "your",
        "just", "some", "any", "use", "using", "task"
    };

    // Request words too generic to identify a task on their own. Matching only these
    // (for example "play", "my", "playlist") must not inject a skill learned for a
    // different subject (anime vs disney); at least one distinctive word must match.
    private static readonly HashSet<string> GenericRequestWords = new(StringComparer.Ordinal)
    {
        "play", "open", "start", "run", "show", "watch", "listen", "find", "search", "look",
        "get", "set", "make", "create", "add", "remove", "delete", "turn", "go", "click",
        "type", "press", "select", "choose", "browse", "visit", "load", "download", "install",
        "launch", "using", "list", "check", "tell", "ask", "give", "send", "save", "close",
        "stop", "my", "me", "please", "can", "could", "would", "should", "want", "need",
        "like", "let", "from", "with", "for", "on", "in", "at", "to", "of", "the", "a", "an",
        "and", "or", "then", "this", "that", "it", "its", "new", "latest", "current", "today",
        "now", "again", "one", "some", "any", "all", "playlist", "video", "song", "songs",
        "music", "file", "files", "folder", "page", "site", "website", "tab", "window", "app",
        "screen", "browser"
    };

    private static readonly HashSet<string> VerbSet = new(StringComparer.Ordinal)
    {
        "play", "open", "export", "download", "search", "create", "edit", "delete", "send",
        "book", "buy", "upload", "save", "find", "watch", "listen", "install", "launch",
        "run", "navigate", "visit", "post", "share", "print", "convert", "extract",
        "summarize", "check", "join", "schedule", "cancel", "update", "remove", "move",
        "copy", "rename", "backup", "sync", "login", "sign", "start", "stop", "pause",
        "resume", "read", "write", "list", "show", "view", "browse", "type", "click"
    };

    private static readonly HashSet<string> GenericModifiers = new(StringComparer.Ordinal)
    {
        "my", "our", "your", "the", "a", "an", "this", "that", "these", "those", "new",
        "latest", "current", "today", "now", "again", "one", "some", "any", "all", "please",
        "me", "for", "to", "of", "in", "on", "at", "from", "with", "and", "or", "then"
    };

    private static readonly HashSet<string> CommonTlds = new(StringComparer.Ordinal)
    {
        "com", "org", "net", "edu", "gov", "io", "co", "example", "ai", "dev", "app",
        "tv", "me", "info", "biz", "invalid"
    };

    private static bool IsDistinctiveRequestToken(string token) =>
        token.Length >= 3 && !GenericRequestWords.Contains(token);

    private static bool HasDistinctiveRequestToken(string? text) =>
        Tokenize(text).Any(IsDistinctiveRequestToken);

    private sealed record Loaded<T>(T Record, string Path);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DateTime> _utcNow;
    private readonly Action<string>? _log;

    public string RootPath { get; }
    public string SkillsPath { get; }
    public string ReflectionsPath { get; }

    public TrainingStore(string rootPath, Func<DateTime>? utcNow = null, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) throw new ArgumentException("Training root path is required.", nameof(rootPath));
        RootPath = Path.GetFullPath(rootPath);
        SkillsPath = Path.Combine(RootPath, SkillsFolderName);
        ReflectionsPath = Path.Combine(RootPath, ReflectionsFolderName);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _log = log;
        EnsureFolders();
    }

    private DateTime NowUtc()
    {
        var now = _utcNow();
        return now.Kind switch
        {
            DateTimeKind.Utc => now,
            DateTimeKind.Local => now.ToUniversalTime(),
            _ => DateTime.SpecifyKind(now, DateTimeKind.Utc)
        };
    }

    public void EnsureFolders()
    {
        try
        {
            EnsureFolderLayout(RootPath);
        }
        catch (Exception ex)
        {
            Log($"[training] could not ensure folders under {RootPath}: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates the Training root plus its capitalised Skills/ and Reflections/ subfolders,
    /// migrating legacy lowercase folders (skills/, reflections/) when the new folder does
    /// not exist yet. Every folder this store creates starts with a capital letter.
    /// </summary>
    public static void EnsureFolderLayout(string rootPath)
    {
        Directory.CreateDirectory(rootPath);
        MigrateLegacyFolder(rootPath, LegacySkillsFolderName, SkillsFolderName);
        MigrateLegacyFolder(rootPath, LegacyReflectionsFolderName, ReflectionsFolderName);
        Directory.CreateDirectory(Path.Combine(rootPath, SkillsFolderName));
        Directory.CreateDirectory(Path.Combine(rootPath, ReflectionsFolderName));
    }

    private static void MigrateLegacyFolder(string rootPath, string legacyName, string currentName)
    {
        try
        {
            // Compare on-disk names case-sensitively: on Windows Directory.Exists treats
            // "skills" and "Skills" as the same folder, so enumerate the real entry names.
            var names = Directory.EnumerateDirectories(rootPath)
                .Select(Path.GetFileName)
                .Where(name => name is not null)
                .ToHashSet(StringComparer.Ordinal);
            if (!names.Contains(legacyName) || names.Contains(currentName)) return;

            var legacyPath = Path.Combine(rootPath, legacyName);
            var currentPath = Path.Combine(rootPath, currentName);
            // A case-only rename needs an intermediate name on case-insensitive filesystems.
            var tempPath = Path.Combine(rootPath, ".training-rename-" + Guid.NewGuid().ToString("N"));
            Directory.Move(legacyPath, tempPath);
            Directory.Move(tempPath, currentPath);
        }
        catch
        {
            // Best effort: the new folder is still created by the caller.
        }
    }

    private void Log(string message) => _log?.Invoke(message);

    // ---------------------------------------------------------------------
    // Intent normalization
    // ---------------------------------------------------------------------

    public static string NormalizeIntentKey(string? siteOrApp, string? taskPattern)
    {
        var site = Slug(siteOrApp, 60);
        var task = Slug(taskPattern, 100);
        if (site.Length == 0) return task;
        if (task.Length == 0) return site;
        return site + "-" + task;
    }

    private static string ResolveIntentKey(TaskOutcome outcome)
    {
        var explicitKey = Slug(outcome.IntentKey, 140);
        if (explicitKey.Length > 0) return explicitKey;
        var site = !string.IsNullOrWhiteSpace(outcome.Site)
            ? outcome.Site
            : !string.IsNullOrWhiteSpace(outcome.Host)
                ? outcome.Host
                : outcome.App;
        var task = !string.IsNullOrWhiteSpace(outcome.TaskPattern) ? outcome.TaskPattern : outcome.Title;
        return NormalizeIntentKey(site, task);
    }

    private static string Slug(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var slug = NonSlug.Replace(value.Trim().ToLowerInvariant(), "-").Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        if (slug.Length > maxLen) slug = slug[..maxLen].Trim('-');
        return slug;
    }

    // ---------------------------------------------------------------------
    // Generic template derivation
    // ---------------------------------------------------------------------

    private sealed record TemplateParts(string Site, string Verb, List<string> ObjectTokens);

    private sealed record OutcomeDerivation(
        string IntentKey, string TemplateKey, List<SkillSlot> Slots, bool Reusable, bool Derived);

    private static string NormalizeTemplateKey(string? value, int maxLen = 140)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var raw = value.Trim().ToLowerInvariant();
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-')
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] is not ('.' or '_' or '-'))
            {
                sb.Append('-');
            }

            if (sb.Length >= maxLen) break;
        }

        var text = sb.ToString().Trim('.', '_', '-');
        while (text.Contains("--", StringComparison.Ordinal)) text = text.Replace("--", "-", StringComparison.Ordinal);
        while (text.Contains("..", StringComparison.Ordinal)) text = text.Replace("..", ".", StringComparison.Ordinal);
        return text;
    }

    private static string CanonicalTemplateKey(string? value)
    {
        var normalized = NormalizeTemplateKey(value);
        return normalized.Replace('.', '-').Replace('_', '-');
    }

    private static bool SameTemplate(string? left, string? right)
    {
        var a = CanonicalTemplateKey(left);
        var b = CanonicalTemplateKey(right);
        return a.Length > 0 && a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    private static string SiteToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Trim().ToLowerInvariant();
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) text = text[(scheme + 3)..];
        var cut = text.IndexOfAny(new[] { '/', '?', '#' });
        if (cut >= 0) text = text[..cut];
        if (text.StartsWith("www.", StringComparison.Ordinal)) text = text[4..];
        var labels = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length == 0) return "";
        var chosen = labels.Length >= 2 && CommonTlds.Contains(labels[^1]) ? labels[^2] : labels[^1];
        return Slug(chosen, 40);
    }

    private static string Singularize(string token)
    {
        if (token.Length <= 3) return token;
        if (token.EndsWith("ies", StringComparison.Ordinal) && token.Length > 4)
            return token[..^3] + "y";
        if (token.EndsWith("sses", StringComparison.Ordinal) ||
            token.EndsWith("ches", StringComparison.Ordinal) ||
            token.EndsWith("shes", StringComparison.Ordinal) ||
            token.EndsWith("xes", StringComparison.Ordinal) ||
            token.EndsWith("zes", StringComparison.Ordinal))
            return token[..^2];
        if (token.EndsWith("s", StringComparison.Ordinal) &&
            !token.EndsWith("ss", StringComparison.Ordinal) &&
            !token.EndsWith("us", StringComparison.Ordinal) &&
            !token.EndsWith("is", StringComparison.Ordinal))
            return token[..^1];
        return token;
    }

    private static bool IsFixedConstant(string token)
    {
        if (token.Length == 0) return true;
        if (token.All(char.IsDigit)) return true;
        if (token.Length >= 16 && token.All(c => Uri.IsHexDigit(c))) return true;
        if (token.Length >= 8 && token.Any(char.IsDigit) && token.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            return true;
        return false;
    }

    private static string StripFixedEntities(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = UrlRegex.Replace(text, " ");
        cleaned = WinPathRegex.Replace(cleaned, " ");
        return cleaned;
    }

    private static TemplateParts? ParseTemplateKey(string? templateKey)
    {
        var key = NormalizeTemplateKey(templateKey);
        if (key.Length == 0) return null;
        string site;
        string action;
        var dot = key.IndexOf('.');
        if (dot > 0)
        {
            site = key[..dot].Replace('_', '-');
            action = key[(dot + 1)..];
        }
        else
        {
            site = "";
            action = key;
        }

        var tokens = action.Split(new[] { '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (tokens.Count == 0) return null;
        var verbIndex = tokens.FindIndex(t => VerbSet.Contains(t));
        if (verbIndex < 0) verbIndex = 0;
        var verb = tokens[verbIndex];
        if (site.Length == 0 && verbIndex > 0)
        {
            site = string.Join("-", tokens.Take(verbIndex));
        }

        var objects = tokens.Skip(verbIndex + 1)
            .Select(Singularize)
            .Where(t => t.Length > 0)
            .ToList();
        if (objects.Count == 0) return null;
        return new TemplateParts(site, verb, objects);
    }

    private static string SlotNameForHead(string head) => head + "_name";

    private static List<SkillSlot> SanitizeSlots(IEnumerable<SkillSlot>? slots)
    {
        var result = new List<SkillSlot>();
        if (slots is null) return result;
        foreach (var slot in slots)
        {
            if (slot is null) continue;
            var name = NormalizeSlotName(slot.Name);
            if (name.Length == 0) continue;
            var description = Clean(slot.Description, 160);
            var example = Clean(slot.Example, 200);
            MergeSlot(result, new SkillSlot { Name = name, Description = description, Example = example });
        }

        return result;
    }

    private static string NormalizeSlotName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var lower = value.Trim().ToLowerInvariant();
        var sb = new StringBuilder();
        foreach (var ch in lower)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
            if (sb.Length >= 40) break;
        }

        return sb.ToString().Trim('_');
    }

    private static List<string> SplitSlotExamples(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return new List<string>();
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => Clean(v, 120))
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void MergeSlot(List<SkillSlot> slots, SkillSlot incoming)
    {
        var existing = slots.FirstOrDefault(s => s.Name.Equals(incoming.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            if (slots.Count >= MaxSkillSlots) return;
            slots.Add(new SkillSlot
            {
                Name = incoming.Name,
                Description = incoming.Description,
                Example = Clean(string.Join(", ", SplitSlotExamples(incoming.Example)), 200)
            });
            return;
        }

        if (existing.Description.Length == 0 && incoming.Description.Length > 0) existing.Description = incoming.Description;
        var values = SplitSlotExamples(existing.Example);
        foreach (var value in SplitSlotExamples(incoming.Example))
        {
            if (!values.Any(v => v.Equals(value, StringComparison.OrdinalIgnoreCase))) values.Add(value);
        }

        existing.Example = Clean(string.Join(", ", values.Take(8)), 200);
    }

    private static List<SkillSlot> MergeSkillSlots(IEnumerable<SkillSlot>? existing, IEnumerable<SkillSlot>? incoming)
    {
        var result = SanitizeSlots(existing);
        if (incoming is null) return result;
        foreach (var slot in incoming)
        {
            if (slot is not null) MergeSlot(result, slot);
        }

        return result;
    }

    private static List<string> ExtractSlotValueTokens(string? text, TemplateParts tpl, SkillRecord? skill = null)
    {
        var tokens = Tokenize(text);
        var remove = new HashSet<string>(StringComparer.Ordinal);
        foreach (var generic in GenericRequestWords) remove.Add(generic);
        foreach (var generic in GenericModifiers) remove.Add(generic);
        foreach (var stop in StopWords) remove.Add(stop);
        remove.Add(tpl.Verb);
        remove.Add(Singularize(tpl.Verb));
        foreach (var obj in tpl.ObjectTokens)
        {
            remove.Add(obj);
            remove.Add(obj + "s");
        }

        if (tpl.Site.Length > 0)
        {
            remove.Add(tpl.Site);
            foreach (var token in Tokenize(tpl.Site)) remove.Add(token);
        }

        foreach (var tld in CommonTlds) remove.Add(tld);
        if (skill is not null)
        {
            foreach (var field in new[] { skill.Site, skill.Host, skill.App })
            {
                foreach (var token in Tokenize(field)) remove.Add(token);
            }
        }

        var values = new List<string>();
        foreach (var token in tokens)
        {
            if (remove.Contains(token)) continue;
            if (remove.Contains(Singularize(token))) continue;
            if (IsFixedConstant(token)) continue;
            values.Add(token);
        }

        return values;
    }

    private static List<SkillSlot> ExtractSlotsFromText(string? text, TemplateParts tpl, List<SkillSlot> provided, SkillRecord? skill = null)
    {
        var result = SanitizeSlots(provided);
        var values = ExtractSlotValueTokens(text, tpl, skill);
        if (values.Count == 0) return result;
        var defaultName = SlotNameForHead(tpl.ObjectTokens[^1]);
        var targetName = result.Any(s => s.Name.Equals(defaultName, StringComparison.OrdinalIgnoreCase))
            ? defaultName
            : result.Count == 1
                ? result[0].Name
                : defaultName;
        var existing = result.FirstOrDefault(s => s.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));
        var description = existing?.Description ?? $"Requested {tpl.ObjectTokens[^1]} name";
        MergeSlot(result, new SkillSlot
        {
            Name = targetName,
            Description = description,
            Example = string.Join(" ", values)
        });
        return result;
    }

    private static OutcomeDerivation? TryDeriveTemplate(TaskOutcome outcome, List<SkillSlot> providedSlots)
    {
        var bookmarkSiteTask = HasBookmarkSiteCues(outcome.TaskPattern) ||
                               HasBookmarkSiteCues(outcome.Title) ||
                               (outcome.ExampleRequests?.Any(e => HasBookmarkSiteCues(e)) ?? false);
        var siteSource = !string.IsNullOrWhiteSpace(outcome.Site)
            ? outcome.Site
            : !string.IsNullOrWhiteSpace(outcome.Host)
                ? outcome.Host
                : outcome.App;
        var siteToken = SiteToken(siteSource);
        if (bookmarkSiteTask) siteToken = "bookmark_sites";
        if (siteToken.Length == 0) return null;

        var textSource = !string.IsNullOrWhiteSpace(outcome.TaskPattern)
            ? outcome.TaskPattern
            : !string.IsNullOrWhiteSpace(outcome.Title)
                ? outcome.Title
                : outcome.ExampleRequests?.FirstOrDefault();
        var text = StripFixedEntities(textSource);
        if (text.Length == 0) return null;
        var tokens = Tokenize(text);
        if (tokens.Count == 0) return null;

        var verbIndex = tokens.FindIndex(t => VerbSet.Contains(t));
        if (verbIndex < 0) return null;
        if (bookmarkSiteTask)
        {
            var playIndex = tokens.FindIndex(t => t is "play" or "watch");
            if (playIndex >= 0) verbIndex = playIndex;
        }
        var verb = tokens[verbIndex];
        var content = tokens.Skip(verbIndex + 1)
            .Where(t => !GenericModifiers.Contains(t) && t != siteToken)
            .ToList();
        if (content.Count == 0) return null;
        var headRaw = content[^1];
        if (IsFixedConstant(headRaw)) return null;
        var head = Singularize(headRaw);
        if (head.Length < 2) return null;
        if (bookmarkSiteTask && head is "site" or "sites" or "bookmark" or "bookmarks" or "list" or "folder" or "folders" or "page" or "pages")
            return null;
        var modifiers = content.Take(content.Count - 1).Where(t => !IsFixedConstant(t)).ToList();
        if (bookmarkSiteTask)
        {
            var bookmarkNoise = new HashSet<string>(StringComparer.Ordinal)
            {
                "bookmark", "bookmarks", "site", "sites", "list", "folder", "folders",
                "play", "watch", "search", "open", "from", "my", "please"
            };
            modifiers = modifiers.Where(t => !bookmarkNoise.Contains(t)).ToList();
        }

        var templateKey = $"{siteToken}.{verb}_{head}";
        var derived = new OutcomeDerivation(Slug(templateKey, 140), templateKey, SanitizeSlots(providedSlots), true, true);
        var parsed = ParseTemplateKey(templateKey);
        if (parsed is null) return null;
        var allSlots = SanitizeSlots(providedSlots);
        if (modifiers.Count > 0)
        {
            MergeSlot(allSlots, new SkillSlot
            {
                Name = SlotNameForHead(head),
                Description = $"Requested {head} name",
                Example = string.Join(" ", modifiers)
            });
        }

        // Also pick up slot values from example requests when the task pattern had none.
        foreach (var example in outcome.ExampleRequests ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(example)) continue;
            if (StripFixedEntities(example).Length == 0) continue;
            allSlots = ExtractSlotsFromText(StripFixedEntities(example), parsed, allSlots);
        }

        return derived with { Slots = allSlots };
    }

    private static OutcomeDerivation ResolveSuccessDerivation(TaskOutcome outcome)
    {
        var explicitTemplate = NormalizeTemplateKey(outcome.TemplateKey);
        var explicitIntent = Slug(outcome.IntentKey, 140);
        var providedSlots = SanitizeSlots(outcome.Slots);

        if (explicitTemplate.Length > 0)
        {
            var parsed = ParseTemplateKey(explicitTemplate);
            var slots = SanitizeSlots(providedSlots);
            if (parsed is not null)
            {
                var textSource = !string.IsNullOrWhiteSpace(outcome.TaskPattern) ? outcome.TaskPattern : outcome.Title;
                slots = ExtractSlotsFromText(StripFixedEntities(textSource), parsed, slots);
                foreach (var example in outcome.ExampleRequests ?? new List<string>())
                {
                    if (!string.IsNullOrWhiteSpace(example))
                        slots = ExtractSlotsFromText(StripFixedEntities(example), parsed, slots);
                }
            }

            var intent = explicitIntent.Length > 0 ? explicitIntent : Slug(explicitTemplate, 140);
            return new OutcomeDerivation(intent, explicitTemplate, slots, true, true);
        }

        if (explicitIntent.Length > 0)
        {
            return new OutcomeDerivation(explicitIntent, "", providedSlots, true, false);
        }

        var derived = TryDeriveTemplate(outcome, providedSlots);
        return derived ?? new OutcomeDerivation("", "", providedSlots, false, false);
    }

    private static string ResolveFailureIntent(TaskOutcome outcome, out string templateKey, out List<SkillSlot> slots)
    {
        templateKey = "";
        slots = new List<SkillSlot>();
        var explicitTemplate = NormalizeTemplateKey(outcome.TemplateKey);
        var explicitIntent = Slug(outcome.IntentKey, 140);
        if (explicitTemplate.Length > 0)
        {
            templateKey = explicitTemplate;
            slots = SanitizeSlots(outcome.Slots);
            var parsed = ParseTemplateKey(explicitTemplate);
            if (parsed is not null)
            {
                var textSource = !string.IsNullOrWhiteSpace(outcome.TaskPattern) ? outcome.TaskPattern : outcome.Title;
                slots = ExtractSlotsFromText(StripFixedEntities(textSource), parsed, slots);
            }

            return explicitIntent.Length > 0 ? explicitIntent : Slug(explicitTemplate, 140);
        }

        if (explicitIntent.Length > 0) return explicitIntent;

        var derived = TryDeriveTemplate(outcome, SanitizeSlots(outcome.Slots));
        if (derived is not null)
        {
            templateKey = derived.TemplateKey;
            slots = derived.Slots;
            return derived.IntentKey;
        }

        return ResolveIntentKey(outcome);
    }

    // ---------------------------------------------------------------------
    // Outcome recording
    // ---------------------------------------------------------------------

    public OutcomeResult RecordOutcome(TaskOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        _gate.Wait();
        try
        {
            EnsureFolders();
            var now = NowUtc();
            if (outcome.Kind == OutcomeKind.VerifiedSuccess)
            {
                var derivation = ResolveSuccessDerivation(outcome);
                if (!derivation.Reusable)
                {
                    var label = Clean(!string.IsNullOrWhiteSpace(outcome.Title) ? outcome.Title : outcome.TaskPattern, 100);
                    Log($"[app] training: skipped non-reusable task{(label.Length > 0 ? " (" + label + ")" : "")}");
                    return new OutcomeResult(null, null, true);
                }

                return HandleSuccess(outcome, derivation, now);
            }

            var intentKey = ResolveFailureIntent(outcome, out var templateKey, out var slots);
            if (intentKey.Length == 0) return new OutcomeResult(null, null, true);
            return HandleFailure(outcome, intentKey, templateKey, slots, now);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool MatchesSkillKey(SkillRecord record, string intentKey, string templateKey)
    {
        if (!string.IsNullOrWhiteSpace(templateKey))
        {
            var effective = !string.IsNullOrWhiteSpace(record.TemplateKey) ? record.TemplateKey : record.IntentKey;
            if (SameTemplate(effective, templateKey)) return true;
        }

        return SameIntent(record.IntentKey, intentKey);
    }

    private OutcomeResult HandleSuccess(TaskOutcome outcome, OutcomeDerivation derivation, DateTime now)
    {
        var intentKey = derivation.IntentKey;
        var templateKey = derivation.TemplateKey;
        var skills = LoadSkillsList();
        var matches = skills
            .Where(x => MatchesSkillKey(x.Record, intentKey, templateKey))
            .OrderByDescending(x => x.Record.SuccessCount)
            .ThenByDescending(x => x.Record.LastVerifiedUtc)
            .ThenByDescending(x => x.Record.LastUsedUtc)
            .ToList();

        Loaded<SkillRecord>? primary = matches.Count > 0 ? matches[0] : null;
        foreach (var duplicate in matches.Skip(1))
        {
            DeleteFile(duplicate.Path);
            skills.Remove(duplicate);
        }

        var rawTitle = Clean(outcome.Title, 200);
        var title = rawTitle.Length > 0 ? rawTitle : Clean(outcome.TaskPattern, 200);
        if (title.Length == 0) title = templateKey.Length > 0 ? templateKey : intentKey;

        var steps = SanitizeSteps(outcome.Steps);
        var preconditions = CleanList(outcome.Preconditions, 12, 200);
        var verifier = CleanList(outcome.Verifier, 10, 200);
        var tags = CleanList(outcome.Tags, MaxSkillTags, 60);
        var examples = CleanList(outcome.ExampleRequests, MaxSkillExamples, 200);
        if (examples.Count == 0)
        {
            examples = CleanList(new[] { outcome.TaskPattern, outcome.Title }.Where(v => !string.IsNullOrWhiteSpace(v)), MaxSkillExamples, 200);
        }

        var slots = derivation.Slots;
        if (derivation.Derived && slots.Count > 0)
        {
            title = GeneralizeTitle(title, slots);
            rawTitle = GeneralizeTitle(rawTitle, slots);
        }

        var actionSteps = BuildActionSteps(outcome, derivation);
        var newGotchas = CleanList(outcome.Gotchas, MaxSkillGotchas, 240);
        var note = SanitizeGotcha(outcome.Gotcha);
        if (note.Length > 0) newGotchas.Insert(0, note);
        var evidence = CleanEvidence(!string.IsNullOrWhiteSpace(outcome.SourceEvidence) ? outcome.SourceEvidence : outcome.Evidence);

        SkillRecord skill;
        string path;
        var improved = false;
        var previousBest = 0;
        var becameOneShot = false;
        if (primary is null)
        {
            skill = new SkillRecord
            {
                Id = "skill-" + Guid.NewGuid().ToString("N"),
                IntentKey = intentKey,
                TemplateKey = templateKey,
                TemplateVersion = CurrentTemplateVersion,
                Title = title,
                Tags = tags,
                IntentPattern = Clean(outcome.TaskPattern, 200),
                ExampleRequests = examples,
                Site = Clean(outcome.Site, 120),
                Host = Clean(outcome.Host, 120),
                App = Clean(outcome.App, 120),
                Environment = Clean(outcome.Environment, 200),
                Preconditions = preconditions,
                Slots = SanitizeSlots(slots),
                Steps = steps,
                ActionSteps = actionSteps,
                Verifier = verifier,
                Gotchas = CleanList(newGotchas, MaxSkillGotchas, 240),
                SuccessCount = 1,
                FailureCount = 0,
                BestExecutionSteps = Math.Max(outcome.ExecutionSteps, 0),
                BestStreak = outcome.ExecutionSteps > 0 ? 1 : 0,
                OneShotReady = false,
                CreatedUtc = now,
                LastVerifiedUtc = now,
                LastUsedUtc = now,
                SourceEvidence = evidence
            };
            path = NewPath(SkillsPath, skill.Id);
            skills.Add(new Loaded<SkillRecord>(skill, path));
        }
        else
        {
            skill = primary.Record;
            path = primary.Path;
            skill.SuccessCount = Math.Max(skill.SuccessCount, 0) + 1;
            skill.LastVerifiedUtc = now;
            skill.LastUsedUtc = now;
            if (rawTitle.Length > 0) skill.Title = rawTitle;
            var taskPattern = Clean(outcome.TaskPattern, 200);
            if (taskPattern.Length > 0) skill.IntentPattern = taskPattern;
            if (templateKey.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(skill.TemplateKey)) skill.TemplateKey = templateKey;
                skill.TemplateVersion = Math.Max(skill.TemplateVersion, CurrentTemplateVersion);
            }

            if (outcome.Site?.Trim().Length > 0) skill.Site = Clean(outcome.Site, 120);
            if (outcome.Host?.Trim().Length > 0) skill.Host = Clean(outcome.Host, 120);
            if (outcome.App?.Trim().Length > 0) skill.App = Clean(outcome.App, 120);
            var environment = Clean(outcome.Environment, 200);
            if (environment.Length > 0) skill.Environment = environment;
            if (tags.Count > 0) skill.Tags = CleanList(skill.Tags.Concat(tags), MaxSkillTags, 60);
            if (examples.Count > 0) skill.ExampleRequests = CleanList(skill.ExampleRequests.Concat(examples), MaxSkillExamples, 200);
            if (preconditions.Count > 0) skill.Preconditions = preconditions;
            if (slots.Count > 0) skill.Slots = MergeSkillSlots(skill.Slots, slots);
            var incomingSteps = Math.Max(outcome.ExecutionSteps, 0);
            previousBest = skill.BestExecutionSteps;
            if (incomingSteps > 0)
            {
                if (previousBest <= 0)
                {
                    skill.BestExecutionSteps = incomingSteps;
                    if (skill.ActionSteps.Count == 0 && actionSteps.Count > 0) skill.ActionSteps = actionSteps;
                }
                else if (incomingSteps < previousBest)
                {
                    skill.BestExecutionSteps = incomingSteps;
                    skill.ImprovementCount = Math.Max(skill.ImprovementCount, 0) + 1;
                    skill.LastImprovedUtc = now;
                    improved = true;
                    if (actionSteps.Count > 0) skill.ActionSteps = actionSteps;
                    if (steps.Count > 0) skill.Steps = steps;
                    if (verifier.Count > 0) skill.Verifier = verifier;
                }
                else if (skill.ActionSteps.Count == 0 && actionSteps.Count > 0)
                {
                    skill.ActionSteps = actionSteps;
                }
            }
            else
            {
                if (actionSteps.Count > 0) skill.ActionSteps = MergeActionSteps(skill.ActionSteps, actionSteps);
                if (steps.Count > 0) skill.Steps = steps;
                if (verifier.Count > 0) skill.Verifier = verifier;
            }

            if (incomingSteps > 0 && skill.BestExecutionSteps > 0)
            {
                if (incomingSteps < previousBest) skill.BestStreak = 1;
                else if (incomingSteps == skill.BestExecutionSteps) skill.BestStreak = Math.Max(skill.BestStreak, 0) + 1;
                else skill.BestStreak = 0;
            }

            if (!skill.OneShotReady && skill.BestStreak >= TrainingStore.OneShotStreak)
            {
                skill.OneShotReady = true;
                becameOneShot = true;
            }

            if (newGotchas.Count > 0) skill.Gotchas = CleanList(skill.Gotchas.Concat(newGotchas), MaxSkillGotchas, 240);
            if (evidence.Length > 0) skill.SourceEvidence = evidence;
        }

        var saved = WriteRecordAtPath(path, skill);
        if (!saved)
        {
            Log($"[training] failed to save skill for {intentKey}");
            return new OutcomeResult(null, null, true);
        }

        TrimSkillsToCap(skills, skill);

        // Promoted/verified skill supersedes every reflection/failure draft for the intent.
        var reflections = LoadReflectionsList();
        foreach (var reflection in reflections.Where(r => MatchesSkillKeyIntentOrTemplate(r.Record.IntentKey, intentKey, templateKey)))
        {
            DeleteFile(reflection.Path);
        }

        return new OutcomeResult(skill, null, false, improved ? previousBest : 0, becameOneShot);
    }

    private static bool MatchesSkillKeyIntentOrTemplate(string reflectionIntent, string intentKey, string templateKey) =>
        SameIntent(reflectionIntent, intentKey) ||
        (!string.IsNullOrWhiteSpace(templateKey) && SameTemplate(reflectionIntent, templateKey));

    private OutcomeResult HandleFailure(TaskOutcome outcome, string intentKey, string templateKey, List<SkillSlot> slots, DateTime now)
    {
        if (IsNoise(outcome)) return new OutcomeResult(null, null, true);

        var rawLesson = Clean(outcome.Lesson, 300);
        var lesson = GeneralizeLesson(rawLesson, slots);
        if (lesson.Length == 0) return new OutcomeResult(null, null, true);

        // A verified skill beats a reflection: record the failure on the skill instead.
        var skills = LoadSkillsList();
        var skill = skills
            .Where(x => MatchesSkillKey(x.Record, intentKey, templateKey))
            .OrderByDescending(x => x.Record.SuccessCount)
            .FirstOrDefault();
        if (skill is not null)
        {
            skill.Record.FailureCount = Math.Max(skill.Record.FailureCount, 0) + 1;
            skill.Record.LastUsedUtc = now;
            skill.Record.BestStreak = 0;
            skill.Record.OneShotReady = false;
            WriteRecordAtPath(skill.Path, skill.Record);
            return new OutcomeResult(skill.Record, null, false);
        }

        var reflections = LoadReflectionsList();
        var existing = reflections.FirstOrDefault(x =>
            SameIntent(x.Record.IntentKey, intentKey) && LessonsOverlap(x.Record.Lesson, lesson));
        if (existing is not null)
        {
            var record = existing.Record;
            record.SeenCount = Math.Max(record.SeenCount, 0) + 1;
            record.Draft = record.SeenCount < 2;
            var floor = record.SeenCount >= 2 ? 0.65 : 0.35;
            record.Confidence = Math.Min(0.95, Math.Max(record.Confidence + 0.15, floor));
            if (record.CreatedUtc == default) record.CreatedUtc = now;
            record.ExpiresUtc = now.AddDays(record.SeenCount >= 2 ? EstablishedTtlDays : DraftTtlDays);
            var evidenceUpdate = CleanEvidence(!string.IsNullOrWhiteSpace(outcome.Evidence) ? outcome.Evidence : outcome.FailureMessage);
            if (evidenceUpdate.Length > 0) record.Evidence = evidenceUpdate;
            var category = Clean(outcome.Category, 80);
            if (category.Length > 0 && string.IsNullOrWhiteSpace(record.Category)) record.Category = category;
            if (!WriteRecordAtPath(existing.Path, record))
            {
                Log($"[training] failed to update reflection for {intentKey}");
                return new OutcomeResult(null, null, true);
            }

            return new OutcomeResult(null, record, false);
        }

        var categoryValue = Clean(outcome.Category, 80);
        if (categoryValue.Length == 0) categoryValue = DefaultCategory(outcome);
        var reflection = new ReflectionRecord
        {
            Id = "ref-" + Guid.NewGuid().ToString("N"),
            IntentKey = intentKey,
            Site = Clean(outcome.Site, 120),
            App = Clean(outcome.App, 120),
            Host = Clean(outcome.Host, 120),
            Lesson = lesson,
            SeenCount = 1,
            Confidence = 0.35,
            Draft = true,
            CreatedUtc = now,
            ExpiresUtc = now.AddDays(DraftTtlDays),
            Evidence = CleanEvidence(!string.IsNullOrWhiteSpace(outcome.Evidence) ? outcome.Evidence : outcome.FailureMessage),
            Category = categoryValue
        };

        while (reflections.Count >= MaxReflections)
        {
            var victim = reflections
                .OrderBy(x => IsExpiredOrLowQuality(x.Record, now) ? 0 : 1)
                .ThenBy(x => x.Record.Confidence)
                .ThenBy(x => x.Record.SeenCount)
                .ThenBy(x => x.Record.CreatedUtc)
                .FirstOrDefault();
            if (victim is null) break;
            DeleteFile(victim.Path);
            reflections.Remove(victim);
        }

        var path = NewPath(ReflectionsPath, reflection.Id);
        if (!WriteRecordAtPath(path, reflection))
        {
            Log($"[training] failed to save reflection for {intentKey}");
            return new OutcomeResult(null, null, true);
        }

        return new OutcomeResult(null, reflection, false);
    }

    private static bool IsNoise(TaskOutcome outcome)
    {
        if (outcome.Reason is FailureReason.Timeout or FailureReason.UserStopped or FailureReason.NetworkError
            or FailureReason.AdOrPopup or FailureReason.Captcha or FailureReason.RandomGuess or FailureReason.Transient)
        {
            return true;
        }

        if (outcome.Kind == OutcomeKind.Stopped && outcome.Reason != FailureReason.Actionable) return true;
        if (outcome.Kind == OutcomeKind.Paused && outcome.Reason is FailureReason.Unknown) return true;

        if (outcome.Reason == FailureReason.Unknown)
        {
            var message = (outcome.FailureMessage ?? "") + " " + (outcome.Evidence ?? "");
            if (message.Trim().Length > 0 && NoiseText.IsMatch(message)) return true;
            if (string.IsNullOrWhiteSpace(outcome.Lesson)) return true;
        }

        return false;
    }

    private static string DefaultCategory(TaskOutcome outcome)
    {
        var text = ((outcome.FailureMessage ?? "") + " " + (outcome.Lesson ?? "")).ToLowerInvariant();
        if (text.Contains("candidate", StringComparison.Ordinal) || text.Contains("option list", StringComparison.Ordinal) ||
            text.Contains("dropdown item", StringComparison.Ordinal))
        {
            return "candidate-selection constraint";
        }

        if (text.Contains("button", StringComparison.Ordinal) || text.Contains("dialog", StringComparison.Ordinal) ||
            text.Contains("modal", StringComparison.Ordinal) || text.Contains("label", StringComparison.Ordinal) ||
            text.Contains("field", StringComparison.Ordinal) || text.Contains("ui", StringComparison.Ordinal))
        {
            return "UI quirk";
        }

        return "site behavior";
    }

    // ---------------------------------------------------------------------
    // Action steps / reflection generalization
    // ---------------------------------------------------------------------

    private static List<SkillActionStep> BuildActionSteps(TaskOutcome outcome, OutcomeDerivation derivation)
    {
        var raw = outcome.ActionSteps ?? new List<SkillActionStep>();
        var parsed = ParseTemplateKey(derivation.TemplateKey);
        if (raw.Count == 0 && derivation.Derived && parsed is not null &&
            parsed.Verb == "play" && parsed.ObjectTokens.Contains("playlist"))
        {
            raw = new List<SkillActionStep>
            {
                new() { Tool = "search", ArgumentsTemplate = "query={playlist_name}; sources=bookmarks,history,web", Verify = "playlist URL resolved" },
                new() { Tool = "open_url", ArgumentsTemplate = "url={playlist_url}", Verify = "playlist page open" },
                new() { Tool = "click", ArgumentsTemplate = "label=Play", Verify = "playback started" },
                new() { Tool = "verify", ArgumentsTemplate = "state=playing", Verify = "playback confirmed" }
            };
        }

        return SanitizeActionSteps(raw, derivation.Slots);
    }

    private static List<SkillActionStep> SanitizeActionSteps(IEnumerable<SkillActionStep>? steps, IEnumerable<SkillSlot>? slots)
    {
        var result = new List<SkillActionStep>();
        if (steps is null) return result;
        var slotList = SanitizeSlots(slots);
        foreach (var step in steps)
        {
            if (result.Count >= MaxSkillActionSteps) break;
            if (step is null) continue;
            var tool = Clean(step.Tool, 80);
            var args = CleanNoCoords(step.ArgumentsTemplate, 400);
            args = GeneralizeActionText(args, slotList);
            var verify = CleanNoCoords(step.Verify, 160);
            verify = GeneralizeActionText(verify, slotList);
            if (tool.Length == 0 && args.Length == 0 && verify.Length == 0) continue;
            // Positional steps (coordinates are stripped) may share an empty or partial
            // template yet remain distinct ordered actions; never dedupe them.
            var canDedupe = CanDedupeActionStep(tool, step.ArgumentsTemplate);
            if (canDedupe && result.Any(existing =>
                    existing.Tool.Equals(tool, StringComparison.OrdinalIgnoreCase) &&
                    existing.ArgumentsTemplate.Equals(args, StringComparison.OrdinalIgnoreCase) &&
                    existing.Verify.Equals(verify, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            result.Add(new SkillActionStep { Tool = tool, ArgumentsTemplate = args, Verify = verify });
        }

        return result;
    }

    private static List<SkillActionStep> MergeActionSteps(IEnumerable<SkillActionStep>? existing, IEnumerable<SkillActionStep>? incoming)
    {
        var result = SanitizeActionSteps(existing, null);
        if (incoming is null) return result;
        foreach (var step in incoming)
        {
            if (step is null || result.Count >= MaxSkillActionSteps) continue;
            var tool = Clean(step.Tool, 80);
            var args = CleanNoCoords(step.ArgumentsTemplate, 400);
            var verify = CleanNoCoords(step.Verify, 160);
            var canDedupe = CanDedupeActionStep(tool, step.ArgumentsTemplate);
            if (canDedupe && result.Any(existingStep =>
                    existingStep.Tool.Equals(tool, StringComparison.OrdinalIgnoreCase) &&
                    existingStep.ArgumentsTemplate.Equals(args, StringComparison.OrdinalIgnoreCase) &&
                    existingStep.Verify.Equals(verify, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            result.Add(new SkillActionStep
            {
                Tool = tool,
                ArgumentsTemplate = args,
                Verify = verify
            });
        }

        return result;
    }

    private static bool CanDedupeActionStep(string? tool, string? rawArguments)
    {
        var name = (tool ?? "").Trim().ToLowerInvariant();
        if (name.EndsWith("_at", StringComparison.Ordinal) || name is "mouse_move" or "move_mouse" or "drag")
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawArguments)) return true;
        return !(CoordPair.IsMatch(rawArguments) || CoordAxis.IsMatch(rawArguments) || CoordWords.IsMatch(rawArguments));
    }

    private static string GeneralizeActionText(string? text, List<SkillSlot> slots)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var result = RedactSecrets(text);
        result = QueryParamRegex.Replace(result, m => m.Groups[1].Value + m.Groups[2].Value + "={" + NormalizeSlotName(m.Groups[2].Value) + "}");
        foreach (var slot in slots)
        {
            foreach (var value in SplitSlotExamples(slot.Example))
            {
                if (value.Length < 2) continue;
                result = Regex.Replace(result, Regex.Escape(value), "{" + slot.Name + "}", RegexOptions.IgnoreCase);
            }
        }

        return Clean(result, 320);
    }

    private static string GeneralizeTitle(string? title, List<SkillSlot> slots)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var result = Clean(title, 200);
        foreach (var slot in slots)
        {
            foreach (var value in SplitSlotExamples(slot.Example))
            {
                if (value.Length < 2) continue;
                result = Regex.Replace(result, Regex.Escape(value), "{" + slot.Name + "}", RegexOptions.IgnoreCase);
            }
        }

        return Clean(result, 200);
    }

    private static string GeneralizeLesson(string? lesson, List<SkillSlot> slots)
    {
        if (string.IsNullOrWhiteSpace(lesson)) return "";
        var result = RedactSecrets(lesson);
        result = QueryParamRegex.Replace(result, m => m.Groups[1].Value + m.Groups[2].Value + "={" + NormalizeSlotName(m.Groups[2].Value) + "}");
        result = UrlRegex.Replace(result, m => CleanGeneralizedUrl(m.Value));
        foreach (var slot in slots)
        {
            foreach (var value in SplitSlotExamples(slot.Example))
            {
                if (value.Length < 2) continue;
                result = Regex.Replace(result, Regex.Escape(value), "{" + slot.Name + "}", RegexOptions.IgnoreCase);
            }
        }

        return Clean(result, 300);
    }

    private static string CleanGeneralizedUrl(string url)
    {
        var result = QueryParamRegex.Replace(url, m => m.Groups[1].Value + m.Groups[2].Value + "={" + NormalizeSlotName(m.Groups[2].Value) + "}");
        return result.Length > 160 ? result[..160] : result;
    }

    private static string RedactSecrets(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return SecretValueRegex.Replace(text, m => m.Groups[1].Value + "=[redacted]");
    }

    // ---------------------------------------------------------------------
    // Retrieval
    // ---------------------------------------------------------------------

    public IReadOnlyList<SkillRecord> Search(string query, string? context = null)
    {
        _gate.Wait();
        try
        {
            EnsureFolders();
            var combined = BuildCombinedQuery(query, context);
            var tokens = Tokenize(combined);
            if (tokens.Count == 0) return Array.Empty<SkillRecord>();

            var skills = LoadSkillsList().Select(x => x.Record).ToList();
            var ranked = new List<(SkillRecord Skill, int Score, bool SiteMatch)>();
            foreach (var skill in skills)
            {
                var (score, strong, siteMatch) = ScoreSkill(skill, combined, tokens);
                if (strong && score > 0) ranked.Add((skill, score, siteMatch));
            }

            return ranked
                .OrderByDescending(x => x.SiteMatch)
                .ThenByDescending(x => x.Score)
                .ThenByDescending(x => x.Skill.SuccessCount)
                .ThenByDescending(x => x.Skill.LastVerifiedUtc)
                .Take(10)
                .Select(x => x.Skill)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public TrainingInjection Retrieve(string query, string? context = null)
    {
        _gate.Wait();
        try
        {
            EnsureFolders();
            var combined = BuildCombinedQuery(query, context);
            var tokens = Tokenize(combined);
            if (tokens.Count == 0) return EmptyInjection();

            var now = NowUtc();
            var skills = LoadSkillsList().Select(x => x.Record).ToList();
            var playbookSkill = skills
                .Where(IsGenericCandidatePlaybook)
                .OrderByDescending(s => s.SuccessCount)
                .ThenByDescending(s => s.LastVerifiedUtc)
                .ThenByDescending(s => s.LastUsedUtc)
                .FirstOrDefault();
            var rankedSkills = new List<(SkillRecord Skill, int Score, bool SiteMatch)>();
            foreach (var skill in skills)
            {
                if (IsGenericCandidatePlaybook(skill)) continue;
                var (score, strong, siteMatch) = ScoreSkill(skill, combined, tokens);
                if (strong && score > 0) rankedSkills.Add((skill, score, siteMatch));
            }

            var bestSkill = rankedSkills
                .OrderByDescending(x => x.SiteMatch)
                .ThenByDescending(x => x.Score)
                .ThenByDescending(x => x.Skill.SuccessCount)
                .ThenByDescending(x => x.Skill.LastVerifiedUtc)
                .ThenByDescending(x => x.Skill.LastUsedUtc)
                .Select(x => x.Skill)
                .FirstOrDefault();

            var activeReflections = LoadReflectionsList()
                .Select(x => x.Record)
                .Where(r => !IsExpiredOrLowQuality(r, now))
                .ToList();

            var pickedReflections = new List<ReflectionRecord>();
            if (bestSkill is not null)
            {
                // Verified skill beats a same-intent reflection; only other strongly matched
                // reflections may accompany the skill.
                var rankedReflections = new List<(ReflectionRecord Reflection, int Score)>();
                foreach (var reflection in activeReflections)
                {
                    if (SameIntent(reflection.IntentKey, bestSkill.IntentKey)) continue;
                    var (score, strong) = ScoreReflection(reflection, combined, tokens);
                    if (strong && score > 0) rankedReflections.Add((reflection, score));
                }

                pickedReflections = rankedReflections
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Reflection.Confidence)
                    .ThenByDescending(x => x.Reflection.SeenCount)
                    .Take(2)
                    .Select(x => x.Reflection)
                    .ToList();
            }
            else
            {
                var rankedReflections = new List<(ReflectionRecord Reflection, int Score)>();
                foreach (var reflection in activeReflections)
                {
                    var (score, strong) = ScoreReflection(reflection, combined, tokens);
                    if (strong && score > 0) rankedReflections.Add((reflection, score));
                }

                pickedReflections = rankedReflections
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Reflection.Confidence)
                    .ThenByDescending(x => x.Reflection.SeenCount)
                    .Take(2)
                    .Select(x => x.Reflection)
                    .ToList();
            }

            var injectPlaybook = playbookSkill is not null && HasCandidateLoopCues(combined);
            if (bestSkill is null && pickedReflections.Count == 0 && !injectPlaybook) return EmptyInjection();

            var text = BuildInjectionText(bestSkill, pickedReflections, combined, injectPlaybook ? playbookSkill : null);
            if (text.Length == 0) return EmptyInjection();
            return new TrainingInjection(bestSkill, pickedReflections, text, injectPlaybook ? playbookSkill : null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TrainingInjection EmptyInjection() => new(null, Array.Empty<ReflectionRecord>(), "");

    private static string BuildCombinedQuery(string? query, string? context)
    {
        var q = Clean(query, 1000);
        var c = Clean(context, 1000);
        if (q.Length == 0) return c;
        if (c.Length == 0) return q;
        return q + " " + c;
    }

    private static (int Score, bool Strong, bool SiteMatch) ScoreSkill(SkillRecord skill, string combined, List<string> queryTokens)
    {
        var parts = new List<string?> { skill.IntentKey, skill.TemplateKey, skill.Title, skill.IntentPattern, skill.Site, skill.Host, skill.App };
        parts.AddRange(skill.Tags ?? new List<string>());
        parts.AddRange(skill.ExampleRequests ?? new List<string>());
        foreach (var slot in skill.Slots ?? new List<SkillSlot>())
        {
            parts.Add(slot.Name);
            parts.Add(slot.Description);
            parts.Add(slot.Example);
        }

        var metaText = Clean(string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))), 4000).ToLowerInvariant();
        var metaTokens = new HashSet<string>(Tokenize(metaText));
        var phrase = combined.ToLowerInvariant();
        var templateParts = ParseTemplateKey(skill.TemplateKey);
        var hasTemplate = !string.IsNullOrWhiteSpace(skill.TemplateKey);
        var siteMatch = false;

        if (templateParts is not null)
        {
            if (MatchesTemplate(templateParts, skill, phrase, queryTokens, out var tplSiteMatch))
            {
                siteMatch = tplSiteMatch;
                var bonus = 20 + (tplSiteMatch ? 15 : 0) + templateParts.ObjectTokens.Count * 2;
                return (bonus, true, siteMatch);
            }
        }

        // Legacy skills (no TemplateKey) use distinctive-token matching; template skills
        // also fall back to exact phrase containment only for their stored examples/title.
        var hasDistinctiveQuery = HasDistinctiveRequestToken(combined);
        var phraseStrong = false;
        var intentLower = (skill.IntentKey ?? "").ToLowerInvariant();
        if (hasDistinctiveQuery && intentLower.Length >= 4 && phrase.Contains(intentLower, StringComparison.Ordinal)) phraseStrong = true;
        var titleLower = (skill.Title ?? "").ToLowerInvariant();
        if (!phraseStrong && hasDistinctiveQuery && titleLower.Length >= 4 &&
            (phrase.Contains(titleLower, StringComparison.Ordinal) ||
             (phrase.Length >= 6 && titleLower.Contains(phrase, StringComparison.Ordinal))))
        {
            phraseStrong = true;
        }

        if (!phraseStrong)
        {
            var patternLower = (skill.IntentPattern ?? "").ToLowerInvariant();
            if (hasDistinctiveQuery && patternLower.Length >= 4 &&
                (phrase.Contains(patternLower, StringComparison.Ordinal) ||
                 (phrase.Length >= 4 && patternLower.Contains(phrase, StringComparison.Ordinal))))
            {
                phraseStrong = true;
            }
        }

        if (!phraseStrong)
        {
            foreach (var example in skill.ExampleRequests ?? new List<string>())
            {
                var lower = (example ?? "").ToLowerInvariant().Trim();
                if (hasDistinctiveQuery && lower.Length >= 4 &&
                    (phrase.Contains(lower, StringComparison.Ordinal) ||
                     (phrase.Length >= 4 && lower.Contains(phrase, StringComparison.Ordinal))))
                {
                    phraseStrong = true;
                    break;
                }
            }
        }

        var matched = 0;
        var distinctiveMatched = 0;
        var score = 0;
        var matchedTokenInMeta = false;
        foreach (var token in queryTokens)
        {
            var inMetaTokens = metaTokens.Contains(token);
            var contains = token.Length >= 4 && metaText.Contains(token, StringComparison.Ordinal);
            if (inMetaTokens || contains)
            {
                matched++;
                if (IsDistinctiveRequestToken(token)) distinctiveMatched++;
                score += token.Length >= 5 ? 3 : 2;
                if (inMetaTokens) score += 2;
                if (inMetaTokens && token.Length >= 4) matchedTokenInMeta = true;
            }
        }

        score += matched * matched;
        if (phraseStrong) score += 20;
        var tokenStrong = (matched >= 2 && distinctiveMatched >= 1) ||
                          (matched == 1 && queryTokens.Count == 1 && matchedTokenInMeta && distinctiveMatched >= 1);
        var strong = phraseStrong || (!hasTemplate && tokenStrong);
        return (score, strong, siteMatch);
    }

    private static bool MatchesTemplate(TemplateParts tpl, SkillRecord? skill, string phrase, List<string> queryTokens, out bool siteMatch)
    {
        siteMatch = false;
        if (!queryTokens.Any(t => Singularize(t) == Singularize(tpl.Verb))) return false;
        if (!tpl.ObjectTokens.All(obj => queryTokens.Any(t => Singularize(t) == obj))) return false;

        if (tpl.Site.Length > 0)
        {
            if (phrase.Contains(tpl.Site, StringComparison.Ordinal))
            {
                siteMatch = true;
            }
            else if (skill is not null)
            {
                foreach (var field in new[] { skill.Host, skill.Site, skill.App })
                {
                    if (string.IsNullOrWhiteSpace(field)) continue;
                    var lower = field.ToLowerInvariant();
                    if (phrase.Contains(lower, StringComparison.Ordinal))
                    {
                        siteMatch = true;
                        break;
                    }

                    var token = SiteToken(field);
                    if (token.Length > 0 && phrase.Contains(token, StringComparison.Ordinal))
                    {
                        siteMatch = true;
                        break;
                    }
                }
            }
        }

        return true;
    }

    private static (int Score, bool Strong) ScoreReflection(ReflectionRecord reflection, string combined, List<string> queryTokens)
    {
        var parts = new List<string?> { reflection.IntentKey, reflection.Lesson, reflection.Site, reflection.App, reflection.Host, reflection.Category };
        var metaText = Clean(string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))), 2000).ToLowerInvariant();
        var metaTokens = new HashSet<string>(Tokenize(metaText));
        var phrase = combined.ToLowerInvariant();
        var reflectionTemplate = ParseTemplateKey(reflection.IntentKey);
        if (reflectionTemplate is not null &&
            MatchesTemplate(reflectionTemplate, null, phrase, queryTokens, out var tplSite))
        {
            return (15 + (tplSite ? 10 : 0), true);
        }

        var hasDistinctiveQuery = HasDistinctiveRequestToken(combined);
        var phraseStrong = false;
        var intentLower = (reflection.IntentKey ?? "").ToLowerInvariant();
        if (hasDistinctiveQuery && intentLower.Length >= 4 && phrase.Contains(intentLower, StringComparison.Ordinal)) phraseStrong = true;
        var lessonLower = (reflection.Lesson ?? "").ToLowerInvariant();
        if (!phraseStrong && hasDistinctiveQuery && lessonLower.Length >= 6 && phrase.Contains(lessonLower, StringComparison.Ordinal)) phraseStrong = true;

        var matched = 0;
        var distinctiveMatched = 0;
        var score = 0;
        var matchedTokenInMeta = false;
        foreach (var token in queryTokens)
        {
            var inMetaTokens = metaTokens.Contains(token);
            var contains = token.Length >= 4 && metaText.Contains(token, StringComparison.Ordinal);
            if (inMetaTokens || contains)
            {
                matched++;
                if (IsDistinctiveRequestToken(token)) distinctiveMatched++;
                score += token.Length >= 5 ? 3 : 2;
                if (inMetaTokens) score += 2;
                if (inMetaTokens && token.Length >= 4) matchedTokenInMeta = true;
            }
        }

        score += matched * matched;
        if (phraseStrong) score += 20;
        var strong = phraseStrong ||
                     (matched >= 2 && distinctiveMatched >= 1) ||
                     (matched == 1 && queryTokens.Count == 1 && matchedTokenInMeta && distinctiveMatched >= 1);
        return (score, strong);
    }

    private static string BuildInjectionText(SkillRecord? skill, List<ReflectionRecord> reflections, string query, SkillRecord? playbook = null)
    {
        var sb = new StringBuilder();
        void Append(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            if (sb.Length > 0)
            {
                if (sb.Length + 1 > MaxInjectedChars) return;
                sb.Append('\n');
            }

            var remaining = MaxInjectedChars - sb.Length;
            if (remaining <= 0) return;
            if (line.Length <= remaining)
            {
                sb.Append(line);
                return;
            }

            var cut = remaining;
            if (cut > 0 && char.IsHighSurrogate(line[cut - 1])) cut--;
            if (cut > 0) sb.Append(line, 0, cut);
        }

        void AppendSkillBlock(SkillRecord record, bool includeSlots)
        {
            var keyLabel = string.IsNullOrWhiteSpace(record.TemplateKey) ? record.IntentKey : record.TemplateKey;
            Append($"Skill: {record.Title} [{keyLabel}]");

            if (record.OneShotReady && record.BestExecutionSteps > 0)
            {
                Append($"One-shot routine (verified x{record.SuccessCount}, best {record.BestExecutionSteps} step(s), streak {record.BestStreak}): execute these steps directly in order without re-planning or exploring; verify each step and finish.");
            }
            else if (record.BestExecutionSteps > 0)
            {
                Append($"Best verified routine: {record.BestExecutionSteps} step(s), improved {record.ImprovementCount} time(s).");
            }

            if (includeSlots)
            {
                var slotLines = BuildCurrentSlotLines(record, query);
                if (slotLines.Count > 0)
                {
                    Append("Slots: " + string.Join("; ", slotLines));
                }
            }

            if (record.Preconditions.Count > 0)
            {
                Append("Preconditions: " + string.Join("; ", record.Preconditions));
            }

            if (record.ActionSteps.Count > 0)
            {
                for (var i = 0; i < record.ActionSteps.Count; i++)
                {
                    var step = record.ActionSteps[i];
                    var args = step.ArgumentsTemplate.Length > 0 ? step.ArgumentsTemplate : "-";
                    var verify = step.Verify.Length > 0 ? step.Verify : "-";
                    Append($"{i + 1}. {step.Tool}: {args} -> {verify}");
                }
            }
            else
            {
                for (var i = 0; i < record.Steps.Count; i++)
                {
                    var step = record.Steps[i];
                    var label = step.VisibleLabel.Length > 0 ? step.VisibleLabel : "-";
                    var expected = step.ExpectedState.Length > 0 ? step.ExpectedState : "-";
                    Append($"{i + 1}. {step.Tool}: {label} -> {expected}");
                }
            }

            if (record.Verifier.Count > 0) Append("Verify: " + string.Join("; ", record.Verifier));
            if (record.Gotchas.Count > 0) Append("Gotchas: " + string.Join("; ", record.Gotchas));
        }

        if (skill is not null) AppendSkillBlock(skill, includeSlots: true);
        if (playbook is not null) AppendSkillBlock(playbook, includeSlots: false);

        foreach (var reflection in reflections)
        {
            Append($"Reflection: {reflection.Lesson}");
        }

        var result = sb.ToString().Trim();
        if (result.Length > MaxInjectedChars) result = result[..MaxInjectedChars];
        if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result = result[..^1];
        return result;
    }

    private static List<string> BuildCurrentSlotLines(SkillRecord skill, string query)
    {
        var lines = new List<string>();
        var tpl = ParseTemplateKey(skill.TemplateKey);
        if (tpl is null && (skill.Slots is null || skill.Slots.Count == 0)) return lines;
        if (string.IsNullOrWhiteSpace(query)) return lines;
        if (tpl is null)
        {
            // Legacy skill with explicit slots but no template: extract nothing safely.
            return lines;
        }

        var tokens = Tokenize(query);
        var values = ExtractSlotValueTokens(query, tpl, skill);
        if (values.Count == 0 && tokens.Count == 0) return lines;
        if (values.Count == 0) return lines;

        var defaultName = SlotNameForHead(tpl.ObjectTokens[^1]);
        var slotName = skill.Slots is { Count: > 0 }
            ? (skill.Slots.Any(s => s.Name.Equals(defaultName, StringComparison.OrdinalIgnoreCase))
                ? defaultName
                : skill.Slots.Count == 1 ? skill.Slots[0].Name : defaultName)
            : defaultName;
        lines.Add($"{slotName}={string.Join(" ", values)}");
        return lines;
    }

    // ---------------------------------------------------------------------
    // Garbage collection
    // ---------------------------------------------------------------------

    public GcResult RunGc()
    {
        _gate.Wait();
        try
        {
            EnsureFolders();
            var now = NowUtc();
            var removedSkills = 0;
            var removedReflections = 0;

            // Skills first: verified skills beat reflections and duplicate skills collapse
            // to the highest-success record per intent key.
            var skills = LoadSkillsList();
            var validSkills = new List<Loaded<SkillRecord>>();
            foreach (var loaded in skills)
            {
                if (loaded.Record.SuccessCount <= 0)
                {
                    DeleteFile(loaded.Path);
                    removedSkills++;
                    continue;
                }

                validSkills.Add(loaded);
            }

            var bestByIntent = new Dictionary<string, Loaded<SkillRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (var loaded in validSkills
                         .OrderByDescending(x => x.Record.SuccessCount)
                         .ThenByDescending(x => x.Record.LastVerifiedUtc)
                         .ThenByDescending(x => x.Record.LastUsedUtc))
            {
                var key = Slug(loaded.Record.IntentKey, 140);
                if (bestByIntent.ContainsKey(key))
                {
                    DeleteFile(loaded.Path);
                    removedSkills++;
                    continue;
                }

                bestByIntent[key] = loaded;
            }

            while (bestByIntent.Count > MaxSkills)
            {
                var victim = bestByIntent.Values
                    .OrderBy(x => x.Record.SuccessCount)
                    .ThenBy(x => x.Record.LastUsedUtc)
                    .ThenBy(x => x.Record.LastVerifiedUtc)
                    .First();
                bestByIntent.Remove(Slug(victim.Record.IntentKey, 140));
                DeleteFile(victim.Path);
                removedSkills++;
            }

            var skillIntents = new HashSet<string>(bestByIntent.Keys, StringComparer.OrdinalIgnoreCase);

            // Reflections: expire/low-score pruning, verified-skill dominance, dedupe, cap.
            var reflections = LoadReflectionsList();
            var candidates = new List<Loaded<ReflectionRecord>>();
            foreach (var loaded in reflections)
            {
                var record = loaded.Record;
                if (IsExpiredOrLowQuality(record, now) || skillIntents.Contains(Slug(record.IntentKey, 140)))
                {
                    DeleteFile(loaded.Path);
                    removedReflections++;
                    continue;
                }

                candidates.Add(loaded);
            }

            var unique = new List<Loaded<ReflectionRecord>>();
            foreach (var candidate in candidates
                         .OrderByDescending(x => x.Record.SeenCount)
                         .ThenByDescending(x => x.Record.Confidence)
                         .ThenBy(x => x.Record.CreatedUtc))
            {
                var duplicate = unique.FirstOrDefault(x =>
                    SameIntent(x.Record.IntentKey, candidate.Record.IntentKey) &&
                    LessonsOverlap(x.Record.Lesson, candidate.Record.Lesson));
                if (duplicate is not null)
                {
                    MergeReflection(duplicate.Record, candidate.Record);
                    WriteRecordAtPath(duplicate.Path, duplicate.Record);
                    DeleteFile(candidate.Path);
                    removedReflections++;
                    continue;
                }

                unique.Add(candidate);
            }

            if (unique.Count > MaxReflections)
            {
                var keep = unique
                    .OrderByDescending(x => x.Record.Confidence)
                    .ThenByDescending(x => x.Record.SeenCount)
                    .ThenByDescending(x => x.Record.ExpiresUtc)
                    .ThenByDescending(x => x.Record.CreatedUtc)
                    .Take(MaxReflections)
                    .ToHashSet();
                foreach (var extra in unique.Where(x => !keep.Contains(x)).ToList())
                {
                    DeleteFile(extra.Path);
                    removedReflections++;
                }
            }

            EnsureFolders();
            return new GcResult(removedSkills, removedReflections);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsExpiredOrLowQuality(ReflectionRecord record, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(record.Lesson) || record.SeenCount <= 0) return true;
        if (record.Confidence < MinConfidence) return true;
        if (record.ExpiresUtc != default && record.ExpiresUtc <= now) return true;
        return false;
    }

    private static void MergeReflection(ReflectionRecord keep, ReflectionRecord other)
    {
        keep.SeenCount = Math.Max(keep.SeenCount, other.SeenCount);
        keep.Confidence = Math.Max(keep.Confidence, other.Confidence);
        if (other.ExpiresUtc > keep.ExpiresUtc) keep.ExpiresUtc = other.ExpiresUtc;
        if (keep.CreatedUtc == default || (other.CreatedUtc != default && other.CreatedUtc < keep.CreatedUtc))
        {
            keep.CreatedUtc = other.CreatedUtc;
        }

        if (string.IsNullOrWhiteSpace(keep.Evidence) && !string.IsNullOrWhiteSpace(other.Evidence)) keep.Evidence = other.Evidence;
        if (string.IsNullOrWhiteSpace(keep.Category) && !string.IsNullOrWhiteSpace(other.Category)) keep.Category = other.Category;
        if (string.IsNullOrWhiteSpace(keep.Site) && !string.IsNullOrWhiteSpace(other.Site)) keep.Site = other.Site;
        if (string.IsNullOrWhiteSpace(keep.App) && !string.IsNullOrWhiteSpace(other.App)) keep.App = other.App;
        if (string.IsNullOrWhiteSpace(keep.Host) && !string.IsNullOrWhiteSpace(other.Host)) keep.Host = other.Host;
        keep.Draft = keep.SeenCount < 2;
    }

    // ---------------------------------------------------------------------
    // Reading / clearing
    // ---------------------------------------------------------------------

    public IReadOnlyList<SkillRecord> ReadSkills()
    {
        _gate.Wait();
        try
        {
            return LoadSkillsList().Select(x => x.Record).Take(MaxSkills).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<ReflectionRecord> ReadReflections()
    {
        _gate.Wait();
        try
        {
            return LoadReflectionsList().Select(x => x.Record).Take(MaxReflections).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Clear()
    {
        _gate.Wait();
        try
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }
            }
            catch (Exception ex)
            {
                Log($"[training] clear failed for {RootPath}: {ex.Message}");
                DeleteDirectoryContents(SkillsPath);
                DeleteDirectoryContents(ReflectionsPath);
            }

            EnsureFolders();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DeleteDirectoryContents(string folder)
    {
        DeleteDirectoryContentsRecursive(folder);
        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    DeleteFile(file);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[training] clear folder failed for {folder}: {ex.Message}");
        }
    }

    private void DeleteDirectoryContentsRecursive(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var dir in Directory.EnumerateDirectories(folder).ToList())
            {
                DeleteDirectoryContentsRecursive(dir);
                try { Directory.Delete(dir, recursive: false); } catch { }
            }

            foreach (var file in Directory.EnumerateFiles(folder).ToList())
            {
                DeleteFile(file);
            }
        }
        catch (Exception ex)
        {
            Log($"[training] clear subfolder failed for {folder}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------------
    // File I/O: bounded reads, atomic writes, safe deletion
    // ---------------------------------------------------------------------

    private List<Loaded<SkillRecord>> LoadSkillsList()
    {
        var loaded = LoadFolder<SkillRecord>(SkillsPath, MaxSkills * 10, r => !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.IntentKey));
        foreach (var item in loaded) NormalizeSkill(item.Record);
        return loaded;
    }

    private List<Loaded<ReflectionRecord>> LoadReflectionsList()
    {
        var loaded = LoadFolder<ReflectionRecord>(ReflectionsPath, MaxReflections * 10, r => !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.IntentKey));
        foreach (var item in loaded) NormalizeReflection(item.Record);
        return loaded;
    }

    private List<Loaded<T>> LoadFolder<T>(string folder, int maxCount, Func<T, bool> isValid) where T : class
    {
        EnsureFolders();
        var list = new List<Loaded<T>>();
        string[] files;
        try
        {
            if (!Directory.Exists(folder)) return list;
            files = Directory.EnumerateFiles(folder)
                .Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            Log($"[training] could not enumerate {folder}: {ex.Message}");
            return list;
        }

        foreach (var file in files)
        {
            if (list.Count >= maxCount) break;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                if (info.Length > MaxFileBytes)
                {
                    Log($"[training] skipped oversize file {Path.GetFileName(file)}");
                    continue;
                }

                var text = File.ReadAllText(file, Encoding.UTF8);
                var record = JsonSerializer.Deserialize<T>(text, JsonOptions);
                if (record is null || !isValid(record))
                {
                    Log($"[training] skipped invalid file {Path.GetFileName(file)}");
                    continue;
                }

                list.Add(new Loaded<T>(record, file));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException)
            {
                Log($"[training] skipped unreadable file {Path.GetFileName(file)}: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log($"[training] skipped file {Path.GetFileName(file)}: {ex.Message}");
            }
        }

        return list;
    }

    private static bool WriteRecordAtPath<T>(string path, T record)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(record, JsonOptions);
        }
        catch
        {
            return false;
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > MaxFileBytes) return false;

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // Best effort temp cleanup.
            }

            return false;
        }
    }

    private void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log($"[training] could not delete {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static string NewPath(string folder, string id)
    {
        var safe = new StringBuilder();
        foreach (var c in id.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') safe.Append(c);
            else if (c is '.' or ' ') safe.Append('-');
        }

        var name = safe.ToString().Trim('-', '.');
        if (name.Length > 80) name = name[..80];
        if (name.Length == 0) name = "record-" + Guid.NewGuid().ToString("N");
        return Path.Combine(folder, name + ".json");
    }

    private void TrimSkillsToCap(List<Loaded<SkillRecord>> skills, SkillRecord keep)
    {
        while (skills.Count > MaxSkills)
        {
            var victim = skills
                .Where(x => !ReferenceEquals(x.Record, keep))
                .OrderBy(x => x.Record.SuccessCount)
                .ThenBy(x => x.Record.LastUsedUtc)
                .ThenBy(x => x.Record.LastVerifiedUtc)
                .FirstOrDefault();
            if (victim is null) break;
            DeleteFile(victim.Path);
            skills.Remove(victim);
        }
    }

    // ---------------------------------------------------------------------
    // Sanitizers / normalization
    // ---------------------------------------------------------------------

    private static void NormalizeSkill(SkillRecord record)
    {
        record.Id = Clean(record.Id, 120);
        record.IntentKey = Slug(record.IntentKey, 140);
        record.TemplateKey = NormalizeTemplateKey(record.TemplateKey);
        if (record.TemplateVersion <= 0) record.TemplateVersion = CurrentTemplateVersion;
        record.Title = Clean(record.Title, 200);
        record.Tags = CleanList(record.Tags, MaxSkillTags, 60);
        record.IntentPattern = Clean(record.IntentPattern, 200);
        record.ExampleRequests = CleanList(record.ExampleRequests, MaxSkillExamples, 200);
        record.Site = Clean(record.Site, 120);
        record.Host = Clean(record.Host, 120);
        record.App = Clean(record.App, 120);
        record.Environment = Clean(record.Environment, 200);
        record.Preconditions = CleanList(record.Preconditions, 12, 200);
        record.Slots = SanitizeSlots(record.Slots);
        record.Steps = SanitizeSteps(record.Steps);
        record.ActionSteps = SanitizeActionSteps(record.ActionSteps, record.Slots);
        record.Verifier = CleanList(record.Verifier, 10, 200);
        record.Gotchas = CleanList(record.Gotchas, MaxSkillGotchas, 240);
        record.SourceEvidence = CleanEvidence(record.SourceEvidence);
        record.SuccessCount = Math.Max(record.SuccessCount, 0);
        record.FailureCount = Math.Max(record.FailureCount, 0);
    }

    private static void NormalizeReflection(ReflectionRecord record)
    {
        record.Id = Clean(record.Id, 120);
        record.IntentKey = Slug(record.IntentKey, 140);
        record.Site = Clean(record.Site, 120);
        record.App = Clean(record.App, 120);
        record.Host = Clean(record.Host, 120);
        record.Lesson = Clean(record.Lesson, 300);
        record.SeenCount = Math.Max(record.SeenCount, 0);
        record.Evidence = CleanEvidence(record.Evidence);
        record.Category = Clean(record.Category, 80);
        if (record.Confidence < 0) record.Confidence = 0;
        if (record.Confidence > 1) record.Confidence = 1;
        if (record.ExpiresUtc == default)
        {
            record.ExpiresUtc = record.CreatedUtc == default
                ? DateTime.MinValue
                : record.CreatedUtc.AddDays(DraftTtlDays);
        }

        record.Draft = record.SeenCount < 2;
    }

    private static List<SkillStep> SanitizeSteps(IEnumerable<SkillStep>? steps)
    {
        var result = new List<SkillStep>();
        if (steps is null) return result;
        foreach (var step in steps)
        {
            if (result.Count >= MaxSkillSteps) break;
            if (step is null) continue;
            var tool = Clean(step.Tool, 80);
            var label = CleanNoCoords(step.VisibleLabel, 160);
            var expected = CleanNoCoords(step.ExpectedState, 200);
            if (tool.Length == 0 && label.Length == 0 && expected.Length == 0) continue;
            result.Add(new SkillStep { Tool = tool, VisibleLabel = label, ExpectedState = expected });
        }

        return result;
    }

    private static List<string> CleanList(IEnumerable<string>? items, int maxItems, int maxLen)
    {
        var result = new List<string>();
        if (items is null) return result;
        foreach (var item in items)
        {
            if (result.Count >= maxItems) break;
            var clean = Clean(item, maxLen);
            if (clean.Length == 0) continue;
            if (result.Any(existing => string.Equals(existing, clean, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(clean);
        }

        return result;
    }

    private static string Clean(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, maxLen));
        var lastSpace = false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }

                continue;
            }

            sb.Append(ch);
            lastSpace = false;
            if (sb.Length >= maxLen) break;
        }

        var text = sb.ToString().Trim();
        if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text = text[..^1];
        return text;
    }

    private static string CleanNoCoords(string? value, int maxLen)
    {
        var text = Clean(value, maxLen + 60);
        if (text.Length == 0) return "";
        text = CoordPair.Replace(text, " ");
        text = CoordAxis.Replace(text, " ");
        text = CoordWords.Replace(text, " ");
        return Clean(text, maxLen);
    }

    private static string SanitizeGotcha(string? value) => Clean(value, 240);

    private static string CleanEvidence(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var kept = new List<string>();
        foreach (var rawLine in value.Replace('\r', '\n').Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.Contains("data:image", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("screenshot", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("base64,", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            kept.Add(line);
        }

        return Clean(string.Join("; ", kept), 500);
    }

    private static bool SameIntent(string? left, string? right) =>
        Slug(left, 140).Equals(Slug(right, 140), StringComparison.OrdinalIgnoreCase);

    public static bool IsGenericCandidatePlaybook(SkillRecord? skill)
    {
        if (skill is null) return false;
        return CanonicalTemplateKey(skill.TemplateKey).Equals(GenericCandidatePlaybookCanonical, StringComparison.OrdinalIgnoreCase) ||
               CanonicalTemplateKey(skill.IntentKey).Equals(GenericCandidatePlaybookCanonical, StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasCandidateLoopCues(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = Regex.Replace(text.ToLowerInvariant().Replace('-', ' ').Replace('_', ' '), @"[^\p{L}\p{Nd}\s]+", " ");
        normalized = System.Text.RegularExpressions.Regex.Replace(normalized, @"\s+", " ").Trim();
        var padded = " " + normalized + " ";
        return padded.Contains(" from my list ", StringComparison.Ordinal) ||
               padded.Contains(" from my bookmarks ", StringComparison.Ordinal) ||
               padded.Contains(" my list ", StringComparison.Ordinal) ||
               padded.Contains(" my bookmarks ", StringComparison.Ordinal) ||
               padded.Contains(" from the list ", StringComparison.Ordinal) ||
               padded.Contains(" from list ", StringComparison.Ordinal) ||
               padded.Contains(" options ", StringComparison.Ordinal) ||
               padded.Contains(" option ", StringComparison.Ordinal) ||
               padded.Contains(" alternative ", StringComparison.Ordinal) ||
               padded.Contains(" alternative", StringComparison.Ordinal) ||
               padded.Contains(" try each ", StringComparison.Ordinal) ||
               padded.Contains(" one by one ", StringComparison.Ordinal) ||
               padded.Contains(" if not ", StringComparison.Ordinal) ||
               padded.Contains(" candidates ", StringComparison.Ordinal) ||
               padded.Contains(" fallback ", StringComparison.Ordinal) ||
               padded.Contains(" bookmark list ", StringComparison.Ordinal) ||
               padded.Contains(" bookmarks list ", StringComparison.Ordinal) ||
               padded.Contains(" from my bookmark ", StringComparison.Ordinal) ||
               padded.Contains(" from bookmarks ", StringComparison.Ordinal) ||
               padded.Contains(" saved sites ", StringComparison.Ordinal) ||
               padded.Contains(" one at a time ", StringComparison.Ordinal) ||
               padded.Contains(" next site ", StringComparison.Ordinal) ||
               padded.Contains(" next sites ", StringComparison.Ordinal) ||
               padded.Contains(" each site ", StringComparison.Ordinal) ||
               padded.Contains(" try next ", StringComparison.Ordinal) ||
               padded.Contains(" search and play ", StringComparison.Ordinal);
    }

    public static bool HasBookmarkSiteCues(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = Regex.Replace(text.ToLowerInvariant().Replace('-', ' ').Replace('_', ' '), @"[^\p{L}\p{Nd}\s]+", " ");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
        var padded = " " + normalized + " ";
        return padded.Contains(" bookmark site ", StringComparison.Ordinal) ||
               padded.Contains(" bookmark sites ", StringComparison.Ordinal) ||
               padded.Contains(" bookmark list ", StringComparison.Ordinal) ||
               padded.Contains(" bookmarks list ", StringComparison.Ordinal) ||
               padded.Contains(" from my bookmarks ", StringComparison.Ordinal) ||
               padded.Contains(" from bookmarks ", StringComparison.Ordinal) ||
               padded.Contains(" saved sites ", StringComparison.Ordinal) ||
               padded.Contains(" bookmark folder ", StringComparison.Ordinal) ||
               padded.Contains(" bookmarked site ", StringComparison.Ordinal) ||
               padded.Contains(" bookmarked sites ", StringComparison.Ordinal);
    }

    private static List<string> Tokenize(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in TokenRegex.Matches(text.ToLowerInvariant()))
        {
            var token = match.Value;
            if (token.Length < 2 || StopWords.Contains(token)) continue;
            if (!seen.Add(token)) continue;
            result.Add(token);
        }

        return result;
    }

    private static string NormalizeLesson(string? lesson)
    {
        var tokens = Tokenize(lesson);
        return string.Join(" ", tokens);
    }

    private static bool LessonsOverlap(string? left, string? right)
    {
        var a = NormalizeLesson(left);
        var b = NormalizeLesson(right);
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        if (a.Length >= 20 && b.Length >= 20 &&
            (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)))
        {
            return true;
        }

        var setA = new HashSet<string>(a.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        var setB = new HashSet<string>(b.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        if (setA.Count == 0 || setB.Count == 0) return false;
        var intersection = setA.Count(setB.Contains);
        var union = setA.Count + setB.Count - intersection;
        return union > 0 && (double)intersection / union >= 0.8;
    }
}
