using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services.Harness.Tools;

/// <summary>
/// Exposes the built-in macro catalog as harness tools: <c>list_macros</c> (ReadOnly)
/// and <c>run_macro</c> (RequiresApproval, confirming per-macro policy at call time).
/// Neither tool is available in network chat; execution routes through
/// <see cref="ChatController.RunMacroCoreAsync"/> so macro logic is never duplicated.
/// </summary>
public static class MacroTools
{
    /// <summary>Supplies the controller-wired macro context while a tool call runs.</summary>
    internal static readonly AsyncLocal<Func<MacroContext>?> MacroContextFactory = new();

    private static readonly ITool ListMacrosTool = Create(
        "list_macros",
        "List built-in task macros with names, argument hints and confirmation policy. Read-only; call before run_macro when unsure of a macro name or its arguments.",
        """{"type":"object","properties":{}}""",
        RiskLevel.ReadOnly,
        networkAvailable: false,
        (args, context, ct) =>
        {
            context.Log?.Invoke("[app] list_macros");
            var catalog = Truncate(ToolMacros.CatalogText(), 4000) +
                          "\n\nNext: call run_macro with name and a JSON object arguments string to execute the matching macro. " +
                          "Do not ask the user for details a macro can look up itself (for example play_playlist resolves the requested " +
                          "playlist name from bookmarks/history; pass the user's playlist description as name, site=\"youtube\" for YouTube).";
            return Task.FromResult(new ToolResult(true, catalog));
        });

    private static readonly ITool RunMacroTool = Create(
        "run_macro",
        "Run a built-in deterministic task macro by name (for example open_bookmark, open_history, play_playlist, search_and_open, news_brief, reminder_create/reminder_list/reminder_delete, open_settings_page, clipboard_copy/clipboard_read, notification_show). Pass arguments as a JSON object string (for example name play_playlist with arguments {\"name\":\"anime playlist\",\"site\":\"youtube\"}). Mutating macros follow normal confirmation; sensitive/always-ask macros confirm every time. Call list_macros for names and argument hints.",
        """{"type":"object","properties":{"name":{"type":"string","description":"Macro name from list_macros"},"arguments":{"type":"string","description":"JSON object string of macro arguments, for example {\"query\":\"anime\"}"}},"required":["name"]}""",
        RiskLevel.RequiresApproval,
        networkAvailable: false,
        async (args, context, ct) =>
        {
            var macroName = Str(args, "name");
            var argumentsJson = RawArguments(args, "arguments");
            var macroContext = MacroContextFactory.Value?.Invoke()
                               ?? new MacroContext { Log = line => context.Log?.Invoke(line) };

            var result = await ChatController.RunMacroCoreAsync(
                macroName,
                argumentsJson,
                macroContext,
                async (macro, parsedArgs) =>
                {
                    if (!ChatController.MacroNeedsConfirmation(macro)) return true;
                    var detail = ChatController.DescribeMacroAction(macro, parsedArgs);
                    var approved = await context.ConfirmAsync(
                            "Run macro " + macro.Name, detail, ChatController.MacroAlwaysAsks(macro), ct)
                        .ConfigureAwait(false);
                    if (!approved) context.Log?.Invoke($"[app] macro {macro.Name}: denied");
                    return approved;
                },
                line => context.Log?.Invoke(line),
                ct).ConfigureAwait(false);

            return result.Text.StartsWith("Error", StringComparison.Ordinal)
                ? new ToolResult(false, result.Text, result.Text, "error")
                : new ToolResult(true, result.Text);
        });

    public static IReadOnlyList<ITool> All() => [ListMacrosTool, RunMacroTool];

    private static ITool Create(
        string name,
        string description,
        string parametersJson,
        RiskLevel risk,
        bool networkAvailable,
        Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> execute)
    {
        using var document = JsonDocument.Parse(parametersJson);
        var definition = new ToolDefinition(name, description, document.RootElement.Clone());
        return new MacroTool(definition, risk, networkAvailable, execute);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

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

    private static string RawArguments(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
        {
            return "";
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Null or JsonValueKind.Undefined => "",
            _ => value.GetRawText()
        };
    }

    private sealed class MacroTool : ITool
    {
        private readonly Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> _execute;

        public MacroTool(
            ToolDefinition definition,
            RiskLevel risk,
            bool networkAvailable,
            Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> execute)
        {
            Definition = definition;
            Risk = risk;
            NetworkAvailable = networkAvailable;
            _execute = execute;
        }

        public string Name => Definition.Name;

        public string Description => Definition.Description;

        public ToolDefinition Definition { get; }

        public RiskLevel Risk { get; }

        // Per-macro alwaysAsk policy (MacroAlwaysAsks/RequiresConfirmation) is resolved at
        // call time and passed to ConfirmAsync, so the tool itself never hard-codes it.
        public bool AlwaysAsk => false;

        public bool NetworkAvailable { get; }

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
            _execute(args, context, cancellationToken);
    }
}
