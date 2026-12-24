using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services.Harness;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>Covers the harness policy and execution gate: network check, confirmation, timeout, cancellation, error translation.</summary>
public sealed class PolicyGateTests
{
    private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement.Clone();

    [Fact]
    public async Task ReadOnlyTool_RunsWithoutConfirm_AndReturnsResultUnchanged()
    {
        var gate = new PolicyGate();
        var expected = new ToolResult(true, "read ok");
        var tool = new FakeTool("list_directory", RiskLevel.ReadOnly, false, true, (_, _, _) => Task.FromResult(expected));
        var confirmCalls = 0;
        var context = CreateContext(confirm: (_, _, _, _) =>
        {
            confirmCalls++;
            return Task.FromResult(false);
        });

        var result = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.Same(expected, result);
        Assert.Equal(0, confirmCalls);
        Assert.Equal(1, tool.ExecuteCount);
    }

    [Fact]
    public async Task RequiresApproval_ConfirmFalse_ReturnsDenied_AndDoesNotExecute()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("write_text_file", RiskLevel.RequiresApproval);
        string? confirmedName = null;
        string? confirmedDetail = null;
        var confirmedAlwaysAsk = true;
        var context = CreateContext(confirm: (name, detail, alwaysAsk, _) =>
        {
            confirmedName = name;
            confirmedDetail = detail;
            confirmedAlwaysAsk = alwaysAsk;
            return Task.FromResult(false);
        });

