using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Covers the extended agent toolset: file metadata/content search, process
/// listing, file management tools, and the guarantee that every advertised
/// tool definition has a dispatcher case.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class AgentToolsetTests
{
    [Fact]
    public void PcTools_FileAgentOperations_WorkEndToEnd()
    {
        using var dir = new TestDirectory();
        var root = Path.Combine(dir.Path, "agent");
        var created = PcTools.CreateDirectory(root);
        Assert.Contains("Created folder", created, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(root));

        var first = Path.Combine(root, "notes.txt");
        var second = Path.Combine(root, "notes-copy.txt");
        var moved = Path.Combine(root, "moved.txt");
        Assert.Contains("Wrote", PcTools.WriteTextFile(first, "alpha\nbeta\n"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Appended", PcTools.AppendTextFile(first, "gamma\n"), StringComparison.OrdinalIgnoreCase);

        var info = PcTools.GetFileInfo(first);
        Assert.Contains("File:", info);
        Assert.Contains("Size:", info);
        Assert.Contains("Modified:", info);

        var search = PcTools.SearchTextFiles(root, "beta", "*.txt");
        Assert.Contains("2: beta", search);
        Assert.DoesNotContain("gamma", search);

        var caseSensitive = PcTools.SearchTextFiles(root, "BETA", "*.txt", caseSensitive: true);
        Assert.Contains("No text matches", caseSensitive, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("Copied", PcTools.CopyFile(first, second), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(second));
        Assert.True(PcTools.CopyFile(first, second).Contains("already exists", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Copied", PcTools.CopyFile(first, second, overwrite: true), StringComparison.OrdinalIgnoreCase);

        Assert.Contains("Moved", PcTools.MoveFile(second, moved), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(moved));
        Assert.Contains("gamma", PcTools.ReadTextFile(moved));
    }

    [Fact]
    public void PcTools_SearchTextFiles_RestrictedRoots_StaysInsideAllowedFolders()
    {
        using var dir = new TestDirectory();
        var allowed = Path.Combine(dir.Path, "allowed");
        var outside = Path.Combine(dir.Path, "outside");
        Directory.CreateDirectory(allowed);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(allowed, "inside.txt"), "needle inside");
        File.WriteAllText(Path.Combine(outside, "outside.txt"), "needle outside");
        var roots = new[] { allowed };

        var inside = PcTools.SearchTextFiles(allowed, "needle", "*.txt", allowedRoots: roots);
        Assert.Contains("needle inside", inside);
        var denied = PcTools.SearchTextFiles(outside, "needle", "*.txt", allowedRoots: roots);
        Assert.Contains("access denied", denied, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("needle outside", denied);
    }

    [Fact]
    public void PcTools_ListProcesses_ReturnsCurrentProcess()
    {
        var current = Process.GetCurrentProcess().ProcessName;
        var result = PcTools.ListProcesses(current, limit: 100);

        Assert.Contains(current, result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("pid", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PcTools_GetFileInfo_MissingPath_ReturnsError()
    {
        using var dir = new TestDirectory();
        var result = PcTools.GetFileInfo(Path.Combine(dir.Path, "missing.txt"));
        Assert.Contains("not found", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToolDefinitions_AllHaveDispatcherCases_AndIncludeExtendedAgentTools()
    {
        var json = ChatClient.ToolContractsJsonForTests();
        var repoRoot = FindRepoRoot();
        var controller = File.ReadAllText(Path.Combine(repoRoot, "Services", "ChatController.cs"));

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

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        foreach (var expected in new[]
                 {
                     "get_file_info", "search_text_files", "list_processes",
                     "create_directory", "append_text_file", "copy_file", "move_file", "open_file",
                     "run_macro", "list_macros"
                 })
        {
            Assert.Contains(expected, names);
        }

        var registry = new ChatClient().Registry;
        foreach (var name in names)
        {
            Assert.True(
                registry.Get(name) is not null || controller.Contains($"case \"{name}\":"),
                $"Tool '{name}' has neither a registry entry nor a dispatcher case.");
        }
    }

    [Fact]
    public void FitToolsToContext_SmallWindow_KeepsCompleteAgentToolsetIncludingOpenUrl()
    {
        var allTools = ChatClient.AllToolDefinitionsForTests();
        var fitted = ChatClient.FitToolsToContext(
            allTools,
            contextTokens: 8192,
            fullPromptTokens: 1800,
            compactPromptTokens: 1200,
            userQuery: "play my anime playlist");

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(fitted));
        var names = doc.RootElement.EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToList();
        Assert.Equal(allTools.Length, fitted.Length);
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        foreach (var expected in new[]
                 {
                     "open_url", "screenshot", "web_search", "web_fetch",
                     "search_resources", "read_resource", "list_history",
                     "read_text_file", "write_text_file", "run_command", "wait"
                 })
        {
            Assert.Contains(expected, names);
        }
        Assert.True(ChatClient.EstimatePromptTokens(fitted) <= 8192 - 1800 - 512 - 2048);
    }

    [Fact]
    public async Task NetworkChat_ExtendedReadTools_AreAllowed_IncludingRestrictedSearch()
    {
        using var dir = new TestDirectory();
        var models = Path.Combine(dir.Path, "Models");
        var outside = Path.Combine(dir.Path, "Outside");
        Directory.CreateDirectory(models);
        Directory.CreateDirectory(outside);
        var insideFile = Path.Combine(models, "inside.txt");
        var outsideFile = Path.Combine(outside, "outside.txt");
        File.WriteAllText(insideFile, "find me inside");
        File.WriteAllText(outsideFile, "find me outside");

        var settingsService = new SettingsService();
        settingsService.Settings.ModelsFolder = models;
        settingsService.Settings.ResourcesFolder = Path.Combine(dir.Path, "Resources");
        settingsService.Settings.TrainingFolder = Path.Combine(dir.Path, "Training");
        settingsService.Settings.EnginesFolder = Path.Combine(dir.Path, "Engines");
        using var server = new EngineServerManager();
        var controller = new ChatController(
            settingsService, server, new ResourceStore(), () => "test-model", () => null, _ => { });

        var info = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("1", "get_file_info", JsonSerializer.Serialize(new { path = insideFile })),
            CancellationToken.None);
        Assert.Contains("File:", info.Text);

        var search = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("2", "search_text_files", JsonSerializer.Serialize(new { folder = models, query = "find me" })),
            CancellationToken.None);
        Assert.Contains("inside.txt", search.Text);
        Assert.DoesNotContain("outside", search.Text, StringComparison.OrdinalIgnoreCase);

        var denied = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("3", "search_text_files", JsonSerializer.Serialize(new { folder = outside, query = "find me" })),
            CancellationToken.None);
        Assert.Contains("access denied", denied.Text, StringComparison.OrdinalIgnoreCase);

        var mutating = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("4", "create_directory", JsonSerializer.Serialize(new { path = Path.Combine(models, "new") })),
            CancellationToken.None);
        Assert.Contains("not available in network chat", mutating.Text, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(models, "new")));
    }

    [Fact]
    public void BookmarkSitePipelineHint_IsAdvertised()
    {
        var hint = ChatClient.BuildToolHint(new AppSettings(), hasResources: true);
        Assert.Contains("list_bookmark_sites", hint);
        Assert.Contains("Bookmark-site pipeline", hint);
        Assert.Contains("one candidate per site", hint);
        Assert.Contains("Never substitute browser-history entries", hint);
        Assert.Contains("stalled candidate", hint);
        Assert.DoesNotContain("list_history", hint);
    }

    [Fact]
    public void CandidateTools_AdvertisedWithSchemas_AndInToolHint()
    {
        var json = ChatClient.ToolContractsJsonForTests();
        using var doc = JsonDocument.Parse(json);
        var functions = doc.RootElement.EnumerateArray()
            .Select(t => t.GetProperty("function"))
            .ToDictionary(f => f.GetProperty("name").GetString()!, f => f, StringComparer.Ordinal);

        Assert.True(functions.ContainsKey("set_candidates"));
        Assert.True(functions.ContainsKey("candidate_result"));

        var setCandidates = functions["set_candidates"].GetProperty("parameters");
        var candidatesProp = setCandidates.GetProperty("properties").GetProperty("candidates");
        Assert.Equal("array", candidatesProp.GetProperty("type").GetString());
        Assert.Equal("string", candidatesProp.GetProperty("items").GetProperty("type").GetString());
        Assert.Contains("candidates", setCandidates.GetProperty("required").EnumerateArray().Select(e => e.GetString()));

        var candidateResult = functions["candidate_result"].GetProperty("parameters");
        var props = candidateResult.GetProperty("properties");
        Assert.True(props.TryGetProperty("status", out _));
        Assert.True(props.TryGetProperty("note", out _));
        Assert.Contains("status", candidateResult.GetProperty("required").EnumerateArray().Select(e => e.GetString()));

        var hint = ChatClient.BuildToolHint(new AppSettings(), hasResources: true);
        Assert.Contains("set_candidates", hint);
        Assert.Contains("candidate_result", hint);
        Assert.Contains("candidate loop", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("exhausted", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("set_candidates", json);
        Assert.Contains("candidate_result", json);
    }

    [Fact]
    public async Task CandidateTools_DispatchThroughChatController_AdvanceBlockSkipSuccessAndExhaust()
    {
        PcTools.ResetTaskCandidateLoop();
        using var server = new EngineServerManager();
        var settingsService = new SettingsService();
        var controller = new ChatController(
            settingsService, server, new ResourceStore(), () => "test-model", () => null, _ => { });
        try
        {
            var noList = await controller.ExecuteToolAsync(
                new ToolCall("0", "candidate_result", JsonSerializer.Serialize(new { status = "failed" })),
                CancellationToken.None);
            Assert.Contains("no candidate list exists yet", noList.Text, StringComparison.OrdinalIgnoreCase);

            var empty = await controller.ExecuteToolAsync(
                new ToolCall("0b", "set_candidates", JsonSerializer.Serialize(new { candidates = Array.Empty<string>() })),
                CancellationToken.None);
            Assert.StartsWith("Error:", empty.Text);
            Assert.Contains("at least one candidate", empty.Text, StringComparison.OrdinalIgnoreCase);

            var set = await controller.ExecuteToolAsync(
                new ToolCall("1", "set_candidates", JsonSerializer.Serialize(new
                {
                    goal = "try sites",
                    candidates = new[] { "siteA", "siteB", "siteC" }
                })),
                CancellationToken.None);
            Assert.Contains("Candidate #1/3 (active): siteA", set.Text);
            Assert.Contains("Active candidate #1/3: siteA", set.Text);
            Assert.Equal(0, PcTools.ActiveTaskCandidateIndex);
            Assert.Equal("siteA", PcTools.GetActiveTaskCandidate()!.Label);

            var failed = await controller.ExecuteToolAsync(
                new ToolCall("2", "candidate_result", JsonSerializer.Serialize(new { status = "failed", note = "not there" })),
                CancellationToken.None);
            Assert.Contains("marked failed", failed.Text);
            Assert.Contains("Active candidate #2/3: siteB", failed.Text);
            var entries = PcTools.SnapshotTaskCandidates();
            Assert.Equal(PcTools.TaskCandidateStatus.Failed, entries[0].Status);
            Assert.Equal("not there", entries[0].Note);
            Assert.Equal(1, entries[0].Attempts);

            var blocked = await controller.ExecuteToolAsync(
                new ToolCall("3", "candidate_result", JsonSerializer.Serialize(new { status = "blocked", note = "login wall" })),
                CancellationToken.None);
            Assert.Contains("marked blocked", blocked.Text);
            Assert.Contains("Active candidate #3/3: siteC", blocked.Text);

            var skipped = await controller.ExecuteToolAsync(
                new ToolCall("4", "candidate_result", JsonSerializer.Serialize(new { status = "skipped", note = "wrong site" })),
                CancellationToken.None);
            Assert.StartsWith("Error:", skipped.Text);
            Assert.Contains("all candidates exhausted", skipped.Text, StringComparison.OrdinalIgnoreCase);
            Assert.True(PcTools.IsTaskCandidateLoopExhausted);
            Assert.Equal(-1, PcTools.ActiveTaskCandidateIndex);

            var afterExhausted = await controller.ExecuteToolAsync(
                new ToolCall("5", "candidate_result", JsonSerializer.Serialize(new { status = "failed" })),
                CancellationToken.None);
            Assert.StartsWith("Error:", afterExhausted.Text);
            Assert.Contains("exhausted", afterExhausted.Text, StringComparison.OrdinalIgnoreCase);

            var invalidStatus = await controller.ExecuteToolAsync(
                new ToolCall("6", "candidate_result", JsonSerializer.Serialize(new { status = "maybe" })),
                CancellationToken.None);
            Assert.StartsWith("Error:", invalidStatus.Text);
            Assert.Contains("unknown candidate status", invalidStatus.Text, StringComparison.OrdinalIgnoreCase);

            PcTools.SetTaskCandidates(new[] { "first", "second" });
            var success = await controller.ExecuteToolAsync(
                new ToolCall("7", "candidate_result", JsonSerializer.Serialize(new { status = "success", note = "verified" })),
                CancellationToken.None);
            Assert.Contains("succeeded", success.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Loop complete", success.Text, StringComparison.OrdinalIgnoreCase);
            Assert.True(PcTools.IsTaskCandidateLoopComplete);
            Assert.False(PcTools.IsTaskCandidateLoopExhausted);

            var afterComplete = await controller.ExecuteToolAsync(
                new ToolCall("8", "candidate_result", JsonSerializer.Serialize(new { status = "failed" })),
                CancellationToken.None);
            Assert.StartsWith("Error:", afterComplete.Text);
            Assert.Contains("already complete", afterComplete.Text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            PcTools.ResetTaskCandidateLoop();
        }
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
