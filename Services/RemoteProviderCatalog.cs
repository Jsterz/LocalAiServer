using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

/// <summary>One OpenAI-compatible remote provider preset (base URL + display name).</summary>
public sealed record RemoteProviderPreset(string Name, string BaseUrl);

/// <summary>
/// Remote (cloud) providers speaking the OpenAI-compatible chat-completions shape,
/// plus the API-key protection and model-list fetching they need.
/// </summary>
public static class RemoteProviderCatalog
{
    public static readonly RemoteProviderPreset[] Presets =
    [
        new("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai"),
        new("OpenAI", "https://api.openai.com/v1"),
        new("OpenRouter", "https://openrouter.ai/api/v1"),
        new("Groq", "https://api.groq.com/openai/v1"),
        new("Mistral", "https://api.mistral.ai/v1"),
        new("DeepSeek", "https://api.deepseek.com/v1"),
        new("xAI", "https://api.x.ai/v1"),
        new("Custom", "")
    ];

    public static RemoteProviderPreset? Find(string? name) =>
        Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public static string DefaultBaseUrl(string? name) => Find(name)?.BaseUrl ?? "";

    /// <summary>True for providers that always need an API key (Custom may not, e.g. a self-hosted gateway).</summary>
    public static bool RequiresKey(string? name) =>
        !string.Equals(name?.Trim(), "Custom", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// DPAPI protection for the remote API key (current Windows user). The stored value is
/// base64 ciphertext, so the JSON settings file never holds the plain-text key. A key
/// protected on another PC/user cannot be decrypted here and reads back as empty.
/// </summary>
public static class RemoteApiKeyProtector
{
    public static string Protect(string? plainKey)
    {
        var trimmed = (plainKey ?? "").Trim();
        if (trimmed.Length == 0) return "";
        try
        {
            var bytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(trimmed), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(bytes);
        }
        catch
        {
            return "";
        }
    }

    public static string Unprotect(string? protectedKey)
    {
        if (string.IsNullOrWhiteSpace(protectedKey)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(protectedKey.Trim()), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            // Protected on another PC/user, or corrupt: treated as "no key entered".
            return "";
        }
    }
}

/// <summary>
/// Fetches the model list (`GET {base}/models`) for a remote profile. Gemini's
/// OpenAI-compatible layer historically does not list models there, so for Gemini the
/// native `GET /v1beta/models` endpoint is tried as a fallback.
/// </summary>
public static class RemoteModelService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static string NormalizeBaseUrl(string? baseUrl)
    {
        var trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/chat/completions".Length].TrimEnd('/');
        }
        return trimmed;
    }

    /// <returns>Distinct model ids, sorted; throws <see cref="InvalidOperationException"/> with a user-facing message on failure.</returns>
    public static async Task<List<string>> FetchModelsAsync(
        string? baseUrl, string? apiKey, string? provider, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        if (string.IsNullOrWhiteSpace(normalized) ||
            !Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("Enter a valid API base URL starting with https:// (or http://).");
        }

        var key = (apiKey ?? "").Trim();
        var isGemini = normalized.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(provider?.Trim(), "Gemini", StringComparison.OrdinalIgnoreCase);

        // 1) OpenAI-compatible {base}/models, works for most providers (and newer Gemini).
        var models = await TryFetchOpenAiModelsAsync(normalized, key, cancellationToken).ConfigureAwait(false);
        if (models is { Count: > 0 }) return models;

        // 2) Gemini native model list (…/v1beta/openai -> …/v1beta), which returns
        //    {"models":[{"name":"models/…"}, …]}.
        if (isGemini)
        {
            var native = await TryFetchGeminiNativeModelsAsync(normalized, key, cancellationToken).ConfigureAwait(false);
            if (native is { Count: > 0 }) return native;
        }

        if (models is null)
        {
            throw new InvalidOperationException(
                $"Could not list models from {normalized}. Check the base URL and API key, then press Refresh again, " +
                "or type a model name manually if you know one.");
        }

        return models;
    }

    private static async Task<List<string>?> TryFetchOpenAiModelsAsync(
        string baseUrl, string key, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
            if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Accept.ParseAdd("application/json");

            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var results = new List<string>();
            // OpenAI shape: {"data":[{"id":"…"}]}
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        var value = id.GetString();
                        if (!string.IsNullOrWhiteSpace(value)) results.Add(value.Trim());
                    }
                }
            }
            // Gemini-native-in-compat shape: {"models":[{"name":"models/…"}]}
            if (results.Count == 0 && root.TryGetProperty("models", out var modelsElement) &&
                modelsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in modelsElement.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                    {
                        var value = name.GetString();
                        if (!string.IsNullOrWhiteSpace(value)) results.Add(value.Trim());
                    }
                }
            }

            return results.Distinct(StringComparer.OrdinalIgnoreCase)
                          .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                          .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<List<string>?> TryFetchGeminiNativeModelsAsync(
        string baseUrl, string key, CancellationToken cancellationToken)
    {
        // …/v1beta/openai -> …/v1beta ; …/v1beta -> itself
        var nativeBase = baseUrl.EndsWith("/openai", StringComparison.OrdinalIgnoreCase)
            ? baseUrl[..^"/openai".Length]
            : baseUrl;
        var url = nativeBase + "/models?pageSize=200";
        if (key.Length > 0) url += "&key=" + Uri.EscapeDataString(key);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (key.Length > 0)
            {
                request.Headers.TryAddWithoutValidation("x-goog-api-key", key);
            }
            request.Headers.Accept.ParseAdd("application/json");

            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("models", out var modelsElement) ||
                modelsElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var results = new List<string>();
            foreach (var item in modelsElement.EnumerateArray())
            {
                if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    var value = name.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) results.Add(value.Trim());
                }
            }

            return results.Distinct(StringComparer.OrdinalIgnoreCase)
                          .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                          .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
