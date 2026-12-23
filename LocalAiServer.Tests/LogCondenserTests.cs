using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for the pure log condenser: normalization, progress-family collapsing,
/// diagnostic compaction, warning repeat counting, critical-line preservation and the
/// fixture reduction target. No WPF dependencies, no clocks, deterministic.
/// </summary>
public sealed class LogCondenserTests
{
    private static List<string> Run(LogCondenser condenser, IEnumerable<string> lines)
    {
        var output = new List<string>();
        foreach (var line in lines)
        {
            var processed = condenser.Process(line);
            if (processed is not null) output.Add(processed);
        }
        output.AddRange(condenser.Flush());
        return output;
    }

    [Fact]
    public void Normalize_StripsAnsiAndCollapsesWhitespace()
    {
        var condenser = new LogCondenser();
        var first = condenser.Process("\u001b[32m[app]  Error:\tdisk \u001b[0mfull\r");
        Assert.Equal("[app] Error: disk full", first);

        var second = condenser.Process("\u001b[1;31mRefused:\u001b[0m   address\tbar used");
        Assert.Equal("Refused: address bar used", second);

        var blank = condenser.Process("   \t\r  ");
        Assert.Null(blank);
    }

    [Fact]
    public void LongLine_IsCappedWithMarker_PreservingErrorKeywordAndTail()
    {
        var condenser = new LogCondenser();
        var line = "[app] Error: request failed " + new string('x', 900) + " status=0xDEAD";
        var output = condenser.Process(line);

        Assert.NotNull(output);
        Assert.True(output!.Length <= 512, $"line length {output.Length}");
        Assert.Contains("Error", output, StringComparison.Ordinal);
        Assert.Contains("…[truncated ", output, StringComparison.Ordinal);
        Assert.EndsWith("status=0xDEAD", output, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomMaxLineLength_IsHonored()
    {
        var condenser = new LogCondenser(new LogCondenserOptions { MaxLineLength = 100 });
        var line = "[app] Sync note " + new string('y', 400);
        var output = condenser.Process(line);

        Assert.NotNull(output);
        Assert.True(output!.Length <= 100, $"line length {output.Length}");
        Assert.Contains("…[truncated ", output, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadingModelPercent_IsSuppressed_StartAndReadyKept()
    {
        var condenser = new LogCondenser();
        var output = new List<string>();
        output.AddRange(Run(condenser, new[]
        {
            "[app] Launching llama-server.exe ...",
            "[app] Loading model… 5%",
            "[app] Loading model… 40%",
            "[app] Loading model… 100%",
            "[app] Server is ready on http://127.0.0.1:8080"
        }));

        Assert.DoesNotContain(output, l => l.Contains("Loading model… 40%", StringComparison.Ordinal));
        Assert.DoesNotContain(output, l => l.Contains("Loading model… 100%", StringComparison.Ordinal));
        Assert.Contains(output, l => l.StartsWith("[app] Launching", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("Server is ready on http://127.0.0.1:8080", StringComparison.Ordinal));
    }

    [Fact]
    public void HealthProgress_IsCoalescedAtCompletion()
    {
        var condenser = new LogCondenser();
        var lines = Enumerable.Range(1, 44).Select(i => $"[health] Checking download links… {i}/44").ToList();
        lines.Add("[health] Health check complete: 44 links, 0 broken.");

        var output = Run(condenser, lines);

        Assert.DoesNotContain(output, l => l.Contains("Checking download links… 17/44", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("Checking download links", StringComparison.Ordinal) &&
                                     l.Contains("44/44", StringComparison.Ordinal) &&
                                     l.Contains("44 intermediate progress lines coalesced", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("Health check complete: 44 links, 0 broken.", StringComparison.Ordinal));
    }

    [Fact]
    public void HealthProgress_WhenAborted_FlushesIntermediateCount()
    {
        var condenser = new LogCondenser();
        var output = Run(condenser, new[]
        {
            "[health] Checking download links… 1/44",
            "[health] Checking download links… 2/44",
            "[health] Checking download links… 3/44",
            "[app] Theme: dark"
        });

        Assert.Contains(output, l => l.Contains("Checking download links", StringComparison.Ordinal) &&
                                     l.Contains("3 intermediate progress lines", StringComparison.Ordinal));
        Assert.Contains(output, l => l == "[app] Theme: dark");
    }

    [Fact]
    public void UpdatesPercentProgress_IsCoalescedAtCompletion()
    {
        var condenser = new LogCondenser();
        var output = Run(condenser, new[]
        {
            "[updates] Downloading engine… 10%",
            "[updates] Downloading engine… 55%",
            "[updates] Downloading engine… 100%",
            "[updates] All installed engines are up to date."
        });

        Assert.DoesNotContain(output, l => l.Contains("Downloading engine… 55%", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("Downloading engine 100%", StringComparison.Ordinal) &&
                                     l.Contains("3 intermediate progress lines coalesced", StringComparison.Ordinal));
        Assert.Contains(output, l => l == "[updates] All installed engines are up to date.");
    }

    [Fact]
    public void ServerLiveTicks_AreSuppressed_CompletionAndReadyKept()
    {
        var condenser = new LogCondenser();
        var lines = new List<string> { "[server] ready on port 8080 (model loaded: test.gguf)" };
        for (var i = 0; i < 30; i++)
            lines.Add($"[server] live | s1 tg=12.{i % 10} tok/s prompt={i * 11} gen={i * 7}");
        lines.Add("[server] s1 done: prompt=128 tok, gen=256 tok, 15.0 tok/s");

        var output = Run(condenser, lines);

        Assert.DoesNotContain(output, l => l.Contains("tg=", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("[server] live | 30 progress lines suppressed", StringComparison.Ordinal));
        Assert.Contains(output, l => l == "[server] s1 done: prompt=128 tok, gen=256 tok, 15.0 tok/s");
        Assert.Contains(output, l => l.Contains("[server] ready on port 8080", StringComparison.Ordinal));
    }

    [Fact]
    public void RepeatedWarnings_AreCountedIntoOneSummary()
    {
        var condenser = new LogCondenser();
        var lines = Enumerable.Range(0, 5)
            .Select(i => $"0.00.000.000 W model has unused tensor blk.{i}.weight.blk.{i}")
            .Append("[app] Theme: dark")
            .ToList();

        var output = Run(condenser, lines);

        Assert.Equal(1, output.Count(l => l.Contains("model has unused tensor", StringComparison.Ordinal)));
        Assert.Contains(output, l => l.Contains("model has unused tensor", StringComparison.Ordinal) &&
                                     l.Contains("… repeated 5x", StringComparison.Ordinal));
        Assert.Contains(output, l => l == "[app] Theme: dark");
    }

    private const string FirstDiagnostic =
        "[app] click_at result: target_hwnd=0x1A2B task_tab=42.123 task_epoch=3 task_owned=true view=v1 focus=- address=- exact=- input=true submit_attempted=false submit_blocked=- dispatched=true nav_verified=false semantic_verified=true hint_changed=true hint_navigated=- settled=true";

    private const string SecondDiagnostic =
        "[app] click_at result: target_hwnd=0x1A2B task_tab=42.123 task_epoch=3 task_owned=true view=v2 focus=- address=- exact=- input=true submit_attempted=false submit_blocked=- dispatched=true nav_verified=false semantic_verified=true hint_changed=false hint_navigated=- settled=true";

    [Fact]
    public void Diagnostics_FirstActionIncludesTarget_ThenOnlyChangedAndNonDashFields()
    {
        var condenser = new LogCondenser();
        var first = condenser.Process(FirstDiagnostic);
        var second = condenser.Process(SecondDiagnostic);

        Assert.NotNull(first);
        Assert.Contains("target_hwnd=0x1A2B", first!, StringComparison.Ordinal);
        Assert.Contains("task_tab=42.123", first!, StringComparison.Ordinal);
        Assert.Contains("task_epoch=3", first!, StringComparison.Ordinal);
        Assert.Contains("view=v1", first!, StringComparison.Ordinal);
        Assert.Contains("dispatched=true", first!, StringComparison.Ordinal);
        Assert.DoesNotContain("focus=-", first!, StringComparison.Ordinal);
        Assert.DoesNotContain("submit_blocked=", first!, StringComparison.Ordinal);

        Assert.NotNull(second);
        Assert.Contains("view=v2", second!, StringComparison.Ordinal);
        Assert.Contains("hint_changed=false", second!, StringComparison.Ordinal);
        Assert.DoesNotContain("target_hwnd=", second!, StringComparison.Ordinal);
        Assert.DoesNotContain("task_epoch=", second!, StringComparison.Ordinal);
        Assert.DoesNotContain("focus=", second!, StringComparison.Ordinal);
        Assert.DoesNotContain("settled=", second!, StringComparison.Ordinal);
        Assert.DoesNotContain("input=", second!, StringComparison.Ordinal);
    }

    [Fact]
    public void Diagnostics_ErrorAndRefusalLinesAreEmittedInFull()
    {
        var condenser = new LogCondenser();
        var errorLine = "[app] click_at result: Error: browser chrome refused at point";
        var refusalLine = "[app] type_text result: target_hwnd=0x1A2B task_tab=42.123 Refused: focused element is the browser address bar";

        Assert.Equal(errorLine, condenser.Process(errorLine));
        Assert.Equal(refusalLine, condenser.Process(refusalLine));
    }

    [Fact]
    public void ConsecutiveSimilarStatusLines_AreCoalesced_AndFlushEmitsSummary()
    {
        var condenser = new LogCondenser();
        var output = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            var result = condenser.Process($"[app] Sync tick {i}");
            if (result is not null) output.Add(result);
        }
        var theme = condenser.Process("[app] Theme: light");
        if (theme is not null) output.Add(theme);
        output.AddRange(condenser.Flush());

        Assert.Contains(output, l => l == "[app] Sync tick 1");
        Assert.Contains(output, l => l == "    ... (4 similar lines suppressed)");
        Assert.Contains(output, l => l == "[app] Theme: light");
        Assert.DoesNotContain(output, l => l.Contains("Sync tick 2", StringComparison.Ordinal));

        var trailing = new LogCondenser();
        var tailOutput = new List<string>();
        for (var i = 1; i <= 3; i++)
        {
            var result = trailing.Process($"[app] Sync tick {i}");
            if (result is not null) tailOutput.Add(result);
        }
        tailOutput.AddRange(trailing.Flush());
        Assert.Contains(tailOutput, l => l == "[app] Sync tick 1");
        Assert.Contains(tailOutput, l => l == "    ... (2 similar lines suppressed)");
    }

    [Fact]
    public void CriticalLines_ArePreservedVerbatim_ErrorsAreNeverSuppressed()
    {
        var condenser = new LogCondenser();
        var critical = new[]
        {
            "Error: failed to open tab",
            "Refused: never use the browser address bar for searches or navigation.",
            "[app] Task failed: 3 actions refused with no progress.",
            "[app] training: promoted skill youtube.play_playlist",
            "[app] Plan set: 3 steps",
            "[app] Confirmation approved: open_url",
            "[app] Confirmation denied: run_command",
            "[app] Log exported to C:\\Temp\\log.txt"
        };

        var output = Run(condenser, critical);

        Assert.Equal(critical, output);

        var repeated = Run(new LogCondenser(), new[] { "Error: boom", "Error: boom", "Error: boom" });
        Assert.Equal(3, repeated.Count(l => l == "Error: boom"));
    }

    [Fact]
    public void LengthOnlySecurityLines_PassThroughWithoutAddedContent()
    {
        var condenser = new LogCondenser();
        var clipboard = "[app] clipboard_copy: ok length=12";
        var typed = "[app] type_text: typed text length=14";

        var output = Run(condenser, new[] { clipboard, typed });

        Assert.Equal(new[] { clipboard, typed }, output);
    }

    [Fact]
    public void Reset_ClearsPendingState_AndRunsAreDeterministic()
    {
        var condenser = new LogCondenser();
        condenser.Process("[health] Checking download links… 1/44");
        condenser.Process("0.00.000.000 W model has unused tensor blk.0");
        condenser.Process("[app] Sync tick 1");

        condenser.Reset();
        Assert.Empty(condenser.Flush());
        Assert.Equal("[app] Theme: dark", condenser.Process("[app] Theme: dark"));

        var first = Run(new LogCondenser(), new[] { FirstDiagnostic, SecondDiagnostic, "[app] Sync tick 1", "[app] Sync tick 2" });
        var second = Run(new LogCondenser(), new[] { FirstDiagnostic, SecondDiagnostic, "[app] Sync tick 1", "[app] Sync tick 2" });
        Assert.Equal(first, second);
    }

    [Fact]
    public void ParallelProcessing_DoesNotThrow_AndFlushReturnsRemaining()
    {
        var condenser = new LogCondenser();
        Parallel.For(0, 4, worker =>
        {
            for (var i = 0; i < 200; i++)
            {
                condenser.Process($"[app] Sync tick {i % 25}");
                condenser.Process($"[server] live | s1 tg=12.{i % 10} tok/s");
            }
        });

        var remaining = condenser.Flush();
        Assert.NotNull(remaining);
        Assert.True(remaining.Count > 0);
    }

    private static List<string> BuildFixture()
    {
        var lines = new List<string>
        {
            "0.00.000.000 I srv initialize: starting local engine",
            "[app] Launching llama-server.exe ...",
            "[server] legend: I=info W=warning E=error; timings use tok/s",
            "[app] Auto launch budget: max context 16,384, max tokens 4,096, batch 512",
            "[server] ready on port 8080 (model loaded: qwen2.5-coder-7b-q4_k_m.gguf)"
        };
        for (var i = 1; i <= 20; i++) lines.Add($"[app] Loading model… {i * 5}%");
        lines.Add("[app] Server is ready on http://127.0.0.1:8080");
        lines.Add("");

        for (var i = 0; i < 140; i++)
            lines.Add($"0.00.000.000 W model has unused tensor blk.{i}.weight.blk.{i}");
        lines.Add("[app] Theme: dark");

        for (var i = 1; i <= 44; i++) lines.Add($"[health] Checking download links… {i}/44");
        lines.Add("[health] Health check complete: 44 links, 0 broken.");
        lines.Add("[health] Removed broken download entry: Old Model (https://example.invalid/old.gguf)");
        lines.Add("[health] Updated download link for Small Model: https://example.invalid/small.gguf");

        for (var i = 1; i <= 18; i++) lines.Add($"[updates] Checking updates… {i}/18");
        lines.Add("[updates] All installed engines are up to date.");
        lines.Add("[updates] llama.cpp: 1.0.0 -> 1.2.0 available.");
        lines.Add("[app] Server stopped.");
        lines.Add("[app] Starting llama-server.exe ...");

        for (var g = 0; g < 16; g++)
        {
            for (var i = 0; i < 20; i++)
            {
                lines.Add($"[server] live | s1 tg={10 + i % 7}.{(i * 3) % 10} tok/s prompt={(i * 11) % 300} gen={(i * 17) % 400} tg_3s={5 + i % 4}.2");
            }
            lines.Add($"[server] s1 done: prompt={128 + g} tok, gen={256 + g * 8} tok, {12.0 + g * 0.5:0.0} tok/s");
        }

        var tools = new[] { "open_url", "click_at", "type_text", "scroll_at", "key_press" };
        for (var i = 0; i < 100; i++)
        {
            var block = i / 20;
            var tool = tools[block % tools.Length];
            var hwnd = $"0x{(0x1A00 + block * 0x100):X}";
            var epoch = 3 + block;
            var tab = $"{40 + block}.123";
            var view = (i % 20) == 0 ? $"v-{1000 + i}" : "v-1000";
            var titleLen = 20 + ((i % 20) == 0 ? 1 : 0);
            lines.Add($"[app] {tool} result: target_hwnd={hwnd} task_tab={tab} task_epoch={epoch} task_owned=true view={view} focus=- address=- exact=- input=true submit_attempted=false submit_blocked=- dispatched=true nav_verified=false semantic_verified=true hint_changed={(block % 2 == 0 ? "true" : "false")} hint_navigated=- settled=true title_len={titleLen}");
        }

        for (var i = 1; i <= 40; i++)
            lines.Add($"[app] Model scan: inspecting candidate folder entry {i} in C:\\Models");
        lines.Add("[app] Model scan failed: access denied to C:\\Models\\broken");

        for (var i = 1; i <= 30; i++) lines.Add($"[app] Sync tick {i}");

        lines.Add("[app] Confirmation approved: open_url");
        lines.Add("[app] Confirmation denied: run_command");
        lines.Add("[app] Plan set: 3 steps for task");
        lines.Add("[app] Plan update: step 2 done");
        lines.Add("[app] macro open_bookmark: opened bookmark 'Docs'");
        lines.Add("[app] training: matched skill youtube.play_playlist");
        lines.Add("[app] training: promoted skill youtube.play_playlist");
        lines.Add("[app] type_text: typed text length=14");
        lines.Add("[app] clipboard_copy: ok length=12");
        lines.Add("Error: failed to open task tab: window handle unavailable");
        lines.Add("Refused: never use the browser address bar for searches or navigation.");
        lines.Add("[app] click_at result: Error: browser chrome at point");
        lines.Add("[app] Task failed: 3 actions in a row failed or were refused with no progress.");
        lines.Add("[app] Task continuation summary: resume from step 2 of 3.");
        lines.Add("[app] Task outcome: completed (verified).");
        lines.Add("[app] Agent stopped: 5 actions in a row failed or were refused with no progress (stuck in a loop).");
        lines.Add("[app] Cleared the Training folder: C:\\Users\\Test\\Training");
        lines.Add("[app] Training folder changed to \"C:\\Users\\Test\\Training\".");
        lines.Add("[app] Log exported to C:\\Users\\Test\\Desktop\\server-log.txt");
        lines.Add("[app] Server stopped.");
        lines.Add("[app] Server is ready on http://127.0.0.1:8080");
        return lines;
    }

    [Fact]
    public void Fixture_IsCondensedAtLeast45Percent_AndKeepsAllCriticalCategories()
    {
        var input = BuildFixture();
        var output = Run(new LogCondenser(), input);
        var joined = string.Join("\n", output);
        var inputChars = input.Sum(l => l.Length);
        var outputChars = output.Sum(l => l.Length);

        Assert.InRange(input.Count, 700, 820);
        Assert.True(output.Count <= input.Count * 0.55,
            $"line reduction too small: {input.Count} -> {output.Count}");
        Assert.True(outputChars <= inputChars * 0.55,
            $"char reduction too small: {inputChars} -> {outputChars}");
        Assert.True(output.Count >= 50, $"over-suppressed: {output.Count} lines remain");

        var required = new[]
        {
            "Error: failed to open task tab",
            "Refused: never use the browser address bar",
            "Task failed:",
            "Task continuation summary:",
            "Task outcome: completed",
            "Server is ready on http://127.0.0.1:8080",
            "[server] s1 done: prompt=128 tok",
            "[server] ready on port 8080",
            "[server] legend:",
            "Auto launch budget: max context",
            "training: promoted skill youtube.play_playlist",
            "training: matched skill youtube.play_playlist",
            "macro open_bookmark: opened bookmark 'Docs'",
            "Plan set: 3 steps for task",
            "Plan update: step 2 done",
            "Confirmation approved: open_url",
            "Confirmation denied: run_command",
            "Log exported to C:\\Users\\Test\\Desktop\\server-log.txt",
            "Health check complete: 44 links, 0 broken.",
            "All installed engines are up to date.",
            "Cleared the Training folder:",
            "Training folder changed to",
            "Server stopped.",
            "Agent stopped: 5 actions",
            "[health] Removing".Replace("Removing", "Removed"),
            "Updated download link for Small Model",
            "Model scan failed: access denied",
            "type_text: typed text length=14",
            "clipboard_copy: ok length=12"
        };
        foreach (var expected in required) Assert.Contains(expected, joined);

        Assert.Contains("repeated 140x", joined);
        Assert.Contains("44 intermediate progress lines coalesced", joined);
        Assert.Contains("39 similar lines suppressed", joined);
        Assert.Contains("29 similar lines suppressed", joined);
        Assert.DoesNotContain("Checking download links… 17/44", joined);
        Assert.DoesNotContain("Loading model… 40%", joined);
        Assert.DoesNotContain("tg=", joined);
        Assert.DoesNotContain("unused tensor blk.12", joined);
    }
}
