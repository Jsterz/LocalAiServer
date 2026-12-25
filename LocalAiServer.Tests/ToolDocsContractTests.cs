using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Contract tests for docs/AGENT_GUIDE.md: every advertised tool, every registered
/// macro (and alias), every dispatcher case, required sections/guards, and doc links
/// must stay in sync with the code. Checks are Contains-based over normalized text
/// (lowercased, whitespace collapsed) so formatting changes never break them.
/// </summary>
public sealed class ToolDocsContractTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static string Guide => Normalize(File.ReadAllText(Path.Combine(RepoRoot, "docs", "AGENT_GUIDE.md")));
    private static string ToolsetDoc => Normalize(File.ReadAllText(Path.Combine(RepoRoot, "docs", "AGENT_TOOLSET.md")));
    private static string Readme => Normalize(File.ReadAllText(Path.Combine(RepoRoot, "README.md")));

    private static string Normalize(string text) =>
        Regex.Replace(text.ToLowerInvariant(), @"\s+", " ");

    [Fact]
    public void Guide_Documents_EveryAdvertisedTool()
    {
        var json = ChatClient.ToolContractsJsonForTests();
        var names = new List<string>();
        using (var doc = JsonDocument.Parse(json))
        {
            foreach (var tool in doc.RootElement.EnumerateArray())
            {
                var name = tool.GetProperty("function").GetProperty("name").GetString();
                Assert.False(string.IsNullOrWhiteSpace(name));
                names.Add(name!);
            }
        }

        Assert.NotEmpty(names);
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        var guide = Guide;
        var missing = names.Where(n => !guide.Contains(n, StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, "AGENT_GUIDE.md is missing tools: " + string.Join(", ", missing));
    }

    [Fact]
    public void Guide_Documents_EveryRegisteredMacroAndAlias()
    {
        var macros = ToolMacros.All;
        Assert.NotEmpty(macros);
        var guide = Guide;
        foreach (var macro in macros)
        {
            Assert.True(guide.Contains(macro.Name, StringComparison.Ordinal),
                "AGENT_GUIDE.md is missing macro: " + macro.Name);
            foreach (var alias in macro.Aliases)
            {
                Assert.True(guide.Contains(alias, StringComparison.Ordinal),
                    "AGENT_GUIDE.md is missing macro alias: " + alias);
            }
        }
    }

    [Fact]
    public void Guide_Documents_EveryDispatcherCase()
    {
        var controller = File.ReadAllText(Path.Combine(RepoRoot, "Services", "ChatController.cs"));
        var cases = Regex.Matches(controller, @"case\s+""([a-z_]+)""\s*:")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(cases);

        // Cases that are intentionally internal/non-advertised can be listed here with a reason.
        // Every model tool dispatcher case is an advertised tool or macro tool; the slash
        // commands in ChatController.HandleSlashCommandAsync are local chat commands (not
        // model tools) and are documented by /help and the README.
        var internalOnly = new HashSet<string>(StringComparer.Ordinal)
        {
            "help", "export", "clear", "status", "macros", "macro"
        };

        var guide = Guide;
        var missing = cases
            .Where(c => !internalOnly.Contains(c) && !guide.Contains(c, StringComparison.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, "AGENT_GUIDE.md is missing dispatcher cases: " + string.Join(", ", missing));
    }

    [Fact]
    public void Guide_HasRequiredSections()
    {
        var guide = Guide;
        foreach (var heading in new[]
                 {
                     "safety and permission model", "tool catalog", "macro catalog",
                     "3-tier vision", "guardrail catalog", "training system",
                     "human-task coverage matrix"
                 })
        {
            Assert.True(guide.Contains(heading, StringComparison.Ordinal),
                "AGENT_GUIDE.md is missing section: " + heading);
        }
    }

    [Fact]
    public void Guide_HasRequiredGuardNames()
    {
        var guide = Guide;
        foreach (var guard in new[]
                 {
                     "duplicate identical tool call", "consecutive observation", "near-duplicate click",
                     "blind-hop", "unverified navigation", "repeated site search", "guessed search",
                     "address bar", "browser chrome", "task tab", "own window", "loading gate",
                     "stale view", "crop conflict", "confirmation revalidation", "inactivity deadline",
                     "stall warning", "stall stop", "plan nudge", "cutoff continuation",
                     "context compaction", "duplicate plan status"
                 })
        {
            Assert.True(guide.Contains(guard, StringComparison.Ordinal),
                "AGENT_GUIDE.md is missing guard: " + guard);
        }
    }

    [Fact]
    public void Guide_CoversPermissionAndSafetyContracts()
    {
        var guide = Guide;
        foreach (var phrase in new[]
                 {
                     "first-action", "alwaysask", "bypasstoolconfirmations", "requiresconfirmation",
                     "clipboard_read", "move_window", "set_window_state", "video_fullscreen",
                     "set_volume", "set_mute", "media_control", "network chat", "read-only",
                     "models", "engines", "resources", "training", "no address bar",
                     "guessed search", "secret", "macros"
                 })
        {
            Assert.True(guide.Contains(phrase, StringComparison.Ordinal),
                "AGENT_GUIDE.md is missing safety phrase: " + phrase);
        }
    }

    [Fact]
    public void Guide_CoverageMatrix_StatesAndStatuses()
    {
        var guide = Guide;
        foreach (var phrase in new[]
                 {
                     "covered", "macro-covered", "gap -> deferred", "reason", "suggested next tool",
                     "web", "bookmarks", "history", "playlists", "files", "apps", "windows",
                     "vision", "audio", "settings", "reminders", "notes", "email", "messaging"
                 })
        {
            Assert.True(guide.Contains(phrase, StringComparison.Ordinal),
                "AGENT_GUIDE.md coverage matrix is missing: " + phrase);
        }
    }

    [Fact]
    public void Guide_CoverageMatrix_CoveredEntriesExistAndDeferredHaveRationale()
    {
        var advertised = new HashSet<string>(StringComparer.Ordinal);
        using (var doc = JsonDocument.Parse(ChatClient.ToolContractsJsonForTests()))
        {
            foreach (var tool in doc.RootElement.EnumerateArray())
            {
                advertised.Add(tool.GetProperty("function").GetProperty("name").GetString()!);
            }
        }

        var controller = File.ReadAllText(Path.Combine(RepoRoot, "Services", "ChatController.cs"));
        foreach (Match match in Regex.Matches(controller, @"case\s+""([a-z_]+)""\s*:"))
        {
            advertised.Add(match.Groups[1].Value);
        }

        var macros = new HashSet<string>(StringComparer.Ordinal);
        foreach (var macro in ToolMacros.All)
        {
            macros.Add(macro.Name);
            foreach (var alias in macro.Aliases) macros.Add(alias);
        }

        var raw = File.ReadAllText(Path.Combine(RepoRoot, "docs", "AGENT_GUIDE.md"));
        var start = raw.IndexOf("## 7. Human-task coverage matrix", StringComparison.Ordinal);
        Assert.True(start >= 0, "AGENT_GUIDE.md is missing the coverage matrix section.");
        var rows = raw[start..].Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("|", StringComparison.Ordinal))
            .Where(l => !l.StartsWith("| ---", StringComparison.Ordinal))
            .Where(l => !l.StartsWith("| Human task", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(rows);

        var coveredRows = 0;
        var deferredRows = 0;
        foreach (var row in rows)
        {
            var cells = row.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (cells.Length < 3) continue;
            var toolsCell = cells[1];
            var statusCell = cells[2].ToLowerInvariant();
            var normalizedRow = row.ToLowerInvariant();

            if (normalizedRow.Contains("gap -> deferred", StringComparison.Ordinal))
            {
                deferredRows++;
                Assert.True(normalizedRow.Contains("suggested next tool", StringComparison.Ordinal),
                    "Deferred coverage row is missing 'Suggested next tool': " + row);
                Assert.True(row.Length > 120,
                    "Deferred coverage row is missing a rationale: " + row);
            }

            if (statusCell.Contains("covered", StringComparison.Ordinal))
            {
                coveredRows++;
                var claimedTools = toolsCell;
                var suggestedIndex = claimedTools.IndexOf("suggested next tool", StringComparison.OrdinalIgnoreCase);
                if (suggestedIndex >= 0) claimedTools = claimedTools[..suggestedIndex];
                foreach (Match match in Regex.Matches(claimedTools, "`([a-z_]+)`"))
                {
                    var name = match.Groups[1].Value;
                    Assert.True(advertised.Contains(name) || macros.Contains(name),
                        $"Coverage matrix claims '{name}' is covered, but it is not an advertised tool or macro.");
                }
            }
        }

        Assert.True(coveredRows >= 10, "Coverage matrix should contain covered/macro-covered rows.");
        Assert.True(deferredRows >= 4, "Coverage matrix should record deferred gaps with rationale.");
        var guide = Guide;
        foreach (var destructive in new[] { "shutdown", "format", "registry" })
        {
            Assert.True(guide.Contains(destructive, StringComparison.Ordinal),
                "Coverage matrix must document deferred destructive actions: " + destructive);
        }
    }

    [Fact]
    public void Guide_Documents_PauseGridAndPointerMarker()
    {
        var guide = Guide;
        foreach (var phrase in new[]
                 {
                     "10x10 normalized grid",
                     "red target ring",
                     "paused while the confirmation dialog is open",
                     "timeout paused while waiting for your confirmation",
                     "repeating the same target or query does not"
                 })
        {
            Assert.True(guide.Contains(phrase, StringComparison.Ordinal),
                "AGENT_GUIDE.md is missing phrase: " + phrase);
        }
    }

    [Fact]
    public void Guide_MacroSection_CoversEveryMacroPolicyAndArgs()
    {
        var guide = Guide;
        foreach (var macro in ToolMacros.All)
        {
            Assert.True(guide.Contains(macro.Name, StringComparison.Ordinal));
            // The catalog table row for the macro must include its first argument schema key.
            var key = Regex.Match(macro.ArgumentsSchema, @"[a-z_]+").Value;
            if (key.Length > 0)
            {
                Assert.True(guide.Contains(key, StringComparison.Ordinal),
                    "AGENT_GUIDE.md macro section is missing an argument for: " + macro.Name);
            }
        }
        Assert.Contains("alwaysask", guide, StringComparison.Ordinal);
        Assert.Contains("reminder_delete", guide, StringComparison.Ordinal);
        Assert.Contains("clipboard_read", guide, StringComparison.Ordinal);
        Assert.Contains("ms-settings", guide, StringComparison.Ordinal);
        Assert.Contains("play_youtube_playlist", guide, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolsetDoc_IsDeveloperMapLinkingGuide()
    {
        var toolset = ToolsetDoc;
        Assert.Contains("agent_guide.md", toolset, StringComparison.Ordinal);
        foreach (var expected in new[]
                 {
                     "run_macro", "list_macros", "screenshot_blocks", "stall warning",
                     "stall stop", "macro", "training", "guard"
                 })
        {
            Assert.True(toolset.Contains(expected, StringComparison.Ordinal),
                "AGENT_TOOLSET.md is missing: " + expected);
        }
    }

    [Fact]
    public void Readme_AgentBullet_LinksGuide()
    {
        var readme = Readme;
        Assert.Contains("docs/agent_guide.md", readme, StringComparison.Ordinal);
        Assert.Contains("docs/agent_toolset.md", readme, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new InvalidOperationException("LocalAiServer.csproj was not found.");
    }
}
