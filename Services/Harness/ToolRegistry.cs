using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalAiServer.Services.Harness;

/// <summary>Name-addressed registry of harness tools; names are unique and case-sensitive.</summary>
public sealed class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);

    public void Register(ITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (string.IsNullOrWhiteSpace(tool.Name))
        {
            throw new ArgumentException("Tool name must not be empty.", nameof(tool));
        }

        if (!_tools.TryAdd(tool.Name, tool))
        {
            throw new InvalidOperationException($"Tool '{tool.Name}' is already registered.");
        }
    }

    public ITool? Get(string name) =>
        name is not null && _tools.TryGetValue(name, out var tool) ? tool : null;

    public IReadOnlyList<ITool> GetAll() => _tools.Values.ToArray();

    public IReadOnlyList<ToolDefinition> GetDefinitions(bool networkReadOnlyOnly)
    {
        var definitions = new List<ToolDefinition>(_tools.Count);
        foreach (var tool in _tools.Values)
        {
            if (networkReadOnlyOnly && !tool.NetworkAvailable)
            {
                continue;
            }

            definitions.Add(tool.Definition);
        }

        return definitions;
    }

    public bool TryGetRisk(string name, out RiskLevel risk)
    {
        if (name is not null && _tools.TryGetValue(name, out var tool))
        {
            risk = tool.Risk;
            return true;
        }

        risk = default;
        return false;
    }
}
