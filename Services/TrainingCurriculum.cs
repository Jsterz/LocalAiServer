using System;
using System.Collections.Generic;
using System.Text;

namespace LocalAiServer.Services;

public enum TrainingDrillTier
{
    Safe,
    Changes,
}

public sealed record TrainingDrill(
    string Id,
    string Group,
    string Title,
    string RequestTemplate,
    TrainingDrillTier Tier,
    string SuccessCheck,
    IReadOnlyDictionary<string, string> Slots)
{
    public string BuildRequest(IReadOnlyDictionary<string, string>? overrides = null)
    {
        var result = new StringBuilder(RequestTemplate.Length + 32);
        var i = 0;
        while (i < RequestTemplate.Length)
        {
            var c = RequestTemplate[i];
            if (c == '{')
            {
                var end = RequestTemplate.IndexOf('}', i + 1);
                if (end > i)
                {
                    var key = RequestTemplate.Substring(i + 1, end - i - 1);
                    string? value = null;
                    if (overrides != null && overrides.TryGetValue(key, out var overrideValue) && !string.IsNullOrEmpty(overrideValue))
                        value = overrideValue;
                    else if (Slots.TryGetValue(key, out var slotValue))
                        value = slotValue;
                    if (value != null)
                    {
                        result.Append(value);
                        i = end + 1;
                        continue;
                    }
                }
            }
            result.Append(c);
            i++;
        }
        return result.ToString();
    }
}

public static class TrainingCurriculum
{
    private static IReadOnlyDictionary<string, string> Slots(params (string Key, string Value)[] entries)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
            dict[key] = value;
        return dict;
    }

    private static readonly IReadOnlyDictionary<string, string> NoSlots = new Dictionary<string, string>(StringComparer.Ordinal);

    public static IReadOnlyList<TrainingDrill> DefaultDrills { get; } = new[]
    {
        new TrainingDrill(
            "web.search_info",
            "Web",
            "Search the web for information",
            "Search the web for {query} and tell me the top result with its source.",
            TrainingDrillTier.Safe,
            "A web search was run and its top result reported with a source",
            Slots(("query", "today's technology news"))),
        new TrainingDrill(
            "web.news_brief",
            "Web",
            "Get a short news brief",
            "Give me a short news brief about {topic} with sources.",
            TrainingDrillTier.Safe,
            "A sourced brief was produced",
            Slots(("topic", "artificial intelligence"))),
        new TrainingDrill(
            "web.weather",
            "Web",
            "Look up the weather",
            "Search the web for the weather in {city} and tell me today's forecast.",
            TrainingDrillTier.Safe,
            "A forecast was reported from a web search",
            Slots(("city", "London"))),
        new TrainingDrill(
            "web.shopping_compare",
            "Web",
            "Compare product prices",
            "Search the web for {product} and compare the prices in the top results.",
            TrainingDrillTier.Safe,
            "Top results were compared with prices",
            Slots(("product", "wireless noise cancelling headphones"))),
        new TrainingDrill(
            "web.directions",
            "Web",
            "Look up directions",
            "Search the web for directions from {from} to {to} and summarize the route.",
            TrainingDrillTier.Safe,
            "A route summary was reported",
            Slots(("from", "London"), ("to", "Cambridge"))),
        new TrainingDrill(
            "bookmarks.open_site",
            "Browser",
            "Open a bookmarked site",
            "From my bookmarks, find and open the site about {topic}.",
            TrainingDrillTier.Safe,
            "A bookmarked site page opened in the browser",
            Slots(("topic", "news"))),
        new TrainingDrill(
            "playlist.play_named",
            "Media",
            "Play a named playlist",
            "Play my {name} playlist on YouTube.",
            TrainingDrillTier.Safe,
            "The playlist page opened and the first video is playing",
            Slots(("name", "favorites"))),
        new TrainingDrill(
            "site.search_and_play_episode",
            "Media",
            "Search bookmarked sites and play an episode",
            "From my bookmark list, search and play {title} episode 1.",
            TrainingDrillTier.Safe,
            "An episode page is playing on a bookmarked site",
            Slots(("title", "mushoku tensei"))),
        new TrainingDrill(
            "mail.open_inbox",
            "Mail",
            "Open webmail inbox",
            "Open my webmail inbox in the browser.",
            TrainingDrillTier.Safe,
            "A webmail inbox page is loaded in the browser",
            NoSlots),
        new TrainingDrill(
            "files.find_and_open",
            "Files",
            "Find and open a file",
            "Find the file named {name} in my {folder} folder and open it.",
            TrainingDrillTier.Safe,
            "The file was found and opened",
            Slots(("name", "notes.txt"), ("folder", "Documents"))),
        new TrainingDrill(
            "files.list_downloads",
            "Files",
            "List the Downloads folder",
            "List the files in my Downloads folder and tell me which one is the largest.",
            TrainingDrillTier.Safe,
            "The Downloads folder was listed and the largest file named",
            NoSlots),
        new TrainingDrill(
            "files.write_note",
            "Files",
            "Create a note file",
            "Create a note named {name} in my Documents folder saying: {text}",
            TrainingDrillTier.Changes,
            "The note file exists with the requested text",
            Slots(("name", "training-note.txt"), ("text", "self-training note"))),
        new TrainingDrill(
            "settings.open_page",
            "Settings",
            "Open a Windows settings page",
            "Open the Windows {page} settings page.",
            TrainingDrillTier.Safe,
            "The requested Windows settings page opened",
            Slots(("page", "bluetooth"))),
        new TrainingDrill(
            "reminders.create",
            "Reminders",
            "Create a reminder",
            "Remind me in {minutes} minutes to {task}.",
            TrainingDrillTier.Changes,
            "A reminder was created for the requested time",
            Slots(("minutes", "30"), ("task", "take a short break"))),
        new TrainingDrill(
            "clipboard.copy_note",
            "Productivity",
            "Copy text to the clipboard",
            "Copy the text \"{text}\" to the clipboard.",
            TrainingDrillTier.Changes,
            "The clipboard copy action completed",
            Slots(("text", "Local AI Server training"))),
    };
}
