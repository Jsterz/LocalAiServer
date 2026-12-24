using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services.Harness;

/// <summary>
/// Registry bridge adapter: wraps an existing advertised tool definition and routes its
/// execution back through the legacy dispatcher through the supplied delegate.
/// </summary>
public sealed class GenericTool : ITool
{
    private readonly Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> _execute;
    private readonly bool _alwaysAsk;
    private readonly bool _networkAvailable;

    public GenericTool(
        ToolDefinition definition,
        RiskLevel risk,
        bool alwaysAsk,
        bool networkAvailable,
        Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> execute)
    {
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        Risk = risk;
        _alwaysAsk = alwaysAsk;
        _networkAvailable = networkAvailable;
    }

    public string Name => Definition.Name;

    public string Description => Definition.Description;

    public ToolDefinition Definition { get; }

    public RiskLevel Risk { get; }

    public bool AlwaysAsk => _alwaysAsk;

    public bool NetworkAvailable => _networkAvailable;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
        _execute(args, context, cancellationToken);
}

/// <summary>
/// Per-call bridge bookkeeping attached to a ToolContext: the original ToolCall (so the
/// legacy switch sees the exact raw argument string) and the rich legacy result (images
/// and metadata) that the compact harness ToolResult cannot carry.
/// </summary>
internal sealed class BridgeCallState
{
    public LocalAiServer.Services.ToolCall? Call { get; set; }

    public LocalAiServer.Services.ToolResult? RichResult { get; set; }

    public bool RecordDesktopReplyState { get; set; } = true;
}

internal static class BridgeCallStates
{
    private static readonly ConditionalWeakTable<ToolContext, BridgeCallState> States = new();

    private static BridgeCallState For(ToolContext context) => States.GetOrCreateValue(context);

    public static void SetCall(ToolContext context, LocalAiServer.Services.ToolCall call) => For(context).Call = call;

    public static LocalAiServer.Services.ToolCall? GetCall(ToolContext context) =>
        States.TryGetValue(context, out var state) ? state.Call : null;

    public static void SetRecordDesktopReplyState(ToolContext context, bool record) =>
        For(context).RecordDesktopReplyState = record;

    public static bool GetRecordDesktopReplyState(ToolContext context) =>
        !States.TryGetValue(context, out var state) || state.RecordDesktopReplyState;

    public static void SetResult(ToolContext context, LocalAiServer.Services.ToolResult result) =>
        For(context).RichResult = result;

    public static bool TryGetResult(ToolContext context, out LocalAiServer.Services.ToolResult result)
    {
        if (States.TryGetValue(context, out var state) && state.RichResult is { } rich)
        {
            result = rich;
            return true;
        }

        result = null!;
        return false;
    }
}
