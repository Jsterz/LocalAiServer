namespace LocalAiServer.Models;

/// <summary>Supported local AI engines. Order is also the auto-detection priority.</summary>
public enum EngineKind
{
    Basalt,
    LlamaCpp,
    Ollama
}
