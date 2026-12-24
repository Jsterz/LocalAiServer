using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services.Harness;

namespace LocalAiServer.Services;

/// <summary>
/// OpenAI-compatible surface for external apps (<c>GET /v1/models</c>,
/// <c>POST /v1/chat/completions</c>). Caller-supplied messages and tools are forwarded
/// verbatim to the configured model endpoint; the desktop toolset is never injected
/// and no desktop tool executes, so no PolicyGate/confirmation runs for API callers.
/// This slice returns non-streaming chat.completion JSON only.
/// </summary>
public sealed class OpenAiApiHandler : IDisposable
{
    private readonly IChatModelClient _model;
    private readonly IDisposable? _ownedModel;
    private long _nextCompletionId;

    public OpenAiApiHandler() : this(new ChatClient(), owned: true)
    {
    }

    private OpenAiApiHandler(IChatModelClient model, bool owned)
    {
        _model = model;
        _ownedModel = owned ? model as IDisposable : null;
    }

    internal OpenAiApiHandler(HttpMessageHandler handler)
        : this(new ChatClient(new ResourceStore(), handler), owned: true)
    {
    }

    public sealed record OpenAiResult(int Status, object Payload);

    /// <summary>True when no token is configured or the header carries the configured bearer token.</summary>
    internal static bool IsAuthorized(AppSettings settings, string? authorizationHeader)
    {
        var token = (settings.LocalApiToken ?? "").Trim();
        if (token.Length == 0) return true;
        if (string.IsNullOrWhiteSpace(authorizationHeader)) return false;
        var header = authorizationHeader.Trim();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(header[prefix.Length..].Trim(), token, StringComparison.Ordinal);
    }

