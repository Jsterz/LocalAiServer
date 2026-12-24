using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

/// <summary>
/// Backs the model's web_search / web_fetch tools (web search is always on).
/// Search uses DuckDuckGo's HTML endpoint (no API key); fetch reads a page as plain text.
/// Every request - the initial URL and each redirect hop - goes through
/// <see cref="SendPublicAsync(Uri, HttpClient, Func{string, CancellationToken, Task{IPAddress[]}}, CancellationToken)"/>,
/// which resolves and validates the host first, so local/private addresses are never
/// contacted even when a public page redirects to one.
/// </summary>
public static class WebTools
{
    private const int MaxFetchChars = 6000;
    private const long MaxFetchBytes = 3_000_000;
    private const int MaxRedirects = 3;

    private static readonly TimeSpan DnsResolveTimeout = TimeSpan.FromSeconds(5);

    // Concise, user-safe messages; callers surface them as "Error: ..." tool results.
    private const string OnlyHttpUrlsMessage = "Only absolute http and https URLs are allowed.";
    private const string UnresolvedHostMessage = "Could not resolve the host name.";
    private const string PrivateAddressMessage = "Local or private network addresses are not allowed.";
    private const string InvalidRedirectMessage = "The redirect did not include a valid target URL.";
    private const string TooManyRedirectsMessage = "Too many redirects.";
    private const string TooLargePageMessage = "The page is too large to fetch.";
    private const string UnsupportedContentTypeMessage = "The page is not text content.";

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
        // Auto-redirect stays off so SendPublicAsync can validate every hop itself;
        // otherwise a public page could redirect the request to a private address.
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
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
        using var response = await SendPublicAsync(new Uri(url), cancellationToken);
        response.EnsureSuccessStatusCode();

        string html;
        try
        {
            html = await ReadBoundedTextAsync(response.Content, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return "Error: " + ex.Message;
        }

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

        var result = "Web search results for \"" + query + "\":\n\n" + string.Join("\n\n", lines);
        PcTools.NoteTaskObservedText(result);
        return result;
    }

    public static Task<string> FetchAsync(string url, CancellationToken cancellationToken = default)
    {
        var guessed = PcTools.GuessedSearchUrlConflict(url);
        if (guessed is not null) return Task.FromResult(guessed);
        var unobserved = PcTools.ObservedTaskUrlConflict(url);
        if (unobserved is not null) return Task.FromResult(unobserved);
        return FetchAsync(url, Http, Dns.GetHostAddressesAsync, cancellationToken);
    }

    /// <summary>Testable core of <see cref="FetchAsync(string, CancellationToken)"/>: caller supplies the client and host resolver.</summary>
    internal static async Task<string> FetchAsync(
        string url,
        HttpClient client,
        Func<string, CancellationToken, Task<IPAddress[]>> resolveHost,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return "Error: only http/https URLs can be fetched.";
        }

        HttpResponseMessage response;
        try
        {
            response = await SendPublicAsync(uri, client, resolveHost, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            // Validation failed (unresolvable host, private address, redirect problem).
            return "Error: " + ex.Message;
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();

            string body;
            try
            {
                body = await ReadBoundedTextAsync(response.Content, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                // Oversized or unsupported responses are reported, never partially decoded.
                return "Error: " + ex.Message;
            }

            var text = StripTags(body);
            if (text.Length > MaxFetchChars)
            {
                text = text[..MaxFetchChars] + "\n…[truncated]";
            }

            return $"Content of {uri}:\n\n{text}";
        }
    }

    /// <summary>
    /// Reads a response body as text while enforcing <see cref="MaxFetchBytes"/> against both
    /// the declared Content-Length and the actual streamed bytes. Only text-like media types
    /// (or a missing content type) are accepted; the encoding honors a BOM first, then a
    /// valid declared charset, defaulting to UTF-8.
    /// </summary>
    internal static async Task<string> ReadBoundedTextAsync(HttpContent content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var contentType = content.Headers.ContentType;
        var mediaType = contentType?.MediaType;
        if (!IsSupportedTextMediaType(mediaType))
        {
            throw new InvalidOperationException(UnsupportedContentTypeMessage);
        }

        var declaredLength = content.Headers.ContentLength;
        if (declaredLength.HasValue && declaredLength.Value > MaxFetchBytes)
        {
            throw new InvalidOperationException(TooLargePageMessage);
        }

        using var memory = new MemoryStream();
        await using (var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxFetchBytes)
                {
                    throw new InvalidOperationException(TooLargePageMessage);
                }

                memory.Write(buffer, 0, read);
            }
        }

