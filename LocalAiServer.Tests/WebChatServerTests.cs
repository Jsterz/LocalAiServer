using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for WebChatServer.TryStart's startup contract: initialization
/// is atomic (a failure in any step — listener bind, HTTPS certificate, accept
/// loop — rolls every partial resource back through Stop, clearing the listener,
/// port, LAN address and HTTPS state), so a subsequent TryStart on the same port
/// can succeed instead of throwing past the leftovers. The requested port is
/// validated and, in local mode, rejected when it equals the configured engine
/// port or a positive actually-running engine port — before anything is bound
/// and before the already-running no-op. That no-op stays a true no-op (same
/// port and HTTPS mode), while a different port or HTTPS mode stops and rebinds.
///
/// No certificate is ever written: HTTPS-on cases inject a deliberately throwing
/// certificate factory, every other case runs with HTTPS off. Listeners bind
/// OS-assigned ports and are released again in Dispose; no engine is started,
/// no request is served, and the certificate store is never touched.
///
/// A second group drives the bounded HTTP parsing and chat-body validation
/// internals (BufferedNetworkReader, ReadBodyAsync, ParseChatTurns,
/// IsValidImageDataUri) directly over MemoryStream: overlong request/header
/// lines, valid and invalid Content-Length and chunked bodies, bad chunk
/// CRLF, malformed JSON, non-user final turns, and image count/size/base64
/// edges including a mixed-case data-URI prefix. No server instance, socket,
/// engine, or real network is involved anywhere.
/// </summary>
public sealed class WebChatServerTests
{
    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>Local-mode settings whose engine port never collides with <paramref name="webPorts"/>.</summary>
    private static AppSettings LocalSettings(params int[] webPorts) => new()
    {
        AiSource = "Local",
        Port = GetFreePortOtherThan(webPorts),
        // Most listener tests run without a certificate; HTTPS default tests inject
        // their own certificate factory or local CA.
        WebChatUseHttps = false
    };

    private static WebChatServer CreateServer(
        AppSettings settings,
        Func<int>? enginePortProvider = null,
        Func<string?, X509Certificate2>? certificateFactory = null,
        Action<string>? log = null,
        LocalCertificateAuthority? certificateAuthority = null) =>
        new(
            settingsProvider: () => settings,
            stateProvider: () => ServerState.Stopped,
            chatTargetProvider: () => new ChatTarget("http://127.0.0.1:0/v1", null, "local", false, "Local"),
            resources: new ResourceStore(),
            log: log ?? (_ => { }),
            enginePortProvider: enginePortProvider,
            certificateFactory: certificateFactory,
            certificateAuthority: certificateAuthority);

    /// <summary>
    /// A port the OS hands out as free right now: bind a probe listener on an
    /// ephemeral port, read the assigned port back, release it again.
    /// </summary>
    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    /// <summary>
    /// A free port equal to none of <paramref name="excluded"/>. The OS almost
    /// never hands the just-released port straight back; the loop makes it a
    /// guarantee instead of a flake.
    /// </summary>
    private static int GetFreePortOtherThan(params int[] excluded)
    {
        while (true)
        {
            var port = GetFreePort();
            if (Array.IndexOf(excluded, port) < 0) return port;
        }
    }

    /// <summary>Proves nothing is listening on <paramref name="port"/>: a fresh bind on all interfaces must succeed.</summary>
    private static void AssertPortIsFree(int port)
    {
        var probe = new TcpListener(IPAddress.Any, port);
        try
        {
            probe.Start();
        }
        catch (SocketException ex)
        {
            Assert.Fail($"Port {port} should be free but is still occupied: {ex.Message}.");
        }
        finally
        {
            try { probe.Stop(); } catch { /* never started */ }
        }
    }

    /// <summary>Proves something is still listening on <paramref name="port"/>: a fresh bind on all interfaces must fail.</summary>
    private static void AssertPortIsHeld(int port)
    {
        var rival = new TcpListener(IPAddress.Any, port);
        try
        {
            rival.Start();
        }
        catch (SocketException)
        {
            return; // expected: the running listener still holds the port
        }
        finally
        {
            try { rival.Stop(); } catch { /* never started or already closed */ }
        }

        Assert.Fail($"Nothing is listening on port {port} anymore.");
    }

    // ---------------------------------------------------------------------
    // Atomic initialization: a certificate failure leaves nothing behind
    // ---------------------------------------------------------------------