    public OpenAiResult ListModels(string? authorizationHeader, AppSettings settings, string? modelName)
    {
        if (!IsAuthorized(settings, authorizationHeader))
        {
            return new OpenAiResult(401, new { error = "Invalid API token." });
        }

        var id = string.IsNullOrWhiteSpace(modelName) ? "local" : modelName.Trim();
        return new OpenAiResult(200, new Dictionary<string, object?>
        {
            ["object"] = "list",
            ["data"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["object"] = "model",
                    ["owned_by"] = "local-ai-server"
                }
            }
        });
    }

    public async Task<OpenAiResult> ChatCompletionsAsync(
        byte[] body,
        string? authorizationHeader,
        AppSettings settings,
        ChatTarget target,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized(settings, authorizationHeader))
        {
            return new OpenAiResult(401, new { error = "Invalid API token." });
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return new OpenAiResult(400, new { error = "Request body is not valid JSON." });
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array ||
                messages.GetArrayLength() == 0)
            {
                return new OpenAiResult(400, new { error = "Expected an OpenAI chat-completions body with messages." });
            }

            var payload = BuildPayload(root, target, settings);
            ChatModelCompletion completion;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(100));
            try
            {
                completion = await _model.CompleteOpenAiAsync(target, payload, log, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                log?.Invoke($"[app] OpenAI API model request timed out: {ex.Message}");
                return new OpenAiResult(504, new { error = "Model request timed out." });
            }
            catch (JsonException ex)
            {
                return new OpenAiResult(502, new { error = $"Invalid model response: {ex.Message}" });
            }
            catch (InvalidOperationException ex)
            {
                log?.Invoke($"[app] OpenAI API model request failed: {ex.Message}");
                return new OpenAiResult(502, new { error = $"Model request failed: {ex.Message}" });
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                log?.Invoke($"[app] OpenAI API model request failed: {ex.Message}");
                return new OpenAiResult(502, new { error = $"Model request failed: {ex.Message}" });
            }

            var text = completion.Text;
            var toolCalls = ToOpenAiToolCalls(completion.ToolCalls);
            var model = string.IsNullOrWhiteSpace(target.Model) ? "local" : target.Model;
            var messageObject = new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = text
            };
            if (toolCalls.Count > 0) messageObject["tool_calls"] = toolCalls;

            var result = new Dictionary<string, object?>
            {
                ["id"] = $"chatcmpl-{Interlocked.Increment(ref _nextCompletionId)}",
                ["object"] = "chat.completion",
                ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["model"] = model,
                ["choices"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["index"] = 0,
                        ["message"] = messageObject,
                        ["finish_reason"] = toolCalls.Count > 0 ? "tool_calls" : "stop"
                    }
                }
            };
            return new OpenAiResult(200, result);
        }
    }

    internal static bool WantsStream(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("stream", out var stream) &&
                   stream.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<OpenAiResult?> StreamChatCompletionsAsync(
        byte[] body,
        string? authorizationHeader,
        AppSettings settings,
        ChatTarget target,
        Action<string>? log,
        Func<CancellationToken, Task> writeHeadersAsync,
        Func<byte[], CancellationToken, Task> writeChunkAsync,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized(settings, authorizationHeader))
        {
            return new OpenAiResult(401, new { error = "Invalid API token." });
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return new OpenAiResult(400, new { error = "Request body is not valid JSON." });
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array ||
                messages.GetArrayLength() == 0)
            {
                return new OpenAiResult(400, new { error = "Expected an OpenAI chat-completions body with messages." });
            }

            var payload = BuildPayload(root, target, settings);
            payload["stream"] = true;
            var model = string.IsNullOrWhiteSpace(target.Model) ? "local" : target.Model;
            var id = $"chatcmpl-{Interlocked.Increment(ref _nextCompletionId)}";
            var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(100));
            var token = timeoutCts.Token;
            var headersWritten = false;
            try
            {
                await foreach (var delta in _model.StreamOpenAiAsync(target, payload, log, token).ConfigureAwait(false))
                {
                    if (string.IsNullOrEmpty(delta)) continue;
                    if (!headersWritten)
                    {
                        await writeHeadersAsync(token).ConfigureAwait(false);
                        headersWritten = true;
                    }

                    var chunk = new Dictionary<string, object?>
                    {
                        ["id"] = id,
                        ["object"] = "chat.completion.chunk",
                        ["created"] = created,
                        ["model"] = model,
                        ["choices"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["index"] = 0,
                                ["delta"] = new Dictionary<string, object?>
                                {
                                    ["role"] = "assistant",
                                    ["content"] = delta
                                }
                            }
                        }
                    };
                    await WriteSseAsync(writeChunkAsync, JsonSerializer.Serialize(chunk), token).ConfigureAwait(false);
                }

                if (!headersWritten)
                {
                    await writeHeadersAsync(token).ConfigureAwait(false);
                    headersWritten = true;
                }

                await WriteSseAsync(
                    writeChunkAsync,
                    "{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}",
                    token).ConfigureAwait(false);
                await WriteSseAsync(writeChunkAsync, "[DONE]", token).ConfigureAwait(false);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                log?.Invoke($"[app] OpenAI API model stream timed out: {ex.Message}");
                return headersWritten ? null : new OpenAiResult(504, new { error = "Model request timed out." });
            }
            catch (JsonException ex)
            {
                if (headersWritten) return null;
                return new OpenAiResult(502, new { error = $"Invalid model response: {ex.Message}" });
            }
            catch (InvalidOperationException ex)
            {
                log?.Invoke($"[app] OpenAI API model stream failed: {ex.Message}");
                if (headersWritten) return null;
                return new OpenAiResult(502, new { error = $"Model request failed: {ex.Message}" });
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (headersWritten)
                {
                    // Client went away while writing; abort the upstream stream.
                    timeoutCts.Cancel();
                    return null;
                }

                log?.Invoke($"[app] OpenAI API model stream failed: {ex.Message}");
                return new OpenAiResult(502, new { error = $"Model request failed: {ex.Message}" });
            }
        }
    }

    private static Task WriteSseAsync(
        Func<byte[], CancellationToken, Task> writeChunkAsync, string data, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes($"data: {data}\n\n");
        return writeChunkAsync(bytes, token);
    }

    private static List<Dictionary<string, object?>> ToOpenAiToolCalls(IReadOnlyList<ToolCall> calls)
    {
        var result = new List<Dictionary<string, object?>>();
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Name)) continue;
            result.Add(new Dictionary<string, object?>
            {
                ["id"] = string.IsNullOrWhiteSpace(call.Id) ? $"call_{result.Count + 1}" : call.Id,
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = call.Name,
                    ["arguments"] = call.Arguments
                }
            });
        }
        return result;
    }

    /// <summary>
    /// Builds the upstream payload from the caller's OpenAI request. Messages and tools are
    /// forwarded verbatim; the desktop toolset is never added to the request.
    /// </summary>
    internal static Dictionary<string, object?> BuildPayload(JsonElement root, ChatTarget target, AppSettings settings)
    {
        var maxTokens = 0;
        if (root.TryGetProperty("max_tokens", out var maxTokensElement) &&
            maxTokensElement.ValueKind == JsonValueKind.Number &&
            maxTokensElement.TryGetInt32(out var requestedMaxTokens) &&
            requestedMaxTokens > 0)
        {
            maxTokens = requestedMaxTokens;
        }
        else if (settings.MaxTokens > 0)
        {
            maxTokens = settings.MaxTokens;
        }

        var temperature = settings.Temperature;
        if (root.TryGetProperty("temperature", out var temperatureElement) &&
            temperatureElement.ValueKind == JsonValueKind.Number &&
            temperatureElement.TryGetDouble(out var requestedTemperature) &&
            double.IsFinite(requestedTemperature))
        {
            temperature = requestedTemperature;
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = string.IsNullOrWhiteSpace(target.Model) ? "local" : target.Model,
            ["messages"] = root.GetProperty("messages").EnumerateArray().Select(message => message.Clone()).ToArray(),
            ["stream"] = false,
            ["temperature"] = temperature
        };
        if (maxTokens > 0) payload["max_tokens"] = maxTokens;
        if (root.TryGetProperty("tools", out var tools) &&
            tools.ValueKind == JsonValueKind.Array &&
            tools.GetArrayLength() > 0)
        {
            payload["tools"] = tools.Clone();
        }

        return payload;
    }

    internal static (string Text, List<Dictionary<string, object?>> ToolCalls) ParseCompletionResponse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("response is not a JSON object");
        }

        if (root.TryGetProperty("error", out var error) &&
            error.ValueKind != JsonValueKind.Null &&
            error.ValueKind != JsonValueKind.Undefined)
        {
            throw new InvalidOperationException(ExtractErrorMessageFromElement(error) ?? error.ToString());
        }

        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0 ||
            choices[0].ValueKind != JsonValueKind.Object ||
            !choices[0].TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("response has no choices[0].message");
        }

        var text = message.TryGetProperty("content", out var content) ? ExtractContentText(content) : "";
        var toolCalls = new List<Dictionary<string, object?>>();
        if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var call in calls.EnumerateArray())
            {
                index++;
                if (call.ValueKind != JsonValueKind.Object) continue;
                if (!call.TryGetProperty("function", out var function) ||
                    function.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = GetString(function, "name") ?? "";
                if (name.Length == 0) continue;
                var arguments = function.TryGetProperty("arguments", out var argsElement)
                    ? argsElement.ValueKind == JsonValueKind.String
                        ? argsElement.GetString() ?? ""
                        : argsElement.GetRawText()
                    : "{}";
                toolCalls.Add(new Dictionary<string, object?>
                {
                    ["id"] = GetString(call, "id") ?? $"call_{index}",
                    ["type"] = GetString(call, "type") ?? "function",
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = name,
                        ["arguments"] = arguments
                    }
                });
            }
        }

        return (text, toolCalls);
    }

    private static string ExtractContentText(JsonElement content)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                return content.GetString() ?? "";
            case JsonValueKind.Array:
                var builder = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(part.GetString());
                        continue;
                    }

                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var text) &&
                        text.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(text.GetString());
                    }
                }

                return builder.ToString();
            default:
                return "";
        }
    }

    private static string ExtractError(string body, int status)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("error", out var error))
                {
                    var message = ExtractErrorMessageFromElement(error);
                    if (!string.IsNullOrWhiteSpace(message)) return message;
                }
            }
            catch (JsonException)
            {
                // Fall through to the raw body.
            }

            return body.Length > 500 ? body[..500] : body;
        }

        return $"Model request failed with status {status}.";
    }

    private static string? ExtractErrorMessageFromElement(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String) return error.GetString();
        if (error.ValueKind == JsonValueKind.Object &&
            error.TryGetProperty("message", out var message) &&
            message.ValueKind == JsonValueKind.String)
        {
            return message.GetString();
        }

        return null;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public void Dispose() => _ownedModel?.Dispose();
}
