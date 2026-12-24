using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services.Harness.ImageGen;

/// <summary>
/// OpenAI-compatible image provider: POSTs to {base}/images/generations and accepts
/// either base64 image data or a download URL in data[0].
/// </summary>
public sealed class OpenAiImageProvider : IImageGenProvider
{
    internal const string DefaultBaseUrl = "https://api.openai.com/v1";
    internal const string DefaultModel = "gpt-image-1";
    private const int DefaultMaxWaitSeconds = 180;
    private const int DownloadMaxWaitSeconds = 60;

    private readonly HttpClient _http;
    private readonly int _maxWaitSeconds;

    public OpenAiImageProvider()
        : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, DefaultMaxWaitSeconds)
    {
    }

    internal OpenAiImageProvider(HttpClient httpClient, int maxWaitSeconds = DefaultMaxWaitSeconds)
    {
        _http = httpClient;
        _maxWaitSeconds = maxWaitSeconds;
    }

    public string Id => "openai";

    public string DisplayName => "OpenAI-compatible API";

    public async Task<ImageGenResult> GenerateAsync(ImageGenRequest request, AppSettings settings, CancellationToken cancellationToken)
    {
        var baseUrl = (settings.ImageGenBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) baseUrl = DefaultBaseUrl;
        var model = ImageGenText.FirstNonEmpty(request.ModelOverride, settings.ImageGenModel, DefaultModel);
        var key = RemoteApiKeyProtector.Unprotect(settings.ImageGenApiKeyProtected).Trim();

        var prompt = request.Prompt ?? "";
        if (!string.IsNullOrWhiteSpace(request.NegativePrompt))
        {
            prompt = $"{prompt} (avoid: {request.NegativePrompt.Trim()})";
        }

        var payload = new JsonObject
        {
            ["model"] = model,
            ["prompt"] = prompt,
            ["n"] = 1
        };
        if (!string.IsNullOrWhiteSpace(request.Size))
        {
            payload["size"] = request.Size.Trim();
        }
        if (request.Seed.HasValue)
        {
            payload["seed"] = request.Seed.Value;
        }

        var url = $"{baseUrl}/images/generations";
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
                if (key.Length > 0)
                {
                    httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                }

                using var response = await _http.SendAsync(httpRequest, cts.Token);
                statusCode = (int)response.StatusCode;
                succeeded = response.IsSuccessStatusCode;
                responseBody = await response.Content.ReadAsStringAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ImageGenResult.Failure($"openai image generation timed out after {_maxWaitSeconds}s", "timeout");
            }
        }

        if (!succeeded)
        {
            return ImageGenResult.Failure($"openai image generation failed with HTTP {statusCode}: {ImageGenText.Snippet(responseBody)}");
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array ||
                data.GetArrayLength() == 0 ||
                data[0].ValueKind != JsonValueKind.Object)
            {
                return ImageGenResult.Failure($"openai image generation returned no image data: {ImageGenText.Snippet(responseBody)}");
            }

            var item = data[0];
            if (item.TryGetProperty("b64_json", out var b64) &&
                b64.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(b64.GetString()))
            {
                byte[] decoded;
                try
                {
                    decoded = Convert.FromBase64String(b64.GetString()!.Trim());
                }
                catch (FormatException)
                {
                    return ImageGenResult.Failure("openai image generation returned invalid base64 image data");
                }

                if (decoded.Length == 0)
                {
                    return ImageGenResult.Failure("openai image generation returned an empty image");
                }

                return ImageGenResult.Success(decoded, FileNameFor(decoded));
            }

            if (item.TryGetProperty("url", out var urlElement) &&
                urlElement.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(urlElement.GetString()))
            {
                var imageUrl = urlElement.GetString()!.Trim();
                Uri baseUri;
                Uri downloadUri;
                try
                {
                    var baseUriText = baseUrl.EndsWith("/", StringComparison.Ordinal) ? baseUrl : baseUrl + "/";
                    baseUri = new Uri(baseUriText, UriKind.Absolute);
                    if (!Uri.TryCreate(baseUri, imageUrl, out downloadUri!) ||
                        (downloadUri.Scheme != Uri.UriSchemeHttp && downloadUri.Scheme != Uri.UriSchemeHttps))
                    {
                        return ImageGenResult.Failure(
                            $"openai image generation returned an invalid image URL: {ImageGenText.Snippet(imageUrl)}");
                    }
                }
                catch (UriFormatException)
                {
                    return ImageGenResult.Failure(
                        $"openai image generation returned an invalid image URL: {ImageGenText.Snippet(imageUrl)}");
                }

                var sameOrigin = string.Equals(
                    downloadUri.GetLeftPart(UriPartial.Authority),
                    baseUri.GetLeftPart(UriPartial.Authority),
                    StringComparison.OrdinalIgnoreCase);
                byte[] downloaded;
                using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                downloadCts.CancelAfter(TimeSpan.FromSeconds(DownloadMaxWaitSeconds));
                try
                {
                    using var downloadRequest = new HttpRequestMessage(HttpMethod.Get, downloadUri);
                    if (sameOrigin && key.Length > 0)
                    {
                        downloadRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    }

                    using var imageResponse = await _http.SendAsync(downloadRequest, downloadCts.Token);
                    if (!imageResponse.IsSuccessStatusCode)
                    {
                        var errorBody = await imageResponse.Content.ReadAsStringAsync(downloadCts.Token);
                        return ImageGenResult.Failure(
                            $"openai image download failed with HTTP {(int)imageResponse.StatusCode}: {ImageGenText.Snippet(errorBody)}");
                    }

                    downloaded = await imageResponse.Content.ReadAsByteArrayAsync(downloadCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return ImageGenResult.Failure($"openai image download timed out after {DownloadMaxWaitSeconds}s", "timeout");
                }

                if (downloaded.Length == 0)
                {
                    return ImageGenResult.Failure("openai image generation returned an empty image");
                }

                return ImageGenResult.Success(downloaded, FileNameFor(downloaded));
            }

            return ImageGenResult.Failure($"openai image generation returned no image data: {ImageGenText.Snippet(responseBody)}");
        }
        catch (JsonException)
        {
            return ImageGenResult.Failure($"openai image generation returned invalid JSON: {ImageGenText.Snippet(responseBody)}");
        }
    }

    private static string FileNameFor(byte[] bytes) => ImageGenText.TimestampedFileName(DetectExtension(bytes));

    private static string DetectExtension(byte[] bytes)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return "png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "jpg";
        }

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "webp";
        }

        return "png";
    }
}
