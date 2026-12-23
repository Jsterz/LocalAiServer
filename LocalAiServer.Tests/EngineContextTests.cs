using System;
using System.IO;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for the effective-context rule shared by desktop and network chat
/// (EngineServerManager.EffectiveContextTokens / ResolveEffectiveContextTokens and
/// WebChatServer.ContextTokensForRequest): local engines and remote mode honor the
/// configured context size, and a wired provider supplies the value when present.
/// Pure settings and manager/server instances only: no engine is started, no server
/// is contacted, no listener is bound.
/// </summary>
public sealed class EngineContextTests
{
    private static AppSettings Settings(EngineKind engine, int contextSize, bool remote = false) => new()
    {
        EngineKind = engine.ToString(),
        AiSource = remote ? "Remote" : "Local",
        ContextSize = contextSize
    };

    [Theory]
    [InlineData(32768)]
    [InlineData(8192)]
    [InlineData(4096)]
    public void ResolveEffectiveContextTokens_RemoteMode_ReturnsConfiguredSize(int contextSize)
    {
        var settings = Settings(EngineKind.Basalt, contextSize, remote: true);
        Assert.Equal(contextSize, EngineServerManager.ResolveEffectiveContextTokens(settings));
    }

    [Theory]
    [InlineData(EngineKind.Basalt, 32768)]
    [InlineData(EngineKind.LlamaCpp, 32768)]
    [InlineData(EngineKind.LlamaCpp, 8192)]
    public void ResolveEffectiveContextTokens_LocalEngines_ReturnConfiguredSize(EngineKind engine, int contextSize)
    {
        var settings = Settings(engine, contextSize);
        Assert.Equal(contextSize, EngineServerManager.ResolveEffectiveContextTokens(settings));
    }

    [Fact]
    public void EffectiveContextTokens_Manager_ReturnsConfiguredSize()
    {
        using var manager = new EngineServerManager();
        Assert.Equal(32768, manager.EffectiveContextTokens(Settings(EngineKind.LlamaCpp, 32768)));
        Assert.Equal(8192, manager.EffectiveContextTokens(Settings(EngineKind.Basalt, 8192)));
    }

    [Fact]
    public void ContextTokensForRequest_ProviderSupplied_ReturnsProviderValue()
    {
        using var server = CreateWebChatServer(contextTokensProvider: () => 16384);
        var settings = Settings(EngineKind.LlamaCpp, 32768);

        Assert.Equal(16384, server.ContextTokensForRequest(settings));
    }

    [Theory]
    [InlineData(EngineKind.Basalt, 32768)]
    [InlineData(EngineKind.LlamaCpp, 32768)]
    [InlineData(EngineKind.LlamaCpp, 8192)]
    public void ContextTokensForRequest_NoProvider_ReturnsConfiguredSize(EngineKind engine, int contextSize)
    {
        using var server = CreateWebChatServer(contextTokensProvider: null);
        var settings = Settings(engine, contextSize);

        Assert.Equal(contextSize, server.ContextTokensForRequest(settings));
    }

    [Fact]
    public void ContextTokensForRequest_NoProvider_RemoteMode_ReturnsConfiguredSize()
    {
        using var server = CreateWebChatServer(contextTokensProvider: null);
        var settings = Settings(EngineKind.LlamaCpp, 32768, remote: true);

        Assert.Equal(32768, server.ContextTokensForRequest(settings));
    }

    private static WebChatServer CreateWebChatServer(Func<int>? contextTokensProvider)
    {
        return new WebChatServer(
            settingsProvider: () => new AppSettings(),
            stateProvider: () => ServerState.Stopped,
            chatTargetProvider: () => new ChatTarget("http://127.0.0.1:8080/v1", null, "local", false, "Local"),
            resources: new ResourceStore(),
            log: _ => { },
            contextTokensProvider: contextTokensProvider);
    }
}
