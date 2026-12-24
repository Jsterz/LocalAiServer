using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services.Harness;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>Covers the harness contracts: ITool, ToolResult, RiskLevel, and ToolRegistry.</summary>
public sealed class HarnessContractsTests
{
    [Fact]
    public void Register_DuplicateName_ThrowsInvalidOperationException()
    {
        var registry = new ToolRegistry();
        registry.Register(new FakeTool("read_text_file"));

        var ex = Assert.Throws<InvalidOperationException>(() => registry.Register(new FakeTool("read_text_file")));
        Assert.Contains("read_text_file", ex.Message);
    }

    [Fact]
    public void GetAndGetAll_RoundTripRegisteredTools_CaseSensitive()
    {
        var registry = new ToolRegistry();
        var first = new FakeTool("list_directory");
        var second = new FakeTool("web_search");
        registry.Register(first);
        registry.Register(second);

        Assert.Same(first, registry.Get("list_directory"));
        Assert.Same(second, registry.Get("web_search"));
        Assert.Null(registry.Get("LIST_DIRECTORY"));
        Assert.Null(registry.Get("missing_tool"));

        var all = registry.GetAll();
        Assert.Equal(2, all.Count);
        Assert.Contains(first, all);
        Assert.Contains(second, all);
    }

    [Fact]
    public void GetDefinitions_FiltersByNetworkAvailability_WhenReadOnlyOnly()
    {
        var registry = new ToolRegistry();
        registry.Register(new FakeTool("web_search", networkAvailable: true));
        registry.Register(new FakeTool("run_command", networkAvailable: false));

        var networkOnly = registry.GetDefinitions(networkReadOnlyOnly: true);
        Assert.Single(networkOnly);
        Assert.Equal("web_search", networkOnly[0].Name);

        var all = registry.GetDefinitions(networkReadOnlyOnly: false);
        Assert.Equal(2, all.Count);
        Assert.Equal(new[] { "web_search", "run_command" }, all.Select(d => d.Name).ToArray());
    }

    [Fact]
    public void TryGetRisk_ReturnsRegisteredRisk_AndFalseForUnknown()
    {
        var registry = new ToolRegistry();
        registry.Register(new FakeTool("run_command", risk: RiskLevel.RequiresApproval));

        Assert.True(registry.TryGetRisk("run_command", out var risk));
        Assert.Equal(RiskLevel.RequiresApproval, risk);
        Assert.False(registry.TryGetRisk("missing_tool", out _));
    }

    [Fact]
    public void ToolResult_DefaultErrorFields_AreNull()
    {
        var result = new ToolResult(true, "done");

        Assert.True(result.Ok);
        Assert.Equal("done", result.Summary);
        Assert.Null(result.Error);
        Assert.Null(result.ErrorKind);
    }

    [Fact]
    public async Task ToolContext_ExposesConstructorValues()
    {
        var settings = new AppSettings();
        var artifacts = new FakeArtifactStore();
        Func<string, string, bool, CancellationToken, Task<bool>> confirm = (_, _, _, _) => Task.FromResult(true);
        var logs = new List<string>();
        var context = new ToolContext(confirm, logs.Add, new[] { @"C:\Models" }, networkReadOnly: true, artifacts, settings);

        Assert.Same(confirm, context.ConfirmAsync);
        Assert.Equal(@"C:\Models", Assert.Single(context.AllowedFolders!));
        Assert.True(context.NetworkReadOnly);
        Assert.Same(artifacts, context.Artifacts);
        Assert.Same(settings, context.Settings);
        context.Log("tool ran");
        Assert.Equal("tool ran", Assert.Single(logs));

        var tool = new FakeTool("read_text_file");
        var result = await tool.ExecuteAsync(JsonDocument.Parse("{}").RootElement.Clone(), context, CancellationToken.None);
        Assert.True(result.Ok);
    }

    private sealed class FakeArtifactStore : IArtifactStore
    {
        public Task<ArtifactRef> SaveAsync(string kind, string fileName, byte[] content, CancellationToken ct) =>
            Task.FromResult(new ArtifactRef(System.Guid.NewGuid().ToString("N")[..8], kind + "/" + fileName, kind, content.LongLength));

        public Task<ArtifactRef> SaveTextAsync(string kind, string fileName, string text, CancellationToken ct) =>
            SaveAsync(kind, fileName, System.Text.Encoding.UTF8.GetBytes(text), ct);
    }

    private sealed class FakeTool : ITool
    {
        private static readonly JsonElement EmptySchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

        public FakeTool(
            string name,
            RiskLevel risk = RiskLevel.ReadOnly,
            bool alwaysAsk = false,
            bool networkAvailable = true)
        {
            Name = name;
            Risk = risk;
            AlwaysAsk = alwaysAsk;
            NetworkAvailable = networkAvailable;
        }

        public string Name { get; }

        public string Description => $"{Name} test tool";

        public ToolDefinition Definition => new(Name, Description, EmptySchema);

        public RiskLevel Risk { get; }

        public bool AlwaysAsk { get; }

        public bool NetworkAvailable { get; }

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult(true, "ok"));
    }
}
