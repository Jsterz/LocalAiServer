using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace LocalAiServer.Services;

/// <summary>
/// Reference material from the user's Resources folder (manuals, notes, documents).
/// Only file metadata (path, size, timestamp) is indexed; contents are read one file
/// at a time on demand so the folder is never preloaded into memory. At most four
/// recent extractions are kept in a bounded cache (<see cref="ExtractTextCachedAsync"/>)
/// so one conversation parses each file once. The model is
/// steered to check this material first: a short index notice and the best matching
/// excerpt are injected into each chat request (<see cref="BuildPromptContextAsync"/>),
/// and the search/read tools (<see cref="SearchAsync"/>/<see cref="ReadAsync"/>) let it
/// dig deeper. Read-only, and only ever reads inside the configured Resources folder.
/// </summary>
public sealed class ResourceStore
{
    private const int MaxFiles = 500;
    private const long MaxFileBytes = 20 * 1024 * 1024;
    private const int MaxStoredCharsPerFile = 200_000;
    private const int MaxPromptContextChars = 8_000;
    private const int MaxSearchScanFiles = 40;
    private const int MaxSearchScanChars = 2_000_000;
    private const int MaxPromptScanFiles = 6;
    private const int MaxPromptScanChars = 800_000;
    private const int MaxReadChunkChars = 8_000;
    private const int MaxEchoChars = 200;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml",
        ".ini", ".log", ".html", ".htm", ".cs", ".ps1", ".bat", ".rtf", ".tex"
    };

    private static readonly string[] StopWords =
    [
        "the", "and", "for", "are", "but", "not", "you", "all", "can", "was", "one",
        "our", "out", "how", "what", "when", "where", "which", "with", "this", "that",
        "from", "have", "has", "had", "will", "would", "there", "their", "about",
        "into", "does", "tell", "give", "show", "want", "need", "please", "using",
        "set", "step", "steps", "brand", "new", "user", "manual", "guide"
    ];

    /// <summary>Vocabulary bridges: manuals often use different words than the question.</summary>
    private static readonly Dictionary<string, string[]> Synonyms = new()
    {
        ["online"] = ["network", "internet", "connection", "connect"],
        ["offline"] = ["network", "internet", "connection"],
        ["connect"] = ["network", "internet", "online", "connection"],
        ["connected"] = ["network", "internet", "online", "connection"],
        ["connectivity"] = ["network", "internet", "online", "connection"],
        ["connection"] = ["network", "internet", "connect", "online"],
        ["setup"] = ["config", "setting", "settings", "configure", "configuration"],
        ["configure"] = ["setup", "config", "setting", "settings", "configuration"],
        ["configuration"] = ["config", "setup", "setting", "settings"],
        ["fix"] = ["troubleshoot", "fault", "issue", "error", "reset", "restart"],
        ["problem"] = ["fault", "issue", "error", "troubleshoot"]
    };

    public sealed record ResourceDocument(string RelativePath, long SizeBytes, long ModifiedUtcTicks);

    // One immutable snapshot is published by a single reference assignment, so readers
    // never see a folder paired with another snapshot's documents/signature.
    private sealed record StoreSnapshot(IReadOnlyList<ResourceDocument> Documents, string? Folder, string? Signature);

    /// <summary>
    /// One metadata scan of a folder: the indexed documents, the signature describing that
    /// same eligible set, and how many entries were unsupported or oversize. Shared by the
    /// reload and change-check paths so both always agree.
    /// </summary>
    private sealed record ResourceScan(IReadOnlyList<ResourceDocument> Documents, string Signature, int Skipped);

    /// <summary>
    /// Extraction cache key: a document's indexed identity (relative path, size, modified
    /// ticks) plus the folder it was indexed from, so changed metadata misses and different
    /// folders or documents never share an entry.
    /// </summary>
    private sealed record ExtractionCacheKey(string Folder, string RelativePath, long SizeBytes, long ModifiedUtcTicks);

    /// <summary>One extraction cache entry: the full extraction stored under its key.</summary>
    private sealed record CachedExtraction(ExtractionCacheKey Key, ExtractedText Extraction);

    private volatile StoreSnapshot _snapshot = new([], null, null);
    private readonly SemaphoreSlim _reloadGate = new(1, 1);

    // The four-entry LRU over full extractions (see ExtractTextCachedAsync): lookup and
    // insertion are atomic and bounded; the lock is never held during file I/O.
    private const int MaxCachedExtractions = 4;
    private readonly object _cacheLock = new();
    private readonly Dictionary<ExtractionCacheKey, LinkedListNode<CachedExtraction>> _cacheIndex = new();
    private readonly LinkedList<CachedExtraction> _cacheLru = new();
    private int _extractionCount;

    public bool IsLoadedFor(string? folder)
    {
        if (folder is null) return false;
        var snapshot = _snapshot;
        return string.Equals(snapshot.Folder, folder, StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ResourceDocument> Documents => _snapshot.Documents;

    /// <summary>
    /// Actual extractions performed since construction, never counting cache hits:
    /// diagnostics and test assertions for the extraction cache.
    /// </summary>
    internal int ExtractionCount => _extractionCount;

    /// <summary>
    /// Indexes file metadata (path, size, timestamp) under <paramref name="folder"/>. File
    /// contents are NOT read here: they are read one file at a time on demand (search, read
    /// and the prompt context), so a growing folder never sits in memory.
    /// </summary>
    public async Task ReloadAsync(string folder, Action<string>? log = null)
    {
        // One reload at a time: concurrent reloads would otherwise interleave and
        // publish mismatched folder/signature/document snapshots.
        await _reloadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // One metadata scan (shared with the change check) produces the documents
            // and the signature from the same eligible set.
            var scan = ScanFolder(folder);

            // Whatever was collected is published in one assignment, and the extraction
            // cache is emptied with it: cached text belongs to the snapshot it was read under.
            _snapshot = new StoreSnapshot(scan.Documents, folder, scan.Signature);
            ClearExtractionCache();
            LogScanResult(scan, folder, log);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    /// <summary>
    /// Reloads only when the folder changed or its contents changed (file added,
    /// removed or modified), so emptying the folder takes effect on the next
    /// message without a server restart, falling back to generic knowledge. The
    /// folder is scanned once, off the caller thread; that scan both decides
    /// whether anything changed and supplies the data to publish.
    /// </summary>
    public async Task EnsureLoadedAsync(string folder, Action<string>? log = null)
    {
        // Capture the snapshot this call compares against, then scan once off the
        // caller thread: an unchanged folder keeps the published documents (and never
        // touches the gate), and a changed folder is enumerated only this once.
        var captured = _snapshot;
        var scan = await Task.Run(() => ScanFolder(folder)).ConfigureAwait(false);

        if (string.Equals(captured.Folder, folder, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(captured.Signature, scan.Signature, StringComparison.Ordinal))
        {
            return;
        }

        // The folder or its contents changed: take the gate only now, and publish under it.
        await _reloadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_snapshot, captured))
            {
                // Nothing else published while we scanned: the precomputed scan is still
                // the freshest view of the folder, so publish it without a second scan.
                _snapshot = new StoreSnapshot(scan.Documents, folder, scan.Signature);
                ClearExtractionCache();
                LogScanResult(scan, folder, log);
                return;
            }

            if (string.Equals(_snapshot.Folder, folder, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_snapshot.Signature, scan.Signature, StringComparison.Ordinal))
            {
                // Another reload already published this exact state; nothing left to do.
                return;
            }

            // Another reload published something newer: discard the stale scan and rescan
            // under the gate, so a stale scan can never overwrite a newer snapshot.
            var fresh = ScanFolder(folder);
            _snapshot = new StoreSnapshot(fresh.Documents, folder, fresh.Signature);
            ClearExtractionCache();
            LogScanResult(fresh, folder, log);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    /// <summary>
    /// One metadata scan of <paramref name="folder"/>: the first <see cref="MaxFiles"/>
    /// eligible documents (supported extension, at most <see cref="MaxFileBytes"/> bytes),
    /// deterministically ordered by relative path, plus the signature describing that same
    /// eligible set. Unsupported and oversize entries count as skipped and can never
    /// consume the document cap, so they cannot hide later valid documents. Missing
    /// folders and failed enumerations yield the same empty scan.
    /// </summary>
    private static ResourceScan ScanFolder(string folder)
    {
        var documents = new List<ResourceDocument>();
        var signature = new StringBuilder();
        var skipped = 0;

        // A missing folder is NOT created here (no default folders on startup or server
        // start): it simply yields no documents, reported by the caller's summary log.
        if (!Directory.Exists(folder))
        {
            return new ResourceScan(documents, signature.ToString(), skipped);
        }

        List<(string Relative, string FullPath)> entries;
        try
        {
            // Enumerate the whole folder first so a failure here yields the same empty
            // result as a missing folder instead of a half-written signature.
            var paths = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList();
            entries = new List<(string Relative, string FullPath)>(paths.Count);
            foreach (var path in paths)
            {
                try
                {
                    var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
                    if (IsTrainingPath(folder, path, relative)) continue;
                    entries.Add((relative, path));
                }
                catch
                {
                    // A name that cannot be relativized keeps the signature's stable
                    // "?" marker instead of aborting the whole scan.
                    if (signature.Length > 0) signature.Append(';');
                    signature.Append('?');
                    skipped++;
                }
            }
        }
        catch
        {
            // Enumeration itself failed: the same empty signature a missing folder
            // reports, so EnsureLoadedAsync does not loop on a random sentinel value.
            return new ResourceScan([], "", 0);
        }

        // Deterministic order by relative path: the same folder state always yields the
        // same scan, whatever order the filesystem happened to enumerate.
        entries.Sort((x, y) => string.Compare(x.Relative, y.Relative, StringComparison.OrdinalIgnoreCase));

        foreach (var (relative, fullPath) in entries)
        {
            // The cap counts eligible documents only; entries beyond it are not indexed.
            if (documents.Count >= MaxFiles) break;

            var extension = Path.GetExtension(relative);
            var supported = extension.ToLowerInvariant() switch
            {
                ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".html" or ".htm" => true,
                _ => TextExtensions.Contains(extension)
            };
            if (!supported)
            {
                skipped++;
                continue;
            }

            try
            {
                // Stat only: no contents are opened or read here.
                var info = new FileInfo(fullPath);
                var length = info.Length;
                var modifiedTicks = info.LastWriteTimeUtc.Ticks;

                if (length > MaxFileBytes)
                {
                    skipped++;
                    continue;
                }

                // The signature is built from the same stat as the document, so it always
                // describes the indexed set. Numbers go through StringBuilder.Append(long),
                // keeping the signature stable even under a culture with non-Latin digits.
                if (signature.Length > 0) signature.Append(';');
                signature.Append(relative).Append('|').Append(length).Append('|').Append(modifiedTicks);

                documents.Add(new ResourceDocument(relative, length, modifiedTicks));
            }
            catch
            {
                // A file that vanished or became unreadable between the enumeration and
                // the stat contributes a stable "?" marker and is skipped, so one
                // deletion cannot abort the scan or empty the index.
                if (signature.Length > 0) signature.Append(';');
                signature.Append('?');
                skipped++;
            }
        }

        return new ResourceScan(documents, signature.ToString(), skipped);
    }

    /// <summary>
    /// True when a file lives inside the configured Training folder or under a directory named
    /// "Training" inside the Resources root. Training is a separate root and must never be
    /// indexed as reference material, even when it sits under Resources.
    /// </summary>
    private static bool IsTrainingPath(string resourcesFolder, string fullPath, string relativePath)
    {
        foreach (var segment in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(segment, SettingsService.DefaultTrainingFolderName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        try
        {
            var training = SettingsService.CurrentTrainingFolder;
            if (string.IsNullOrWhiteSpace(training)) return false;
            var excluded = Path.GetFullPath(training);
            var excludedPrefix = excluded.EndsWith(Path.DirectorySeparatorChar)
                ? excluded
                : excluded + Path.DirectorySeparatorChar;
            return Path.GetFullPath(fullPath).StartsWith(excludedPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The per-folder summary the reload paths log; wording unchanged.</summary>
    private static void LogScanResult(ResourceScan scan, string folder, Action<string>? log)
    {
        if (log is null) return;

        var totalBytes = 0L;
        foreach (var document in scan.Documents) totalBytes += document.SizeBytes;
        var totalMb = totalBytes / (1024.0 * 1024.0);

        log(scan.Documents.Count == 0
            ? Directory.Exists(folder)
                ? $"[app] Resources: no readable reference files in {folder} (drop manuals/notes there; txt, md, pdf, docx supported)."
                : $"[app] Resources: folder {folder} does not exist (create it and drop manuals/notes there if wanted; txt, md, pdf, docx supported)."
            : $"[app] Resources: indexed {scan.Documents.Count} file(s) from {folder} ({totalMb:0.0} MB total, read on demand" +
              (scan.Skipped > 0 ? $", {scan.Skipped} skipped" : "") + "). The model checks this folder first.");
    }

    // ---------------------------------------------------------------------
    // Search / read (used by the model's resource tools and prompt injection)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Keyword search over the indexed folder; reads candidate files one at a time on
    /// demand (bounded, through the shared extraction cache) and returns ranked excerpts.
    /// </summary>
    public async Task<string> SearchAsync(string query, CancellationToken ct = default)
    {
        var snapshot = _snapshot;
        var documents = snapshot.Documents;
        if (documents.Count == 0)
        {
            return "No reference material is loaded. The Resources folder is empty or has no readable files.";
        }

        var folder = snapshot.Folder;
        var terms = Tokenize(query);
        var phrase = query.Trim().ToLowerInvariant();

        // Rank by file name first (cheap, metadata only), then scan a bounded number of
        // candidates one at a time, keeping only the best five and displaying the top three.
        var candidates = documents
            .Select(d => (Document: d, PathScore: ScorePath(d.RelativePath, terms, phrase)))
            .OrderByDescending(c => c.PathScore)
            .ThenBy(c => c.Document.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hits = new List<(string RelativePath, int Score, string Excerpt)>();
        var filesScanned = 0;
        long charsScanned = 0;

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (folder is null) break;
            if (filesScanned >= MaxSearchScanFiles) break;
            if (charsScanned >= MaxSearchScanChars) break;
            if (filesScanned >= 15 && hits.Count >= 3) break;

            var fullPath = ResolveFullPath(folder, candidate.Document);
            if (fullPath is null) continue;

            // Count the attempt first so corrupt/missing files still consume the budget.
            filesScanned++;
            string text;
            try
            {
                text = (await ExtractTextCachedAsync(folder, candidate.Document, fullPath, MaxStoredCharsPerFile, ct).ConfigureAwait(false)).Text;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }

            charsScanned += text.Length;
            if (string.IsNullOrWhiteSpace(text)) continue;

            var lower = text.ToLowerInvariant();
            var score = ScoreText(text, lower, terms, phrase);
            if (score > 0)
            {
                var excerpt = ExcerptAround(text, lower, terms, maxChars: 1200);
                hits.Add((candidate.Document.RelativePath, score, excerpt));
                hits = hits
                    .OrderByDescending(h => h.Score)
                    .ThenBy(h => h.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Take(5)
                    .ToList();
            }

            // The file's text/lower text go out of scope here; only the best five
            // excerpts are retained, so memory stays bounded however large the folder.
        }

        if (hits.Count == 0)
        {
            return $"No resources match \"{Echo(query)}\". Do not guess from the file titles; try search_resources with different keywords. Available resources:\n" + CatalogList(documents);
        }

        var builder = new StringBuilder();
        builder.AppendLine($"Reference material matching \"{Echo(query)}\" (from the Resources folder, checked first), most relevant first. Use only this excerpt text; call read_resource for more of a matching file:");
        foreach (var hit in hits.Take(3))
        {
            builder.AppendLine();
            builder.AppendLine($"--- {hit.RelativePath} ---");
            builder.AppendLine(hit.Excerpt);
        }

        return builder.ToString().Trim();
    }

    /// <summary>
    /// Reads one indexed resource by relative path (or file name) in chunks, serving each
    /// window from one cached full extraction, and tells the model which offset to use next.
    /// </summary>
    public async Task<string> ReadAsync(string path, int offset = 0, int maxChars = MaxReadChunkChars, CancellationToken ct = default)
    {
        var snapshot = _snapshot;
        var documents = snapshot.Documents;
        var folder = snapshot.Folder;
        var document = FindDocument(documents, path);
        var fullPath = document is null || folder is null ? null : ResolveFullPath(folder, document);
        if (document is null || fullPath is null)
        {
            return $"Resource \"{Echo(path)}\" not found. Available resources:\n" + CatalogList(documents);
        }

        var display = Echo(document.RelativePath);

        offset = Math.Max(0, offset);
        maxChars = Math.Clamp(maxChars, 1000, MaxReadChunkChars);

        if (offset >= MaxStoredCharsPerFile)
        {
            return $"{display}: read_resource is limited to the first {MaxStoredCharsPerFile:N0} characters of a file. " +
                   "Use search_resources to locate the relevant part instead.";
        }

        // Extract through the four-entry cache: the file parses once at the per-file cap
        // and this window is served from that cached text. The size arithmetic is done in
        // long so a large offset cannot overflow.
        var requestLimit = (long)offset + maxChars + 1;
        var extractionLimit = (int)Math.Min(MaxStoredCharsPerFile, Math.Max(0, requestLimit));
        var extraction = await ExtractTextCachedAsync(folder!, document, fullPath, extractionLimit, ct).ConfigureAwait(false);
        var text = extraction.Text;

        // A file with no text at all needs a different answer than "you read past the end":
        // empty, unreadable and text-less formats (e.g. a scanned PDF) all land here.
        if (text.Length == 0)
        {
            return $"No extractable text in \"{display}\" (the file is empty, unreadable, or its format has no text layer).";
        }

        if (offset >= text.Length)
        {
            if (extraction.Truncated)
            {
                return $"{display}: no more text was extracted at offset {offset}; call read_resource with a smaller offset.";
            }

            return $"{display}: offset {offset} is past the end (file has {text.Length} chars); call read_resource with offset 0.";
        }

        var end = Math.Min(text.Length, offset + maxChars);
        var slice = text[offset..end];

        var builder = new StringBuilder();
        builder.AppendLine(extraction.Truncated
            ? $"--- {display} (chars {offset}-{end} of the first {extractionLimit:N0}+) ---"
            : $"--- {display} (chars {offset}-{end} of ~{text.Length}) ---");
        builder.Append(slice);
        if (extraction.Truncated || end < text.Length)
        {
            builder.AppendLine();
            // Default chunk is 8k chars, well under the 12k upstream tool-result cap; the
            // model continues with the offset below instead of asking for the whole file.
            builder.Append($"[More available: call read_resource with offset={end}.]");
        }

        return builder.ToString();
    }

    /// <summary>
    /// A short index notice (never file contents) plus, when a filename looks relevant, the
    /// single best matching excerpt and a compact catalog, all within <paramref name="budgetChars"/>.
    /// Injected into the system prompt so the folder is checked first even without a tool call.
    /// </summary>
    public async Task<string?> BuildPromptContextAsync(string queryText, int budgetChars = MaxPromptContextChars, CancellationToken ct = default)
    {
        var snapshot = _snapshot;
        var documents = snapshot.Documents;
        if (documents.Count == 0 || string.IsNullOrWhiteSpace(queryText)) return null;
        if (budgetChars < 400) return null;

        var terms = Tokenize(queryText);
        if (terms.Count == 0) return null;

        var phrase = queryText.Trim().ToLowerInvariant();
        var folder = snapshot.Folder;

        var candidates = documents
            .Select(d => (Document: d, PathScore: ScorePath(d.RelativePath, terms, phrase)))
            .OrderByDescending(c => c.PathScore)
            .ThenBy(c => c.Document.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var builder = new StringBuilder();
        builder.AppendLine(
            $"Reference material: the user's Resources folder on this PC (including all subfolders) has {documents.Count} file(s). " +
            "The files are indexed recursively, not loaded: always check them before web search or general knowledge. " +
            "Use search_resources(\"keywords\") to find passages, then read_resource(path, offset) to read a file in chunks. " +
            "Answer from the returned document text only - never invent steps, menu names or values from file titles. " +
            "If the excerpt is not enough, use read_resource on the matching section (continuing with the offset shown) before answering. " +
            "If the folder has no answer, use web_search; if that also gives no clear answer, say you don't know.");
        var remaining = budgetChars - builder.Length;

        // Content scan: only when a filename looks relevant, and only a few candidates, one
        // file at a time. The best match's excerpt is kept; every other text is released.
        if (folder is not null && remaining > 500 && candidates.Any(c => c.PathScore > 0))
        {
            (string RelativePath, int Score, string Excerpt)? best = null;
            var filesScanned = 0;
            long charsScanned = 0;

            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (candidate.PathScore <= 0) break;
                if (filesScanned >= MaxPromptScanFiles) break;
                if (charsScanned >= MaxPromptScanChars) break;

                var fullPath = ResolveFullPath(folder, candidate.Document);
                if (fullPath is null) continue;

                // Count the attempt first so corrupt/missing files still consume the budget.
                filesScanned++;
                string text;
                try
                {
                    text = (await ExtractTextCachedAsync(folder, candidate.Document, fullPath, MaxStoredCharsPerFile, ct).ConfigureAwait(false)).Text;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    continue;
                }

                charsScanned += text.Length;
                if (string.IsNullOrWhiteSpace(text)) continue;

                var lower = text.ToLowerInvariant();
                var score = ScoreText(text, lower, terms, phrase);
                if (score <= 0 || (best is not null && score <= best.Value.Score)) continue;

                var header = $"--- {candidate.Document.RelativePath} ---";
                // Reserve the header, its two newlines and the "… " / " …" decorations.
                var excerptBudget = Math.Min(1200, remaining - header.Length - 2 - 4);
                var excerpt = ExcerptAround(text, lower, terms, excerptBudget);
                if (excerpt.Length > 0) best = (candidate.Document.RelativePath, score, excerpt);
            }

            if (best is { } found)
            {
                builder.AppendLine();
                builder.AppendLine($"--- {found.RelativePath} ---");
                builder.AppendLine(found.Excerpt);
                remaining = budgetChars - builder.Length;
            }
        }

        // Compact catalog within the remaining budget (paths and sizes only, no contents).
        const int catalogLimit = 40;
        var listed = 0;
        foreach (var document in documents)
        {
            if (listed >= catalogLimit) break;
            var line = $"- {document.RelativePath} ({document.SizeBytes / 1024.0:0} KB)";
            if (builder.Length + line.Length + 1 > budgetChars) break;
            builder.AppendLine(line);
            listed++;
        }

        if (listed < documents.Count)
        {
            var more = $"- … and {documents.Count - listed} more file(s)";
            if (builder.Length + more.Length + 1 <= budgetChars) builder.AppendLine(more);
        }

        if (builder.Length == 0) return null;

        // Final guard: never exceed the budget, and never split a surrogate pair.
        var result = builder.ToString();
        if (result.Length > budgetChars) result = result[..budgetChars];
        if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result = result[..^1];
        return result.TrimEnd();
    }

    private static string CatalogList(IReadOnlyList<ResourceDocument> documents)
    {
        // Bounded like the prompt-context catalog: 60 lines or 4000 chars, then a trailer.
        const int maxLines = 60;
        const int maxChars = 4000;
        const int trailerReserve = 60;

        var builder = new StringBuilder();
        var listed = 0;
        foreach (var document in documents)
        {
            if (listed >= maxLines) break;
            var line = $"- {document.RelativePath} ({document.SizeBytes:N0} bytes)";
            if (builder.Length + line.Length + 1 > maxChars - trailerReserve) break;
            builder.AppendLine(line);
            listed++;
        }

        if (listed < documents.Count)
        {
            var more = $"- … and {documents.Count - listed} more file(s)";
            if (builder.Length + more.Length + 1 <= maxChars) builder.AppendLine(more);
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>Clamps a caller-supplied query/path echoed in a header or message.</summary>
    private static string Echo(string value)
    {
        if (value.Length <= MaxEchoChars) return value;
        return value[..MaxEchoChars] + "…";
    }

    private static ResourceDocument? FindDocument(IReadOnlyList<ResourceDocument> documents, string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        if (normalized.Length == 0) return null;
        return documents.FirstOrDefault(d =>
                   string.Equals(d.RelativePath, normalized, StringComparison.OrdinalIgnoreCase))
               ?? documents.FirstOrDefault(d =>
                   string.Equals(Path.GetFileName(d.RelativePath), Path.GetFileName(normalized), StringComparison.OrdinalIgnoreCase))
               ?? documents.FirstOrDefault(d =>
                   d.RelativePath.EndsWith(normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Combines an indexed relative path with the loaded folder and verifies (via
    /// <see cref="Path.GetFullPath(string)"/>) that the result stays inside that folder,
    /// so a model-supplied path can never escape the Resources directory.
    /// </summary>
    private static string? ResolveFullPath(string folder, ResourceDocument document)
    {
        try
        {
            var root = Path.GetFullPath(folder);
            var full = Path.GetFullPath(Path.Combine(root, document.RelativePath));
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // A junction/symlink anywhere below the root must not redirect reads outside it,
            // so every component (directories and the file itself) is checked, not just the leaf.
            var relative = Path.GetRelativePath(root, full);
            var current = root;
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Length == 0 || segment == ".") continue;

                current = Path.Combine(current, segment);
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
                }
                catch (FileNotFoundException)
                {
                    break; // A missing component cannot be a reparse point; extraction reports it.
                }
                catch (DirectoryNotFoundException)
                {
                    break;
                }
            }

            // Keep the leaf check as well: the indexed file itself may have been swapped.
            var info = new FileInfo(full);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;

            return full;
        }
        catch
        {
            return null;
        }
    }

    private static List<string> Tokenize(string text)
    {
        var terms = new List<string>();
        foreach (Match match in Regex.Matches(text.ToLowerInvariant(), "[a-z0-9][a-z0-9\\-]{1,}"))
        {
            var term = match.Value.Trim('-');
            if (term.Length < 2) continue;
            if (StopWords.Contains(term)) continue;
            if (!terms.Contains(term)) terms.Add(term);
        }

        // Light stemming + synonym expansion so e.g. "online" also matches the
        // network/internet vocabulary the manuals actually use.
        var expanded = new List<string>(terms);
        foreach (var term in terms)
        {
            if (term.Length > 3 && term.EndsWith('s') && !expanded.Contains(term[..^1]))
            {
                expanded.Add(term[..^1]);
            }

            // Add common verb/gerund stems ("programming" -> "program",
            // "configuring" -> "configur", "settings" -> "setting") so the
            // model's wording still matches the manual's wording.
            foreach (var suffix in new[] { "ing", "ed", "tion" })
            {
                if (term.Length <= suffix.Length + 2 || !term.EndsWith(suffix, StringComparison.Ordinal)) continue;
                var stem = term[..^suffix.Length];
                if (stem.Length > 2 && stem[^1] == stem[^2]) stem = stem[..^1];
                if (stem.Length >= 3 && !expanded.Contains(stem)) expanded.Add(stem);
            }

            if (Synonyms.TryGetValue(term, out var synonyms))
            {
                foreach (var synonym in synonyms)
                {
                    if (!expanded.Contains(synonym)) expanded.Add(synonym);
                }
            }
        }

        return expanded;
    }

    /// <summary>Title/filename scoring: token matches dominate, then substring and phrase.</summary>
    private static int ScorePath(string relativePath, List<string> terms, string phrase)
    {
        var score = 0;
        var title = relativePath.ToLowerInvariant();
        var titleTokens = new HashSet<string>(
            Regex.Matches(title, "[a-z0-9]+").Select(m => m.Value));
        foreach (var term in terms)
        {
            // Filename/product-name matches dominate: a question naming a product
            // ranks that product's documents above every unrelated document.
            if (titleTokens.Contains(term)) score += 50;
            else if (title.Contains(term)) score += 15;
        }

        if (phrase.Length >= 4 && title.Contains(phrase)) score += 40;
        return score;
    }

    /// <summary>Content scoring: term occurrences (capped) plus the phrase bonus.</summary>
    private static int ScoreText(string text, string lowerText, List<string> terms, string phrase)
    {
        var score = 0;
        foreach (var term in terms)
        {
            score += Math.Min(CountOccurrences(lowerText, term), 20);
        }

        if (phrase.Length >= 4 && lowerText.Contains(phrase)) score += 25;
        return score;
    }

    private static int CountOccurrences(string haystack, string needle, int cap = 20)
    {
        var count = 0;
        var index = 0;
        while (count < cap && (index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += Math.Max(1, needle.Length);
        }

        return count;
    }

    private static string ExcerptAround(string text, string lowerText, List<string> terms, int maxChars)
    {
        if (maxChars <= 0) return "";
        if (text.Length <= maxChars) return text;

        // Score every candidate window around each query-term occurrence and pick
        // the best one. This avoids the old "first occurrence of a common term"
        // bias, which often selected a table of contents or a cover notice instead
        // of the manual body where the actual instructions are.
        var distinctTerms = terms.Where(t => t.Length > 0).Distinct().ToList();
        var bestIndex = -1;
        var bestScore = int.MinValue;

        foreach (var term in distinctTerms)
        {
            var occurrence = 0;
            var index = 0;
            while (occurrence++ < 80 &&
                   (index = lowerText.IndexOf(term, index, StringComparison.Ordinal)) >= 0)
            {
                var start = Math.Max(0, Math.Min(lowerText.Length - 1, index - maxChars / 3));
                var end = Math.Min(text.Length, start + maxChars);
                var window = lowerText[start..end];

                var score = 0;
                foreach (var candidateTerm in distinctTerms)
                {
                    var count = CountOccurrences(window, candidateTerm, cap: 6);
                    if (count == 0) continue;
                    score += 12 + Math.Min(count, 6) * 2;
                }

                if (window.Length > 0)
                {
                    // Table-of-contents / cover pages are usually many short lines
                    // with dot leaders and page numbers. Penalize those so a body
                    // paragraph with the same words wins.
                    var lines = window.Split('\n');
                    var shortLines = lines.Count(l =>
                    {
                        var trimmed = l.Trim();
                        return trimmed.Length is > 0 and < 35;
                    });
                    if (lines.Length >= 6 && shortLines * 2 > lines.Length) score -= 35;
                    score -= Regex.Matches(window, @"\.{4,}").Count * 12;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = index;
                }

                index += Math.Max(1, term.Length);
            }
        }

        if (bestIndex < 0) return text[..maxChars].Trim() + " …";

        var excerptStart = Math.Max(0, bestIndex - maxChars / 3);
        if (excerptStart > 0)
        {
            var space = text.IndexOf(' ', excerptStart);
            if (space > excerptStart && space < bestIndex) excerptStart = space + 1;
        }

        var length = Math.Min(maxChars, text.Length - excerptStart);
        var excerpt = text.Substring(excerptStart, length).Trim();
        return (excerptStart > 0 ? "… " : "") + excerpt + (excerptStart + length < text.Length ? " …" : "");
    }

    // ---------------------------------------------------------------------
    // Text extraction: plain text, HTML, Office (zip XML), PDF (basic)
    // ---------------------------------------------------------------------

    /// <summary>Result of an extraction: the bounded text plus whether the source had more.</summary>
    private sealed record ExtractedText(string Text, bool Truncated);

    // ---------------------------------------------------------------------
    // Extraction cache: a four-entry LRU over full extractions
    // ---------------------------------------------------------------------

    /// <summary>
    /// Extracts one indexed document through the extraction cache. A miss parses the file
    /// once at <see cref="MaxStoredCharsPerFile"/> and caches the result — including empty
    /// and failed-to-extract results, and never beyond the per-file limits that
    /// <see cref="ExtractTextAsync"/> already enforces. A hit serves the requested window
    /// from that cached full text, recomputing the window's <c>Truncated</c> flag. The cache
    /// lock is never held during file I/O, so concurrent calls may duplicate one extraction,
    /// but every lookup and insertion is atomic and the cache stays bounded to
    /// <see cref="MaxCachedExtractions"/> entries.
    /// </summary>
    private async Task<ExtractedText> ExtractTextCachedAsync(
        string folder, ResourceDocument document, string fullPath, int maxChars, CancellationToken ct)
    {
        var key = new ExtractionCacheKey(
            folder, document.RelativePath, document.SizeBytes, document.ModifiedUtcTicks);

        var cached = TryGetCachedExtraction(key);
        if (cached is not null)
        {
            return WindowOfCachedExtraction(cached, maxChars);
        }

        // Actual parse (counted, never under the cache lock): the whole file is extracted
        // once at the per-file cap so every later window can be served from this result.
        Interlocked.Increment(ref _extractionCount);
        var full = await ExtractTextAsync(fullPath, MaxStoredCharsPerFile, ct).ConfigureAwait(false);
        StoreCachedExtraction(key, full);
        return WindowOfCachedExtraction(full, maxChars);
    }

    /// <summary>
    /// One requested window of a cached full extraction: the text capped to
    /// <paramref name="maxChars"/>, with <c>Truncated</c> recomputed for that window — more
    /// text existed beyond the window when the cached text had to be cut, and beyond the
    /// file exactly when the full extraction itself was truncated.
    /// </summary>
    private static ExtractedText WindowOfCachedExtraction(ExtractedText full, int maxChars)
    {
        if (maxChars <= 0) return new ExtractedText("", false);
        if (full.Text.Length <= maxChars) return full;
        return new ExtractedText(full.Text[..maxChars], Truncated: true);
    }

    private ExtractedText? TryGetCachedExtraction(ExtractionCacheKey key)
    {
        lock (_cacheLock)
        {
            if (_cacheIndex.TryGetValue(key, out var node))
            {
                // Promote the hit to most recently used so eviction tracks actual use.
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                return node.Value.Extraction;
            }

            return null;
        }
    }

    private void StoreCachedExtraction(ExtractionCacheKey key, ExtractedText extraction)
    {
        lock (_cacheLock)
        {
            // A concurrent duplicate extraction simply replaces the earlier entry in place.
            if (_cacheIndex.TryGetValue(key, out var existing))
            {
                _cacheLru.Remove(existing);
                _cacheIndex.Remove(key);
            }

            var node = new LinkedListNode<CachedExtraction>(new CachedExtraction(key, extraction));
            _cacheLru.AddFirst(node);
            _cacheIndex[key] = node;

            // Bounded: evict the least recently used entry beyond the cap.
            while (_cacheIndex.Count > MaxCachedExtractions)
            {
                var lru = _cacheLru.Last;
                if (lru is null) break;
                _cacheLru.RemoveLast();
                _cacheIndex.Remove(lru.Value.Key);
            }
        }
    }

    /// <summary>
    /// Empties the cache: called with every published snapshot, so cached text never
    /// outlives the index it was extracted under (changed metadata also misses by key).
    /// </summary>
    private void ClearExtractionCache()
    {
        lock (_cacheLock)
        {
            _cacheIndex.Clear();
            _cacheLru.Clear();
        }
    }

    /// <summary>
    /// Extracts a bounded amount of text from one file, on demand. Plain-text (and HTML)
    /// files are read with a bounded stream read; PDF/Office still parse the whole file
    /// (bounded by <see cref="MaxFileBytes"/>) but stop accumulating at
    /// <paramref name="maxChars"/>. Control/symbol-font junk is dropped first.
    /// </summary>
    private static async Task<ExtractedText> ExtractTextAsync(string fullPath, int maxChars, CancellationToken ct)
    {
        if (maxChars <= 0) return new ExtractedText("", false);

        // The file may have been replaced since indexing: never parse something huge.
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length > MaxFileBytes) return new ExtractedText("", false);
        }
        catch
        {
            return new ExtractedText("", false);
        }

        var extension = Path.GetExtension(fullPath);

        // Ask for one char more than the window so we can tell whether text was cut off.
        var cap = (int)Math.Min(int.MaxValue, (long)maxChars + 1);

        string raw;
        bool sourceTruncated;
        switch (extension.ToLowerInvariant())
        {
            case ".pdf":
            {
                var (pdfText, stoppedEarly) = await ExtractPdfAsync(fullPath, cap, ct).ConfigureAwait(false);
                raw = pdfText;
                sourceTruncated = stoppedEarly;
                break;
            }

            case ".docx" or ".xlsx" or ".pptx":
            {
                var (officeText, stoppedEarly) = await ExtractOfficeAsync(fullPath, cap, ct).ConfigureAwait(false);
                raw = officeText;
                sourceTruncated = stoppedEarly;
                break;
            }

            case ".html" or ".htm":
            {
                // HTML offsets must be stable: strip the whole indexed file once, then truncate.
                var html = await ReadTextBoundedAsync(
                    fullPath, (int)Math.Min(int.MaxValue, MaxFileBytes), ct).ConfigureAwait(false);
                raw = StripHtml(html);
                // The flag must describe the stripped text: markup can make the raw HTML long
                // while the visible text still fits, which would advertise a false continuation.
                sourceTruncated = raw.Length > maxChars;
                break;
            }

            default:
            {
                if (!TextExtensions.Contains(extension)) return new ExtractedText("", false);

                // The bounded read stops at cap (maxChars + 1): a full buffer means there was more.
                raw = await ReadTextBoundedAsync(fullPath, cap, ct).ConfigureAwait(false);
                sourceTruncated = raw.Length > maxChars;
                break;
            }
        }

        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(raw)) return new ExtractedText("", false);

        // Drop control/symbol-font junk so it doesn't waste context or search hits.
        var cleaned = new string(raw.Where(c => c is '\n' or '\t' or '\r' || !char.IsControl(c)).ToArray());
        if (string.IsNullOrWhiteSpace(cleaned)) return new ExtractedText("", false);

        // The flag is decided on the untrimmed text, so trimming or collapsing spaces can
        // never hide a cut-off source.
        var truncated = sourceTruncated || cleaned.Length > maxChars;
        var result = cleaned[..Math.Min(cleaned.Length, maxChars)].Trim();
        return new ExtractedText(result, truncated);
    }

    /// <summary>
    /// Reads at most <paramref name="maxChars"/> characters from a text file with a bounded
    /// buffer, so a huge file is never loaded whole just to be searched or excerpted.
    /// </summary>
    private static async Task<string> ReadTextBoundedAsync(string path, int maxChars, CancellationToken ct)
    {
        if (maxChars <= 0) return "";
        ct.ThrowIfCancellationRequested();

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var buffer = new char[Math.Min(maxChars, 8192)];
        var builder = new StringBuilder(Math.Min(maxChars, 16 * 1024));
        while (builder.Length < maxChars)
        {
            var toRead = Math.Min(buffer.Length, maxChars - builder.Length);
            var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0) break;
            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }

    private static string StripHtml(string html)
    {
        var noScripts = Regex.Replace(html, "<(script|style)\\b[^>]*>.*?</\\1\\s*>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var noTags = Regex.Replace(noScripts, "<[^>]+>", " ");
        return Regex.Replace(WebUtility.HtmlDecode(noTags), "\\s+", " ").Trim();
    }

    /// <summary>Streaming settings shared by the Office XML readers: no DTDs, no DOM.</summary>
    private static XmlReaderSettings CreateOfficeXmlSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        IgnoreComments = true,
        IgnoreWhitespace = true,
        CloseInput = true
    };

    /// <summary>
    /// Text from an Office file (.docx/.pptx/.xlsx), streamed part by part with
    /// <see cref="XmlReader"/>. Nothing is buffered or parsed as a whole DOM, and the walk stops
    /// once <paramref name="maxChars"/> is reached; the flag reports that early stop.
    /// </summary>
    private static async Task<(string Text, bool StoppedEarly)> ExtractOfficeAsync(
        string path, int maxChars, CancellationToken ct)
    {
        // Bounded by MaxFileBytes (checked by the caller): the XML itself must never be
        // truncated, because a cut-off document.xml/sharedStrings.xml would no longer parse.
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var builder = new StringBuilder();

        if (string.Equals(Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            // Spreadsheets: resolve shared strings first, then walk each worksheet's rows.
            // A missing sharedStrings.xml simply leaves inline/numeric cells only.
            var sharedStrings = ReadSharedStrings(archive, maxChars, ct);
            var stopped = ReadWorksheets(archive, sharedStrings, builder, maxChars, ct);
            return (builder.ToString(), stopped);
        }

        // .docx/.pptx: paragraph text from the document, slides, headers and footers.
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (builder.Length > maxChars) return (builder.ToString(), true);

            var name = entry.FullName.Replace('\\', '/');
            var isContent = name.EndsWith("document.xml", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("/slides/slide", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("/header", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("/footer", StringComparison.OrdinalIgnoreCase);
            if (!isContent || !name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                using var stream = entry.Open();
                if (ReadParagraphText(stream, builder, maxChars, ct)) return (builder.ToString(), true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip unreadable parts.
            }
        }

        return (builder.ToString(), builder.Length > maxChars);
    }

    /// <summary>
    /// Streams one Word/PowerPoint XML part: while a &lt;p&gt; is open its text/CDATA nodes are
    /// appended, and each closing paragraph emits a newline — the old paragraph text without a
    /// DOM. Returns true when the character cap was reached.
    /// </summary>
    private static bool ReadParagraphText(Stream stream, StringBuilder builder, int maxChars, CancellationToken ct)
    {
        using var reader = XmlReader.Create(stream, CreateOfficeXmlSettings());
        var paragraphDepth = 0;
        var nodes = 0;
        while (reader.Read())
        {
            if (++nodes >= 2048)
            {
                nodes = 0;
                ct.ThrowIfCancellationRequested();
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "p")
            {
                if (!reader.IsEmptyElement) paragraphDepth++;
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "p")
            {
                if (paragraphDepth > 0) paragraphDepth--;
                builder.Append('\n');
            }
            else if (paragraphDepth > 0 &&
                     reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
            {
                builder.Append(reader.Value);
            }

            if (builder.Length > maxChars) return true;
        }

        return false;
    }

    /// <summary>
    /// Streams xl/sharedStrings.xml one &lt;si&gt; at a time, stopping once the loaded strings
    /// pass Math.Max(maxChars * 4, 200_000) characters. The loaded prefix stays usable, so cells
    /// beyond it fall back to their raw values instead of losing the sheet.
    /// </summary>
    private static List<string> ReadSharedStrings(ZipArchive archive, int maxChars, CancellationToken ct)
    {
        var sharedStrings = new List<string>();
        var shared = archive.GetEntry("xl/sharedStrings.xml");
        if (shared is null) return sharedStrings;

        var budget = Math.Max((long)maxChars * 4, 200_000L);
        long loadedChars = 0;

        try
        {
            using var stream = shared.Open();
            using var reader = XmlReader.Create(stream, CreateOfficeXmlSettings());
            var value = new StringBuilder();
            var inString = false;
            var nodes = 0;

            while (reader.Read())
            {
                if (++nodes >= 2048)
                {
                    nodes = 0;
                    ct.ThrowIfCancellationRequested();
                }

                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si")
                {
                    if (sharedStrings.Count >= 200_000) return sharedStrings;
                    value.Clear();
                    inString = !reader.IsEmptyElement;
                    if (reader.IsEmptyElement) sharedStrings.Add("");
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "si")
                {
                    if (inString)
                    {
                        var text = value.ToString();
                        sharedStrings.Add(text);
                        loadedChars += text.Length;
                        inString = false;
                    }

                    if (loadedChars > budget) break;
                }
                else if (inString &&
                         reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
                {
                    value.Append(reader.Value);
                    // Bound per chunk as well: one huge <si> must not blow past the budget.
                    if (loadedChars + value.Length > budget) return sharedStrings;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Keep what was loaded: the sheets then show raw values for the rest.
        }

        return sharedStrings;
    }

    /// <summary>
    /// Streams every worksheet's rows into <paramref name="builder"/>, one sheet at a time.
    /// Returns true when the character cap stopped the walk.
    /// </summary>
    private static bool ReadWorksheets(
        ZipArchive archive, List<string> sharedStrings, StringBuilder builder, int maxChars, CancellationToken ct)
    {
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (builder.Length > maxChars) return true;

            var name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                using var stream = entry.Open();
                if (ReadRows(stream, sharedStrings, builder, maxChars, ct)) return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip an unreadable sheet.
            }
        }

        return false;
    }

    /// <summary>
    /// Streams the rows of one worksheet. A cell's "r" reference (e.g. "C5") gives its 0-based
    /// column, so sparse rows keep their tab alignment instead of shifting left; cells are
    /// joined with '\t', rows with '\n'. Returns true when the character cap was reached.
    /// </summary>
    private static bool ReadRows(
        Stream stream, List<string> sharedStrings, StringBuilder builder, int maxChars, CancellationToken ct)
    {
        using var reader = XmlReader.Create(stream, CreateOfficeXmlSettings());
        var row = new List<string>();
        var value = new StringBuilder();
        var inline = new StringBuilder();
        var inRow = false;
        var inCell = false;
        var cellType = "";
        var cellColumn = -1;
        var capture = '\0';
        var nodes = 0;

        void FinishCell()
        {
            var text = inline.Length > 0
                ? inline.ToString()
                : ResolveCellValue(value.ToString(), cellType, sharedStrings);

            if (cellColumn >= 0)
            {
                while (row.Count < cellColumn) row.Add("");
                if (row.Count == cellColumn) row.Add(text);
                else row[cellColumn] = text;
            }
            else
            {
                row.Add(text);
            }

            inCell = false;
            cellColumn = -1;
            cellType = "";
            capture = '\0';
            value.Clear();
            inline.Clear();
        }

        void FinishRow()
        {
            if (row.Count > 0)
            {
                builder.Append(string.Join('\t', row)).Append('\n');
                row.Clear();
            }

            inRow = false;
        }

        while (reader.Read())
        {
            if (++nodes >= 2048)
            {
                nodes = 0;
                ct.ThrowIfCancellationRequested();
            }

            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    switch (reader.LocalName)
                    {
                        case "row":
                            row.Clear();
                            inRow = !reader.IsEmptyElement;
                            break;

                        case "c":
                            if (!inRow) break;
                            inCell = true;
                            cellType = reader.GetAttribute("t") ?? "";
                            cellColumn = ColumnIndexFromReference(reader.GetAttribute("r"));
                            capture = '\0';
                            value.Clear();
                            inline.Clear();
                            if (reader.IsEmptyElement) FinishCell();
                            break;

                        case "v":
                            if (inCell && !reader.IsEmptyElement) capture = 'v';
                            break;

                        case "t":
                            if (inCell && !reader.IsEmptyElement) capture = 't';
                            break;
                    }

                    break;

                case XmlNodeType.EndElement:
                    switch (reader.LocalName)
                    {
                        case "row":
                            FinishRow();
                            break;

                        case "c":
                            if (inCell) FinishCell();
                            break;

                        case "v":
                        case "t":
                            capture = '\0';
                            break;
                    }

                    break;

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.SignificantWhitespace:
                    if (!inCell || capture == '\0') break;
                    if (capture == 'v') value.Append(reader.Value);
                    else inline.Append(reader.Value);
                    break;
            }

            if (builder.Length > maxChars) return true;
        }

        return false;
    }

    /// <summary>0-based column index from a cell reference like "C5" (A=0 … Z=25, AA=26).</summary>
    private static int ColumnIndexFromReference(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return -1;

        var index = 0;
        var letters = 0;
        foreach (var c in reference)
        {
            if (c is >= 'A' and <= 'Z') index = index * 26 + (c - 'A' + 1);
            else if (c is >= 'a' and <= 'z') index = index * 26 + (c - 'a' + 1);
            else break;

            if (++letters > 3) return -1; // XFD (16,384 columns) is the widest reference.
        }

        if (letters == 0) return -1;
        index--; // A=0, AA=26
        return index is >= 0 and < 16384 ? index : -1;
    }

    /// <summary>One spreadsheet cell: inline string, shared-string reference, or raw value.</summary>
    private static string ResolveCellValue(string raw, string cellType, List<string> sharedStrings)
    {
        if (string.Equals(cellType, "s", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var index) &&
            index >= 0 && index < sharedStrings.Count)
        {
            return sharedStrings[index];
        }

        return raw;
    }

    private static async Task<(string Text, bool StoppedEarly)> ExtractPdfAsync(
        string path, int maxChars, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var latin = Encoding.Latin1.GetString(bytes);
        var builder = new StringBuilder();
        var inflateCap = Math.Min((long)maxChars * 2, 4_000_000L);
        var stoppedEarly = false;

        foreach (Match match in Regex.Matches(latin, "stream\\r?\\n(.*?)\\r?\\nendstream", RegexOptions.Singleline))
        {
            ct.ThrowIfCancellationRequested();
            if (builder.Length > maxChars)
            {
                stoppedEarly = true;
                break;
            }

            var streamText = match.Groups[1].Value;
            string? content = null;

            if (streamText.Contains("BT") && (streamText.Contains("Tj") || streamText.Contains("TJ")))
            {
                content = streamText; // uncompressed content stream
            }
            else
            {
                var raw = Encoding.Latin1.GetBytes(streamText);
                foreach (var inflate in new Func<Stream, Stream>[]
                         {
                             s => new ZLibStream(s, CompressionMode.Decompress),
                             s => new DeflateStream(s, CompressionMode.Decompress)
                         })
                {
                    try
                    {
                        using var inflated = new MemoryStream();
                        var hitCap = false;
                        using (var decompressor = inflate(new MemoryStream(raw)))
                        {
                            // Decompression bombs are capped: read in 64KB chunks and stop hard.
                            var buffer = new byte[64 * 1024];
                            long written = 0;
                            while (written < inflateCap)
                            {
                                ct.ThrowIfCancellationRequested();
                                var want = (int)Math.Min(buffer.Length, inflateCap - written);
                                var read = await decompressor.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                                if (read == 0) break;
                                inflated.Write(buffer, 0, read);
                                written += read;
                            }

                            // Filling the cap only means "maybe clipped": probe one extra byte so a
                            // stream that ended exactly at the cap is not reported as truncated.
                            hitCap = written >= inflateCap;
                            if (hitCap)
                            {
                                var probe = new byte[1];
                                hitCap = (await decompressor.ReadAsync(probe, ct).ConfigureAwait(false)) > 0;
                            }
                        }

                        var decoded = Encoding.Latin1.GetString(inflated.ToArray());
                        if (decoded.Contains("Tj") || decoded.Contains("TJ"))
                        {
                            content = decoded;
                            // The clipped stream could hold more text, so report the cut-off.
                            if (hitCap) stoppedEarly = true;
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Try the next decompressor / skip this stream.
                    }
                }
            }

            if (content is not null)
            {
                try
                {
                    var remaining = maxChars - builder.Length;
                    if (remaining <= 0)
                    {
                        stoppedEarly = true;
                        break;
                    }

                    var extracted = ExtractPdfText(content);
                    if (extracted.Length > remaining)
                    {
                        extracted = extracted[..remaining];
                        stoppedEarly = true;
                    }

                    builder.Append(extracted);
                }
                catch
                {
                    // One bad stream must not lose the whole file.
                }

                builder.Append('\n');
                if (builder.Length > maxChars)
                {
                    stoppedEarly = true;
                    break;
                }
            }
        }

        // Raw builder plus the flag: ExtractTextAsync does the trimming, so a trim can never
        // hide that more text existed.
        return (Regex.Replace(builder.ToString(), "[ \\t]+", " "), stoppedEarly);
    }

    /// <summary>
    /// Best-effort text from a PDF content stream, via a linear token parser
    /// (literal/hex strings, TJ arrays with kerning word-gaps, Tj/TJ/'/" operators).
    /// A single regex over whole streams backtracks catastrophically on real manuals.
    /// </summary>
    private static string ExtractPdfText(string content)
    {
        var builder = new StringBuilder();
        var operands = new List<object>();
        var i = 0;

        void EmitLastString()
        {
            switch (operands.LastOrDefault())
            {
                case string text:
                    builder.Append(text);
                    break;
                case List<object> fragments:
                    EmitFragments(fragments);
                    break;
            }
        }

        void EmitFragments(List<object> fragments)
        {
            foreach (var fragment in fragments)
            {
                if (fragment is string text)
                {
                    builder.Append(text);
                }
                else if (fragment is double adjustment && adjustment < -150 &&
                         builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }
            }
        }

        string ScanLiteral()
        {
            var start = i;
            var depth = 0;
            while (i < content.Length)
            {
                var c = content[i];
                if (c == '\\')
                {
                    i += 2;
                    continue;
                }

                if (c == '(') depth++;
                else if (c == ')' && --depth == 0)
                {
                    i++;
                    break;
                }

                i++;
            }

            return DecodePdfLiteral(content[start..Math.Min(i, content.Length)]);
        }

        string ReadWord()
        {
            var start = i;
            while (i < content.Length &&
                   !char.IsWhiteSpace(content[i]) &&
                   "()<>[]{}/%".IndexOf(content[i]) < 0)
            {
                i++;
            }

            return content[start..i];
        }

        void SkipSpacesAndComments()
        {
            while (i < content.Length)
            {
                if (char.IsWhiteSpace(content[i]))
                {
                    i++;
                }
                else if (content[i] == '%')
                {
                    while (i < content.Length && content[i] != '\n') i++;
                }
                else
                {
                    break;
                }
            }
        }

        while (i < content.Length && builder.Length < 400_000)
        {
            SkipSpacesAndComments();
            if (i >= content.Length) break;

            var c = content[i];
            switch (c)
            {
                case '(':
                    operands.Add(ScanLiteral());
                    break;

                case '<':
                    if (i + 1 < content.Length && content[i + 1] == '<')
                    {
                        i += 2;
                        operands.Clear();
                    }
                    else
                    {
                        var end = content.IndexOf('>', i);
                        if (end < 0) { i = content.Length; break; }
                        operands.Add(DecodePdfHex(content[i..(end + 1)]));
                        i = end + 1;
                    }

                    break;

                case '>':
                    i += i + 1 < content.Length && content[i + 1] == '>' ? 2 : 1;
                    operands.Clear();
                    break;

                case '[':
                {
                    i++;
                    var fragments = new List<object>();
                    while (i < content.Length)
                    {
                        SkipSpacesAndComments();
                        if (i >= content.Length) break;
                        var inner = content[i];
                        if (inner == ']') { i++; break; }
                        if (inner == '(') { fragments.Add(ScanLiteral()); continue; }
                        if (inner == '[') { i++; continue; }
                        if (inner == '<' && i + 1 < content.Length && content[i + 1] != '<')
                        {
                            var end = content.IndexOf('>', i);
                            if (end < 0) { i = content.Length; break; }
                            fragments.Add(DecodePdfHex(content[i..(end + 1)]));
                            i = end + 1;
                            continue;
                        }

                        var word = ReadWord();
                        if (word.Length == 0) { i++; continue; }
                        if (double.TryParse(word, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var number))
                        {
                            fragments.Add(number);
                        }
                    }

                    operands.Add(fragments);
                    break;
                }

                case '/':
                    i++;
                    ReadWord();
                    break;

                default:
                {
                    var word = ReadWord();
                    if (word.Length == 0) { i++; break; }

                    if (double.TryParse(word, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var number))
                    {
                        operands.Add(number);
                        break;
                    }

                    switch (word)
                    {
                        case "Tj":
                            EmitLastString();
                            break;
                        case "TJ":
                            if (operands.LastOrDefault() is List<object> fragments) EmitFragments(fragments);
                            break;
                        case "'":
                        case "\"":
                            builder.Append('\n');
                            EmitLastString();
                            break;
                        case "Td":
                        case "TD":
                        case "T*":
                            builder.Append('\n');
                            break;
                    }

                    operands.Clear();
                    break;
                }
            }
        }

        return builder.ToString();
    }

    private static string DecodePdfLiteral(string token)
    {
        if (token.Length < 2) return "";
        var inner = token[1..^1];
        var builder = new StringBuilder();
        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c == '\\' && i + 1 < inner.Length)
            {
                var next = inner[++i];
                switch (next)
                {
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case '(':
                    case ')':
                    case '\\': builder.Append(next); break;
                    default:
                        if (next is >= '0' and <= '7')
                        {
                            var octal = new StringBuilder().Append(next);
                            while (octal.Length < 3 && i + 1 < inner.Length && inner[i + 1] is >= '0' and <= '7')
                            {
                                octal.Append(inner[++i]);
                            }

                            builder.Append((char)Convert.ToInt32(octal.ToString(), 8));
                        }
                        else
                        {
                            builder.Append(next);
                        }

                        break;
                }
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static string DecodePdfHex(string token)
    {
        var hex = Regex.Replace(token.Trim('<', '>'), "\\s+", "");
        if (hex.Length % 2 == 1) hex += "0";
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }

        return Encoding.Latin1.GetString(bytes);
    }
}