    [Fact]
    public void TryStart_CertificateFactoryThrows_ReturnsFalseAndClearsStartState()
    {
        var settings = new AppSettings { AiSource = "Local", WebChatUseHttps = true };
        var port = GetFreePortOtherThan(settings.Port);
        using var server = CreateServer(
            settings,
            certificateFactory: _ => throw new InvalidOperationException("cert factory exploded"));

        var started = server.TryStart(port, out var error);

        // False (not a throw), with the original exception message in error.
        Assert.False(started);
        Assert.Equal("cert factory exploded", error);

        // Every partial resource was rolled back and the state cleared.
        Assert.False(server.IsRunning);
        Assert.Equal(0, server.Port);
        Assert.Null(server.LanAddress);
        Assert.Null(server.Url);

        // The failed start did not leave a listener holding the port.
        AssertPortIsFree(port);
    }

    [Fact]
    public void TryStart_CertificateFactoryThrows_RetryWithoutHttpsOnSamePortSucceeds()
    {
        var settings = new AppSettings { AiSource = "Local", WebChatUseHttps = true };
        var port = GetFreePortOtherThan(settings.Port);
        using var server = CreateServer(
            settings,
            certificateFactory: _ => throw new InvalidOperationException("cert factory exploded"));

        Assert.False(server.TryStart(port, out var failure));
        Assert.False(server.IsRunning);
        Assert.Equal("cert factory exploded", failure);

        // Switching HTTPS off (so no certificate is needed) and retrying on the
        // same port must succeed: the failed start left nothing behind.
        settings.WebChatUseHttps = false;
        Assert.True(server.TryStart(port, out var retryError));
        Assert.Equal("", retryError);
        Assert.True(server.IsRunning);
        Assert.Equal(port, server.Port);
    }