        var result = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("", result.Summary);
        Assert.Equal("denied by user", result.Error);
        Assert.Equal("denied", result.ErrorKind);
        Assert.Equal("write_text_file", confirmedName);
        Assert.Equal(tool.Description, confirmedDetail);
        Assert.False(confirmedAlwaysAsk);
        Assert.Equal(0, tool.ExecuteCount);
    }

    [Fact]
    public async Task RequiresApproval_ConfirmTrue_Executes()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("write_text_file", RiskLevel.RequiresApproval);
        var confirmCalls = 0;
        var context = CreateContext(confirm: (_, _, _, _) =>
        {
            confirmCalls++;
            return Task.FromResult(true);
        });

        var result = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(1, confirmCalls);
        Assert.Equal(1, tool.ExecuteCount);
    }

    [Fact]
    public async Task AlwaysAsk_ConfirmsEveryCall_EvenWhenReadOnly()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("move_window", RiskLevel.ReadOnly, true, false);
        var confirmCalls = 0;
        var alwaysAskSeen = new List<bool>();
        var context = CreateContext(confirm: (_, _, alwaysAsk, _) =>
        {
            confirmCalls++;
            alwaysAskSeen.Add(alwaysAsk);
            return Task.FromResult(true);
        });

        var first = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);
        var second = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.True(first.Ok);
        Assert.True(second.Ok);
        Assert.Equal(2, confirmCalls);
        Assert.All(alwaysAskSeen, v => Assert.True(v));
        Assert.Equal(2, tool.ExecuteCount);
    }

    [Fact]
    public async Task ExecuteException_SurfacesAsErrorResult_NotThrown()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("run_command", RiskLevel.RequiresApproval, false, true, (_, _, _) => throw new InvalidOperationException("boom"));
        var context = CreateContext(confirm: ConfirmTrue);

        var result = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("", result.Summary);
        Assert.Equal("boom", result.Error);
        Assert.Equal("error", result.ErrorKind);
        Assert.Equal(1, tool.ExecuteCount);
    }

    [Fact]
    public async Task ConfirmException_BecomesErrorResult_NotThrown()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("write_text_file", RiskLevel.RequiresApproval);
        var context = CreateContext(confirm: (_, _, _, _) => throw new InvalidOperationException("confirm failed"));

        var result = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("confirm failed", result.Error);
        Assert.Equal("error", result.ErrorKind);
        Assert.Equal(0, tool.ExecuteCount);
    }

    [Fact]
    public async Task Timeout_ReturnsTimeoutResult()
    {
        var gate = new PolicyGate(TimeSpan.FromMilliseconds(50));
        var tool = new FakeTool("web_fetch", RiskLevel.ReadOnly, false, true, async (_, _, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ToolResult(true, "unreachable");
        });

        var result = await gate.GateAsync(tool, EmptyArgs, CreateContext(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("", result.Summary);
        Assert.Equal("timed out after 50ms", result.Error);
        Assert.Equal("timeout", result.ErrorKind);
        Assert.Equal(1, tool.ExecuteCount);
    }

    [Fact]
    public void DefaultTimeout_ExposesExact120sMessage()
    {
        var gate = new PolicyGate();

        Assert.Equal("timed out after 120s", gate.TimeoutMessage);
    }

    [Fact]
    public async Task NetworkReadOnly_BlocksNonNetworkTool_WithoutConfirmOrExecute()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("run_command", RiskLevel.RequiresApproval, false, false);
        var confirmCalls = 0;
        var context = CreateContext(
            confirm: (_, _, _, _) =>
            {
                confirmCalls++;
                return Task.FromResult(true);
            },
            networkReadOnly: true);

        var result = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("", result.Summary);
        Assert.Equal("not available in network chat", result.Error);
        Assert.Equal("refused", result.ErrorKind);
        Assert.Equal(0, confirmCalls);
        Assert.Equal(0, tool.ExecuteCount);
    }

    [Fact]
    public async Task NetworkReadOnly_AllowsNetworkAvailableReadOnlyTool()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("web_search", RiskLevel.ReadOnly, false, true);
        var context = CreateContext(networkReadOnly: true);

        var result = await gate.GateAsync(tool, EmptyArgs, context, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(1, tool.ExecuteCount);
    }

    [Fact]
    public async Task PreCancelledToken_ShortCircuits_WithoutConfirmOrExecute()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("list_directory", RiskLevel.ReadOnly, false, true);
        var confirmCalls = 0;
        var context = CreateContext(confirm: (_, _, _, _) =>
        {
            confirmCalls++;
            return Task.FromResult(true);
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await gate.GateAsync(tool, EmptyArgs, context, cts.Token);

        Assert.False(result.Ok);
        Assert.Equal("", result.Summary);
        Assert.Equal("cancelled", result.Error);
        Assert.Equal("cancelled", result.ErrorKind);
        Assert.Equal(0, confirmCalls);
        Assert.Equal(0, tool.ExecuteCount);
    }

    [Fact]
    public async Task CallerCancellationDuringExecution_ReturnsCancelledResult()
    {
        var gate = new PolicyGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new FakeTool("web_fetch", RiskLevel.ReadOnly, false, true, async (_, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ToolResult(true, "unreachable");
        });
        using var cts = new CancellationTokenSource();

        var pending = gate.GateAsync(tool, EmptyArgs, CreateContext(), cts.Token);
        await started.Task;
        cts.Cancel();
        var result = await pending;

        Assert.False(result.Ok);
        Assert.Equal("cancelled", result.Error);
        Assert.Equal("cancelled", result.ErrorKind);
    }

    [Fact]
    public async Task Logging_ContainsToolNameButNeverArgumentContents()
    {
        var gate = new PolicyGate();
        var tool = new FakeTool("write_text_file", RiskLevel.RequiresApproval);
        var logs = new List<string>();
        var context = CreateContext(confirm: ConfirmTrue, logs: logs);
        var args = JsonDocument.Parse("""{"path":"C:\\secret\\file.txt","content":"super-secret-text"}""").RootElement.Clone();

        var result = await gate.GateAsync(tool, args, context, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.NotEmpty(logs);
        Assert.Contains(logs, line => line.Contains("write_text_file", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("super-secret-text", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("secret", StringComparison.Ordinal));
    }

    private static Task<bool> ConfirmTrue(string name, string detail, bool alwaysAsk, CancellationToken ct) =>
        Task.FromResult(true);

    private static ToolContext CreateContext(
        Func<string, string, bool, CancellationToken, Task<bool>>? confirm = null,
        bool networkReadOnly = false,
        List<string>? logs = null)
    {
        confirm ??= (_, _, _, _) => Task.FromResult(true);
        logs ??= new List<string>();
        return new ToolContext(confirm, logs.Add, null, networkReadOnly, new FakeArtifactStore(), new AppSettings());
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
        private readonly Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> _execute;

        public FakeTool(
            string name,
            RiskLevel risk = RiskLevel.ReadOnly,
            bool alwaysAsk = false,
            bool networkAvailable = true,
            Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>>? execute = null)
        {
            Name = name;
            Risk = risk;
            AlwaysAsk = alwaysAsk;
            NetworkAvailable = networkAvailable;
            _execute = execute ?? ((_, _, _) => Task.FromResult(new ToolResult(true, "ok")));
        }

        public string Name { get; }

        public string Description => $"{Name} test tool";

        public ToolDefinition Definition => new(Name, Description, EmptySchema);

        public RiskLevel Risk { get; }

        public bool AlwaysAsk { get; }

        public bool NetworkAvailable { get; }

        public int ExecuteCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            return _execute(args, context, cancellationToken);
        }
    }
}