        var bytes = memory.ToArray();
        var (encoding, offset) = ResolveTextEncoding(contentType?.CharSet, bytes);
        return encoding.GetString(bytes, offset, bytes.Length - offset);
    }

    private static bool IsSupportedTextMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return true;
        }

        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static (Encoding Encoding, int Offset) ResolveTextEncoding(string? charset, byte[] bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return (Encoding.UTF32, 4);
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return (new UTF32Encoding(bigEndian: true, byteOrderMark: true), 4);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Encoding.UTF8, 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode, 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode, 2);
        }

        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return (Encoding.GetEncoding(charset.Trim().Trim('"')), 0);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                // Unknown or unavailable charset: fall back to UTF-8.
            }
        }

        return (Encoding.UTF8, 0);
    }

    /// <summary>
    /// Sends a GET for a public web resource, validating before every request: the URI
    /// must be absolute http/https, the host must resolve within the DNS timeout, and
    /// every resolved address must be public (see <see cref="IsDisallowedAddress"/>).
    /// Redirect responses (301/302/303/307/308) are followed manually at most
    /// <see cref="MaxRedirects"/> times - relative Location values resolve against the
    /// current URI - and every target is revalidated before it is requested. The
    /// returned response is never a redirect response; the caller owns and disposes it.
    /// Validation failures throw <see cref="InvalidOperationException"/> with a concise,
    /// user-safe message.
    /// </summary>
    internal static Task<HttpResponseMessage> SendPublicAsync(Uri uri, CancellationToken cancellationToken = default)
        => SendPublicAsync(uri, Http, Dns.GetHostAddressesAsync, cancellationToken);

    /// <summary>Testable core of <see cref="SendPublicAsync(Uri, CancellationToken)"/>: caller supplies the client and host resolver.</summary>
    internal static async Task<HttpResponseMessage> SendPublicAsync(
        Uri uri,
        HttpClient client,
        Func<string, CancellationToken, Task<IPAddress[]>> resolveHost,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var current = uri;
        for (var redirect = 0; ; redirect++)
        {
            await EnsurePublicTargetAsync(current, resolveHost, cancellationToken);

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            // Only the five hop statuses are followed; anything else (including other
            // 3xx responses) is handed back for the caller's existing success handling.
            if (!IsRedirectResponse(response.StatusCode))
            {
                return response;
            }

            using (response)
            {
                if (redirect >= MaxRedirects)
                {
                    throw new InvalidOperationException(TooManyRedirectsMessage);
                }

                var location = response.Headers.Location;
                if (location is null)
                {
                    throw new InvalidOperationException(InvalidRedirectMessage);
                }

                Uri target;
                try
                {
                    target = location.IsAbsoluteUri ? location : new Uri(current, location);
                }
                catch (Exception ex) when (ex is UriFormatException or ArgumentException)
                {
                    throw new InvalidOperationException(InvalidRedirectMessage, ex);
                }

                current = target;
            }
        }
    }

    /// <summary>
    /// Validates one request hop: absolute http/https only, a host that resolves within
    /// the five-second linked DNS timeout, and no disallowed resolved address. DNS
    /// errors and timeouts fail closed - the request is never sent. Caller cancellation
    /// still surfaces as <see cref="OperationCanceledException"/>.
    /// </summary>
    private static async Task EnsurePublicTargetAsync(
        Uri uri,
        Func<string, CancellationToken, Task<IPAddress[]>> resolveHost,
        CancellationToken cancellationToken)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException(OnlyHttpUrlsMessage);
        }

        IPAddress[] addresses;
        using (var dnsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            dnsTimeout.CancelAfter(DnsResolveTimeout);
            try
            {
                addresses = await resolveHost(uri.DnsSafeHost, dnsTimeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // The linked DNS timeout fired before the caller was cancelled.
                throw new InvalidOperationException(UnresolvedHostMessage);
            }
            catch (Exception ex)
            {
                // Any DNS failure fails closed.
                throw new InvalidOperationException(UnresolvedHostMessage, ex);
            }
        }

        if (addresses is null || addresses.Length == 0)
        {
            throw new InvalidOperationException(UnresolvedHostMessage);
        }

        foreach (var address in addresses)
        {
            if (IsDisallowedAddress(address))
            {
                throw new InvalidOperationException(PrivateAddressMessage);
            }
        }
    }

    /// <summary>Every request is a GET, so every redirect is followed with GET.</summary>
    private static bool IsRedirectResponse(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Moved or        // 301
               HttpStatusCode.Found or              // 302
               HttpStatusCode.SeeOther or           // 303
               HttpStatusCode.TemporaryRedirect or  // 307
               (HttpStatusCode)308;                 // permanent redirect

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

    /// <summary>
    /// True for any address the web tools must never contact: loopback (127/8, ::1),
    /// unspecified (IPv4 0.0.0.0/8, IPv6 all-zero), IPv4-mapped forms of any blocked
    /// IPv4 range, 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10, 169.254.0.0/16, 172.16.0.0/12,
    /// 192.168.0.0/16, IPv6 fc00::/7, fe80::/10, fec0::/10, and multicast (224/4,
    /// ff00::/8). Unknown address families fail closed.
    /// </summary>
    private static bool IsDisallowedAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;

        var b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] == 0 ||                              // 0.0.0.0/8 (includes unspecified)
                   b[0] == 10 ||                             // 10.0.0.0/8
                   (b[0] == 100 && (b[1] & 0xC0) == 0x40) || // 100.64.0.0/10 (CGNAT)
                   (b[0] == 169 && b[1] == 254) ||           // 169.254.0.0/16 (link-local)
                   (b[0] == 172 && (b[1] & 0xF0) == 0x10) || // 172.16.0.0/12
                   (b[0] == 192 && b[1] == 168) ||           // 192.168.0.0/16
                   (b[0] & 0xF0) == 0xE0;                    // 224.0.0.0/4 (multicast)
        }

        if (b.Length == 16)
        {
            return ip.Equals(IPAddress.IPv6Any) ||                     // :: (unspecified)
                   (b[0] & 0xFE) == 0xFC ||                             // fc00::/7 (unique-local)
                   (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) ||           // fe80::/10 (link-local)
                   (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) ||           // fec0::/10 (site-local)
                   b[0] == 0xFF;                                        // ff00::/8 (multicast)
        }

        return true;
    }
}
