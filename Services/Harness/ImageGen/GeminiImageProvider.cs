using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services.Harness.ImageGen;

/// <summary>
/// Google Gemini image provider: POSTs to {base}/models/{model}:generateContent and
/// extracts the base64 inline image from candidates[0].content.parts[].
/// </summary>
public sealed class GeminiImageProvider : IImageGenProvider
{
    internal const string DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    internal const string DefaultModel = "gemini-2.5-flash-image";
    private const int DefaultMaxWaitSeconds = 180;
    private const string MissingKeyMessage = "set the image generation API key (Gemini) in settings";

    private readonly HttpClient _http;
    private readonly int _maxWaitSeconds;

    public GeminiImageProvider()
        : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, DefaultMaxWaitSeconds)
    {
    }

    internal GeminiImageProvider(HttpClient httpClient, int maxWaitSeconds = DefaultMaxWaitSeconds)
    {
        _http = httpClient;
        _maxWaitSeconds = maxWaitSeconds;
    }

    public string Id => "gemini";

    public string DisplayName => "Gemini";

    public async Task<ImageGenResult> GenerateAsync(ImageGenRequest request, AppSettings settings, CancellationToken cancellationToken)
    {
        var key = RemoteApiKeyProtector.Unprotect(settings.ImageGenApiKeyProtected).Trim();
        if (key.Length == 0)
        {
            return ImageGenResult.Failure(MissingKeyMessage, "refused");
        }

        var baseUrl = (settings.ImageGenBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) baseUrl = DefaultBaseUrl;
        var model = ImageGenText.FirstNonEmpty(request.ModelOverride, settings.ImageGenModel, DefaultModel);
        if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            model = model["models/".Length..];
        }

        var prompt = request.Prompt ?? "";
        if (!string.IsNullOrWhiteSpace(request.NegativePrompt))
        {
            prompt = $"{prompt} (avoid: {request.NegativePrompt.Trim()})";
        }

        var generationConfig = new JsonObject
        {
            ["responseModalities"] = new JsonArray("TEXT", "IMAGE")
        };
        if (request.Seed.HasValue)
        {
            generationConfig["seed"] = request.Seed.Value;
        }

        var payload = new JsonObject
        {
            ["contents"] = new JsonArray(
                new JsonObject
                {
                    ["parts"] = new JsonArray(
                        new JsonObject { ["text"] = prompt })
                }),
            ["generationConfig"] = generationConfig
        };

        var url = $"{baseUrl}/models/{Uri.EscapeDataString(model)}:generateContent";
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(_maxWaitSeconds);
        int statusCode;
        bool succeeded;
        string responseBody;
        using (var cts = ImageGenText.CreateDeadlineCts(deadline, cancellationToken))
        {
            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
                };
                httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", key);
                using var response = await _http.SendAsync(httpRequest, cts.Token);
                statusCode = (int)response.StatusCode;
                succeeded = response.IsSuccessStatusCode;
                responseBody = await response.Content.ReadAsStringAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ImageGenResult.Failure($"gemini image generation timed out after {_maxWaitSeconds}s", "timeout");
            }
        }

        if (!succeeded)
        {
            return ImageGenResult.Failure($"gemini image generation failed with HTTP {statusCode}: {ImageGenText.Snippet(responseBody)}");
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ImageGenResult.Failure($"gemini image generation returned invalid JSON: {ImageGenText.Snippet(responseBody)}");
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            {
                string? message = null;
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var messageElement) &&
                    messageElement.ValueKind == JsonValueKind.String)
                {
                    message = messageElement.GetString();
                }

                return ImageGenResult.Failure(
                    message is { Length: > 0 }
                        ? $"gemini image generation error: {message}"
                        : $"gemini image generation error: {ImageGenText.Snippet(error.GetRawText())}");
            }

            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
            {
                return ImageGenResult.Failure($"gemini image generation returned no image data: {ImageGenText.Snippet(responseBody)}");
            }

            foreach (var candidate in candidates.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object ||
                    !candidate.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object ||
                    !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) continue;
                    if (!TryGetInlineData(part, out var inline)) continue;
                    if (!inline.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != JsonValueKind.String) continue;
                    var data = dataElement.GetString();
                    if (string.IsNullOrWhiteSpace(data)) continue;

                    var mime = "";
                    if (inline.TryGetProperty("mimeType", out var mimeElement) && mimeElement.ValueKind == JsonValueKind.String)
                    {
                        mime = mimeElement.GetString() ?? "";
                    }
                    else if (inline.TryGetProperty("mime_type", out mimeElement) && mimeElement.ValueKind == JsonValueKind.String)
                    {
                        mime = mimeElement.GetString() ?? "";
                    }

                    byte[] bytes;
                    try
                    {
                        bytes = Convert.FromBase64String(data.Trim());
                    }
                    catch (FormatException)
                    {
                        return ImageGenResult.Failure("gemini image generation returned invalid base64 image data");
                    }

                    if (bytes.Length == 0)
                    {
                        return ImageGenResult.Failure("gemini image generation returned an empty image");
                    }

                    return ImageGenResult.Success(bytes, ImageGenText.TimestampedFileName(ExtensionForMime(mime)));
                }
            }

            return ImageGenResult.Failure($"gemini image generation returned no image data: {ImageGenText.Snippet(responseBody)}");
        }
        catch (JsonException)
        {
            return ImageGenResult.Failure($"gemini image generation returned invalid JSON: {ImageGenText.Snippet(responseBody)}");
        }
    }

    private static bool TryGetInlineData(JsonElement part, out JsonElement inline)
    {
        if (part.TryGetProperty("inlineData", out inline) && inline.ValueKind == JsonValueKind.Object) return true;
        if (part.TryGetProperty("inline_data", out inline) && inline.ValueKind == JsonValueKind.Object) return true;
        inline = default;
        return false;
    }

    private static string ExtensionForMime(string? mime)
    {
        var value = (mime ?? "").ToLowerInvariant();
        if (value.Contains("jpeg", StringComparison.Ordinal) || value.Contains("jpg", StringComparison.Ordinal)) return "jpg";
        if (value.Contains("webp", StringComparison.Ordinal)) return "webp";
        return "png";
    }
}
