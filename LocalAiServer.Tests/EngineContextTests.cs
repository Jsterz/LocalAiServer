using System;
using System.IO;
using System.Reflection;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for the effective-context rule shared by desktop and browser chat
/// (EngineServerManager.ResolveEffectiveContextTokens / EffectiveContextTokens and
/// WebChatServer.ContextTokensForRequest): a standalone Ollama serve is launched
/// with OLLAMA_CONTEXT_LENGTH set to the configured size, so it honors the
/// configured context — only an adopted Ollama server keeps the conservative
/// clamp to its own 4096 default. Pure settings and manager/server instances
/// only: no engine is started, no server is contacted, no listener is bound.
/// </summary>
public sealed class EngineContextTests
{
    private static AppSettings Settings(EngineKind engine, int contextSize, bool remote = false) => new()
    {
        EngineKind = engine.ToString(),
        AiSource = remote ? "Remote" : "Local",
        ContextSize = contextSize
    };

    // ---------------------------------------------------------------------
    // Remote: always the configured profile size
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(32768)]
    [InlineData(4096)]
    [InlineData(512)]
    public void ResolveEffectiveContextTokens_RemoteMode_ReturnsConfiguredSize(int contextSize)
    {
        // Remote wins even for Ollama with an adopted server: nothing local runs.
        var settings = Settings(EngineKind.Ollama, contextSize, remote: true);

        Assert.Equal(contextSize,
            EngineServerManager.ResolveEffectiveContextTokens(settings, adoptedServer: true));
        Assert.Equal(contextSize,
            EngineServerManager.ResolveEffectiveContextTokens(settings, adoptedServer: false));
    }

    // ---------------------------------------------------------------------
    // Basalt / llama.cpp: the configured size either way
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(EngineKind.Basalt)]
    [InlineData(EngineKind.LlamaCpp)]
    public void ResolveEffectiveContextTokens_BasaltAndLlamaCpp_ReturnConfiguredSize(EngineKind engine)
    {
        var settings = Settings(engine, 32768);

        // The adopted flag only ever describes an Ollama server, but both
        // values must yield the configured size for these engines.
        Assert.Equal(32768,
            EngineServerManager.ResolveEffectiveContextTokens(settings, adoptedServer: false));
        Assert.Equal(32768,
            EngineServerManager.ResolveEffectiveContextTokens(settings, adoptedServer: true));
    }

    // ---------------------------------------------------------------------
    // Ollama: only an adopted server keeps the conservative 4096 clamp
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(8192)]    // above 4096: the standalone serve honors the configured size
    [InlineData(32768)]
    [InlineData(4096)]     // exactly 4096: clamp and configured size agree
    [InlineData(2048)]     // below 4096: the smaller configured size wins
    public void ResolveEffectiveContextTokens_StandaloneOllama_ReturnsConfiguredSize(int contextSize)
    {
        var settings = Settings(EngineKind.Ollama, contextSize);

        Assert.Equal(contextSize,
            EngineServerManager.ResolveEffectiveContextTokens(settings, adoptedServer: false));
    }

    [Theory]
    [InlineData(8192, 4096)]    // above 4096: clamped to the adopted server's own default
    [InlineData(32768, 4096)]
    [InlineData(4096, 4096)]
    [InlineData(2048, 2048)]     // below 4096: the configured size is the smaller one
    public void ResolveEffectiveContextTokens_AdoptedOllama_ClampsToConfiguredOr4096(
        int contextSize,
        int expected)
    {
        var settings = Settings(EngineKind.Ollama, contextSize);

        Assert.Equal(expected,
            EngineServerManager.ResolveEffectiveContextTokens(settings, adoptedServer: true));
    }

    // ---------------------------------------------------------------------
    // EngineServerManager.EffectiveContextTokens follows the tracked launch
    // ---------------------------------------------------------------------

    [Fact]
    public void EffectiveContextTokens_FreshManager_TreatsOllamaAsStandalone()
    {
        using var manager = new EngineServerManager();
        var settings = Settings(EngineKind.Ollama, 32768);

        // Never started: nothing was adopted, so the configured size applies.
        Assert.Equal(32768, manager.EffectiveContextTokens(settings));
    }

    [Fact]
    public void EffectiveContextTokens_AdoptedOllamaManager_ClampsTo4096()
    {
        using var manager = new EngineServerManager();

        SetAdoptedServer(manager, true);
        Assert.Equal(4096, manager.EffectiveContextTokens(Settings(EngineKind.Ollama, 32768)));

        // A fresh standalone launch clears the adopted flag again.
        SetAdoptedServer(manager, false);
        Assert.Equal(32768, manager.EffectiveContextTokens(Settings(EngineKind.Ollama, 32768)));

        // Other engines are never clamped, adopted flag or not.
        SetAdoptedServer(manager, true);
        Assert.Equal(32768, manager.EffectiveContextTokens(Settings(EngineKind.Basalt, 32768)));
    }

    /// <summary>
    /// The adopted flag is read by browser/status callers off the UI thread,
    /// so it must stay volatile — a source contract, like the manager's other
    /// cross-thread invariants.
    /// </summary>
    [Fact]
    public void Source_AdoptedServerFlagIsVolatile()
    {
        Assert.Contains("private volatile bool _adoptedServer;", ReadSource());
    }

    // ---------------------------------------------------------------------
    // WebChatServer: the provider wins when wired, else the conservative
    // fallback that always clamps Ollama to 4096
    // ---------------------------------------------------------------------

    [Fact]
    public void ContextTokensForRequest_ProviderSupplied_ReturnsProviderValue()
    {
        using var server = CreateWebChatServer(contextTokensProvider: () => 16384);
        var settings = Settings(EngineKind.Ollama, 32768);

        // The desktop manager owns the launch knowledge: with it wired, the
        // value it computed is honored — not the conservative Ollama clamp.
        Assert.Equal(16384, server.ContextTokensForRequest(settings));
    }

    [Theory]
    [InlineData(EngineKind.Ollama, 32768, 4096)]    // fallback still clamps Ollama
    [InlineData(EngineKind.Ollama, 2048, 2048)]
    [InlineData(EngineKind.Basalt, 32768, 32768)]    // every other engine is unaffected
    [InlineData(EngineKind.LlamaCpp, 32768, 32768)]
    public void ContextTokensForRequest_NoProvider_AppliesConservativeFallback(
        EngineKind engine,
        int contextSize,
        int expected)
    {
        using var server = CreateWebChatServer(contextTokensProvider: null);
        var settings = Settings(engine, contextSize);

        Assert.Equal(expected, server.ContextTokensForRequest(settings));
    }

    [Fact]
    public void ContextTokensForRequest_NoProvider_RemoteMode_ReturnsConfiguredSize()
    {
        using var server = CreateWebChatServer(contextTokensProvider: null);
        var settings = Settings(EngineKind.Ollama, 32768, remote: true);

        Assert.Equal(32768, server.ContextTokensForRequest(settings));
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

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

    private static void SetAdoptedServer(EngineServerManager manager, bool value)
    {
        var field = typeof(EngineServerManager).GetField(
            "_adoptedServer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(field is not null, "EngineServerManager must keep the _adoptedServer field.");
        field!.SetValue(manager, value);
    }

    private static string ReadSource()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                $"LocalAiServer.csproj was not found in any parent directory of {AppContext.BaseDirectory}.");
        }

        return File.ReadAllText(Path.Combine(directory.FullName, "Services", "EngineServerManager.cs"));
    }
}
