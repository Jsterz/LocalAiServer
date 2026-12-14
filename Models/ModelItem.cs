namespace LocalAiServer.Models;

/// <summary>An entry in the model picker.</summary>
public sealed class ModelItem
{
    public required string Path { get; init; }

    public required string Display { get; init; }

    public override string ToString() => Display;
}
