using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for Ollama model listing: a cancelled refresh must propagate cancellation
/// before probing another port or launching the CLI, and /api/tags parsing keeps
/// its existing name/size rules without touching a real Ollama server.
/// </summary>
public sealed class EngineCatalogTests
{
    [Theory]
    [InlineData(EngineCatalog.DefaultOllamaPort)]
    [InlineData(EngineCatalog.DefaultOllamaPort + 1)]
    public async Task ListOllamaModelsAsync_PreCancelledToken_ThrowsWithoutFallbackOrCli(int preferredPort)
    {
        using var temp = new TestDirectory();
        var fakeCli = Path.Combine(temp.Path, "ollama.exe");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => EngineCatalog.ListOllamaModelsAsync(fakeCli, preferredPort, cts.Token));
    }

    [Fact]
    public void ParseOllamaTagsJson_NormalResponse_ReturnsNamesAndFormattedSizes()
    {
        const string json = """
            {
              "models": [
                { "name": "llama3:8b", "size": 5368709120 },
                { "name": "qwen2.5:7b", "size": 524288000 },
                { "name": "just-name" },
                { "name": "zero-size", "size": 0 },
                { "size": 1024 },
                { "name": "   ", "size": 1024 }
              ]
            }
            """;

        var models = EngineCatalog.ParseOllamaTagsJson(json);

        Assert.NotNull(models);
        var expectedGb = (5368709120L / 1024d / 1024d / 1024d).ToString("0.0") + " GB";
        Assert.Equal(
            new List<(string Name, string Size)>
            {
                ("llama3:8b", expectedGb),
                ("qwen2.5:7b", "500 MB"),
                ("just-name", ""),
                ("zero-size", "")
            },
            models);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"models\":null}")]
    [InlineData("{\"models\":{}}")]
    public void ParseOllamaTagsJson_MissingOrInvalidModels_ReturnsNull(string json)
    {
        Assert.Null(EngineCatalog.ParseOllamaTagsJson(json));
    }

    [Theory]
    [InlineData("int8", "int8")]
    [InlineData("nvfp4", "nvfp4")]
    [InlineData("bogus", "int8")]
    public void BasaltStartInfo_PassesSelectedContextAndKvFormat(string configuredKv, string expectedKv)
    {
        var settings = new AppSettings
        {
            ContextSize = 131072,
            BasaltKvFormat = configuredKv,
            BasaltResidentBudgetGb = 4
        };

        var startInfo = EngineCatalog.Get(EngineKind.Basalt)
            .BuildStartInfo(@"C:\fake\bin\basalt.exe", settings, @"C:\fake\model.basalt");

        var args = new List<string>(startInfo.ArgumentList);
        var contextIndex = args.IndexOf("--max-context");
        Assert.True(contextIndex >= 0);
        Assert.Equal("131072", args[contextIndex + 1]);
        var kvIndex = args.IndexOf("--kv");
        Assert.True(kvIndex >= 0);
        Assert.Equal(expectedKv, args[kvIndex + 1]);
    }

    [Theory]
    [InlineData(8192, "int8", 8192L * 12100)]
    [InlineData(131072, "int8", 131072L * 12100)]
    [InlineData(131072, "nvfp4", 131072L * 7300)]
    [InlineData(131072, "NVFP4", 131072L * 7300)]
    [InlineData(0, "int8", 0)]
    public void EstimateKvBytes_UsesFormatSpecificBytesPerToken(int context, string kv, long expected)
    {
        Assert.Equal(expected, EngineCatalog.EstimateKvBytes(context, kv));
    }

    [Fact]
    public void SelectableEngines_OnlyOffersInstalledEnginesInStableOrder()
    {
        var choices = EngineCatalog.SelectableEngines(
            new[] { EngineKind.Ollama, EngineKind.Basalt, EngineKind.Ollama });

        Assert.Equal(new[] { EngineKind.Basalt, EngineKind.Ollama }, choices);
    }

    [Fact]
    public void SelectableEngines_NoInstalledEngines_ReturnsEmpty()
    {
        Assert.Empty(EngineCatalog.SelectableEngines(Array.Empty<EngineKind>()));
    }

    [Fact]
    public void ResolveSelection_KeepsInstalledChoiceOrFallsBackToFirstInstalled()
    {
        var choices = new[] { EngineKind.Basalt, EngineKind.LlamaCpp };

        Assert.Equal(EngineKind.LlamaCpp,
            EngineCatalog.ResolveSelection(EngineKind.LlamaCpp, choices));
        Assert.Equal(EngineKind.Basalt,
            EngineCatalog.ResolveSelection(EngineKind.Ollama, choices));
        Assert.Null(EngineCatalog.ResolveSelection(EngineKind.Basalt, Array.Empty<EngineKind>()));
    }
}
