using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for
/// <see cref="WebTools.SendPublicAsync(Uri, HttpClient, Func{string, CancellationToken, Task{IPAddress[]}}, CancellationToken)"/>,
/// the single validation gate for web_search/web_fetch/download_file requests: before
/// every request hop (the initial URL and each manual redirect target) the host must
/// resolve within the five-second linked DNS timeout to addresses the public web tools
/// may contact, and DNS failures must fail closed with no request sent. Auto-redirect is
/// disabled on the shared handler, so the helper itself follows at most three redirects
/// and revalidates every target. No test touches the network: resolvers and handlers are
/// fakes, and the production overload (real HttpClient and Dns.GetHostAddressesAsync)
/// is never invoked.
/// </summary>
public sealed class WebToolsTests
{
    // ---------------------------------------------------------------------
    // Validation before the initial request
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("http://127.0.0.1/x")]              // loopback
    [InlineData("http://0.0.0.0/x")]                // unspecified (inside 0.0.0.0/8)
    [InlineData("http://0.1.2.3/x")]               // 0.0.0.0/8
    [InlineData("http://10.1.2.3/x")]              // 10.0.0.0/8
    [InlineData("http://100.64.0.1/x")]             // 100.64.0.0/10 (CGNAT)
    [InlineData("http://100.127.255.255/x")]        // 100.64.0.0/10 upper edge
    [InlineData("http://169.254.1.1/x")]           // 169.254.0.0/16 (link-local)
    [InlineData("http://172.16.0.1/x")]             // 172.16.0.0/12
    [InlineData("http://172.31.255.254/x")]        // 172.16.0.0/12 upper edge
    [InlineData("http://192.168.1.1/x")]           // 192.168.0.0/16
    [InlineData("http://224.0.0.1/x")]             // 224.0.0.0/4 (multicast)
    [InlineData("http://[::1]/x")]                 // IPv6 loopback
    [InlineData("http://[::]/x")]                   // IPv6 unspecified
    [InlineData("http://[fe80::1]/x")]             // fe80::/10 (link-local)
    [InlineData("http://[fc00::1]/x")]             // fc00::/7 (unique-local)
    [InlineData("http://[fd12::1]/x")]             // fc00::/7, fd... half
    [InlineData("http://[fec0::1]/x")]             // fec0::/10 (site-local)
    [InlineData("http://[ff02::1]/x")]             // ff00::/8 (multicast)
    [InlineData("http://[::ffff:10.1.2.3]/x")]     // IPv4-mapped private
    [InlineData("http://[::ffff:169.254.1.1]/x")]  // IPv4-mapped link-local
    [InlineData("http://[::ffff:127.0.0.1]/x")]     // IPv4-mapped loopback
    [InlineData("http://[::ffff:224.0.0.1]/x")]     // IPv4-mapped multicast
    public async Task PrivateTarget_RejectsBeforeAnyRequest(string url)
    {
        var resolver = new FakeResolver();
        var handler = new FakeHandler();
        using var client = new HttpClient(handler);
        var uri = new Uri(url);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(uri, client, resolver.Resolve, CancellationToken.None));

        Assert.Equal("Local or private network addresses are not allowed.", exception.Message);
        Assert.Empty(handler.Requests);
        Assert.Equal(new[] { uri.DnsSafeHost }, resolver.Lookups);
    }

    [Theory]
    [InlineData("::ffff:127.0.0.1")]    // IPv4-mapped loopback
    [InlineData("::ffff:10.1.2.3")]    // IPv4-mapped private
    [InlineData("::ffff:169.254.1.1")] // IPv4-mapped link-local
    [InlineData("::ffff:0.0.0.0")]     // IPv4-mapped unspecified
    [InlineData("::ffff:224.0.0.1")]   // IPv4-mapped multicast
    [InlineData("::ffff:172.16.0.1")]  // IPv4-mapped 172.16/12
    [InlineData("::ffff:192.168.1.1")] // IPv4-mapped 192.168/16
    [InlineData("::ffff:100.64.0.1")]  // IPv4-mapped CGNAT
    [InlineData("::1")]                // IPv6 loopback
    [InlineData("::")]                 // IPv6 unspecified
    [InlineData("fe80::1")]            // link-local
    [InlineData("fec0::1")]            // site-local
    [InlineData("fc00::1")]            // unique-local
    [InlineData("fd12::1")]            // unique-local
    [InlineData("ff02::1")]            // multicast
    public async Task ResolvedPrivateAddress_RejectsBeforeAnyRequest(string resolved)
    {
        var resolver = new FakeResolver().Host("rebind.example", resolved);
        var handler = new FakeHandler();
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://rebind.example/x"), client, resolver.Resolve, CancellationToken.None));

        Assert.Equal("Local or private network addresses are not allowed.", exception.Message);
        Assert.Empty(handler.Requests);
        Assert.Equal(new[] { "rebind.example" }, resolver.Lookups);
    }

    [Theory]
    [InlineData("93.184.216.34")]                    // public IPv4
    [InlineData("8.8.8.8")]                          // public IPv4
    [InlineData("2606:2800:220:1:248:1893:25c8:1946")] // public IPv6
    public async Task ResolvedPublicAddress_IsAllowed(string resolved)
    {
        var resolver = new FakeResolver().Host("public.example", resolved);
        var handler = new FakeHandler().Route("https://public.example/x", () => Ok("fine"));
        using var client = new HttpClient(handler);

        using var response = await WebTools.SendPublicAsync(
            new Uri("https://public.example/x"), client, resolver.Resolve, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { "https://public.example/x" }, handler.Requests);
    }

    [Fact]
    public async Task NonHttpTarget_ThrowsWithoutRequest()
    {
        var resolver = new FakeResolver();
        var handler = new FakeHandler();
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("ftp://example.com/file"), client, resolver.Resolve, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("/relative/page", UriKind.Relative), client, resolver.Resolve, CancellationToken.None));

        Assert.Empty(handler.Requests);
        Assert.Empty(resolver.Lookups); // the scheme check precedes any DNS lookup
    }

    [Fact]
    public async Task DnsFailure_FailsClosedWithoutRequest()
    {
        var resolver = new FakeResolver();
        var handler = new FakeHandler().Route("https://missing.example/x", () => Ok("never"));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://missing.example/x"), client, resolver.Throwing, CancellationToken.None));

        Assert.Equal("Could not resolve the host name.", exception.Message);
        Assert.Empty(handler.Requests);
        Assert.Equal(new[] { "missing.example" }, resolver.Lookups);
    }

    [Fact]
    public async Task DnsTimeout_FailsClosedWithoutRequest()
    {
        var resolver = new FakeResolver();
        var handler = new FakeHandler().Route("https://slow.example/x", () => Ok("never"));
        using var client = new HttpClient(handler);

        // The resolver ends cancelled while the caller's token is still live, which is
        // exactly what the helper's linked five-second DNS timeout produces.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://slow.example/x"), client, resolver.TimingOut, CancellationToken.None));

        Assert.Equal("Could not resolve the host name.", exception.Message);
        Assert.Empty(handler.Requests);
        Assert.Equal(new[] { "slow.example" }, resolver.Lookups);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesAsOperationCanceled()
    {
        var resolver = new FakeResolver();
        var handler = new FakeHandler();
        using var client = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://example.com/x"), client, resolver.Resolve, cts.Token));
    }

    // ---------------------------------------------------------------------
    // Manual redirect handling
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task EachRedirectStatus_IsFollowedOnce(int status)
    {
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/page", () => Redirect((HttpStatusCode)status, "/final"))
            .Route("https://example.com/final", () => Ok("done"));
        using var client = new HttpClient(handler);

        using var response = await WebTools.SendPublicAsync(
            new Uri("https://example.com/page"), client, resolver.Resolve, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("done", await response.Content.ReadAsStringAsync());
        Assert.Equal(
            new[] { "https://example.com/page", "https://example.com/final" },
            handler.Requests);
        Assert.Equal(new[] { "example.com", "example.com" }, resolver.Lookups); // every hop revalidated
    }

    [Fact]
    public async Task RelativeRedirect_IsResolvedAgainstCurrentUri()
    {
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/page", () => Redirect(HttpStatusCode.Found, "/moved?x=1"))
            .Route("https://example.com/moved?x=1", () => Ok("final"));
        using var client = new HttpClient(handler);

        using var response = await WebTools.SendPublicAsync(
            new Uri("https://example.com/page"), client, resolver.Resolve, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("final", await response.Content.ReadAsStringAsync());
        Assert.Equal(
            new[] { "https://example.com/page", "https://example.com/moved?x=1" },
            handler.Requests);
    }

    [Fact]
    public async Task EachRedirectResponse_IsDisposedBeforeFollowing()
    {
        var intermediate = new TrackingContent();
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/page", () => Redirect(HttpStatusCode.Found, "/final", intermediate))
            .Route("https://example.com/final", () => Ok("done"));
        using var client = new HttpClient(handler);

        using var response = await WebTools.SendPublicAsync(
            new Uri("https://example.com/page"), client, resolver.Resolve, CancellationToken.None);

        Assert.True(intermediate.Disposed);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RedirectToPrivate_RejectedAfterExactlyOneRequest()
    {
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/page", () => Redirect(HttpStatusCode.Found, "http://10.0.0.9/secret"));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://example.com/page"), client, resolver.Resolve, CancellationToken.None));

        Assert.Equal("Local or private network addresses are not allowed.", exception.Message);
        Assert.Equal(new[] { "https://example.com/page" }, handler.Requests); // exactly one request
        Assert.Equal(new[] { "example.com", "10.0.0.9" }, resolver.Lookups);  // target revalidated first
    }

    [Fact]
    public async Task RedirectToNonHttpScheme_Throws()
    {
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/page", () => Redirect(HttpStatusCode.MovedPermanently, "ftp://example.com/file"));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://example.com/page"), client, resolver.Resolve, CancellationToken.None));

        Assert.Equal("Only absolute http and https URLs are allowed.", exception.Message);
        Assert.Equal(new[] { "https://example.com/page" }, handler.Requests);
    }

    [Fact]
    public async Task RedirectWithoutLocation_Throws()
    {
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/page", () => new HttpResponseMessage(HttpStatusCode.Found));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://example.com/page"), client, resolver.Resolve, CancellationToken.None));

        Assert.Equal("The redirect did not include a valid target URL.", exception.Message);
        Assert.Equal(new[] { "https://example.com/page" }, handler.Requests);
    }

    [Fact]
    public async Task ThreeRedirects_StillSucceed()
    {
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/start", () => Redirect(HttpStatusCode.Moved, "/r1"))
            .Route("https://example.com/r1", () => Redirect(HttpStatusCode.Found, "/r2"))
            .Route("https://example.com/r2", () => Redirect((HttpStatusCode)308, "/r3"))
            .Route("https://example.com/r3", () => Ok("done"));
        using var client = new HttpClient(handler);

        using var response = await WebTools.SendPublicAsync(
            new Uri("https://example.com/start"), client, resolver.Resolve, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            new[] { "https://example.com/start", "https://example.com/r1", "https://example.com/r2", "https://example.com/r3" },
            handler.Requests);
    }

    [Fact]
    public async Task FourthRedirect_ThrowsWithoutFollowingIt()
    {
        var resolver = new FakeResolver().Host("example.com", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://example.com/start", () => Redirect(HttpStatusCode.Moved, "/r1"))
            .Route("https://example.com/r1", () => Redirect(HttpStatusCode.Found, "/r2"))
            .Route("https://example.com/r2", () => Redirect(HttpStatusCode.TemporaryRedirect, "/r3"))
            .Route("https://example.com/r3", () => Redirect((HttpStatusCode)308, "/r4"));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.SendPublicAsync(
                new Uri("https://example.com/start"), client, resolver.Resolve, CancellationToken.None));

        Assert.Equal("Too many redirects.", exception.Message);
        Assert.Equal(
            new[] { "https://example.com/start", "https://example.com/r1", "https://example.com/r2", "https://example.com/r3" },
            handler.Requests); // three redirects followed; the fourth was refused
    }

    // ---------------------------------------------------------------------
    // Bounded response reading and FetchAsync body handling
    // ---------------------------------------------------------------------

    private const int FetchCapBytes = 3_000_000;

    [Fact]
    public async Task ReadBoundedTextAsync_DeclaredLengthOverCap_RejectsBeforeReading()
    {
        var content = new TestContent(
            () => throw new InvalidOperationException("stream should not be opened"),
            "text/html",
            declaredLength: FetchCapBytes + 1);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.ReadBoundedTextAsync(content, CancellationToken.None));

        Assert.Equal("The page is too large to fetch.", exception.Message);
        Assert.Equal(0, content.OpenCount);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_UnknownLengthOneByteOverCap_Throws()
    {
        var content = new TestContent(new byte[FetchCapBytes + 1], "text/plain");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.ReadBoundedTextAsync(content, CancellationToken.None));

        Assert.Equal("The page is too large to fetch.", exception.Message);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_ExactCap_Succeeds()
    {
        var bytes = new byte[FetchCapBytes];
        Array.Fill(bytes, (byte)'a');
        var content = new TestContent(bytes, "text/plain");

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal(FetchCapBytes, text.Length);
        Assert.Equal('a', text[0]);
        Assert.Equal('a', text[^1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    [InlineData("text/html")]
    [InlineData("application/xhtml+xml")]
    [InlineData("application/json")]
    public async Task ReadBoundedTextAsync_AcceptsTextLikeOrMissingContentType(string? mediaType)
    {
        var content = new TestContent(Encoding.UTF8.GetBytes("hello"), mediaType);

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal("hello", text);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_RejectsUnsupportedMediaTypeBeforeReading()
    {
        var content = new TestContent(
            () => throw new InvalidOperationException("stream should not be opened"),
            "image/png");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WebTools.ReadBoundedTextAsync(content, CancellationToken.None));

        Assert.Equal("The page is not text content.", exception.Message);
        Assert.Equal(0, content.OpenCount);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_Utf8Content_IsDecoded()
    {
        const string expected = "café — 日本語";
        var content = new TestContent(Encoding.UTF8.GetBytes(expected), "text/plain", "utf-8");

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_DeclaredCharset_IsHonored()
    {
        const string expected = "charset text";
        var content = new TestContent(Encoding.Unicode.GetBytes(expected), "text/plain", "utf-16");

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_InvalidCharset_FallsBackToUtf8()
    {
        const string expected = "café";
        var content = new TestContent(Encoding.UTF8.GetBytes(expected), "text/plain", "not-a-real-charset");

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_Utf8Bom_IsHonoredAndStripped()
    {
        var payload = Encoding.UTF8.GetBytes("BOM café");
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(payload).ToArray();
        var content = new TestContent(bytes, "text/html");

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal("BOM café", text);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_Utf16Bom_IsHonoredAndStripped()
    {
        var payload = Encoding.Unicode.GetBytes("BOM text");
        var bytes = new byte[] { 0xFF, 0xFE }.Concat(payload).ToArray();
        var content = new TestContent(bytes, "text/plain", "utf-8");

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal("BOM text", text);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_PreCancelledToken_ThrowsWithoutReading()
    {
        var content = new TestContent(
            () => throw new InvalidOperationException("stream should not be opened"),
            "text/plain");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WebTools.ReadBoundedTextAsync(content, cts.Token));

        Assert.Equal(0, content.OpenCount);
    }

    [Fact]
    public async Task ReadBoundedTextAsync_CancellationDuringRead_Throws()
    {
        using var cts = new CancellationTokenSource();
        var content = new TestContent(
            () => new CancellingStream(cts),
            "text/plain");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WebTools.ReadBoundedTextAsync(content, cts.Token));
    }

    [Fact]
    public async Task ReadBoundedTextAsync_StreamEndsPrematurely_ReturnsBytesRead()
    {
        var content = new TestContent(
            () => new MemoryStream(Encoding.UTF8.GetBytes("partial")),
            "text/plain",
            declaredLength: 1000);

        var text = await WebTools.ReadBoundedTextAsync(content, CancellationToken.None);

        Assert.Equal("partial", text);
    }

    [Fact]
    public async Task FetchAsync_RemovesScriptStyleAndCollapsesHtml()
    {
        const string html =
            "<html><head><style>body{color:red}</style><script>alert(1)</script></head>" +
            "<body><p>Hello &amp; welcome</p>\n\n <span>world</span></body></html>";
        var resolver = new FakeResolver().Host("public.example", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://public.example/page", () => OkWithContent(html, "text/html"));
        using var client = new HttpClient(handler);

        var result = await WebTools.FetchAsync(
            "https://public.example/page", client, resolver.Resolve, CancellationToken.None);

        Assert.Equal(
            "Content of https://public.example/page:\n\nHello & welcome world",
            result);
    }

    [Fact]
    public async Task FetchAsync_LongBody_IsTruncatedTo6000Chars()
    {
        var html = new string('x', 7000);
        var resolver = new FakeResolver().Host("public.example", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://public.example/page", () => OkWithContent(html, "text/plain"));
        using var client = new HttpClient(handler);

        var result = await WebTools.FetchAsync(
            "https://public.example/page", client, resolver.Resolve, CancellationToken.None);

        Assert.Contains(new string('x', 6000) + "\n…[truncated]", result);
        Assert.DoesNotContain(new string('x', 6001), result);
    }

    [Fact]
    public async Task FetchAsync_OversizedBody_ReturnsErrorResultWithoutPartialContent()
    {
        var html = new string('a', FetchCapBytes + 1);
        var resolver = new FakeResolver().Host("public.example", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://public.example/page", () => OkWithContent(html, "text/html"));
        using var client = new HttpClient(handler);

        var result = await WebTools.FetchAsync(
            "https://public.example/page", client, resolver.Resolve, CancellationToken.None);

        Assert.Equal("Error: The page is too large to fetch.", result);
    }

    [Fact]
    public async Task FetchAsync_UnsupportedMediaType_ReturnsErrorResultWithoutContent()
    {
        var resolver = new FakeResolver().Host("public.example", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://public.example/file", () => OkWithContent("not text", "image/png"));
        using var client = new HttpClient(handler);

        var result = await WebTools.FetchAsync(
            "https://public.example/file", client, resolver.Resolve, CancellationToken.None);

        Assert.Equal("Error: The page is not text content.", result);
    }

    [Fact]
    public async Task FetchAsync_NonSuccessStatus_StillThrows()
    {
        var resolver = new FakeResolver().Host("public.example", "93.184.216.34");
        var handler = new FakeHandler()
            .Route("https://public.example/missing", () => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => WebTools.FetchAsync(
                "https://public.example/missing", client, resolver.Resolve, CancellationToken.None));
    }

    // ---------------------------------------------------------------------
    // Fakes: no live network, no real DNS
    // ---------------------------------------------------------------------

    /// <summary>
    /// Stub DNS: configured hosts return their mapped addresses, other host strings
    /// parse as IP literals, and anything else is unresolvable.
    /// </summary>
    private sealed class FakeResolver
    {
        private readonly Dictionary<string, IPAddress[]> _hosts = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Lookups { get; } = new();

        public FakeResolver Host(string host, params string[] addresses)
        {
            _hosts[host] = addresses.Select(IPAddress.Parse).ToArray();
            return this;
        }

        public Func<string, CancellationToken, Task<IPAddress[]>> Resolve => (host, _) =>
        {
            Lookups.Add(host);
            if (_hosts.TryGetValue(host, out var addresses)) return Task.FromResult(addresses);
            if (IPAddress.TryParse(host, out var literal)) return Task.FromResult(new[] { literal });
            throw new SocketException((int)SocketError.HostNotFound);
        };

        public Func<string, CancellationToken, Task<IPAddress[]>> Throwing => (host, _) =>
        {
            Lookups.Add(host);
            throw new SocketException((int)SocketError.HostNotFound);
        };

        /// <summary>
        /// Simulates the five-second DNS timeout firing: the lookup ends cancelled
        /// while the caller's own token is still live.
        /// </summary>
        public Func<string, CancellationToken, Task<IPAddress[]>> TimingOut => (host, _) =>
        {
            Lookups.Add(host);
            return Task.FromException<IPAddress[]>(new OperationCanceledException());
        };
    }

    /// <summary>Routes by request URL (matched on AbsoluteUri) and records every request.</summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Requests { get; } = new();

        public FakeHandler Route(string url, Func<HttpResponseMessage> respond)
        {
            _routes[url] = respond;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            if (!_routes.TryGetValue(url, out var respond))
            {
                throw new KeyNotFoundException("No fake response registered for " + url);
            }

            return Task.FromResult(respond());
        }
    }

    /// <summary>Content that reports when it has been disposed, to prove redirect responses are disposed.</summary>
    private sealed class TrackingContent : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// In-memory response body controlled by the test: optional media type/charset and
    /// declared Content-Length, a counting stream opener, and no implicit buffering.
    /// </summary>
    private sealed class TestContent : HttpContent
    {
        private readonly Func<Stream> _open;

        public int OpenCount { get; private set; }

        public TestContent(
            byte[] bytes,
            string? mediaType = "text/plain",
            string? charset = null,
            long? declaredLength = null)
            : this(() => new MemoryStream(bytes, writable: false), mediaType, charset, declaredLength)
        {
        }

        public TestContent(
            Func<Stream> open,
            string? mediaType = "text/plain",
            string? charset = null,
            long? declaredLength = null)
        {
            _open = open;
            if (mediaType is not null)
            {
                var header = new MediaTypeHeaderValue(mediaType);
                if (charset is not null)
                {
                    header.CharSet = charset;
                }

                Headers.ContentType = header;
            }

            if (declaredLength.HasValue)
            {
                Headers.ContentLength = declaredLength.Value;
            }
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            OpenCount++;
            return Task.FromResult(_open());
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>
    /// Stream that yields one byte, cancels the caller's token, then observes the token on
    /// the next read to prove the token is passed through every chunk read.
    /// </summary>
    private sealed class CancellingStream : Stream
    {
        private readonly CancellationTokenSource _cts;
        private int _reads;

        public CancellingStream(CancellationTokenSource cts) => _cts = cts;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_reads++ == 0)
            {
                buffer.Span[0] = (byte)'a';
                _cts.Cancel();
                return new ValueTask<int>(1);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<int>(0);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage OkWithContent(string content, string mediaType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, mediaType)
        };
        return response;
    }

    private static HttpResponseMessage Ok(string content) =>
        new(HttpStatusCode.OK) { Content = new StringContent(content) };

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location, HttpContent? content = null)
    {
        var response = new HttpResponseMessage(status) { Content = content ?? new StringContent("") };
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }
}
