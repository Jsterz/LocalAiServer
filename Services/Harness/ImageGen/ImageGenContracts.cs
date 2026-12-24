using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services.Harness.ImageGen;

/// <summary>Provider-agnostic image generation request.</summary>
public sealed record ImageGenRequest(
    string Prompt,
    long? Seed,
    string? NegativePrompt,
    string? ProviderOverride,
    string? ModelOverride,
    string? Size);

/// <summary>Outcome of one image generation call; failures travel in the result.</summary>
public sealed record ImageGenResult(bool Ok, byte[]? Bytes, string FileName, string? Error, string ErrorKind = "error")
{
    public static ImageGenResult Success(byte[] bytes, string fileName) => new(true, bytes, fileName, null, "ok");

    public static ImageGenResult Failure(string error, string errorKind = "error") => new(false, null, "", error, errorKind);
}

/// <summary>One image generation backend (ComfyUI, OpenAI-compatible images API, Gemini).</summary>
public interface IImageGenProvider
{
    string Id { get; }

    string DisplayName { get; }

    Task<ImageGenResult> GenerateAsync(ImageGenRequest request, AppSettings settings, CancellationToken cancellationToken);
}

/// <summary>Shared helpers for image providers.</summary>
internal static class ImageGenText
{
    public static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            var trimmed = (value ?? "").Trim();
            if (trimmed.Length > 0) return trimmed;
        }

        return "";
    }

    public static string Snippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(empty response)";
        var trimmed = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length <= 300 ? trimmed : trimmed[..300] + "...";
    }

    public static string TimestampedFileName(string extension) =>
        $"image-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.{extension}";

    public static CancellationTokenSource CreateDeadlineCts(DateTime deadline, CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var remaining = deadline - DateTime.UtcNow;
        cts.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        return cts;
    }
}
