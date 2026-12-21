using System;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>
/// Where a chat request actually goes: either the local engine on 127.0.0.1 or a remote
/// OpenAI-compatible API. One shape for desktop chat, quick chat and network chat.
/// </summary>
public sealed record ChatTarget(
    string BaseUrl,
    string? ApiKey,
    string Model,
    bool IsRemote,
    string ProviderName)
{
    /// <summary>Full chat-completions endpoint URL.</summary>
    public string ChatUrl => BaseUrl.TrimEnd('/') +
        (BaseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? "" : "/chat/completions");

    /// <summary>Short label for status bars, e.g. "Gemini · models/gemini-flash-lite-latest".</summary>
    public string DisplayLabel => IsRemote
        ? $"{ProviderName} · {(string.IsNullOrWhiteSpace(Model) ? "no model picked" : Model)}"
        : Model;
}

/// <summary>Builds the <see cref="ChatTarget"/> for the current AI-source setting.</summary>
public static class ChatTargetResolver
{
    /// <param name="settings">Current settings.</param>
    /// <param name="localPort">Local engine port (engine's actual port while running).</param>
    /// <param name="localModelName">Model name for a local request (from the model picker).</param>
    public static ChatTarget Resolve(AppSettings settings, int localPort, string localModelName)
    {
        if (settings.IsRemoteMode)
        {
            var baseUrl = RemoteModelService.NormalizeBaseUrl(
                string.IsNullOrWhiteSpace(settings.RemoteBaseUrl)
                    ? RemoteProviderCatalog.DefaultBaseUrl(settings.RemoteProvider)
                    : settings.RemoteBaseUrl);
            var provider = string.IsNullOrWhiteSpace(settings.RemoteProvider)
                ? "Remote"
                : settings.RemoteProvider.Trim();
            return new ChatTarget(
                baseUrl,
                RemoteApiKeyProtector.Unprotect(settings.RemoteApiKeyProtected),
                (settings.RemoteModel ?? "").Trim(),
                IsRemote: true,
                ProviderName: provider);
        }

        return new ChatTarget(
            $"http://127.0.0.1:{localPort}/v1",
            null,
            string.IsNullOrWhiteSpace(localModelName) ? "local" : localModelName,
            IsRemote: false,
            ProviderName: "Local");
    }

    /// <summary>Why chat cannot run right now, or null when it can. Used for friendly error messages.</summary>
    public static string? UnavailableReason(AppSettings settings, bool localRunning)
    {
        if (settings.IsRemoteMode)
        {
            if (string.IsNullOrWhiteSpace(settings.RemoteBaseUrl) &&
                string.IsNullOrWhiteSpace(RemoteProviderCatalog.DefaultBaseUrl(settings.RemoteProvider)))
            {
                return "Remote mode needs an API base URL. Set one in Settings → AI settings.";
            }
            if (string.IsNullOrWhiteSpace(settings.RemoteModel))
            {
                return "Remote mode needs a model. Pick one in Settings → AI settings (press Refresh to list models).";
            }
            if (RemoteProviderCatalog.RequiresKey(settings.RemoteProvider) &&
                string.IsNullOrWhiteSpace(RemoteApiKeyProtector.Unprotect(settings.RemoteApiKeyProtected)))
            {
                return "Remote mode needs an API key. Paste one in Settings → AI settings.";
            }
            return null;
        }

        return localRunning ? null : "The local AI server is not running. Pick a model and press Start (or switch to Remote in Settings).";
    }
}
