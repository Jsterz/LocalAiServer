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

/// <summary>A verified, reusable procedure for one normalized intent key.</summary>
public sealed class SkillRecord
{
    public string Id { get; set; } = "";
    public string IntentKey { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public string IntentPattern { get; set; } = "";
    public List<string> ExampleRequests { get; set; } = new();
    public string Site { get; set; } = "";
    public string Host { get; set; } = "";
    public string App { get; set; } = "";
    public string Environment { get; set; } = "";
    public List<string> Preconditions { get; set; } = new();
    public List<SkillStep> Steps { get; set; } = new();
    public List<string> Verifier { get; set; } = new();
    public List<string> Gotchas { get; set; } = new();
    public int SuccessCount { get; set; }
    public int FailureCount { get; set; }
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
    public string Site { get; set; } = "";
    public string Host { get; set; } = "";
    public string App { get; set; } = "";
    public string Title { get; set; } = "";
    public string TaskPattern { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public List<string> ExampleRequests { get; set; } = new();
    public List<string> Preconditions { get; set; } = new();
    public List<SkillStep> Steps { get; set; } = new();
    public List<string> Verifier { get; set; } = new();
    public List<string> Gotchas { get; set; } = new();
    public string Gotcha { get; set; } = "";
    public string Lesson { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string FailureMessage { get; set; } = "";
    public string Category { get; set; } = "";
    public string Environment { get; set; } = "";
    public string SourceEvidence { get; set; } = "";
}

public sealed record OutcomeResult(SkillRecord? Skill, ReflectionRecord? Reflection, bool Ignored);

public sealed record TrainingInjection(SkillRecord? PrimarySkill, IReadOnlyList<ReflectionRecord> Reflections, string Text)
{
    public bool HasInjection => PrimarySkill is not null || Reflections.Count > 0;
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
    private const string LegacySkillsFolderName = "skills";
    private const string LegacyReflectionsFolderName = "reflections";
    private const int MaxSkillSteps = 30;
    private const int MaxSkillTags = 20;
    private const int MaxSkillGotchas = 20;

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
            var intentKey = ResolveIntentKey(outcome);
            if (intentKey.Length == 0) return new OutcomeResult(null, null, true);

            return outcome.Kind == OutcomeKind.VerifiedSuccess
                ? HandleSuccess(outcome, intentKey, now)
                : HandleFailure(outcome, intentKey, now);
        }
        finally
        {
            _gate.Release();
        }
    }

    private OutcomeResult HandleSuccess(TaskOutcome outcome, string intentKey, DateTime now)
    {
        var skills = LoadSkillsList();
        var matches = skills
            .Where(x => SameIntent(x.Record.IntentKey, intentKey))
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
        if (title.Length == 0) title = intentKey;

        var steps = SanitizeSteps(outcome.Steps);
        var preconditions = CleanList(outcome.Preconditions, 12, 200);
        var verifier = CleanList(outcome.Verifier, 10, 200);
        var tags = CleanList(outcome.Tags, MaxSkillTags, 60);
        var examples = CleanList(outcome.ExampleRequests, 10, 200);
        var newGotchas = CleanList(outcome.Gotchas, MaxSkillGotchas, 240);
        var note = SanitizeGotcha(outcome.Gotcha);
        if (note.Length > 0) newGotchas.Insert(0, note);
        var evidence = CleanEvidence(!string.IsNullOrWhiteSpace(outcome.SourceEvidence) ? outcome.SourceEvidence : outcome.Evidence);

        SkillRecord skill;
        string path;
        if (primary is null)
        {
            skill = new SkillRecord
            {
                Id = "skill-" + Guid.NewGuid().ToString("N"),
                IntentKey = intentKey,
                Title = title,
                Tags = tags,
                IntentPattern = Clean(outcome.TaskPattern, 200),
                ExampleRequests = examples,
                Site = Clean(outcome.Site, 120),
                Host = Clean(outcome.Host, 120),
                App = Clean(outcome.App, 120),
                Environment = Clean(outcome.Environment, 200),
                Preconditions = preconditions,
                Steps = steps,
                Verifier = verifier,
                Gotchas = CleanList(newGotchas, MaxSkillGotchas, 240),
                SuccessCount = 1,
                FailureCount = 0,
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
            if (outcome.Site?.Trim().Length > 0) skill.Site = Clean(outcome.Site, 120);
            if (outcome.Host?.Trim().Length > 0) skill.Host = Clean(outcome.Host, 120);
            if (outcome.App?.Trim().Length > 0) skill.App = Clean(outcome.App, 120);
            var environment = Clean(outcome.Environment, 200);
            if (environment.Length > 0) skill.Environment = environment;
            if (tags.Count > 0) skill.Tags = CleanList(skill.Tags.Concat(tags), MaxSkillTags, 60);
            if (examples.Count > 0) skill.ExampleRequests = CleanList(skill.ExampleRequests.Concat(examples), 10, 200);
            if (preconditions.Count > 0) skill.Preconditions = preconditions;
            if (steps.Count > 0) skill.Steps = steps;
            if (verifier.Count > 0) skill.Verifier = verifier;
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
        foreach (var reflection in reflections.Where(r => SameIntent(r.Record.IntentKey, intentKey)))
        {
            DeleteFile(reflection.Path);
        }

        return new OutcomeResult(skill, null, false);
    }

    private OutcomeResult HandleFailure(TaskOutcome outcome, string intentKey, DateTime now)
    {
        if (IsNoise(outcome)) return new OutcomeResult(null, null, true);

        var lesson = Clean(outcome.Lesson, 300);
        if (lesson.Length == 0) return new OutcomeResult(null, null, true);

        // A verified skill beats a reflection: record the failure on the skill instead.
        var skills = LoadSkillsList();
        var skill = skills
            .Where(x => SameIntent(x.Record.IntentKey, intentKey))
            .OrderByDescending(x => x.Record.SuccessCount)
            .FirstOrDefault();
        if (skill is not null)
        {
            skill.Record.FailureCount = Math.Max(skill.Record.FailureCount, 0) + 1;
            skill.Record.LastUsedUtc = now;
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
            var ranked = new List<(SkillRecord Skill, int Score)>();
            foreach (var skill in skills)
            {
                var (score, strong) = ScoreSkill(skill, combined, tokens);
                if (strong && score > 0) ranked.Add((skill, score));
            }

            return ranked
                .OrderByDescending(x => x.Score)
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
            var rankedSkills = new List<(SkillRecord Skill, int Score)>();
            foreach (var skill in skills)
            {
                var (score, strong) = ScoreSkill(skill, combined, tokens);
                if (strong && score > 0) rankedSkills.Add((skill, score));
            }

            var bestSkill = rankedSkills
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Skill.SuccessCount)
                .ThenByDescending(x => x.Skill.LastVerifiedUtc)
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

            if (bestSkill is null && pickedReflections.Count == 0) return EmptyInjection();

            var text = BuildInjectionText(bestSkill, pickedReflections);
            if (text.Length == 0) return EmptyInjection();
            return new TrainingInjection(bestSkill, pickedReflections, text);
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

    private static (int Score, bool Strong) ScoreSkill(SkillRecord skill, string combined, List<string> queryTokens)
    {
        var parts = new List<string?> { skill.IntentKey, skill.Title, skill.IntentPattern, skill.Site, skill.Host, skill.App };
        parts.AddRange(skill.Tags ?? new List<string>());
        parts.AddRange(skill.ExampleRequests ?? new List<string>());
        var metaText = Clean(string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))), 4000).ToLowerInvariant();
        var metaTokens = new HashSet<string>(Tokenize(metaText));
        var phrase = combined.ToLowerInvariant();

        // A skill matches only when the request shares at least one distinctive word
        // (not just generic verbs like play/open/my/playlist). Without this, "play my
        // disney playlist" matched the anime-playlist skill through play/my/playlist and
        // injected the wrong recipe. Phrase containment is likewise gated so a generic
        // prefix cannot match a longer stored example/title.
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
        var strong = phraseStrong ||
                     (matched >= 2 && distinctiveMatched >= 1) ||
                     (matched == 1 && queryTokens.Count == 1 && matchedTokenInMeta && distinctiveMatched >= 1);
        return (score, strong);
    }

    private static (int Score, bool Strong) ScoreReflection(ReflectionRecord reflection, string combined, List<string> queryTokens)
    {
        var parts = new List<string?> { reflection.IntentKey, reflection.Lesson, reflection.Site, reflection.App, reflection.Host, reflection.Category };
        var metaText = Clean(string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))), 2000).ToLowerInvariant();
        var metaTokens = new HashSet<string>(Tokenize(metaText));
        var phrase = combined.ToLowerInvariant();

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

    private static string BuildInjectionText(SkillRecord? skill, List<ReflectionRecord> reflections)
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

        if (skill is not null)
        {
            Append($"Skill: {skill.Title} [{skill.IntentKey}]");
            if (skill.Preconditions.Count > 0)
            {
                Append("Preconditions: " + string.Join("; ", skill.Preconditions));
            }

            for (var i = 0; i < skill.Steps.Count; i++)
            {
                var step = skill.Steps[i];
                var label = step.VisibleLabel.Length > 0 ? step.VisibleLabel : "-";
                var expected = step.ExpectedState.Length > 0 ? step.ExpectedState : "-";
                Append($"{i + 1}. {step.Tool}: {label} -> {expected}");
            }

            if (skill.Verifier.Count > 0) Append("Verify: " + string.Join("; ", skill.Verifier));
            if (skill.Gotchas.Count > 0) Append("Gotchas: " + string.Join("; ", skill.Gotchas));
        }

        foreach (var reflection in reflections)
        {
            Append($"Reflection: {reflection.Lesson}");
        }

        var result = sb.ToString().Trim();
        if (result.Length > MaxInjectedChars) result = result[..MaxInjectedChars];
        if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result = result[..^1];
        return result;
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
        record.Title = Clean(record.Title, 200);
        record.Tags = CleanList(record.Tags, MaxSkillTags, 60);
        record.IntentPattern = Clean(record.IntentPattern, 200);
        record.ExampleRequests = CleanList(record.ExampleRequests, 10, 200);
        record.Site = Clean(record.Site, 120);
        record.Host = Clean(record.Host, 120);
        record.App = Clean(record.App, 120);
        record.Environment = Clean(record.Environment, 200);
        record.Preconditions = CleanList(record.Preconditions, 12, 200);
        record.Steps = SanitizeSteps(record.Steps);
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
