using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services.Harness.Tools;

/// <summary>
/// Web search/fetch and Resources folder tools migrated out of the legacy switch.
/// All four are ReadOnly (network chat may call them as well) and delegate to the
/// existing <see cref="WebTools"/> and <see cref="ResourceStore"/> methods.
/// </summary>
public static class WebResourceTools
{
    public static IReadOnlyList<ITool> All(ResourceStore? resources = null)
    {
        resources ??= new ResourceStore();
        return
        [
            Create(
                "web_search",
                "Search the web for current facts. Use it for up-to-date news, prices or releases only AFTER search_resources finds no relevant answer; say you don't know if results are unclear. Never use site: queries instead of a site's visible search box (type_text target=\"page_field\"), and never invent or guess search/filter URLs or page slugs.",
                """{"type":"object","properties":{"query":{"type":"string","description":"Search query"}},"required":["query"]}""",
                RiskLevel.ReadOnly, networkAvailable: true,
                async (args, context, ct) =>
                {
                    var query = Str(args, "query");
                    context.Log?.Invoke($"[app] web_search: \"{query}\"");
                    var results = await WebTools.SearchAsync(query, ct);
                    PcTools.NoteTaskObservedText(results);
                    return Text(results);
                }),

            Create(
                "web_fetch",
                "Fetch text from a URL returned by web_search, list_bookmarks/list_history, supplied by the user, or already visited in this task. Never guess search/filter URLs or page slugs: use the site's visible search box (type_text target=\"page_field\") or click a visible result link.",
                """{"type":"object","properties":{"url":{"type":"string","description":"The URL to fetch"}},"required":["url"]}""",
                RiskLevel.ReadOnly, networkAvailable: true,
                async (args, context, ct) =>
                {
                    var url = Str(args, "url");
                    context.Log?.Invoke($"[app] web_fetch: {url}");
                    var guessed = PcTools.GuessedSearchUrlConflict(url);
                    if (guessed is not null)
                    {
                        context.Log?.Invoke($"[app] web_fetch refused: guessed search/filter URL {url}");
                        return new ToolResult(false, "", guessed, "refused");
                    }
                    var unobserved = PcTools.ObservedTaskUrlConflict(url);
                    if (unobserved is not null)
                    {
                        context.Log?.Invoke($"[app] web_fetch refused: unobserved URL {url}");
                        return new ToolResult(false, "", unobserved, "refused");
                    }
                    return Text(await WebTools.FetchAsync(url, ct));
                }),

            Create(
                "search_resources",
                "Search the reference material in the user's Resources folder and all its subfolders (manuals and documents). The folder is indexed recursively, not preloaded, and searched on demand. ALWAYS use this first for questions about topics the material may cover (e.g. a named product, device or manual) before web search or general knowledge, so answers come from the user's own documents. If nothing relevant is found, use web_search, and if that has no clear answer say you don't know.",
                """{"type":"object","properties":{"query":{"type":"string","description":"Search terms, e.g. the product/model name plus what you need to know"}},"required":["query"]}""",
                RiskLevel.ReadOnly, networkAvailable: true,
                async (args, context, ct) =>
                {
                    var query = Str(args, "query");
                    context.Log?.Invoke($"[app] search_resources: \"{query}\"");
                    return Text(await resources.SearchAsync(query, ct));
                }),

            Create(
                "read_resource",
                "Read one reference file from the Resources folder on demand, in chunks (by the path search_resources returned). Files are not preloaded, so read only what you need; the result says which offset to use next to continue.",
                """{"type":"object","properties":{"path":{"type":"string","description":"Resource path exactly as listed by search_resources"},"offset":{"type":"integer","description":"Character offset to continue from (the value the previous result said to use next). Omit or 0 to start at the beginning."}},"required":["path"]}""",
                RiskLevel.ReadOnly, networkAvailable: true,
                async (args, context, ct) =>
                {
                    var path = Str(args, "path");
                    var offset = (int)Math.Max(0, Num(args, "offset", 0));
                    context.Log?.Invoke($"[app] read_resource: {path}");
                    return Text(await resources.ReadAsync(path, offset, ct: ct));
                })
        ];
    }

    private static ITool Create(
        string name,
        string description,
        string parametersJson,
        RiskLevel risk,
        bool networkAvailable,
        Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> execute)
    {
        using var document = JsonDocument.Parse(parametersJson);
        var parameters = document.RootElement.Clone();
        return new WebResourceTool(new ToolDefinition(name, description, parameters), risk, networkAvailable, execute);
    }

    private static ToolResult Text(string text) => new(true, text);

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

    private static double Num(JsonElement args, string name, double fallback)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return fallback;
    }

    private sealed class WebResourceTool : ITool
    {
        private readonly Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> _execute;

        public WebResourceTool(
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

        public bool AlwaysAsk => false;

        public bool NetworkAvailable { get; }

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
            _execute(args, context, cancellationToken);
    }
}
