using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LocalAiServer.Services;

/// <summary>Bounded limits for <see cref="LogCondenser"/>.</summary>
internal sealed class LogCondenserOptions
{
    /// <summary>Maximum length of any emitted line (including its truncation marker).</summary>
    public int MaxLineLength { get; init; } = 512;
}

/// <summary>
/// Pure, deterministic log condenser: normalizes lines, collapses noisy progress families,
/// compacts successful action diagnostics, counts repeated warnings and coalesces consecutive
/// similar status lines, while keeping every critical line category intact. No WPF dependencies.
/// </summary>
internal sealed class LogCondenser
{
    private static readonly Regex AnsiRegex = new(
        @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])",
        RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(@"[ ]{2,}", RegexOptions.Compiled);
    private static readonly Regex TimestampRegex = new(@"^\d+(?:\.\d+){3}\s+[IEW]\s+", RegexOptions.Compiled);
    private static readonly Regex TimestampLevelWRegex = new(@"^\d+(?:\.\d+){3}\s+W\s", RegexOptions.Compiled);
    private static readonly Regex NumberRegex = new(@"\d+(?:\.\d+)?", RegexOptions.Compiled);
    private static readonly Regex ErrorishRegex = new(@"\b(?:error|exception|failed|refused)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LoadingModelRegex = new(
        @"^\[app\]\s+Loading model(?:…|\.\.\.)\s*\d+\s*%\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ServerLiveRegex = new(@"^\[server\]\s+live\b", RegexOptions.Compiled);

    private static readonly Regex FamilyCountRegex = new(
        @"^\[(?<family>health|updates)\]\s+(?<label>.*?)\s*(?<cur>\d+)\s*/\s*(?<total>\d+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FamilyPercentRegex = new(
        @"^\[(?<family>health|updates)\]\s+(?<label>.*?)\s*(?<cur>\d+)\s*%\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FamilyExclusionRegex = new(
        @"\b(?:failed|error|errors|complete|completed|removed|updated|postponed|available|installed|installing|uninstalled|uninstalling|in progress|up to date|restarting|stopping|broken)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DiagRegex = new(
        @"^\[app\]\s+(?<tool>[A-Za-z_][A-Za-z0-9_]*)\s+result:\s*(?<rest>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex FieldRegex = new(@"(?<key>[A-Za-z_][A-Za-z0-9_]*)=(?<value>\S+)", RegexOptions.Compiled);

    private static readonly Regex CriticalRegex = new(
        @"\b(?:error|errors|exception|failed|failure|refused|refusing|guard|guarded|denied|declined|deny" +
        @"|task (?:failed|outcome|complete|finished)|continuation|training:|training folder|plan|server (?:is ready|started|starting|stopped|stopping|ready|start|stop)" +
        @"|port \d+|max context|up to date|update check|update postponed|update failed|updated in|updated download" +
        @"|health check|removed broken|check failed|confirm(?:ation|ed)?|approved|export(?:ed)?|macro" +
        @"|could not|cannot|timed out|timeout|launching)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed class FamilyState
    {
        public string Family = "";
        public string Label = "";
        public string LastText = "";
        public int Count;
        public bool Complete;
    }

    private readonly object _gate = new();
    private readonly LogCondenserOptions _options;
    private readonly Queue<string> _ready = new();
    private readonly Dictionary<string, FamilyState> _families = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastDiag = new(StringComparer.Ordinal);
    private bool _hasDiagHistory;
    private int _liveCount;
    private string? _warnKey;
    private string? _warnFirst;
    private int _warnCount;
    private string? _coalesceKey;
    private int _coalesceCount;

    public LogCondenser() : this(new LogCondenserOptions())
    {
    }

    internal LogCondenser(LogCondenserOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Condenses one raw log line; returns the next ready output line or null when suppressed.</summary>
    public string? Process(string line)
    {
        lock (_gate)
        {
            return ProcessCore(line);
        }
    }

    /// <summary>Flushes pending repeat/progress summaries and returns all remaining ready lines.</summary>
    public IReadOnlyList<string> Flush()
    {
        lock (_gate)
        {
            CloseFamilies(aborted: true);
            CloseLive();
            FlushWarn();
            FlushCoalesce();
            if (_ready.Count == 0) return Array.Empty<string>();
            var list = new List<string>(_ready);
            _ready.Clear();
            return list;
        }
    }

    /// <summary>Clears all pending state and queued output.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _ready.Clear();
            _families.Clear();
            _liveCount = 0;
            _warnKey = null;
            _warnFirst = null;
            _warnCount = 0;
            _coalesceKey = null;
            _coalesceCount = 0;
            _lastDiag.Clear();
            _hasDiagHistory = false;
        }
    }

    private string? ProcessCore(string line)
    {
        var normalized = Normalize(line);
        if (normalized.Length == 0)
        {
            CloseFamilies(aborted: true);
            CloseLive();
            FlushWarn();
            FlushCoalesce();
            return Dequeue();
        }

        if (LoadingModelRegex.IsMatch(normalized)) return Dequeue();

        if (TryGetFamilyProgress(normalized, out var family, out var label, out var lastText, out var complete))
        {
            CloseLive();
            FlushWarn();
            HandleFamilyProgress(family, label, lastText, complete);
            return Dequeue();
        }

        if (ServerLiveRegex.IsMatch(normalized))
        {
            CloseFamilies(aborted: true);
            FlushWarn();
            _liveCount++;
            return Dequeue();
        }

        CloseFamilies(aborted: true);
        CloseLive();

        if (IsWarningLine(normalized))
        {
            HandleWarning(normalized);
            return Dequeue();
        }

        FlushWarn();

        if (TryCompactDiagnostic(normalized, out var compacted))
        {
            RouteNonCritical(compacted);
            return Dequeue();
        }

        if (IsCriticalLine(normalized))
        {
            FlushCoalesce();
            AppendOutput(normalized);
            return Dequeue();
        }

        RouteNonCritical(normalized);
        return Dequeue();
    }

    private string? Dequeue() => _ready.Count > 0 ? _ready.Dequeue() : null;

    private static string Normalize(string? line)
    {
        if (string.IsNullOrEmpty(line)) return "";
        var s = AnsiRegex.Replace(line, string.Empty);
        s = s.Replace('\r', ' ').Replace('\t', ' ').Replace('\0', ' ');
        s = MultiSpaceRegex.Replace(s, " ");
        return s.Trim();
    }

    private static string PatternKey(string line)
    {
        var s = TimestampRegex.Replace(line, string.Empty);
        s = NumberRegex.Replace(s, "#");
        s = MultiSpaceRegex.Replace(s, " ");
        return s.Trim();
    }

    private static bool TryGetFamilyProgress(string line, out string family, out string label, out string lastText, out bool complete)
    {
        family = "";
        label = "";
        lastText = "";
        complete = false;
        if (!line.StartsWith("[health]", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("[updates]", StringComparison.OrdinalIgnoreCase)) return false;
        if (FamilyExclusionRegex.IsMatch(line)) return false;

        var m = FamilyCountRegex.Match(line);
        if (m.Success)
        {
            family = m.Groups["family"].Value.ToLowerInvariant();
            label = CleanLabel(m.Groups["label"].Value);
            var cur = int.Parse(m.Groups["cur"].Value, CultureInfo.InvariantCulture);
            var total = int.Parse(m.Groups["total"].Value, CultureInfo.InvariantCulture);
            if (label.Length == 0 || total <= 0) return false;
            lastText = $"{cur}/{total}";
            complete = cur >= total;
            return true;
        }

        m = FamilyPercentRegex.Match(line);
        if (m.Success)
        {
            family = m.Groups["family"].Value.ToLowerInvariant();
            label = CleanLabel(m.Groups["label"].Value);
            var cur = int.Parse(m.Groups["cur"].Value, CultureInfo.InvariantCulture);
            if (label.Length == 0) return false;
            lastText = $"{cur}%";
            complete = cur >= 100;
            return true;
        }

        return false;
    }

    private static string CleanLabel(string value) => value.Trim().TrimEnd('…', '.', ' ').Trim();

    private void HandleFamilyProgress(string family, string label, string lastText, bool complete)
    {
        if (_families.TryGetValue(family, out var existing) &&
            !string.Equals(existing.Label, label, StringComparison.Ordinal))
        {
            CloseFamily(family, aborted: true);
        }
        if (!_families.TryGetValue(family, out var state))
        {
            state = new FamilyState { Family = family, Label = label };
            _families[family] = state;
        }
        state.Count++;
        state.LastText = lastText;
        state.Complete = complete;
        if (complete) CloseFamily(family, aborted: false);
    }

    private void CloseFamilies(bool aborted)
    {
        if (_families.Count == 0) return;
        var keys = new List<string>(_families.Keys);
        keys.Sort(StringComparer.Ordinal);
        foreach (var key in keys) CloseFamily(key, aborted);
    }

    private void CloseFamily(string family, bool aborted)
    {
        if (!_families.Remove(family, out var st)) return;
        FlushCoalesce();
        string summary;
        if (aborted && !st.Complete && st.Count > 0)
            summary = $"[{st.Family}] {st.Label} … {st.Count} intermediate progress lines (last {st.LastText})";
        else if (st.Count > 1)
            summary = $"[{st.Family}] {st.Label} {st.LastText} ({st.Count} intermediate progress lines coalesced)";
        else
            summary = $"[{st.Family}] {st.Label} {st.LastText}";
        AppendOutput(summary);
    }

    private void CloseLive()
    {
        if (_liveCount == 0) return;
        var count = _liveCount;
        _liveCount = 0;
        FlushCoalesce();
        AppendOutput($"[server] live | {count} progress lines suppressed");
    }

    private static bool IsWarningLine(string line)
    {
        if (IsCriticalLine(line)) return false;
        return line.Contains("unused tensor", StringComparison.OrdinalIgnoreCase)
            || TimestampLevelWRegex.IsMatch(line)
            || line.StartsWith("warning", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("[warn]", StringComparison.OrdinalIgnoreCase)
            || line.Contains(" warning", StringComparison.OrdinalIgnoreCase);
    }

    private static string WarningPatternKey(string line)
    {
        if (line.Contains("unused tensor", StringComparison.OrdinalIgnoreCase)) return "model has unused tensor";
        return PatternKey(line);
    }

    private void HandleWarning(string line)
    {
        var key = WarningPatternKey(line);
        if (_warnCount > 0 && string.Equals(key, _warnKey, StringComparison.Ordinal))
        {
            _warnCount++;
            return;
        }
        FlushWarn();
        _warnKey = key;
        _warnFirst = line;
        _warnCount = 1;
    }

    private void FlushWarn()
    {
        if (_warnCount == 0) return;
        var first = _warnFirst ?? "";
        var count = _warnCount;
        _warnKey = null;
        _warnFirst = null;
        _warnCount = 0;
        FlushCoalesce();
        AppendOutput(count > 1 ? $"{first} … repeated {count}x" : first);
    }

    private bool TryCompactDiagnostic(string line, out string compacted)
    {
        compacted = line;
        var m = DiagRegex.Match(line);
        if (!m.Success) return false;
        var rest = m.Groups["rest"].Value;
        if (rest.IndexOf("Refused", StringComparison.OrdinalIgnoreCase) >= 0 ||
            rest.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0 ||
            rest.IndexOf("refusal", StringComparison.OrdinalIgnoreCase) >= 0 ||
            rest.IndexOf("guard", StringComparison.OrdinalIgnoreCase) >= 0)
            return false;
        if (FieldRegex.Replace(rest, "").Trim().Length > 0) return false;

        var matches = FieldRegex.Matches(rest);
        if (matches.Count == 0) return false;

        var kept = new List<string>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match f in matches)
        {
            var key = f.Groups["key"].Value;
            var val = f.Groups["value"].Value;
            seen[key] = val;
            var isTarget = key is "target_hwnd" or "task_tab" or "task_epoch" or "task_owned";
            var changed = !_hasDiagHistory || !_lastDiag.TryGetValue(key, out var prev) ||
                          !string.Equals(prev, val, StringComparison.Ordinal);
            if (isTarget)
            {
                if (changed) kept.Add($"{key}={val}");
            }
            else if (val != "-" && changed)
            {
                kept.Add($"{key}={val}");
            }
        }
        foreach (var kv in seen) _lastDiag[kv.Key] = kv.Value;
        _hasDiagHistory = true;

        var tool = m.Groups["tool"].Value;
        compacted = $"[app] {tool} result: " + (kept.Count > 0 ? string.Join(' ', kept) : "ok (unchanged)");
        return true;
    }

    private static bool IsCriticalLine(string line)
    {
        if (line.StartsWith("[server] ", StringComparison.OrdinalIgnoreCase)) return true;
        if (line.StartsWith("[plan]", StringComparison.OrdinalIgnoreCase)) return true;
        return CriticalRegex.IsMatch(line);
    }

    private void RouteNonCritical(string line)
    {
        var key = PatternKey(line);
        if (_coalesceKey is not null && string.Equals(key, _coalesceKey, StringComparison.Ordinal))
        {
            _coalesceCount++;
            return;
        }
        FlushCoalesce();
        AppendOutput(line);
        _coalesceKey = key;
        _coalesceCount = 0;
    }

    private void FlushCoalesce()
    {
        if (_coalesceCount > 0)
        {
            var count = _coalesceCount;
            _coalesceKey = null;
            _coalesceCount = 0;
            AppendOutput($"    ... ({count} similar lines suppressed)");
            return;
        }
        _coalesceKey = null;
    }

    private void AppendOutput(string line) => _ready.Enqueue(ApplyLineCap(line));

    private string ApplyLineCap(string line)
    {
        var max = Math.Max(32, _options.MaxLineLength);
        if (line.Length <= max) return line;

        var keepTail = ErrorishRegex.IsMatch(line);
        var removed = line.Length - max + 24;
        var head = max;
        var tail = 0;
        var marker = "";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            marker = $"…[truncated {removed}]";
            var avail = max - marker.Length;
            if (avail < 8)
            {
                head = Math.Min(max, line.Length);
                tail = 0;
                removed = line.Length - head;
                break;
            }
            head = keepTail ? (int)(avail * 0.65) : avail;
            tail = keepTail ? avail - head : 0;
            var newRemoved = line.Length - head - tail;
            if (newRemoved == removed) break;
            removed = newRemoved;
        }
        marker = $"…[truncated {removed}]";
        var total = head + tail + marker.Length;
        if (total > max)
        {
            var over = total - max;
            if (tail >= over) tail -= over;
            else
            {
                over -= tail;
                tail = 0;
                head = Math.Max(0, head - over);
            }
        }
        if (tail > 0 && head + tail < line.Length)
            return line[..head] + marker + line[^tail..];
        return head >= line.Length ? line : line[..head] + marker;
    }
}
