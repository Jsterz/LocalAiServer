using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

/// <summary>
/// Backs the model's web_search / web_fetch tools (used when Online mode is on).
/// Search uses DuckDuckGo's HTML endpoint (no API key); fetch reads a page as plain text.
/// </summary>
public static class WebTools
{
    private const int MaxFetchChars = 6000;
    private const long MaxFetchBytes = 3_000_000;

    internal static readonly HttpClient Http = CreateClient();

    private static readonly Regex ScriptStyleRegex = new(
        "<(script|style)\\b[^>]*>.*?</\\1\\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TagRegex = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new("\\s+", RegexOptions.Compiled);

    private static readonly Regex ResultLinkRegex = new(
        "<a\\b(?=[^>]*class=\"result__a\")[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ResultSnippetRegex = new(
        "<a\\b(?=[^>]*class=\"result__snippet\")[^>]*>(.*?)</a>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        return client;
    }

    public static async Task<string> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Error: empty search query.";
        query = query.Trim();

        var url = "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query);
        var html = await Http.GetStringAsync(url, cancellationToken);

        var links = ResultLinkRegex.Matches(html);
        if (links.Count == 0)
        {
            return "No results found for \"" + query + "\". The search page may have blocked the request; " +
                   "answer from your own knowledge and say the search was unavailable.";
        }

        var snippets = ResultSnippetRegex.Matches(html);
        var lines = new List<string>();

        for (var i = 0; i < Math.Min(5, links.Count); i++)
        {
            var title = StripTags(links[i].Groups[2].Value);
            var href = UnwrapDuckDuckGoUrl(links[i].Groups[1].Value);
            var snippet = i < snippets.Count ? StripTags(snippets[i].Groups[1].Value) : "";
            lines.Add($"{i + 1}. {title}\n   {href}\n   {snippet}");
        }

        return "Web search results for \"" + query + "\":\n\n" + string.Join("\n\n", lines);
    }

    public static async Task<string> FetchAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return "Error: only http/https URLs can be fetched.";
        }

        if (IsPrivateOrLoopback(uri))
        {
            return "Error: fetching local or private addresses is not allowed.";
        }

        using var response = await Http.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength > MaxFetchBytes)
        {
            return "Error: the page is too large to fetch.";
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var text = StripTags(body);
        if (text.Length > MaxFetchChars)
        {
            text = text[..MaxFetchChars] + "\n…[truncated]";
        }

        return $"Content of {uri}:\n\n{text}";
    }

    private static string StripTags(string html)
    {
        var noScripts = ScriptStyleRegex.Replace(html, " ");
        var decoded = WebUtility.HtmlDecode(TagRegex.Replace(noScripts, " "));
        return WhitespaceRegex.Replace(decoded, " ").Trim();
    }

    private static string UnwrapDuckDuckGoUrl(string href)
    {
        var marker = href.IndexOf("uddg=", StringComparison.Ordinal);
        if (marker >= 0)
        {
            var start = marker + "uddg=".Length;
            var end = href.IndexOf('&', start);
            var encoded = end >= 0 ? href[start..end] : href[start..];
            return Uri.UnescapeDataString(encoded);
        }

        return href.StartsWith("//", StringComparison.Ordinal) ? "https:" + href : href;
    }

    internal static bool IsPrivateOrLoopback(Uri uri)
    {
        var host = uri.DnsSafeHost;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        if (IPAddress.TryParse(host, out var literal)) return IsPrivate(literal);

        try
        {
            foreach (var address in Dns.GetHostAddresses(host))
            {
                if (IsPrivate(address)) return true;
            }
        }
        catch
        {
            // Unresolvable hosts will fail in the request itself.
        }

        return false;
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;

        var b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254) ||
                   (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        // IPv6 unique-local (fc00::/7) and link-local (fe80::/10)
        return b.Length == 16 && ((b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80));
    }
}
