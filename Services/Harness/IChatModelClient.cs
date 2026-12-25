using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services.Harness;

/// <summary>
/// Provider abstraction over the model's streaming chat loop. Both llama.cpp (local)
/// and remote APIs speak OpenAI-style SSE; their parsing differences live in
/// <c>ChatClient.ParseDelta</c>/<c>ParseObjectChunk</c>, so adapters own parsing
/// differences and the harness loop stays provider-agnostic.
/// </summary>
public sealed record ChatModelCompletion(string Text, IReadOnlyList<ToolCall> ToolCalls, string? FinishReason = null, long? PromptTokens = null, long? CompletionTokens = null);

public interface IChatModelClient
{
    /// <summary>
    /// Sends a single OpenAI-compatible completion request verbatim (no desktop system prompt,
    /// no built-in tools) and aggregates the model's text and tool calls.
    /// </summary>
    Task<ChatModelCompletion> CompleteOpenAiAsync(
        ChatTarget target,
        IReadOnlyDictionary<string, object?> payload,
        Action<string>? log,
        CancellationToken cancellationToken);

    IAsyncEnumerable<string> StreamOpenAiAsync(
        ChatTarget target,
        IReadOnlyDictionary<string, object?> payload,
        Action<string>? log,
        CancellationToken cancellationToken);

    IAsyncEnumerable<string> StreamOpenAiRawAsync(
        ChatTarget target,
        IReadOnlyDictionary<string, object?> payload,
        Action<string>? log,
        CancellationToken cancellationToken);

    IAsyncEnumerable<string> StreamWithToolsAsync(
        ChatTarget target,
        IReadOnlyList<ChatTurn> turns,
        AppSettings settings,
        Func<ToolCall, CancellationToken, Task<LocalAiServer.Services.ToolResult>> executeTool,
        CancellationToken cancellationToken,
        string? resourceContext = null,
        AgentDeadlineTracker? agentDeadline = null,
        bool includePcTools = true,
        string? environmentContext = null,
        int? contextTokens = null,
        Func<bool>? planIncomplete = null,
        Action<string>? log = null,
        string? trainingContext = null);
}
