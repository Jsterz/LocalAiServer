using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>Tests for the agent process sandbox, Strata catalog, log trimming and update checks.</summary>
public sealed class MaintenanceAndSandboxTests
{
    [Fact]
    public void EngineUpdateParsers_ReadInstalledAndLatestVersions()
    {
        Assert.Equal("0.11.0", EngineUpdateService.ParseSemanticVersion("v0.11.0 (14a54d7236)"));
        Assert.Equal("0.2.40", EngineUpdateService.ParseSemanticVersion("strata 0.2.40 (build 0.1.92; python 3.12)"));
        Assert.True(EngineUpdateService.IsNewerVersion("0.11.1", "0.11.0"));
        Assert.True(EngineUpdateService.IsNewerVersion("0.2.40", "0.2.39"));
        Assert.False(EngineUpdateService.IsNewerVersion("0.2.40", "0.2.40"));
        Assert.False(EngineUpdateService.IsNewerVersion("0.2.40", "unknown"));

        Assert.Equal(13645, EngineUpdateService.ParseLlamaBuild(
            "version: 1.2.0-dev (build 13645, commit 147ebbd51)"));
        Assert.True(EngineUpdateService.TryParseLlamaTag("b13649", out var build));
        Assert.Equal(13649, build);
        Assert.False(EngineUpdateService.TryParseLlamaTag("v1.0", out _));

        var report = new EngineUpdateReport(new[]
        {
            new EngineUpdateStatus(EngineKind.Basalt, "Basalt", "v0.10.0", "v0.11.0", true),
            new EngineUpdateStatus(EngineKind.LlamaCpp, "llama.cpp", "build 13645", "build 13649", true),
            new EngineUpdateStatus(EngineKind.Strata, "Strata", "v0.2.40", "v0.2.40", false)
        });
        Assert.True(report.AnyUpdateAvailable);
        Assert.Contains("Update available", report.Summary);
        Assert.Contains("Basalt v0.10.0 -> v0.11.0", report.Summary);

        var upToDate = new EngineUpdateReport(new[]
        {
            new EngineUpdateStatus(EngineKind.Basalt, "Basalt", "v0.11.0", "v0.11.0", false)
        });
        Assert.False(upToDate.AnyUpdateAvailable);
        Assert.Contains("up to date", upToDate.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StrataCatalog_HasCompatibleDownloadableModels()
    {
        var models = ModelCatalog.GetModels(EngineKind.Strata);
        Assert.NotEmpty(models);
        Assert.All(models, model =>
        {
            Assert.Equal(EngineKind.Strata, model.Engine);
            Assert.NotEmpty(model.Files);
            Assert.All(model.Files, file =>
            {
                Assert.StartsWith("https://huggingface.co/", file.Url);
                Assert.EndsWith(".gguf", file.FileName, StringComparison.OrdinalIgnoreCase);
            });
        });
        Assert.Contains(models, model => model.Name.Contains("Glimmer", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(models, model => model.Name.Contains("Qwen3.6", StringComparison.OrdinalIgnoreCase));

        using var dir = new TestDirectory();
        var items = ModelCatalog.BuildDownloadList(EngineKind.Strata, 32, 16, dir.Path);
        Assert.NotEmpty(items);
        Assert.Single(items, item => item.IsRecommended);
        Assert.DoesNotContain(items, item => item.Model.Name.Contains("Huge", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AgentProcessTracker_RecordsAndKillsStartedProcess()
    {
        var before = AgentProcessTracker.SnapshotProcessIds();
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 30 127.0.0.1 > nul",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(process);

        Assert.True(AgentProcessTracker.TrackStarted(process, before, "test"));
        Assert.Contains(process!.Id, AgentProcessTracker.TrackedProcessIds);

        AgentProcessTracker.KillAll();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { process.WaitForExit(8000); } catch { /* already gone */ }
        Assert.True(process.HasExited, "Agent-started process was not stopped by sandbox cleanup.");
    }

    [Fact]
    public void WebChatPage_TrimsBrowserHistoryToBoundedCircularLimit()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "LocalAiServer.csproj")))
            root = root.Parent;
        Assert.NotNull(root);
        var code = File.ReadAllText(Path.Combine(root!.FullName, "Services", "WebChatServer.cs"));

        Assert.Contains("MAX_HISTORY_MESSAGES", code);
        Assert.Contains("trimHistory()", code);
        Assert.Contains("history.shift()", code);
    }
}