    // ---------------------------------------------------------------------
    // Port validation and engine-port clashes are rejected before any binding
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(100000)]
    public void TryStart_OutOfRangePort_IsRejectedWithoutBinding(int port)
    {
        using var server = CreateServer(LocalSettings(port));

        Assert.False(server.TryStart(port, out var error));
        Assert.Equal($"Invalid network chat port {port}.", error);
        Assert.False(server.IsRunning);
    }

    [Fact]
    public void TryStart_PortEqualsConfiguredEnginePort_IsRejectedBeforeBinding()
    {
        var port = GetFreePort();
        var settings = new AppSettings { AiSource = "Local", Port = port };
        using var server = CreateServer(settings);

        Assert.False(server.TryStart(port, out var error));
        Assert.Equal(
            $"Network chat port {port} is the same as the AI server port. Pick a different port in Settings.",
            error);
        Assert.False(server.IsRunning);

        // Rejected before binding: the port was never taken.
        AssertPortIsFree(port);
    }

    [Fact]
    public void TryStart_PortEqualsActuallyRunningEnginePort_IsRejectedBeforeBinding()
    {
        // The engine runs adopted/started on a different port than the setting;
        // only the provider knows the real one, and it must win over a bindable
        // port before any listener is created.
        var actualEnginePort = GetFreePort();
        var settings = new AppSettings
        {
            AiSource = "Local",
            Port = GetFreePortOtherThan(actualEnginePort)
        };
        using var server = CreateServer(settings, enginePortProvider: () => actualEnginePort);

        Assert.False(server.TryStart(actualEnginePort, out var error));
        Assert.Equal(
            $"Network chat port {actualEnginePort} is the same as the AI server port. Pick a different port in Settings.",
            error);
        Assert.False(server.IsRunning);
        Assert.Equal(0, server.Port);

        // Rejected before binding: the port was never taken.
        AssertPortIsFree(actualEnginePort);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TryStart_EngineStoppedOrUnknown_NonPositiveActualPortDoesNotConflict(int actualPort)
    {
        var port = GetFreePort();
        using var server = CreateServer(LocalSettings(port), enginePortProvider: () => actualPort);

        Assert.True(server.TryStart(port, out var error));
        Assert.Equal("", error);
        Assert.True(server.IsRunning);
        Assert.Equal(port, server.Port);
    }

    [Fact]
    public void TryStart_RemoteMode_EnginePortsAreNotChecked()
    {
        // In remote mode nothing local listens on the engine ports, so even a
        // port equal to both the configured and actually running values is fine.
        var port = GetFreePort();
        var settings = new AppSettings { AiSource = "Remote", Port = port };
        using var server = CreateServer(settings, enginePortProvider: () => port);

        Assert.True(server.TryStart(port, out var error));
        Assert.Equal("", error);
        Assert.True(server.IsRunning);
        Assert.Equal(port, server.Port);
    }

    // ---------------------------------------------------------------------
    // The already-running no-op only applies when port and HTTPS mode match
    // ---------------------------------------------------------------------

    [Fact]
    public void TryStart_AlreadyRunningOnSamePortAndHttpsMode_IsANoOp()
    {
        var port = GetFreePort();
        var logCalls = 0;
        using var server = CreateServer(LocalSettings(port), log: _ => logCalls++);

        Assert.True(server.TryStart(port, out _));
        Assert.Equal(1, logCalls);

        Assert.True(server.TryStart(port, out var error));
        Assert.Equal("", error);
        Assert.True(server.IsRunning);
        Assert.Equal(port, server.Port);

        // A true no-op: no Stop/rebind happened, so the banner was not logged
        // again and the original listener still holds the port.
        Assert.Equal(1, logCalls);
        AssertPortIsHeld(port);
    }

    [Fact]
    public void TryStart_AlreadyRunningOnDifferentPort_StopsTheOldListenerAndBindsTheNewOne()
    {
        var first = GetFreePort();
        var second = GetFreePortOtherThan(first);
        var logCalls = 0;
        using var server = CreateServer(
            LocalSettings(first, second),
            log: _ => logCalls++);

        Assert.True(server.TryStart(first, out _));
        Assert.Equal(1, logCalls);

        Assert.True(server.TryStart(second, out var error));
        Assert.Equal("", error);
        Assert.Equal(2, logCalls); // restarted on the new port
        Assert.True(server.IsRunning);
        Assert.Equal(second, server.Port);

        // The old listener was stopped (not abandoned), the new one holds its port.
        AssertPortIsFree(first);
        AssertPortIsHeld(second);
    }

    [Fact]
    public void TryStart_AlreadyRunningWhenHttpsModeChanges_RestartsInsteadOfNoOp()
    {
        var settings = new AppSettings
        {
            AiSource = "Local",
            Port = GetFreePort(),
            WebChatUseHttps = false
        };
        var port = GetFreePortOtherThan(settings.Port);
        using var server = CreateServer(
            settings,
            certificateFactory: _ => throw new InvalidOperationException("cert factory exploded"));

        // Running with HTTPS off.
        Assert.True(server.TryStart(port, out _));
        Assert.True(server.IsRunning);

        // Flipping HTTPS on (with a failing factory) must not hit the no-op
        // path: the mode differs, so the old listener is stopped and the new
        // start fails atomically — no certificate is ever created.
        settings.WebChatUseHttps = true;
        Assert.False(server.TryStart(port, out var error));
        Assert.Equal("cert factory exploded", error);
        Assert.False(server.IsRunning);
        AssertPortIsFree(port);
    }

    // ---------------------------------------------------------------------
    // HTTP parsing and chat-body validation: internal helpers driven directly
    // over MemoryStream (no server instance, socket, engine, or network).
    // ---------------------------------------------------------------------

    /// <summary>A <see cref="WebChatServer.BufferedNetworkReader"/> over a fresh MemoryStream holding the UTF-8 bytes of <paramref name="text"/>.</summary>
    private static WebChatServer.BufferedNetworkReader ReaderOf(string text) =>
        new(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    /// <summary>A case-insensitive header map built from key/value pairs.</summary>
    private static Dictionary<string, string> Headers(params (string Key, string Value)[] pairs)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs) headers[key] = value;
        return headers;
    }

    /// <summary>A valid PNG data URI over <paramref name="bytes"/> (zero bytes still base64-encode and decode fine).</summary>
    private static string PngDataUri(byte[] bytes) =>
        "data:image/png;base64," + Convert.ToBase64String(bytes);

    // ----- ReadLineAsync: 16,384-byte line cap -----

    [Fact]
    public async Task ReadLineAsync_ReadsLinesAndTrimsTrailingCr()
    {
        var reader = ReaderOf("GET / HTTP/1.1\r\nHost: x\r\n");

        Assert.Equal("GET / HTTP/1.1", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Equal("Host: x", await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReadLineAsync_EmptyStream_ReturnsNull()
    {
        var reader = ReaderOf("");

        Assert.Null(await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReadLineAsync_LineOfExactly16384Bytes_IsAccepted()
    {
        var reader = ReaderOf(new string('A', 16_384) + "\n");

        Assert.Equal(new string('A', 16_384), await reader.ReadLineAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(16_385)]
    [InlineData(20_000)]
    [InlineData(8 * 1024 * 1024 + 1)]
    public async Task ReadLineAsync_OverlongLine_ThrowsHttpStatus400(int lineLength)
    {
        // The old cap admitted an 8 MB header line; anything past 16,384 bytes
        // must now be refused outright.
        var reader = ReaderOf(new string('A', lineLength) + "\r\n");

        var ex = await Assert.ThrowsAsync<WebChatServer.HttpStatusException>(
            () => reader.ReadLineAsync(CancellationToken.None));

        Assert.Equal(400, ex.Status);
        Assert.Equal("Request header line is too long.", ex.Message);
    }

    // ----- ReadBodyAsync: Content-Length -----

    [Fact]
    public async Task ReadBodyAsync_ValidContentLength_ReturnsExactlyThatManyBytes()
    {
        var reader = ReaderOf("hello");

        var body = await WebChatServer.ReadBodyAsync(
            reader, Headers(("Content-Length", "5")), CancellationToken.None);

        Assert.Equal("hello", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public async Task ReadBodyAsync_NoContentLength_ReturnsEmptyBody()
    {
        var body = await WebChatServer.ReadBodyAsync(
            ReaderOf(""), Headers(), CancellationToken.None);

        Assert.Empty(body);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData(" ")]
    [InlineData("-1")]
    public async Task ReadBodyAsync_InvalidContentLength_ThrowsHttpStatus400(string contentLength)
    {
        var reader = ReaderOf("hello");

        var ex = await Assert.ThrowsAsync<WebChatServer.HttpStatusException>(
            () => WebChatServer.ReadBodyAsync(
                reader, Headers(("Content-Length", contentLength)), CancellationToken.None));

        Assert.Equal(400, ex.Status);
        Assert.Equal("Invalid Content-Length.", ex.Message);
    }

    [Theory]
    [InlineData("8388609")]    // 8 MB + 1
    [InlineData("100000000")]
    public async Task ReadBodyAsync_ContentLengthOverEightMegabytes_ThrowsHttpStatus413(string contentLength)
    {
        var reader = ReaderOf("");

        var ex = await Assert.ThrowsAsync<WebChatServer.HttpStatusException>(
            () => WebChatServer.ReadBodyAsync(
                reader, Headers(("Content-Length", contentLength)), CancellationToken.None));

        Assert.Equal(413, ex.Status);
        Assert.Equal("Request body is too large.", ex.Message);
    }

    [Fact]
    public async Task ReadBodyAsync_StreamShorterThanContentLength_ThrowsIOException()
    {
        var reader = ReaderOf("he");

        await Assert.ThrowsAsync<IOException>(
            () => WebChatServer.ReadBodyAsync(
                reader, Headers(("Content-Length", "5")), CancellationToken.None));
    }

    // ----- ReadBodyAsync: chunked bodies -----

    [Fact]
    public async Task ReadBodyAsync_ValidChunkedBody_ConcatenatesChunks()
    {
        var reader = ReaderOf("2\r\nhe\r\n3\r\nllo\r\n0\r\n\r\n");

        var body = await WebChatServer.ReadBodyAsync(
            reader, Headers(("Transfer-Encoding", "chunked")), CancellationToken.None);

        Assert.Equal("hello", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public async Task ReadBodyAsync_EmptyChunkedBody_ReturnsEmptyBody()
    {
        var body = await WebChatServer.ReadBodyAsync(
            ReaderOf("0\r\n\r\n"), Headers(("Transfer-Encoding", "chunked")), CancellationToken.None);

        Assert.Empty(body);
    }

    [Fact]
    public async Task ReadBodyAsync_ChunkExtensionsAndTrailers_AreHandled()
    {
        var reader = ReaderOf(
            "5;name=a;b=\"c d\"\r\nhello\r\n" +
            "0;done\r\n" +
            "X-Trailer: ignored\r\n" +
            "\r\n");

        var body = await WebChatServer.ReadBodyAsync(
            reader, Headers(("Transfer-Encoding", "chunked")), CancellationToken.None);

        Assert.Equal("hello", Encoding.UTF8.GetString(body));
    }

    [Theory]
    [InlineData("zz\r\nhello\r\n0\r\n\r\n")]
    [InlineData("-1\r\nhello\r\n0\r\n\r\n")]
    [InlineData("0x5\r\nhello\r\n0\r\n\r\n")]
    [InlineData("5 extra\r\nhello\r\n0\r\n\r\n")]
    public async Task ReadBodyAsync_MalformedChunkSize_ThrowsHttpStatus400(string raw)
    {
        var reader = ReaderOf(raw);

        var ex = await Assert.ThrowsAsync<WebChatServer.HttpStatusException>(
            () => WebChatServer.ReadBodyAsync(
                reader, Headers(("Transfer-Encoding", "chunked")), CancellationToken.None));

        Assert.Equal(400, ex.Status);
        Assert.Equal("Invalid chunked request body.", ex.Message);
    }

    [Theory]
    [InlineData("5\r\nhelloXY\r\n0\r\n\r\n")]   // garbage instead of CRLF
    [InlineData("5\r\nhello\n0\r\n\r\n")]       // bare LF after the chunk data
    [InlineData("5\r\nhello\rX0\r\n\r\n")]       // CR followed by a non-LF byte
    public async Task ReadBodyAsync_ChunkNotTerminatedByCrLf_ThrowsHttpStatus400(string raw)
    {
        var reader = ReaderOf(raw);

        var ex = await Assert.ThrowsAsync<WebChatServer.HttpStatusException>(
            () => WebChatServer.ReadBodyAsync(
                reader, Headers(("Transfer-Encoding", "chunked")), CancellationToken.None));

        Assert.Equal(400, ex.Status);
        Assert.Equal("Invalid chunked request body.", ex.Message);
    }

    [Fact]
    public async Task ReadBodyAsync_DeclaredChunkOverEightMegabytes_ThrowsHttpStatus413()
    {
        // 0x900000 = 9,437,184 declared bytes: rejected before the chunk data is
        // read, so no multi-megabyte payload is needed in the test.
        var reader = ReaderOf("900000\r\n");

        var ex = await Assert.ThrowsAsync<WebChatServer.HttpStatusException>(
            () => WebChatServer.ReadBodyAsync(
                reader, Headers(("Transfer-Encoding", "chunked")), CancellationToken.None));

        Assert.Equal(413, ex.Status);
        Assert.Equal("Request body is too large.", ex.Message);
    }

    [Fact]
    public async Task ReadBodyAsync_ChunkedBodyTruncatedMidStream_ThrowsIOException()
    {
        var reader = ReaderOf("5\r\nhel");

        await Assert.ThrowsAsync<IOException>(
            () => WebChatServer.ReadBodyAsync(
                reader, Headers(("Transfer-Encoding", "chunked")), CancellationToken.None));
    }

    // ----- ParseChatTurns: shape, roles, last-user rule, size caps -----

    [Fact]
    public void ParseChatTurns_ValidUserMessage_ReturnsSingleUserTurn()
    {
        var turns = WebChatServer.ParseChatTurns(
            Encoding.UTF8.GetBytes("{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}"));

        var turn = Assert.Single(turns);
        Assert.Equal("user", turn.Role);
        Assert.Equal("hi", turn.Text);
        Assert.Empty(turn.Images);
    }

    [Fact]
    public void ParseChatTurns_MalformedJson_ThrowsHttpStatus400()
    {
        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes("not json")));

        Assert.Equal(400, ex.Status);
        Assert.Equal("Request body is not valid JSON.", ex.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"messages\":{}}")]
    [InlineData("{\"messages\":[]}")]
    public void ParseChatTurns_MissingOrEmptyMessages_ThrowsHttpStatus400(string body)
    {
        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body)));

        Assert.Equal(400, ex.Status);
        Assert.Equal("Expected { \"messages\": [...] }.", ex.Message);
    }

    [Fact]
    public void ParseChatTurns_FinalTurnNotFromUser_ThrowsHttpStatus400()
    {
        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(
                "{\"messages\":[{\"role\":\"user\",\"content\":\"a\"},{\"role\":\"assistant\",\"content\":\"b\"}]}")));

        Assert.Equal(400, ex.Status);
        Assert.Equal("The last message must be from the user.", ex.Message);
    }

    [Fact]
    public void ParseChatTurns_SystemAndUnknownRolesAreIgnored_AssistantKept()
    {
        var turns = WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(
            "{\"messages\":[" +
            "{\"role\":\"system\",\"content\":\"sys\"}," +
            "{\"role\":\"user\",\"content\":\"a\"}," +
            "{\"role\":\"assistant\",\"content\":\"b\"}," +
            "{\"role\":\"tool\",\"content\":\"t\"}," +
            "{\"role\":\"user\",\"content\":\"c\"}]}"));

        Assert.Equal(3, turns.Count);
        Assert.Equal(("user", "a"), (turns[0].Role, turns[0].Text));
        Assert.Equal(("assistant", "b"), (turns[1].Role, turns[1].Text));
        Assert.Equal(("user", "c"), (turns[2].Role, turns[2].Text));
    }

    [Fact]
    public void ParseChatTurns_TwoHundredMessages_AreAccepted()
    {
        var json = new StringBuilder("{\"messages\":[");
        for (var i = 0; i < 200; i++)
        {
            if (i > 0) json.Append(',');
            json.Append("{\"role\":\"user\",\"content\":\"hi\"}");
        }
        json.Append("]}");

        var turns = WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(json.ToString()));

        Assert.Equal(200, turns.Count);
    }

    [Fact]
    public void ParseChatTurns_MoreThanTwoHundredMessages_ThrowsHttpStatus413()
    {
        var json = new StringBuilder("{\"messages\":[");
        for (var i = 0; i < 201; i++)
        {
            if (i > 0) json.Append(',');
            json.Append("{\"role\":\"user\",\"content\":\"hi\"}");
        }
        json.Append("]}");

        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(json.ToString())));

        Assert.Equal(413, ex.Status);
        Assert.Equal("Conversation is too long. Clear the chat and try again.", ex.Message);
    }

    [Fact]
    public void ParseChatTurns_MessageOverOneHundredThousandChars_ThrowsHttpStatus413()
    {
        var body = "{\"messages\":[{\"role\":\"user\",\"content\":\"" + new string('a', 100_001) + "\"}]}";

        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body)));

        Assert.Equal(413, ex.Status);
        Assert.Equal("A message is too long.", ex.Message);
    }

    [Fact]
    public void ParseChatTurns_HistoryOverFourHundredThousandChars_ThrowsHttpStatus413()
    {
        // Five 90k-char turns each pass the per-message cap but together (450k
        // chars) overrun the conversation cap; the last turn stays a user turn.
        var json = new StringBuilder("{\"messages\":[");
        for (var i = 0; i < 5; i++)
        {
            if (i > 0) json.Append(',');
            json.Append("{\"role\":\"").Append(i % 2 == 0 ? "user" : "assistant")
                .Append("\",\"content\":\"").Append('a', 90_000).Append("\"}");
        }
        json.Append("]}");

        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(json.ToString())));

        Assert.Equal(413, ex.Status);
        Assert.Equal("Conversation is too long. Clear the chat and try again.", ex.Message);
    }

    // ----- Images: per-message count, validity, decoded size, total budget -----

    [Fact]
    public void ParseChatTurns_TwoValidImages_AreKeptOnTheTurn()
    {
        var image = PngDataUri(new byte[16]);
        var body = "{\"messages\":[{\"role\":\"user\",\"content\":\"look\",\"images\":[\"" +
                   image + "\",\"" + image + "\"]}]}";

        var turns = WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body));

        Assert.Equal(2, Assert.Single(turns).Images.Count);
    }

    [Fact]
    public void ParseChatTurns_MixedCaseDataUriPrefix_IsAccepted()
    {
        var uri = "DaTa:ImAgE/JPEG;bAsE64," + Convert.ToBase64String(new byte[16]);
        var body = "{\"messages\":[{\"role\":\"user\",\"content\":\"look\",\"images\":[\"" + uri + "\"]}]}";

        var turns = WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body));

        Assert.Single(Assert.Single(turns).Images);
    }

    [Fact]
    public void ParseChatTurns_ThreeImagesInOneMessage_ThrowsHttpStatus413()
    {
        var image = PngDataUri(new byte[16]);
        var body = "{\"messages\":[{\"role\":\"user\",\"content\":\"look\",\"images\":[\"" +
                   image + "\",\"" + image + "\",\"" + image + "\"]}]}";

        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body)));

        Assert.Equal(413, ex.Status);
        Assert.Equal("At most 2 photos per message.", ex.Message);
    }

    [Fact]
    public void ParseChatTurns_ContentPartsAndImagesArray_CountTowardTheSameCap()
    {
        // OpenAI-style image_url parts in a content array and the plain
        // "images" array share the two-photos-per-message limit.
        var image = PngDataUri(new byte[16]);
        var body = "{\"messages\":[{\"role\":\"user\",\"content\":[" +
                   "{\"type\":\"image_url\",\"image_url\":{\"url\":\"" + image + "\"}}," +
                   "{\"type\":\"image_url\",\"image_url\":{\"url\":\"" + image + "\"}}]," +
                   "\"images\":[\"" + image + "\"]}]}";

        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body)));

        Assert.Equal(413, ex.Status);
        Assert.Equal("At most 2 photos per message.", ex.Message);
    }

    [Fact]
    public void ParseChatTurns_InvalidImage_ThrowsHttpStatus400()
    {
        var body = "{\"messages\":[{\"role\":\"user\",\"content\":\"look\",\"images\":[\"data:text/plain;base64,QUJD\"]}]}";

        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body)));

        Assert.Equal(400, ex.Status);
        Assert.Equal("An attached photo is invalid or too large (max ~1.5 MB, JPEG/PNG/WebP/GIF).", ex.Message);
    }

    [Fact]
    public void ParseChatTurns_TotalImageCharsOverFiveMillion_ThrowsHttpStatus413()
    {
        // Two messages x two 1.2 MB images: every image is individually valid,
        // but the conversation-wide 5M-character budget is exceeded.
        var image = PngDataUri(new byte[1_200_000]);
        var message = "{\"role\":\"user\",\"content\":\"look\",\"images\":[\"" + image + "\",\"" + image + "\"]}";
        var body = "{\"messages\":[" + message + "," + message + "]}";

        var ex = Assert.Throws<WebChatServer.HttpStatusException>(
            () => WebChatServer.ParseChatTurns(Encoding.UTF8.GetBytes(body)));

        Assert.Equal(413, ex.Status);
        Assert.Equal("Conversation photos are too large. Clear the chat and try again.", ex.Message);
    }

    // ----- IsValidImageDataUri -----

    [Theory]
    [InlineData("data:image/png;base64,iVBORw0KGgo=")]
    [InlineData("data:image/jpeg;base64,iVBORw0KGgo=")]
    [InlineData("data:image/jpg;base64,iVBORw0KGgo=")]
    [InlineData("data:image/webp;base64,iVBORw0KGgo=")]
    [InlineData("data:image/gif;base64,iVBORw0KGgo=")]
    public void IsValidImageDataUri_KnownPrefixesWithValidBase64_AreValid(string uri)
    {
        Assert.True(WebChatServer.IsValidImageDataUri(uri));
    }

    [Theory]
    [InlineData("DaTa:ImAgE/PnG;bAsE64,iVBORw0KGgo=")]
    [InlineData("DATA:image/JPEG;BASE64,iVBORw0KGgo=")]
    [InlineData("data:image/WebP;base64,iVBORw0KGgo=")]
    public void IsValidImageDataUri_MixedCasePrefix_IsValid(string uri)
    {
        // The prefix match is case-insensitive without lowercasing the URI.
        Assert.True(WebChatServer.IsValidImageDataUri(uri));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("data:image/bmp;base64,iVBORw0KGgo=")]
    [InlineData("data:image/png;base64,")]
    [InlineData("data:image/png;base64,!!!")]
    [InlineData("data:image/png;base64,iVBORw0KGgo")]
    public void IsValidImageDataUri_BadUris_AreInvalid(string? uri)
    {
        Assert.False(WebChatServer.IsValidImageDataUri(uri));
    }

    [Fact]
    public void IsValidImageDataUri_DecodedBytesAtAndOverOneAndAHalfMegabytes()
    {
        // 1,500,000 bytes base64-encode to exactly 2,000,000 chars, still under
        // the 2.2M-char URI cap; one decoded byte more is rejected.
        Assert.True(WebChatServer.IsValidImageDataUri(PngDataUri(new byte[1_500_000])));
        Assert.False(WebChatServer.IsValidImageDataUri(PngDataUri(new byte[1_500_001])));
    }

    [Fact]
    public void IsValidImageDataUri_UriOverTheCharacterCap_IsInvalid()
    {
        // 1.7 MB of data base64-encodes to ~2.27M chars, over the 2.2M-char cap.
        Assert.False(WebChatServer.IsValidImageDataUri(PngDataUri(new byte[1_700_000])));
    }

    // ---------------------------------------------------------------------
    // Chunked response writer: one coalesced write per chunk.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Counts every data write and flush over an in-memory buffer so tests can
    /// assert WriteChunkAsync emits exactly one contiguous write per chunk.
    /// Optionally fails every write to prove errors propagate untouched.
    /// </summary>
    private sealed class WriteCountingStream(bool failOnWrite = false) : Stream
    {
        private readonly MemoryStream _inner = new();

        public int WriteCount { get; private set; }
        public int FlushCount { get; private set; }
        public byte[] WrittenBytes => _inner.ToArray();
        public int LastWriteLength { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !failOnWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            FlushCount++;
            _inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCount++;
            return _inner.FlushAsync(cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteCount++;
            LastWriteLength = count;
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            WriteCount++;
            LastWriteLength = buffer.Length;
            _inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (failOnWrite) throw new IOException("write failed");
            WriteCount++;
            LastWriteLength = count;
            return _inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (failOnWrite) throw new IOException("write failed");
            WriteCount++;
            LastWriteLength = buffer.Length;
            return _inner.WriteAsync(buffer, cancellationToken);
        }
    }

    private static byte[] ExpectedChunkBytes(byte[] payload)
    {
        var header = Encoding.ASCII.GetBytes(payload.Length.ToString("X") + "\r\n");
        var result = new byte[header.Length + payload.Length + 2];
        header.CopyTo(result, 0);
        payload.CopyTo(result, header.Length);
        result[^2] = (byte)'\r';
        result[^1] = (byte)'\n';
        return result;
    }

    [Fact]
    public async Task WriteChunkAsync_EmptyData_IsNoOp()
    {
        var stream = new WriteCountingStream();

        await WebChatServer.WriteChunkAsync(stream, Array.Empty<byte>());

        Assert.Equal(0, stream.WriteCount);
        Assert.Equal(0, stream.FlushCount);
        Assert.Empty(stream.WrittenBytes);
    }

    [Fact]
    public async Task WriteChunkAsync_AsciiPayload_IsOneWriteWithIdenticalFraming()
    {
        var stream = new WriteCountingStream();
        var payload = Encoding.UTF8.GetBytes("hello");

        await WebChatServer.WriteChunkAsync(stream, payload);

        Assert.Equal(1, stream.WriteCount);
        Assert.Equal(1, stream.FlushCount);
        Assert.Equal(ExpectedChunkBytes(payload), stream.WrittenBytes);
        Assert.Equal("5\r\nhello\r\n", Encoding.UTF8.GetString(stream.WrittenBytes));
    }

    [Fact]
    public async Task WriteChunkAsync_MultibyteUtf8Payload_IsOneWriteWithIdenticalFraming()
    {
        var stream = new WriteCountingStream();
        var payload = Encoding.UTF8.GetBytes("héllo 😀 世界");

        await WebChatServer.WriteChunkAsync(stream, payload);

        Assert.Equal(1, stream.WriteCount);
        Assert.Equal(1, stream.FlushCount);
        Assert.Equal(ExpectedChunkBytes(payload), stream.WrittenBytes);
        // Header length is the UTF-8 byte count, not the character count.
        var firstCrLf = Array.IndexOf(stream.WrittenBytes, (byte)'\r');
        Assert.Equal(payload.Length.ToString("X"), Encoding.ASCII.GetString(stream.WrittenBytes, 0, firstCrLf));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(65536)]
    public async Task WriteChunkAsync_BoundarySizedPayloads_AreOneWriteWithIdenticalFraming(int size)
    {
        var stream = new WriteCountingStream();
        var payload = new byte[size];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);

        await WebChatServer.WriteChunkAsync(stream, payload);

        Assert.Equal(1, stream.WriteCount);
        Assert.Equal(1, stream.FlushCount);
        Assert.Equal(ExpectedChunkBytes(payload), stream.WrittenBytes);
    }

    [Fact]
    public async Task WriteChunkAsync_PreCancelledToken_ThrowsAndWritesNothing()
    {
        var stream = new WriteCountingStream();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WebChatServer.WriteChunkAsync(stream, Encoding.UTF8.GetBytes("hello"), cts.Token));

        Assert.Equal(0, stream.WriteCount);
        Assert.Equal(0, stream.FlushCount);
        Assert.Empty(stream.WrittenBytes);
    }

    [Fact]
    public async Task WriteChunkAsync_FailedWrite_PropagatesIOExceptionAndDoesNotFlush()
    {
        var stream = new WriteCountingStream(failOnWrite: true);

        var ex = await Assert.ThrowsAsync<IOException>(
            () => WebChatServer.WriteChunkAsync(stream, Encoding.UTF8.GetBytes("hello")));

        Assert.Equal("write failed", ex.Message);
        Assert.Equal(0, stream.FlushCount);
    }
}
