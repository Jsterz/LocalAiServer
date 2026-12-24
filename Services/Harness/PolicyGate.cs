using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services.Harness;

/// <summary>
/// Single policy and execution gate for every harness tool call: network-chat filtering,
/// user confirmation, timeout handling, cancellation and exception-to-result translation.
/// Tool argument contents are never logged; the gate never lets an exception escape.
/// </summary>
public sealed class PolicyGate
{
    public static readonly TimeSpan DefaultToolTimeout = TimeSpan.FromSeconds(120);

    private readonly TimeSpan _toolTimeout;
    private readonly string _timeoutDescription;

    public PolicyGate(TimeSpan? toolTimeout = null)
    {
        if (toolTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(toolTimeout), "Tool timeout must be positive.");
        }

        _toolTimeout = toolTimeout ?? DefaultToolTimeout;
        _timeoutDescription = FormatTimeout(_toolTimeout);
    }

    public string TimeoutMessage => $"timed out after {_timeoutDescription}";

    public async Task<ToolResult> GateAsync(ITool tool, JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        if (tool is null || context is null)
        {
            return new ToolResult(false, "", "policy gate requires a tool and context", "error");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Cancelled();
        }

        if (context.NetworkReadOnly && !tool.NetworkAvailable)
        {
            SafeLog(context, $"[policy] {tool.Name}: refused (not available in network chat)");
            return new ToolResult(false, "", "not available in network chat", "refused");
        }

        if (tool.AlwaysAsk || tool.Risk != RiskLevel.ReadOnly)
        {
            bool approved;
            try
            {
                approved = await context.ConfirmAsync(tool.Name, tool.Description, tool.AlwaysAsk, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }
            catch (Exception ex)
            {
                SafeLog(context, $"[policy] {tool.Name}: confirmation failed");
                return new ToolResult(false, "", ex.Message, "error");
            }

            if (!approved)
            {
                SafeLog(context, $"[policy] {tool.Name}: denied by user");
                return new ToolResult(false, "", "denied by user", "denied");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(_toolTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                SafeLog(context, $"[policy] {tool.Name}: executing");
                return await tool.ExecuteAsync(args, context, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                SafeLog(context, $"[policy] {tool.Name}: timed out");
                return new ToolResult(false, "", TimeoutMessage, "timeout");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }
        }
        catch (Exception ex)
        {
            SafeLog(context, $"[policy] {tool.Name}: error");
            return new ToolResult(false, "", ex.Message, "error");
        }
    }

    private static ToolResult Cancelled() => new(false, "", "cancelled", "cancelled");

    private static void SafeLog(ToolContext context, string message)
    {
        try
        {
            context.Log?.Invoke(message);
        }
        catch
        {
            // Logging must never break the gate.
        }
    }

    private static string FormatTimeout(TimeSpan timeout) =>
        timeout.TotalSeconds >= 1
            ? $"{(int)Math.Round(timeout.TotalSeconds)}s"
            : $"{timeout.TotalMilliseconds:0}ms";
}