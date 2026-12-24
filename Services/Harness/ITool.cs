using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services.Harness;

/// <summary>How much trust a tool needs before it may run.</summary>
public enum RiskLevel
{
    ReadOnly,
    SafeWrite,
    RequiresApproval
}

/// <summary>Outcome of one tool call; failures travel in the result, never as exceptions to the chat loop.</summary>
public sealed record ToolResult(bool Ok, string Summary, string? Error = null, string? ErrorKind = null);

/// <summary>OpenAI-style function definition for a registered tool.</summary>
public sealed record ToolDefinition(string Name, string Description, JsonElement Parameters);

/// <summary>Execution context passed to every tool.</summary>
public sealed class ToolContext
{
    public ToolContext(
        Func<string, string, bool, CancellationToken, Task<bool>> confirm,
        Action<string> log,
        IReadOnlyList<string>? allowedFolders,
        bool networkReadOnly,
        IArtifactStore artifacts,
        AppSettings settings)
    {
        ConfirmAsync = confirm;
        Log = log;
        AllowedFolders = allowedFolders;
        NetworkReadOnly = networkReadOnly;
        Artifacts = artifacts;
        Settings = settings;
    }

    /// <summary>Allow/Deny confirmation matching the app's existing ConfirmToolAsync flow.</summary>
    public Func<string, string, bool, CancellationToken, Task<bool>> ConfirmAsync { get; }

    public Action<string> Log { get; }

    public IReadOnlyList<string>? AllowedFolders { get; }

    public bool NetworkReadOnly { get; }

    public IArtifactStore Artifacts { get; }

    public AppSettings Settings { get; }
}

/// <summary>A single harness-callable tool.</summary>
public interface ITool
{
    string Name { get; }

    string Description { get; }

    ToolDefinition Definition { get; }

    RiskLevel Risk { get; }

    bool AlwaysAsk { get; }

    bool NetworkAvailable { get; }

    Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken);
}
