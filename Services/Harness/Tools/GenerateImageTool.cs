using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services.Harness.ImageGen;

namespace LocalAiServer.Services.Harness.Tools;

/// <summary>
/// Provider-agnostic image generation tool: renders an image from a text prompt
/// using the configured provider (ComfyUI, OpenAI-compatible images API or Gemini),
/// saves it through the artifact store and returns only a compact artifact reference.
/// </summary>
public sealed class GenerateImageTool : ITool
{
    private const string ToolName = "generate_image";
    private const string DisabledMessage = "image generation is not enabled: choose a provider in Settings (☰ → AI)";
    private const string SupportedProviders = "comfyui, openai, gemini";
    private const string ToolDescription =
        "Generate an image from a text prompt using the configured image provider (ComfyUI, OpenAI-compatible images API, or Gemini) and save it as an artifact; returns a compact artifact reference.";

    private static readonly JsonElement Schema = ParseSchema(
        """{"type":"object","properties":{"prompt":{"type":"string","description":"Text prompt describing the image to generate"},"provider":{"type":"string","description":"Optional provider override: comfyui, openai, or gemini (defaults to the image provider chosen in settings)"},"model":{"type":"string","description":"Optional model id override for remote providers"},"size":{"type":"string","description":"Optional image size, e.g. 1024x1024"},"seed":{"type":"integer","description":"Optional random seed for reproducible results"},"negative_prompt":{"type":"string","description":"Optional text describing what to avoid"}},"required":["prompt"]}""");

    private readonly Dictionary<string, IImageGenProvider> _providers;

    public GenerateImageTool()
        : this(new IImageGenProvider[]
        {
            new ComfyUiImageProvider(),
            new OpenAiImageProvider(),
            new GeminiImageProvider()
        })
    {
    }

    internal GenerateImageTool(HttpClient httpClient)
        : this(new IImageGenProvider[]
        {
            new ComfyUiImageProvider(httpClient),
            new OpenAiImageProvider(httpClient),
            new GeminiImageProvider(httpClient)
        })
    {
    }

    internal GenerateImageTool(IEnumerable<IImageGenProvider> providers)
    {
        _providers = providers
            .Where(provider => !string.IsNullOrWhiteSpace(provider.Id))
            .GroupBy(provider => provider.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
    }

    public string Name => ToolName;

    public string Description => ToolDescription;

    public ToolDefinition Definition { get; } = new(ToolName, ToolDescription, Schema);

    public RiskLevel Risk => RiskLevel.ReadOnly;

    public bool AlwaysAsk => false;

    public bool NetworkAvailable => false;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var settings = context.Settings;
        var rawOverride = NullableStr(args, "provider");
        var rawProvider = !string.IsNullOrWhiteSpace(rawOverride)
            ? rawOverride!.Trim()
            : (settings.ImageGenProvider ?? "").Trim();
        var providerId = NormalizeProviderId(rawProvider);

        if (providerId.Length == 0)
        {
            return new ToolResult(false, "", DisabledMessage, "refused");
        }

        if (!_providers.TryGetValue(providerId, out var provider))
        {
            return new ToolResult(
                false,
                "",
                $"unknown image provider \"{rawProvider}\"; supported providers: {SupportedProviders}",
                "error");
        }

        var prompt = Str(args, "prompt");
        var seed = NullableInteger(args, "seed");
        var negativePrompt = NullableStr(args, "negative_prompt");
        var model = NullableStr(args, "model");
        var size = NullableStr(args, "size");

        var request = new ImageGenRequest(
            prompt,
            seed,
            string.IsNullOrWhiteSpace(negativePrompt) ? null : negativePrompt,
            providerId,
            string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            string.IsNullOrWhiteSpace(size) ? null : size.Trim());

        try
        {
            var result = await provider.GenerateAsync(request, settings, cancellationToken);
            if (!result.Ok)
            {
                return new ToolResult(
                    false,
                    "",
                    result.Error ?? "image generation failed",
                    string.IsNullOrWhiteSpace(result.ErrorKind) ? "error" : result.ErrorKind);
            }

            if (result.Bytes is null || result.Bytes.Length == 0)
            {
                return new ToolResult(false, "", "image generation returned an empty image", "error");
            }

            var artifact = await context.Artifacts.SaveAsync("image", result.FileName, result.Bytes, cancellationToken);
            var summary = $"generated image [artifact:{artifact.Id}] {artifact.RelativePath} ({artifact.Bytes} bytes)";
            context.Log?.Invoke($"[app] generate_image: artifact {artifact.Id} -> {artifact.RelativePath}");
            return new ToolResult(true, summary);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ToolResult(false, "", "cancelled", "cancelled");
        }
        catch (Exception ex)
        {
            return new ToolResult(false, "", ex.Message, "error");
        }
    }

    internal static string NormalizeProviderId(string? value)
    {
        var trimmed = (value ?? "").Trim().ToLowerInvariant();
        return trimmed switch
        {
            "" or "none" => "",
            "comfy" or "comfyui" => "comfyui",
            "openai" or "openai-compatible" or "api" => "openai",
            "gemini" or "google" => "gemini",
            _ => trimmed
        };
    }

    private static JsonElement ParseSchema(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string Str(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? "";
        }

        return "";
    }

    private static string? NullableStr(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static long? NullableInteger(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
