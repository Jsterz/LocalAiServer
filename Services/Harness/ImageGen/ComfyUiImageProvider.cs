using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services.Harness.ImageGen;

/// <summary>
/// ComfyUI image provider: renders an image from a prompt using a local ComfyUI
/// server (API-format workflow export).
/// </summary>
public sealed class ComfyUiImageProvider : IImageGenProvider
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);
    private const int DefaultMaxWaitSeconds = 180;
    internal const string MissingWorkflowMessage = "set ComfyUiWorkflowJsonPath in settings to an API-format workflow export";
    private const string DefaultBaseUrl = "http://127.0.0.1:8188";

    private readonly HttpClient _http;
    private readonly TimeSpan _pollInterval;
    private readonly int _maxWaitSeconds;

    public ComfyUiImageProvider()
        : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, DefaultPollInterval, DefaultMaxWaitSeconds)
    {
    }

    internal ComfyUiImageProvider(HttpClient httpClient, TimeSpan? pollInterval = null, int maxWaitSeconds = DefaultMaxWaitSeconds)
    {
        _http = httpClient;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _maxWaitSeconds = maxWaitSeconds;
    }

    public string Id => "comfyui";

    public string DisplayName => "ComfyUI";

    public async Task<ImageGenResult> GenerateAsync(ImageGenRequest request, AppSettings settings, CancellationToken cancellationToken)
    {
        var workflowPath = ResolveWorkflowPath(settings.ComfyUiWorkflowJsonPath);
        if (workflowPath is null || !File.Exists(workflowPath))
        {
            return ImageGenResult.Failure(MissingWorkflowMessage, "refused");
        }

        var prompt = request.Prompt ?? "";
        var seed = request.Seed;
        var negativePrompt = request.NegativePrompt;

        string templateJson;
        try
        {
            templateJson = await File.ReadAllTextAsync(workflowPath, Encoding.UTF8, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ImageGenResult.Failure($"could not read ComfyUI workflow file: {ex.Message}");
        }

        string workflowJson;
        try
        {
            workflowJson = InjectWorkflow(templateJson, prompt, seed, negativePrompt);
        }
        catch (WorkflowException ex)
        {
            return ImageGenResult.Failure(ex.Message);
        }
        catch (JsonException ex)
        {
            return ImageGenResult.Failure($"invalid ComfyUI workflow JSON: {ex.Message}");
        }

        var baseUrl = (settings.ComfyUiBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) baseUrl = DefaultBaseUrl;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(_maxWaitSeconds);

        // 1) Queue the prompt.
        var promptUrl = $"{baseUrl}/prompt";
        int promptStatusCode;
        bool promptSucceeded;
        string promptBody;
        using (var promptCts = ImageGenText.CreateDeadlineCts(deadline, cancellationToken))
        {
            try
            {
                using var promptContent = new StringContent(
                    "{\"prompt\":" + workflowJson + "}",
                    Encoding.UTF8,
                    "application/json");
                using var promptResponse = await _http.PostAsync(promptUrl, promptContent, promptCts.Token);
                promptStatusCode = (int)promptResponse.StatusCode;
                promptSucceeded = promptResponse.IsSuccessStatusCode;
                promptBody = await promptResponse.Content.ReadAsStringAsync(promptCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ImageGenResult.Failure(
                    $"ComfyUI POST /prompt timed out after {_maxWaitSeconds}s",
                    "timeout");
            }
        }

        if (!promptSucceeded)
        {
            return ImageGenResult.Failure(
                $"ComfyUI POST /prompt failed with HTTP {promptStatusCode}: {ImageGenText.Snippet(promptBody)}");
        }

        string? promptId = null;
        try
        {
            using var promptDoc = JsonDocument.Parse(promptBody);
            if (promptDoc.RootElement.TryGetProperty("prompt_id", out var idElement) &&
                idElement.ValueKind == JsonValueKind.String)
            {
                promptId = idElement.GetString();
            }
        }
        catch (JsonException)
        {
            return ImageGenResult.Failure($"ComfyUI POST /prompt returned invalid JSON: {ImageGenText.Snippet(promptBody)}");
        }

        if (string.IsNullOrWhiteSpace(promptId))
        {
            var error = ExtractComfyError(promptBody);
            return ImageGenResult.Failure(
                error ?? $"ComfyUI POST /prompt returned no prompt_id: {ImageGenText.Snippet(promptBody)}");
        }

        // 2) Poll history until an output image is ready.
        var historyUrl = $"{baseUrl}/history/{Uri.EscapeDataString(promptId)}";
        var timeoutResult = ImageGenResult.Failure(
            $"ComfyUI generation timed out after {_maxWaitSeconds}s (prompt_id {promptId})",
            "timeout");
        ImageRef? image = null;
        while (image is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline) return timeoutResult;

            string historyBody;
            using (var historyCts = ImageGenText.CreateDeadlineCts(deadline, cancellationToken))
            {
                try
                {
                    using var historyResponse = await _http.GetAsync(historyUrl, historyCts.Token);
                    historyBody = await historyResponse.Content.ReadAsStringAsync(historyCts.Token);
                    if (!historyResponse.IsSuccessStatusCode)
                    {
                        return ImageGenResult.Failure(
                            $"ComfyUI GET /history/{promptId} failed with HTTP {(int)historyResponse.StatusCode}: {ImageGenText.Snippet(historyBody)}");
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return timeoutResult;
                }
            }

            var history = ParseHistory(historyBody, promptId);
            if (history.Error is not null)
            {
                return ImageGenResult.Failure(history.Error);
            }

            image = history.Image;
            if (image is not null) break;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return timeoutResult;
            await Task.Delay(remaining < _pollInterval ? remaining : _pollInterval, cancellationToken);
        }

        // 3) Download the first output image.
        var viewUrl = $"{baseUrl}/view?filename={Uri.EscapeDataString(image.FileName)}" +
                      $"&subfolder={Uri.EscapeDataString(image.Subfolder)}&type={Uri.EscapeDataString(image.Type)}";
        byte[] bytes;
        using (var viewCts = ImageGenText.CreateDeadlineCts(deadline, cancellationToken))
        {
            try
            {
                using var viewResponse = await _http.GetAsync(viewUrl, viewCts.Token);
                if (!viewResponse.IsSuccessStatusCode)
                {
                    var body = await viewResponse.Content.ReadAsStringAsync(viewCts.Token);
                    return ImageGenResult.Failure(
                        $"ComfyUI GET /view failed with HTTP {(int)viewResponse.StatusCode}: {ImageGenText.Snippet(body)}");
                }

                bytes = await viewResponse.Content.ReadAsByteArrayAsync(viewCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ImageGenResult.Failure(
                    $"ComfyUI GET /view timed out after {_maxWaitSeconds}s (prompt_id {promptId})",
                    "timeout");
            }
        }

        if (bytes.Length == 0)
        {
            return ImageGenResult.Failure("ComfyUI returned an empty image");
        }

        return ImageGenResult.Success(bytes, image.FileName);
    }

    /// <summary>
    /// Applies the prompt (and optional negative prompt / seed) to a ComfyUI
    /// API-format workflow JSON and returns the mutated workflow JSON.
    /// </summary>
    internal static string InjectWorkflow(string workflowJson, string prompt, long? seed, string? negativePrompt)
    {
        if (JsonNode.Parse(workflowJson) is not JsonObject root)
        {
            throw new WorkflowException("ComfyUI workflow JSON must be an object mapping node ids to nodes");
        }

        var clipNodes = new List<JsonObject>();
        foreach (var (_, node) in root)
        {
            if (node is not JsonObject nodeObject) continue;
            if (nodeObject["class_type"] is JsonValue classValue &&
                classValue.TryGetValue<string>(out var classType) &&
                string.Equals(classType, "CLIPTextEncode", StringComparison.Ordinal))
            {
                clipNodes.Add(nodeObject);
            }
        }

        if (clipNodes.Count == 0)
        {
            throw new WorkflowException("ComfyUI workflow has no CLIPTextEncode node to receive the prompt");
        }

        // Resolve the sampler's positive/negative inputs back to their CLIPTextEncode
        // sources instead of relying on JSON property order.
        JsonObject? samplerInputs = null;
        foreach (var (_, node) in root)
        {
            if (node is not JsonObject nodeObject) continue;
            if (nodeObject["class_type"] is not JsonValue samplerClassValue ||
                !samplerClassValue.TryGetValue<string>(out var samplerClass) ||
                !samplerClass.Contains("Sampler", StringComparison.Ordinal))
            {
                continue;
            }

            if (nodeObject["inputs"] is JsonObject samplerNodeInputs &&
                (samplerNodeInputs.ContainsKey("positive") || samplerNodeInputs.ContainsKey("negative")))
            {
                samplerInputs = samplerNodeInputs;
                break;
            }
        }

        var positiveNode = ResolveTextEncodeSource(root, samplerInputs?["positive"]);
        var negativeNode = ResolveTextEncodeSource(root, samplerInputs?["negative"]);

        EnsureInputs(positiveNode ?? clipNodes[0])["text"] = prompt;
        if (negativePrompt is not null)
        {
            var negativeTarget = negativeNode ?? (clipNodes.Count > 1 ? clipNodes[1] : null);
            if (negativeTarget is not null)
            {
                EnsureInputs(negativeTarget)["text"] = negativePrompt;
            }
        }

        if (seed.HasValue)
        {
            foreach (var (_, node) in root)
            {
                if (node is not JsonObject nodeObject) continue;
                if (nodeObject["inputs"] is not JsonObject inputs) continue;
                if (inputs.ContainsKey("seed"))
                {
                    inputs["seed"] = seed.Value;
                }
            }
        }

        return root.ToJsonString();
    }

    private static JsonObject? ResolveTextEncodeSource(JsonObject root, JsonNode? link)
    {
        if (link is not JsonArray linkArray || linkArray.Count == 0) return null;
        var idNode = linkArray[0];
        string? sourceId = null;
        if (idNode is JsonValue idValue)
        {
            if (idValue.TryGetValue<string>(out var stringId))
            {
                sourceId = stringId;
            }
            else if (idValue.TryGetValue<long>(out var numericId))
            {
                sourceId = numericId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        if (string.IsNullOrWhiteSpace(sourceId)) return null;
        if (root[sourceId] is not JsonObject sourceNode) return null;
        if (sourceNode["class_type"] is not JsonValue classValue ||
            !classValue.TryGetValue<string>(out var classType) ||
            !classType.Contains("CLIPTextEncode", StringComparison.Ordinal))
        {
            return null;
        }

        return sourceNode;
    }

    private static JsonObject EnsureInputs(JsonObject node)
    {
        if (node["inputs"] is JsonObject existing) return existing;
        var inputs = new JsonObject();
        node["inputs"] = inputs;
        return inputs;
    }

    private readonly record struct HistoryOutcome(ImageRef? Image, string? Error);

    private static HistoryOutcome ParseHistory(string historyBody, string promptId)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(historyBody);
        }
        catch (JsonException)
        {
            return new HistoryOutcome(null,
                $"ComfyUI GET /history/{promptId} returned invalid JSON: {ImageGenText.Snippet(historyBody)}");
        }

        if (parsed is not JsonObject history)
        {
            return new HistoryOutcome(null,
                $"ComfyUI GET /history/{promptId} returned invalid JSON: {ImageGenText.Snippet(historyBody)}");
        }

        if (history[promptId] is not JsonObject found)
        {
            if (history.ContainsKey(promptId))
            {
                return new HistoryOutcome(null,
                    $"ComfyUI GET /history/{promptId} returned an invalid history entry: {ImageGenText.Snippet(historyBody)}");
            }

            // Entry not present yet: keep polling.
            return new HistoryOutcome(null, null);
        }

        var executionFailed = false;
        string? failureMessage = null;
        if (found["status"] is JsonObject status)
        {
            if (status["status_str"] is JsonValue statusValue &&
                statusValue.TryGetValue<string>(out var statusStr) &&
                string.Equals(statusStr, "error", StringComparison.OrdinalIgnoreCase))
            {
                executionFailed = true;
            }

            if (status["messages"] is JsonArray messages)
            {
                foreach (var messageNode in messages)
                {
                    if (messageNode is not JsonArray pair || pair.Count == 0) continue;
                    var eventName = pair[0] is JsonValue eventValue &&
                                    eventValue.TryGetValue<string>(out var value) ? value : "";
                    if (!eventName.Contains("error", StringComparison.OrdinalIgnoreCase)) continue;
                    executionFailed = true;
                    if (pair.Count >= 2 && pair[1] is JsonObject details)
                    {
                        failureMessage = ReadFailureMessage(details) ?? failureMessage;
                    }
                }
            }
        }

        if (executionFailed)
        {
            return new HistoryOutcome(null,
                failureMessage is { Length: > 0 }
                    ? $"ComfyUI execution failed for prompt_id {promptId}: {failureMessage}"
                    : $"ComfyUI execution failed for prompt_id {promptId} (status reported error)");
        }

        if (found["outputs"] is not JsonObject outputs)
        {
            return new HistoryOutcome(null, null);
        }

        foreach (var (_, nodeValue) in outputs)
        {
            if (nodeValue is not JsonObject node) continue;
            if (node["images"] is not JsonArray images) continue;
            foreach (var imageNode in images)
            {
                if (imageNode is not JsonObject image) continue;
                if (image["filename"] is not JsonValue fileNameValue ||
                    !fileNameValue.TryGetValue<string>(out var fileName) ||
                    string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                var subfolder = image["subfolder"] is JsonValue subfolderValue &&
                                subfolderValue.TryGetValue<string>(out var subfolderText) ? subfolderText : "";
                var type = image["type"] is JsonValue typeValue &&
                           typeValue.TryGetValue<string>(out var typeText) ? typeText : "output";
                return new HistoryOutcome(new ImageRef(fileName, subfolder ?? "", type ?? "output"), null);
            }
        }

        return new HistoryOutcome(null, null);
    }

    private static string? ReadFailureMessage(JsonObject details)
    {
        foreach (var key in new[] { "exception_message", "message", "exception_type" })
        {
            if (details[key] is JsonValue value &&
                value.TryGetValue<string>(out var text) &&
                !string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }

        return null;
    }

    private static string? ExtractComfyError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString();
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var message) &&
                    message.ValueKind == JsonValueKind.String)
                {
                    return $"ComfyUI error: {message.GetString()}";
                }
                return $"ComfyUI error: {ImageGenText.Snippet(error.GetRawText())}";
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string? ResolveWorkflowPath(string? storedPath)
    {
        if (string.IsNullOrWhiteSpace(storedPath)) return null;
        try
        {
            return SettingsService.ResolveRuntimePath(storedPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private sealed record ImageRef(string FileName, string Subfolder, string Type);

    private sealed class WorkflowException : Exception
    {
        public WorkflowException(string message) : base(message)
        {
        }
    }
}
