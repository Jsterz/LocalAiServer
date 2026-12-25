using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>
/// Serves the basic network chat (<see cref="HtmlPage"/>) on the LAN while the app is
/// open, so any browser on the network can open
/// <c>http://&lt;this PC's LAN IP&gt;:&lt;port&gt;</c>. Chat itself only works while the
/// engine server is running; otherwise the page shows the same state messages
/// as desktop chat ("Begin service to start chatting." / "Server starting, please wait...").
///
/// Deliberately a small hand-rolled HTTP server over <see cref="TcpListener"/>:
/// <c>HttpListener</c> cannot bind a LAN address without an admin-granted URLACL,
/// while a socket listener needs no elevation.
///
/// Network chat is plain chat plus web_search/web_fetch, the Resources
/// tools, and - when Settings allows browser PC reads - the read-only PC tools
/// (file/system reads and screenshots) via the desktop executor. Write/edit/delete/
/// download/open/run/click tools are never offered or executed here. Each browser
/// keeps its own conversation history client-side, requests are independent of the
/// desktop chat; clearing the desktop chat bumps a clear epoch (see
/// <see cref="AppStatusService.WebClearEpoch"/>) that makes open pages drop theirs.
/// </summary>
public sealed class WebChatServer : IDisposable
{
    // Body cap raised from 512 KB so camera photos (downscaled JPEG data URIs) fit:
    // up to 2 images per message, ~1.5 MB decoded each.
    private const int MaxBodyBytes = 8 * 1024 * 1024;
    private const int MaxMessages = 200;
    private const int MaxMessageChars = 100_000;
    private const int MaxHistoryChars = 400_000;
    private const int MaxImagesPerMessage = 2;
    private const int MaxImageDataUriChars = 2_200_000;
    private const long MaxTotalImageChars = 5_000_000;

    // Request-head bounds: the request line and every header line (and, via the
    // same reader, chunk-size and trailer lines) are capped at 16,384 bytes,
    // and a request may carry at most 100 header lines. A real head is a few KB
    // with far fewer headers, so anything past these caps gets an HTTP 400 JSON
    // response instead of being parsed.
    private const int MaxHeaderLineBytes = 16 * 1024;
    private const int MaxRequestHeaders = 100;

    private static readonly byte[] CrLfBytes = Encoding.ASCII.GetBytes("\r\n");
    private static readonly byte[] FinalChunkBytes = Encoding.ASCII.GetBytes("0\r\n\r\n");

    private readonly Func<AppSettings> _settingsProvider;
    private readonly Func<ServerState> _stateProvider;
    private readonly Func<ChatTarget> _chatTargetProvider;
    private readonly Action<string> _log;
    private readonly ResourceStore _resources;
    private readonly ChatClient _chat;
    private readonly OpenAiApiHandler _openAiApi;
    private readonly Func<ToolCall, CancellationToken, Task<ToolResult>>? _readOnlyToolExecutor;
    private readonly Func<int>? _contextTokensProvider;
    private readonly Func<int>? _enginePortProvider;
    private readonly Func<string?, X509Certificate2>? _certificateFactory;
    private readonly LocalCertificateAuthority? _configuredCertificateAuthority;
    private readonly SemaphoreSlim _generationGate = new(1, 1);
    private readonly HashSet<TcpClient> _clients = [];
    private readonly object _clientsLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _stopCts;
    private X509Certificate2? _certificate;
    private byte[]? _caCertificateDer;
    private byte[]? _caCertificatePem;
    private bool _useHttps;
    private bool _disposed;

    public WebChatServer(
        Func<AppSettings> settingsProvider,
        Func<ServerState> stateProvider,
        Func<ChatTarget> chatTargetProvider,
        ResourceStore resources,
        Action<string> log,
        Func<ToolCall, CancellationToken, Task<ToolResult>>? readOnlyToolExecutor = null,
        Func<int>? contextTokensProvider = null,
        Func<int>? enginePortProvider = null,
        Func<string?, X509Certificate2>? certificateFactory = null,
        LocalCertificateAuthority? certificateAuthority = null,
        OpenAiApiHandler? openAiApiHandler = null)
    {
        _settingsProvider = settingsProvider;
        _stateProvider = stateProvider;
        _chatTargetProvider = chatTargetProvider;
        _resources = resources;
        _chat = new ChatClient(resources);
        _openAiApi = openAiApiHandler ?? new OpenAiApiHandler();
        _log = log;
        _readOnlyToolExecutor = readOnlyToolExecutor;
        _contextTokensProvider = contextTokensProvider;
        _enginePortProvider = enginePortProvider;
        _certificateFactory = certificateFactory;
        _configuredCertificateAuthority = certificateAuthority;
    }

    public bool IsRunning => _listener is not null;

    public int Port { get; private set; }

    public string? LanAddress { get; private set; }

    /// <summary>The address to type into a browser on another LAN device, e.g. http://192.168.0.160:8081</summary>
    public string? Url => LanAddress is null ? null : $"http{(_useHttps ? "s" : "")}://{LanAddress}:{Port}";

    /// <summary>
    /// Starts listening at <paramref name="port"/> on all interfaces (network chat is
    /// always LAN-accessible; no-op when already running on the same port and HTTPS mode).
    /// </summary>
    public bool TryStart(int port, out string error)
    {
        error = "";
        if (_disposed)
        {
            error = "The network chat server has been disposed.";
            return false;
        }

        var settings = _settingsProvider();
        var useHttps = settings.WebChatUseHttps;

        if (port is < 1 or > 65535)
        {
            error = $"Invalid network chat port {port}.";
            return false;
        }

        // Clash check against the engine's ports (local mode only, in remote
        // mode nothing local listens there unless the user started it manually):
        // both the configured engine port and the port the engine actually serves
        // on when it runs adopted with a different setting.
        if (!settings.IsRemoteMode)
        {
            var enginePort = _enginePortProvider?.Invoke() ?? 0;
            if (port == settings.Port || (enginePort > 0 && port == enginePort))
            {
                error = $"Network chat port {port} is the same as the AI server port. Pick a different port in Settings.";
                return false;
            }
        }

        if (IsRunning && Port == port && _useHttps == useHttps) return true;
        Stop();

        // Atomic start: the listener, HTTPS certificate, and accept loop are all
        // initialized inside one try, so any failure rolls every partial resource
        // back through Stop (which disposes the listener and certificate and clears
        // the port/LAN/HTTPS state) and a later TryStart on the same port
        // starts from a clean slate instead of throwing past the leftovers.
        // Network chat is always reachable on the LAN (no loopback-only mode).
        var listener = new TcpListener(GetBindAddress(), port);
        try
        {
            _listener = listener;
            listener.Start();
            Port = port;
            LanAddress = GetLanAddress();
            _useHttps = useHttps;
            if (useHttps)
            {
                if (_certificateFactory is not null)
                {
                    _certificate = _certificateFactory(LanAddress);
                }
                else
                {
                    var authority = _configuredCertificateAuthority ?? LocalCertificateAuthority.Default;
                    _certificate = authority.CreateServerCertificate(LanAddress);
                    _caCertificateDer = authority.AuthorityCertificateDer;
                    _caCertificatePem = Encoding.ASCII.GetBytes(authority.AuthorityCertificatePem);
                }

                if (_configuredCertificateAuthority is not null && _caCertificateDer is null)
                {
                    _caCertificateDer = _configuredCertificateAuthority.AuthorityCertificateDer;
                    _caCertificatePem = Encoding.ASCII.GetBytes(_configuredCertificateAuthority.AuthorityCertificatePem);
                }
            }

            _stopCts = new CancellationTokenSource();
            var token = _stopCts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, token));
        }
        catch (Exception ex)
        {
            Stop();
            error = ex is SocketException
                ? $"Could not start network chat on port {port}: {ex.Message} " +
                  "(another app may already be using that port)."
                : ex.Message;
            return false;
        }

        _log($"[app] Network chat{(useHttps ? " (HTTPS, trusted local CA certificate)" : "")}: {Url ?? $"https://<this PC IP>:{port}"}, open it in a browser on this network. " +
             (useHttps ? $"Other devices can trust the local CA once from {Url ?? $"https://<this PC IP>:{port}"}/ca.cer. " : "") +
             "The page shows the same state messages as desktop chat while the AI server is stopped/starting and connects automatically when it starts. " +
             "Network chat can read this PC (read-only) only inside the Models, Engines, Resources and Training folders (and settings are not shared). " +
             "If other devices cannot connect, allow this port through Windows Firewall (Settings → Allow through Windows Firewall).");
        return true;
    }

    public void Stop()
    {
        _stopCts?.Cancel();
        _stopCts?.Dispose();
        _stopCts = null;

        _listener?.Stop();
        _listener = null;
        Port = 0;
        LanAddress = null;

        lock (_clientsLock)
        {
            foreach (var client in _clients) client.Dispose();
            _clients.Clear();
        }

        if (_certificate is not null)
        {
            // Remove the server certificate from the CurrentUser store; the local CA
            // itself is persistent and remains trusted across restarts.
            try
            {
                using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                foreach (var stored in store.Certificates.Find(
                             X509FindType.FindByThumbprint, _certificate.Thumbprint, false))
                {
                    store.Remove(stored);
                }

                store.Close();
            }
            catch
            {
                // Best effort only.
            }

            _certificate.Dispose();
            _certificate = null;
        }

        // Runtime bind state only; the persisted setting is never mutated here.
        _useHttps = false;
        _caCertificateDer = null;
        _caCertificatePem = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _generationGate.Dispose();
        _chat.Dispose();
        _openAiApi.Dispose();
    }

    /// <summary>This PC's preferred LAN IPv4 address (192.168.x.x first), or null when none is up.</summary>
    public static string? GetLanAddress()
    {
        try
        {
            var candidates = new List<(int Score, IPAddress Address)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = unicast.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ip)) continue;

                    var b = ip.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue; // link-local / APIPA
                    if (b[0] == 0) continue;

                    var score = (b[0], b[1]) switch
                    {
                        (192, 168) => 0,
                        (10, _) => 1,
                        (172, _) when b[1] is >= 16 and <= 31 => 2,
                        _ => 3
                    };
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score -= 10;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211) score -= 9;

                    candidates.Add((score, ip));
                }
            }

            return candidates.OrderBy(c => c.Score).FirstOrDefault().Address?.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Address the network chat listener binds: all interfaces so other LAN
    /// devices can reach the page (network chat is always LAN-accessible).
    /// </summary>
    internal static IPAddress GetBindAddress() => IPAddress.Any;

    internal static IPAddress GetBindAddress(bool _) => IPAddress.Any;

    // ---------------------------------------------------------------------
    // Accept / request handling
    // ---------------------------------------------------------------------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException)
            {
                if (token.IsCancellationRequested) return;
                try { await Task.Delay(250, token); } catch (OperationCanceledException) { return; }
                continue;
            }

            lock (_clientsLock) _clients.Add(client);
            _ = HandleClientSafelyAsync(client, token);
        }
    }

    private async Task HandleClientSafelyAsync(TcpClient client, CancellationToken serverToken)
    {
        try
        {
            await HandleClientAsync(client, serverToken);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            // Client went away mid-request; nothing useful to do.
        }
        catch (Exception ex)
        {
            _log($"[app] Network chat request failed: {ex.Message}");
        }
        finally
        {
            lock (_clientsLock) _clients.Remove(client);
            client.Dispose();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        Stream stream = client.GetStream();
        if (_useHttps && _certificate is not null)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, serverToken);
            }
            catch (Exception ex)
            {
                _log($"[app] Network chat TLS handshake failed: {ex.Message}");
                ssl.Dispose();
                return;
            }

            stream = ssl;
        }

        var reader = new BufferedNetworkReader(stream);

        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        readCts.CancelAfter(TimeSpan.FromSeconds(30));
        var readToken = readCts.Token;

        // Bounded head parsing: an overlong line or an oversized header block
        // throws HttpStatusException, answered here with HTTP 400 JSON instead
        // of only being logged after it escapes this handler.
        string method;
        string path;
        Dictionary<string, string> headers;
        try
        {
            var requestLine = await reader.ReadLineAsync(readToken);
            if (string.IsNullOrWhiteSpace(requestLine)) return;

            var parts = requestLine.Split(' ');
            if (parts.Length < 2) return;
            method = parts[0].ToUpperInvariant();
            path = parts[1].Split('?', 2)[0];

            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var headerLines = 0;
            string? headerLine;
            while (!string.IsNullOrWhiteSpace(headerLine = await reader.ReadLineAsync(readToken)))
            {
                if (++headerLines > MaxRequestHeaders)
                {
                    throw new HttpStatusException(400, "Too many request headers.");
                }

                var colon = headerLine.IndexOf(':');
                if (colon <= 0) continue;
                headers[headerLine[..colon].Trim()] = headerLine[(colon + 1)..].Trim();
            }
        }
        catch (HttpStatusException ex)
        {
            await WriteJsonErrorAsync(stream, ex.Status, ex.Message);
            return;
        }

        // LAN client identity for the Status tab (page sends a persistent X-Client-Id).
        var clientIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
        var userAgent = headers.TryGetValue("User-Agent", out var ua) ? ua : "";
        var clientId = headers.TryGetValue("X-Client-Id", out var cid) ? cid : "";
        var session = AppStatusService.WebSessionSeen(clientId, clientIp, userAgent);

        if (method != "OPTIONS")
        {
            var disabledReason = RouteDisabledReason(_settingsProvider(), path);
            if (disabledReason is not null)
            {
                await WriteJsonErrorAsync(stream, 404, disabledReason);
                return;
            }
        }

        switch ((method, path.ToLowerInvariant()))
        {
            case ("GET", "/"):
            case ("GET", "/index.html"):
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(HtmlPage));
                break;

            case ("GET", "/ca.cer"):
            case ("GET", "/local-ca.cer"):
                if (_caCertificateDer is null)
                {
                    await WriteJsonErrorAsync(stream, 404, "No local CA certificate is available.");
                    break;
                }
                await WriteResponseAsync(stream, 200, "application/pkix-cert", _caCertificateDer,
                    "Content-Disposition: attachment; filename=\"LocalAiServer-LocalCA.cer\"\r\n");
                break;

            case ("GET", "/ca.crt"):
            case ("GET", "/ca.pem"):
            case ("GET", "/local-ca.crt"):
            case ("GET", "/local-ca.pem"):
                if (_caCertificatePem is null)
                {
                    await WriteJsonErrorAsync(stream, 404, "No local CA certificate is available.");
                    break;
                }
                await WriteResponseAsync(stream, 200, "application/x-x509-ca-cert", _caCertificatePem,
                    "Content-Disposition: attachment; filename=\"LocalAiServer-LocalCA.crt\"\r\n");
                break;

            case ("GET", "/api/status"):
                await WriteJsonAsync(stream, 200, StatusPayload());
                break;

            case ("GET", "/health"):
                await WriteJsonAsync(stream, 200, new { ok = true, running = IsChatAvailable(_settingsProvider()) });
                break;

            case ("POST", "/api/chat"):
            {
                byte[] body;
                try
                {
                    body = await ReadBodyAsync(reader, headers, readToken);
                }
                catch (HttpStatusException ex)
                {
                    await WriteJsonErrorAsync(stream, ex.Status, ex.Message);
                    break;
                }

                await HandleChatAsync(stream, body, serverToken, session.Id);
                break;
            }

            case ("GET", "/v1/models"):
            {
                var authorization = headers.TryGetValue("Authorization", out var authHeader) ? authHeader : null;
                var result = _openAiApi.ListModels(authorization, _settingsProvider(), SafeModelName());
                await WriteJsonAsync(stream, result.Status, result.Payload);
                break;
            }

            case ("POST", "/v1/chat/completions"):
            {
                var settingsNow = _settingsProvider();
                var authorization = headers.TryGetValue("Authorization", out var authHeader) ? authHeader : null;
                if (!OpenAiApiHandler.IsAuthorized(settingsNow, authorization))
                {
                    await WriteJsonErrorAsync(stream, 401, "Invalid API token.");
                    break;
                }

                byte[] body;
                try
                {
                    body = await ReadBodyAsync(reader, headers, readToken);
                }
                catch (HttpStatusException ex)
                {
                    await WriteJsonErrorAsync(stream, ex.Status, ex.Message);
                    break;
                }

                if (!settingsNow.IsRemoteMode && _stateProvider() != ServerState.Running)
                {
                    await WriteJsonErrorAsync(stream, 503, "engine not started");
                    break;
                }

                var gateAcquired = false;
                try
                {
                    await _generationGate.WaitAsync(serverToken);
                    gateAcquired = true;
                }
                catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    if (OpenAiApiHandler.WantsStream(body))
                    {
                        OpenAiApiHandler.OpenAiResult? streamResult;
                        try
                        {
                            streamResult = await _openAiApi.StreamChatCompletionsAsync(
                                body, authorization, settingsNow, SafeTarget(), _log,
                                ct => WriteSseHeadersAsync(stream, ct),
                                (data, ct) => WriteChunkAsync(stream, data, ct),
                                serverToken);
                        }
                        catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                        {
                            return;
                        }

                        if (streamResult is not null)
                        {
                            await WriteJsonAsync(stream, streamResult.Status, streamResult.Payload);
                        }
                        else
                        {
                            try
                            {
                                await WriteFinalChunkAsync(stream, serverToken);
                            }
                            catch (IOException)
                            {
                                // Client already gone.
                            }
                            catch (OperationCanceledException)
                            {
                                // Client or server went away.
                            }
                        }
                        break;
                    }

                    OpenAiApiHandler.OpenAiResult result;
                    try
                    {
                        result = await _openAiApi.ChatCompletionsAsync(
                            body, authorization, settingsNow, SafeTarget(), _log, serverToken);
                    }
                    catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException ex)
                    {
                        _log($"[app] OpenAI API model request timed out or was cancelled: {ex.Message}");
                        await WriteJsonErrorAsync(stream, 504, "Model request timed out or was cancelled.");
                        break;
                    }

                    await WriteJsonAsync(stream, result.Status, result.Payload);
                    break;
                }
                finally
                {
                    if (gateAcquired)
                    {
                        _generationGate.Release();
                    }
                }
            }

            case ("OPTIONS", _):
                await WriteResponseAsync(stream, 204, "text/plain; charset=utf-8", []);
                break;

            default:
                await WriteJsonErrorAsync(stream, 404, "Not found.");
                break;
        }
    }

    /// <summary>Whether chat can run for browser clients right now (local running, or remote configured).</summary>
    private bool IsChatAvailable(AppSettings settings)
    {
        if (settings.IsRemoteMode)
        {
            return ChatTargetResolver.UnavailableReason(settings, localRunning: true) is null;
        }
        return _stateProvider() == ServerState.Running;
    }

    private ChatTarget SafeTarget()
    {
        try { return _chatTargetProvider(); }
        catch { return new ChatTarget("http://127.0.0.1:0/v1", null, "local", false, "Local"); }
    }

    private object StatusPayload()
    {
        var settings = _settingsProvider();
        var target = SafeTarget();
        return new
        {
            running = IsChatAvailable(settings),
            localRunning = _stateProvider() == ServerState.Running,
            state = _stateProvider().ToString(),
            remote = settings.IsRemoteMode,
            provider = settings.IsRemoteMode ? target.ProviderName : "Local",
            model = string.IsNullOrWhiteSpace(target.Model) ? "local" : target.Model,
            onlineMode = true,
            port = Port,
            loopbackOnly = false,
            https = _useHttps,
            caCertUrl = _caCertificateDer is null ? null : "/ca.cer",
            clients = AppStatusService.WebSessionCount,
            active = AppStatusService.WebActiveGenerations,
            pcRead = true,
            clearEpoch = AppStatusService.WebClearEpoch
        };
    }

    /// <summary>Model name for display/chat; never let a provider failure drop the connection.</summary>
    private string SafeModelName()
    {
        var target = SafeTarget();
        return string.IsNullOrWhiteSpace(target.Model) ? "local" : target.Model;
    }

    /// <summary>
    /// Context tokens the engine will actually honor for a browser request: the desktop
    /// manager's value when a provider is wired, else the configured fallback.
    /// </summary>
    internal int ContextTokensForRequest(AppSettings settings)
    {
        if (_contextTokensProvider is { } provider)
        {
            var provided = provider();
            if (provided > 0) return provided;
        }

        return ChatClient.ResolveContextTokens(settings, null);
    }

    private async Task HandleChatAsync(Stream stream, byte[] body, CancellationToken serverToken, string clientId)
    {
        List<ChatTurn> turns;
        try
        {
            turns = ParseChatTurns(body);
        }
        catch (HttpStatusException ex)
        {
            await WriteJsonErrorAsync(stream, ex.Status, ex.Message);
            return;
        }

        var settingsNow = _settingsProvider();
        var target = SafeTarget();
        var unavailable = ChatTargetResolver.UnavailableReason(settingsNow, _stateProvider() == ServerState.Running);
        if (unavailable is not null)
        {
            await WriteJsonErrorAsync(stream, 409, unavailable);
            return;
        }

        bool gateTaken;
        try
        {
            gateTaken = await _generationGate.WaitAsync(0, serverToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!gateTaken)
        {
            await WriteJsonErrorAsync(stream, 409,
                "Another network chat reply is already in progress. Wait for it to finish.");
            return;
        }

        using var generationCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        AppStatusService.WebGenerationStarted(clientId);
        AppStatusService.WebMessageSent(clientId, 0);
        try
        {
            await WriteStreamingHeadersAsync(stream);

            var settings = _settingsProvider();
            var effectiveContext = ContextTokensForRequest(settings);

            // A resource failure must degrade to chat without resource context, not drop
            // the browser connection mid-stream.
            string? resourceContext = null;
            try
            {
                await _resources.EnsureLoadedAsync(settings.ResourcesFolder, _log);
                var resourceQuery = string.Join("\n", turns.TakeLast(4).Select(t => t.Text));
                resourceContext = await _resources.BuildPromptContextAsync(
                    resourceQuery, Math.Clamp(effectiveContext / 2, 1500, 8000), generationCts.Token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log($"[app] Resource context unavailable: {ex.Message}");
            }

            // Keep the newest turns within their share of the context budget (counted in
            // tokens: text at chars-per-token, images at the fixed vision cost) so long
            // browser conversations cannot push the system prompt out of the window.
            var historyBudget = Math.Max(2000, (int)(effectiveContext * ChatClient.HistoryBudgetFractionFor(settings.IsRemoteMode)));
            var historyTokens = 0;
            var keepFrom = turns.Count;
            for (var i = turns.Count - 1; i >= 0; i--)
            {
                var cost = ChatClient.EstimateTurnTokens(turns[i].Text.Length, turns[i].Images);
                if (historyTokens + cost > historyBudget && i < turns.Count - 1) break;
                historyTokens += cost;
                keepFrom = i;
            }

            if (keepFrom > 0) turns.RemoveRange(0, keepFrom);
            var wroteAny = false;
            try
            {
                await foreach (var chunk in _chat.StreamBrowserChatAsync(
                                   target, turns, settings, _log, generationCts.Token,
                                   resourceContext: resourceContext,
                                   readOnlyToolExecutor: _readOnlyToolExecutor,
                                   contextTokens: effectiveContext,
                                   environmentContext: EnvironmentProbe.Summary()))
                {
                    if (chunk.Length == 0) continue;

                    try
                    {
                        await WriteChunkAsync(stream, Encoding.UTF8.GetBytes(chunk), generationCts.Token);
                    }
                    catch (IOException)
                    {
                        // Browser navigated away / pressed Stop: abort the generation.
                        generationCts.Cancel();
                        break;
                    }

                    wroteAny = true;
                    AppStatusService.WebCharsAdded(clientId, chunk.Length);
                }

                if (!wroteAny && !generationCts.IsCancellationRequested)
                {
                    await WriteChunkAsync(stream, Encoding.UTF8.GetBytes("(empty response)"), generationCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped (server shutting down or client gone after a write failure).
            }
            catch (Exception ex)
            {
                _log($"[app] Network chat failed: {ex.Message}");
                try
                {
                    await WriteChunkAsync(stream, Encoding.UTF8.GetBytes($"\n\n[Error: {ex.Message}]"), generationCts.Token);
                }
                catch (IOException)
                {
                    // Client already gone.
                }
            }

            try
            {
                await stream.WriteAsync(FinalChunkBytes);
                await stream.FlushAsync();
            }
            catch (IOException)
            {
                // Client already gone.
            }
        }
        finally
        {
            AppStatusService.WebGenerationEnded(clientId);
            _generationGate.Release();
        }
    }

    /// <summary>
    /// Returns why <paramref name="path"/> is disabled by the current settings, or null when
    /// the route is allowed (including shared routes such as /ca.cer and /health).
    /// </summary>
    internal static string? RouteDisabledReason(AppSettings settings, string path)
    {
        var normalized = path.ToLowerInvariant();
        if (!settings.ExternalApiEnabled && normalized is "/v1/models" or "/v1/chat/completions")
        {
            return "External API is disabled.";
        }
        if (!settings.WebChatEnabled && normalized is "/" or "/index.html" or "/api/status" or "/api/chat")
        {
            return "Network chat is disabled.";
        }
        return null;
    }

    internal static async Task WriteFinalChunkAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        await stream.WriteAsync(FinalChunkBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    internal static List<ChatTurn> ParseChatTurns(byte[] body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new HttpStatusException(400, "Request body is not valid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array ||
                messages.GetArrayLength() == 0)
            {
                throw new HttpStatusException(400, "Expected { \"messages\": [...] }.");
            }

            if (messages.GetArrayLength() > MaxMessages)
            {
                throw new HttpStatusException(413, "Conversation is too long. Clear the chat and try again.");
            }

            var turns = new List<ChatTurn>();
            var totalChars = 0;
            long totalImageChars = 0;
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object) continue;

                var role = message.TryGetProperty("role", out var roleElement) &&
                           roleElement.ValueKind == JsonValueKind.String
                    ? roleElement.GetString()
                    : null;
                if (role is not ("user" or "assistant")) continue; // client-supplied system turns are ignored

                var text = message.TryGetProperty("content", out var content)
                    ? ExtractText(content)
                    : "";

                // Camera photos: OpenAI-style image_url parts in content, or a plain
                // "images": ["data:image/…", …] array (what this page sends).
                var images = new List<string>();
                if (message.TryGetProperty("content", out var contentForImages))
                {
                    images.AddRange(ExtractImages(contentForImages));
                }
                if (message.TryGetProperty("images", out var imagesElement) &&
                    imagesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in imagesElement.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            images.Add(item.GetString() ?? "");
                        }
                    }
                }
                if (images.Count > MaxImagesPerMessage)
                {
                    throw new HttpStatusException(413, $"At most {MaxImagesPerMessage} photos per message.");
                }
                foreach (var image in images)
                {
                    if (!IsValidImageDataUri(image))
                    {
                        throw new HttpStatusException(400, "An attached photo is invalid or too large (max ~1.5 MB, JPEG/PNG/WebP/GIF).");
                    }
                    totalImageChars += image.Length;
                }
                if (totalImageChars > MaxTotalImageChars)
                {
                    throw new HttpStatusException(413, "Conversation photos are too large. Clear the chat and try again.");
                }

                if (string.IsNullOrWhiteSpace(text) && images.Count == 0) continue;
                if (text.Length > MaxMessageChars)
                {
                    throw new HttpStatusException(413, "A message is too long.");
                }

                totalChars += text.Length;
                if (totalChars > MaxHistoryChars)
                {
                    throw new HttpStatusException(413, "Conversation is too long. Clear the chat and try again.");
                }

                turns.Add(new ChatTurn(role, text, images));
            }

            if (turns.Count == 0 || turns[^1].Role != "user")
            {
                throw new HttpStatusException(400, "The last message must be from the user.");
            }

            return turns;
        }
    }

    private static string ExtractText(JsonElement content)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                return content.GetString() ?? "";
            case JsonValueKind.Array:
                var builder = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var text) &&
                        text.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(text.GetString());
                    }
                }

                return builder.ToString();
            default:
                return "";
        }
    }

    /// <summary>Extracts image_url parts (data URIs) from OpenAI-style content arrays.</summary>
    private static List<string> ExtractImages(JsonElement content)
    {
        var images = new List<string>();
        if (content.ValueKind != JsonValueKind.Array) return images;
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            if (part.TryGetProperty("image_url", out var imageUrl) &&
                imageUrl.ValueKind == JsonValueKind.Object &&
                imageUrl.TryGetProperty("url", out var url) &&
                url.ValueKind == JsonValueKind.String)
            {
                images.Add(url.GetString() ?? "");
            }
            else if (part.TryGetProperty("url", out var directUrl) &&
                     directUrl.ValueKind == JsonValueKind.String &&
                     (directUrl.GetString() ?? "").StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                images.Add(directUrl.GetString() ?? "");
            }
        }
        return images;
    }

    internal static bool IsValidImageDataUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || uri.Length > MaxImageDataUriChars) return false;
        string[] prefixes =
        [
            "data:image/png;base64,", "data:image/jpeg;base64,", "data:image/jpg;base64,",
            "data:image/webp;base64,", "data:image/gif;base64,"
        ];
        // Case-insensitive prefix match on the URI itself: multi-megabyte photos
        // are not copied via ToLowerInvariant just to check their prefix.
        var prefix = prefixes.FirstOrDefault(p => uri.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        if (prefix is null) return false;
        try
        {
            var bytes = Convert.FromBase64String(uri[prefix.Length..]);
            return bytes.Length > 0 && bytes.Length <= 1_500_000;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------------
    // HTTP plumbing (Connection: close; chunked only for the chat stream)
    // ---------------------------------------------------------------------

    internal sealed class HttpStatusException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    internal static async Task<byte[]> ReadBodyAsync(
        BufferedNetworkReader reader,
        Dictionary<string, string> headers,
        CancellationToken token)
    {
        if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) &&
            transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var collected = new MemoryStream();
            while (true)
            {
                var sizeLine = await reader.ReadLineAsync(token)
                               ?? throw new IOException("Connection closed while reading the request body.");
                var sizeText = sizeLine.Split(';', 2)[0].Trim();
                if (!int.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out var size) || size < 0)
                {
                    throw new HttpStatusException(400, "Invalid chunked request body.");
                }

                if (size == 0)
                {
                    // Trailers (if any) end at the first empty line.
                    string? trailer;
                    while (!string.IsNullOrEmpty(trailer = await reader.ReadLineAsync(token)))
                    {
                        // discard
                    }

                    break;
                }

                if (collected.Length + size > MaxBodyBytes)
                {
                    throw new HttpStatusException(413, "Request body is too large.");
                }

                var chunk = await reader.ReadExactAsync(size, token);
                collected.Write(chunk, 0, chunk.Length);

                // Every nonempty chunk must end with exactly CRLF; anything
                // else (bare LF, garbage) is a malformed body, not two bytes
                // to discard sight unseen.
                var terminator = await reader.ReadExactAsync(2, token);
                if (terminator[0] != CrLfBytes[0] || terminator[1] != CrLfBytes[1])
                {
                    throw new HttpStatusException(400, "Invalid chunked request body.");
                }
            }

            return collected.ToArray();
        }

        var length = 0;
        if (headers.TryGetValue("Content-Length", out var contentLength) &&
            !int.TryParse(contentLength, out length))
        {
            throw new HttpStatusException(400, "Invalid Content-Length.");
        }

        if (length < 0)
        {
            throw new HttpStatusException(400, "Invalid Content-Length.");
        }

        if (length > MaxBodyBytes)
        {
            throw new HttpStatusException(413, "Request body is too large.");
        }

        return length == 0 ? [] : await reader.ReadExactAsync(length, token);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        409 => "Conflict",
        413 => "Payload Too Large",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Error"
    };

    private static async Task WriteResponseAsync(
        Stream stream, int status, string contentType, byte[] body, string extraHeaders = "")
    {
        var header =
            $"HTTP/1.1 {status} {ReasonPhrase(status)}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            extraHeaders +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
        if (body.Length > 0) await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static async Task WriteStreamingHeadersAsync(Stream stream)
    {
        var header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
        await stream.FlushAsync();
    }

    private static async Task WriteSseHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/event-stream\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    internal static async Task WriteChunkAsync(
        Stream stream, byte[] data, CancellationToken cancellationToken = default)
    {
        if (data.Length == 0) return;
        cancellationToken.ThrowIfCancellationRequested();

        var headerBytes = Encoding.ASCII.GetBytes(data.Length.ToString("X") + "\r\n");
        var totalLength = headerBytes.Length + data.Length + CrLfBytes.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(totalLength);
        try
        {
            headerBytes.CopyTo(buffer, 0);
            Buffer.BlockCopy(data, 0, buffer, headerBytes.Length, data.Length);
            CrLfBytes.CopyTo(buffer, headerBytes.Length + data.Length);
            await stream.WriteAsync(buffer.AsMemory(0, totalLength), cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteJsonAsync(Stream stream, int status, object payload)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await WriteResponseAsync(stream, status, "application/json; charset=utf-8", body);
    }

    private static Task WriteJsonErrorAsync(Stream stream, int status, string message) =>
        WriteJsonAsync(stream, status, new { error = message });

    /// <summary>Buffered line/exact reader over the socket so header bytes past the blank line are kept for the body.</summary>
    internal sealed class BufferedNetworkReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _pos;
        private int _len;

        private async Task<bool> FillAsync(CancellationToken token)
        {
            if (_pos < _len) return true;
            _len = await stream.ReadAsync(_buffer, token);
            _pos = 0;
            return _len > 0;
        }

        public async Task<string?> ReadLineAsync(CancellationToken token)
        {
            var builder = new StringBuilder();
            while (true)
            {
                if (!await FillAsync(token))
                {
                    return builder.Length == 0 ? null : builder.ToString().TrimEnd('\r');
                }

                var b = _buffer[_pos++];
                if (b == (byte)'\n') break;
                if (builder.Length >= MaxHeaderLineBytes)
                {
                    throw new HttpStatusException(400, "Request header line is too long.");
                }

                builder.Append((char)b);
            }

            return builder.ToString().TrimEnd('\r');
        }

        public async Task<byte[]> ReadExactAsync(int count, CancellationToken token)
        {
            var result = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                if (_pos < _len)
                {
                    var take = Math.Min(count - offset, _len - _pos);
                    Array.Copy(_buffer, _pos, result, offset, take);
                    _pos += take;
                    offset += take;
                    continue;
                }

                var read = await stream.ReadAsync(result.AsMemory(offset, count - offset), token);
                if (read == 0) break;
                offset += read;
            }

            if (offset < count)
            {
                throw new IOException("Connection closed while reading the request body.");
            }

            return result;
        }
    }

    // ---------------------------------------------------------------------
    // The page itself (single file, no external resources)
    // ---------------------------------------------------------------------

    /// <summary>Raw network-chat page HTML for contract tests (slash commands, no export button layout).</summary>
    internal static string HtmlPageForTests => HtmlPage;

    private const string HtmlPage = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Local AI Chat</title>
        <style>
        * { box-sizing: border-box; }
        body { margin: 0; font-family: Segoe UI, system-ui, -apple-system, sans-serif; background: #0a0a0a; color: #ffffff; display: flex; flex-direction: column; height: 100vh; height: 100dvh; }
        header { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 12px 16px; border-bottom: 1px solid #2b2b2b; background: #0e0e0e; }
        h1 { font-size: 16px; margin: 0; }
        .muted { color: #d2d2d2; font-size: 12px; margin-top: 2px; }
        main { flex: 1; overflow-y: auto; padding: 16px; display: flex; flex-direction: column; gap: 8px; }
        .row { display: flex; }
        .row.user { justify-content: flex-end; }
        .bubble { max-width: min(680px, 85%); background: #1a1a1a; border: 1px solid #2b2b2b; border-radius: 12px; padding: 10px 14px; font-size: 14px; line-height: 1.5; white-space: pre-wrap; word-break: break-word; user-select: text; -webkit-user-select: text; }
        ::selection { background: #ededed; color: #111; }
        .bubble a { color: #ffffff; text-decoration: underline; word-break: break-all; }
        .row.user .bubble { background: #2e2e2e; }
        .bubble.error { background: #2e1215; border-color: #6e2a30; }
        .bubble.thinking { color: #d2d2d2; }
        .tdot { opacity: .25; animation: tdotPulse 1.2s ease-in-out infinite; }
        .tdot.d2 { animation-delay: .2s; }
        .tdot.d3 { animation-delay: .4s; }
        @keyframes tdotPulse { 0%, 100% { opacity: .25; } 50% { opacity: 1; } }
        @media (prefers-reduced-motion: reduce) { .tdot { animation: none; opacity: 1; } }
        .bubble .para-alt { color: #9e9e9e; }
        .empty { color: #d2d2d2; text-align: center; margin: auto; font-size: 13px; line-height: 1.6; }
        form { display: flex; gap: 8px; padding: 12px 16px; border-top: 1px solid #2b2b2b; background: #0e0e0e; align-items: center; }
        textarea { flex: 1; resize: none; max-height: 150px; background: #1a1a1a; color: #ffffff; border: 1px solid #2b2b2b; border-radius: 8px; padding: 9px; font: inherit; font-size: 14px; }
        textarea:disabled { opacity: .5; }
        button { cursor: pointer; border-radius: 8px; border: 1px solid #2b2b2b; background: #242424; color: #ffffff; padding: 9px 14px; font-size: 13px; }
        button:hover { opacity: .85; }
        button:disabled { opacity: .4; cursor: default; }
        #sendBtn { background: #ededed; color: #111; font-weight: 600; border-color: #ededed; width: 84px; min-width: 84px; padding-left: 0; padding-right: 0; box-sizing: border-box; text-align: center; flex: 0 0 auto; }
        #sendBtn.stop { background: #242424; color: #ffffff; font-weight: 400; border-color: #2b2b2b; }
        .ghost { background: transparent; color: #d2d2d2; }
        .iconbtn { width: 38px; min-width: 38px; padding: 9px 0; font-size: 15px; line-height: 1; text-align: center; box-sizing: border-box; flex: 0 0 auto; }
        .iconbtn.on { background: #ededed; color: #111; border-color: #ededed; }
        .iconbtn:disabled { opacity: .4; cursor: default; }
        .iconbtn.unavailable { opacity: .4; cursor: pointer; }
        #pendingImages { display: flex; flex-wrap: wrap; gap: 8px; padding: 0 16px; }
        #pendingImages:empty { display: none; }
        .chip { position: relative; width: 56px; height: 56px; border-radius: 8px; overflow: hidden; border: 1px solid #2b2b2b; }
        .chip img { width: 100%; height: 100%; object-fit: cover; display: block; }
        .chip button { position: absolute; top: 0; right: 0; width: 20px; height: 20px; padding: 0; border-radius: 0 0 0 8px; font-size: 12px; line-height: 1; }
        #mediaHint { padding: 0 16px 8px; color: #d2d2d2; font-size: 12px; }
        #mediaHint:empty { display: none; }
        #camOverlay { position: fixed; inset: 0; background: rgba(0,0,0,.88); display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 12px; z-index: 10; padding: 16px; }
        #camOverlay[hidden] { display: none; }
        #camVideo { max-width: min(92vw, 640px); max-height: 62vh; border-radius: 12px; border: 1px solid #2b2b2b; background: #111; }
        .camrow { display: flex; gap: 8px; }
        @media (max-width: 600px) { .bubble { max-width: 92%; } }
        </style>
        </head>
        <body>
        <header>
          <div>
            <h1>Local AI Chat</h1>
            <div id="status" class="muted">Connecting…</div>
          </div>
          <div style="display:flex;align-items:center;gap:10px;">
            <a href="/ca.cer" download="LocalAiServer-LocalCA.cer" title="Download the Local CA certificate; trust it on this device once to remove the browser HTTPS warning" style="color:#d2d2d2;font-size:12px;text-decoration:underline;">Trust certificate</a>
            <button id="clearBtn" class="ghost" type="button">Clear</button>
          </div>
        </header>
        <main id="messages">
          <div id="empty" class="empty">Send a message to start chatting.</div>
        </main>
        <div id="pendingImages" aria-label="Attached photos"></div>
        <div id="mediaHint"></div>
        <form id="composer">
          <textarea id="input" rows="1" placeholder="Message… (/help for commands, Enter to send, Shift+Enter for a new line)" autofocus></textarea>
          <button id="micBtn" type="button" class="iconbtn" title="Voice input (dictate a message)" disabled>🎤</button>
          <button id="camBtn" type="button" class="iconbtn" title="Take a photo with the camera and attach it" disabled>📷</button>
          <button id="speakBtn" type="button" class="iconbtn" title="Read replies aloud">🔇</button>
          <button id="sendBtn" type="submit">Send</button>
        </form>
        <div id="camOverlay" hidden>
          <video id="camVideo" autoplay playsinline muted></video>
          <div class="camrow">
            <button id="camCapture" type="button">Capture photo</button>
            <button id="camCancel" type="button" class="ghost">Cancel</button>
          </div>
        </div>
        <script>
        const messagesEl = document.getElementById('messages');
        const emptyEl = document.getElementById('empty');
        const form = document.getElementById('composer');
        const input = document.getElementById('input');
        const sendBtn = document.getElementById('sendBtn');
        const statusEl = document.getElementById('status');
        const micBtn = document.getElementById('micBtn');
        const camBtn = document.getElementById('camBtn');
        const speakBtn = document.getElementById('speakBtn');
        const mediaHint = document.getElementById('mediaHint');
        const readyEmptyHtml = emptyEl.innerHTML;
        // Persistent per-browser identity so the desktop Status tab can show this device.
        let clientId = null;
        try {
          clientId = localStorage.getItem('las-client-id');
          if (!clientId) {
            clientId = 'web-' + Math.random().toString(36).slice(2) + Date.now().toString(36);
            localStorage.setItem('las-client-id', clientId);
          }
        } catch (e) { clientId = 'web-' + Math.random().toString(36).slice(2); }
        function clientHeaders(extra) {
          const h = Object.assign({}, extra || {});
          h['X-Client-Id'] = clientId;
          return h;
        }
        let history = [];
        const MAX_HISTORY_MESSAGES = 120;
        const MAX_HISTORY_CHARS = 300000;
        function historyCost(message) {
          const text = message && message.content ? String(message.content).length : 0;
          const images = message && message.images
            ? message.images.reduce((sum, uri) => sum + String(uri || '').length, 0)
            : 0;
          return text + images;
        }
        // Circular chat log: drop the oldest turns when the browser-side
        // conversation gets too long so page memory stays bounded.
        function trimHistory() {
          while (history.length > MAX_HISTORY_MESSAGES) history.shift();
          let total = history.reduce((sum, message) => sum + historyCost(message), 0);
          while (history.length > 2 && total > MAX_HISTORY_CHARS) {
            total -= historyCost(history.shift());
          }
        }
        let clearEpoch = null;
        let pendingImages = [];
        let controller = null;
        let running = false;
        let hasMic = false;
        let hasCam = false;
        let micAvailable = false;
        let camAvailable = false;
        let lastStatus = null;

        function scrollBottom() { messagesEl.scrollTop = messagesEl.scrollHeight; }

        // Assistant text: paragraphs (blank-line separated in the raw text) render on
        // consecutive lines - no empty lines - in alternating white/gray blocks.
        // Explicit tool-round markers start a new alternating block (each task step
        // gets its own shade); within one response, a heading and its contents use
        // opposite shades, list/content paragraphs stay grouped, and standalone
        // plain paragraphs still alternate one by one. Links stay linkified.
        const ROUND_SEPARATOR = '\u001e';
        function plainChatText(text) {
          return String(text || '').split(ROUND_SEPARATOR).join('\n\n');
        }
        function isListParagraph(text) {
          return String(text).split('\n').some((line) => {
            const trimmed = line.replace(/^\s+/, '');
            return /^(?:[-*+•–]|\d+[.)])\s+/.test(trimmed);
          });
        }
        function isHeadingParagraph(text) {
          const lines = String(text).split('\n');
          for (let i = lines.length - 1; i >= 0; i--) {
            const trimmed = lines[i].trim();
            if (trimmed.length > 0) return trimmed.endsWith(':');
          }
          return false;
        }
        function assignParagraphColors(paragraphs, startColor) {
          const colors = [];
          if (!paragraphs.length) return colors;
          // A structured response (heading/list contents) keeps one shade for the
          // lead and one for all remaining related contents, regardless of how many
          // blank-line paragraphs they span. Plain standalone paragraphs alternate
          // one by one (e.g. task-step updates).
          let hasStructuredContent = isHeadingParagraph(paragraphs[0]) || isListParagraph(paragraphs[0]);
          for (let i = 1; i < paragraphs.length && !hasStructuredContent; i++) {
            hasStructuredContent = isHeadingParagraph(paragraphs[i]) || isListParagraph(paragraphs[i]);
          }
          for (let i = 0; i < paragraphs.length; i++) {
            if (hasStructuredContent) colors.push(i === 0 ? startColor : 1 - startColor);
            else colors.push(i % 2 === 0 ? startColor : 1 - startColor);
          }
          return colors;
        }
        function renderParagraphs(el, text) {
          el.textContent = '';
          const rounds = String(text || '').split(ROUND_SEPARATOR);
          let startColor = 0;
          let emitted = 0;
          rounds.forEach((round) => {
            const parts = round.split(/\n{2,}/)
              .map((part) => part.replace(/^\n+|\n+$/g, ''))
              .filter((part) => part.trim().length > 0);
            if (!parts.length) return;
            const colors = assignParagraphColors(parts, startColor);
            parts.forEach((part, i) => {
              if (emitted > 0) el.appendChild(document.createElement('br'));
              const span = document.createElement('span');
              if (colors[i] % 2 === 1) span.className = 'para-alt';
              linkifyInto(span, part);
              el.appendChild(span);
              emitted++;
            });
            startColor = 1 - colors[colors.length - 1];
          });
        }

        function addBubble(role, text) {
          const row = document.createElement('div');
          row.className = 'row ' + (role === 'user' ? 'user' : 'assistant');
          const bubble = document.createElement('div');
          bubble.className = 'bubble';
          if (role === 'user') linkifyInto(bubble, text); else renderParagraphs(bubble, text);
          row.appendChild(bubble);
          messagesEl.appendChild(row);
          emptyEl.style.display = 'none';
          scrollBottom();
          return bubble;
        }

        // Pending reply: animated "Thinking..." inside the still-empty assistant
        // bubble, replaced by the streamed text as soon as any arrives.
        function showThinking(bubble) {
          bubble.classList.add('thinking');
          bubble.setAttribute('aria-label', 'Thinking');
          bubble.innerHTML = 'Thinking<span class="tdot">.</span><span class="tdot d2">.</span><span class="tdot d3">.</span>';
        }
        function clearThinking(bubble) {
          bubble.classList.remove('thinking');
          bubble.removeAttribute('aria-label');
        }

        // Turn markdown links [label](url) and bare URLs into real anchors (DOM-safe).
        // Web pages open in a new tab; file/image links are left to the browser (download/open).
        function linkifyInto(el, text) {
          el.textContent = '';
          const pattern = /\[([^\]]+)\]\((https?:\/\/[^\s)]+)\)|(https?:\/\/[^\s<>"']+)|(www\.[^\s<>"']+)/g;
          let last = 0; let m;
          while ((m = pattern.exec(text)) !== null) {
            if (m.index > last) el.appendChild(document.createTextNode(text.slice(last, m.index)));
            let label, url, suffix = '';
            if (m[1]) { label = m[1]; url = m[2]; }
            else {
              const raw = m[3] || m[4];
              let clean = raw.replace(/[.,;:!?'"”’\]]+$/, '');
              while (clean.endsWith(')')) {
                const opens = (clean.match(/\(/g) || []).length;
                const closes = (clean.match(/\)/g) || []).length;
                if (opens >= closes) break;
                clean = clean.slice(0, -1);
              }
              suffix = raw.slice(clean.length);
              label = clean;
              url = m[4] ? 'https://' + clean : clean;
            }
            const a = document.createElement('a');
            a.href = url;
            a.textContent = label;
            const urlPath = url.split(/[?#]/)[0].toLowerCase();
            if (/\.(png|jpe?g|gif|webp|bmp|avif|tiff?|pdf|zip|rar|7z|tar|gz|docx?|xlsx?|pptx?|csv|txt|md|rtf|odt|ods|odp|mp3|mp4|wav|mov|avi|mkv|exe|msi|iso|apk|jar|json|xml|log|ps1|bat|cmd|sh)$/.test(urlPath)) {
              a.removeAttribute('target');
            } else {
              a.target = '_blank';
              a.rel = 'noopener noreferrer';
            }
            el.appendChild(a);
            if (suffix) el.appendChild(document.createTextNode(suffix));
            last = m.index + m[0].length;
          }
          if (last < text.length) el.appendChild(document.createTextNode(text.slice(last)));
        }

        async function refreshStatus() {
          try {
            const r = await fetch('/api/status', { cache: 'no-store', headers: clientHeaders() });
            const s = await r.json();
            lastStatus = s;
            running = !!s.running;
            // Desktop Clear bumps clearEpoch: drop this page's remembered conversation too.
            if (typeof s.clearEpoch === 'number') {
              if (clearEpoch !== null && s.clearEpoch !== clearEpoch && !controller) {
                stopSpeaking();
                lastReplyText = '';
                pendingImages = [];
                renderPending();
                history = [];
                input.value = '';
                messagesEl.querySelectorAll('.row').forEach((n) => n.remove());
                emptyEl.style.display = '';
              }
              clearEpoch = s.clearEpoch;
            }
            // Same state messages as the desktop/quick-chat chat hints.
            let stateText;
            if (running) stateText = 'Send a message to start chatting.';
            else if (s.remote) stateText = 'Remote mode is selected, but this profile is incomplete.';
            else if (s.state === 'Starting') stateText = 'Server starting, please wait...';
            else stateText = 'Begin service to start chatting.';
            statusEl.textContent = stateText;
            // The centered empty hint carries the same state message while chat is
            // unavailable; once ready it shows the page capabilities text again.
            if (running) emptyEl.innerHTML = readyEmptyHtml;
            else emptyEl.textContent = stateText;
            input.disabled = !running && !controller;
            sendBtn.disabled = !running && !controller;
            updateMediaButtonDisabled();
          } catch (e) {
            // App closed / page server unreachable: not started; keep retrying
            // on the next poll (the composer re-enables itself once status succeeds again).
            running = false;
            statusEl.textContent = 'Begin service to start chatting.';
            emptyEl.textContent = 'Begin service to start chatting.';
            input.disabled = !controller;
            sendBtn.disabled = !controller;
            updateMediaButtonDisabled();
          }
        }
        setInterval(refreshStatus, 5000);

        // ----- Voice input (Web Speech), camera photos, read-aloud -----
        let speakOn = false;
        let lastReplyText = '';
        try { speakOn = localStorage.getItem('las-speak') === '1'; } catch (e) { /* default off */ }
        function updateSpeakBtn() {
          speakBtn.textContent = speakOn ? '🔊' : '🔇';
          speakBtn.classList.toggle('on', speakOn);
          speakBtn.title = speakOn ? 'Read replies aloud is ON: click to turn off' : 'Read replies aloud: click to turn on';
        }
        function speakText(text) {
          if (!speakOn || !('speechSynthesis' in window) || !text) return;
          try {
            window.speechSynthesis.cancel();
            const u = new SpeechSynthesisUtterance(String(text).slice(0, 4000));
            u.rate = 1;
            window.speechSynthesis.speak(u);
          } catch (e) { /* speech is best-effort */ }
        }
        function stopSpeaking() { try { if ('speechSynthesis' in window) window.speechSynthesis.cancel(); } catch (e) { /* ignore */ } }
        speakBtn.addEventListener('click', () => {
          speakOn = !speakOn;
          try { localStorage.setItem('las-speak', speakOn ? '1' : '0'); } catch (e) { /* ignore */ }
          updateSpeakBtn();
          if (!speakOn) stopSpeaking(); else speakText(lastReplyText);
        });
        updateSpeakBtn();
        if (!('speechSynthesis' in window)) { speakBtn.disabled = true; speakBtn.title = 'Text-to-speech is not supported in this browser'; }

        const pendingEl = document.getElementById('pendingImages');
        function renderPending() {
          pendingEl.innerHTML = '';
          pendingImages.forEach((src, i) => {
            const chip = document.createElement('div');
            chip.className = 'chip';
            const img = document.createElement('img');
            img.src = src; img.alt = 'Attached photo';
            const rm = document.createElement('button');
            rm.type = 'button'; rm.textContent = '×'; rm.title = 'Remove photo';
            rm.addEventListener('click', () => { pendingImages.splice(i, 1); renderPending(); });
            chip.appendChild(img); chip.appendChild(rm); pendingEl.appendChild(chip);
          });
        }

        // Voice input: interim transcript goes into the composer, finals append.
        const SR = window.SpeechRecognition || window.webkitSpeechRecognition || null;
        let recognition = null;
        let recognizing = false;
        let recogBase = '';
        function setMicState() {
          micBtn.classList.toggle('on', recognizing);
          if (micAvailable) micBtn.title = recognizing ? 'Stop voice input' : 'Voice input (dictate a message)';
        }
        function updateMediaButtonDisabled() {
          const gated = !running && !controller;
          micBtn.disabled = gated || !micAvailable;
          camBtn.disabled = gated || !camAvailable;
        }
        async function refreshMediaAvailability() {
          let audioInput = false;
          let videoInput = false;
          if (window.isSecureContext && navigator.mediaDevices && navigator.mediaDevices.enumerateDevices) {
            try {
              const devices = await navigator.mediaDevices.enumerateDevices();
              audioInput = devices.some((d) => d.kind === 'audioinput');
              videoInput = devices.some((d) => d.kind === 'videoinput');
            } catch (e) { /* no device list: treat as unavailable */ }
          }
          hasMic = audioInput;
          hasCam = videoInput;
          micAvailable = !!SR && window.isSecureContext && hasMic;
          camAvailable = !!(navigator.mediaDevices && navigator.mediaDevices.getUserMedia) && window.isSecureContext && hasCam;

          if (micAvailable) {
            setMicState();
          } else {
            micBtn.classList.remove('on');
            micBtn.title = !window.isSecureContext
              ? 'Voice input needs a trusted HTTPS connection: open /ca.cer and trust the Local CA certificate on this device'
              : !SR
                ? 'Voice input is not supported in this browser (try Chrome or Edge)'
                : 'No microphone detected';
          }

          if (camAvailable) {
            camBtn.title = 'Take a photo with the camera and attach it';
          } else {
            camBtn.title = !window.isSecureContext
              ? 'Camera needs a trusted HTTPS connection: open /ca.cer and trust the Local CA certificate on this device'
              : (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia)
                ? 'Camera is not available in this browser'
                : 'No camera detected';
          }

          updateMediaButtonDisabled();
        }
        if (navigator.mediaDevices && navigator.mediaDevices.addEventListener) {
          navigator.mediaDevices.addEventListener('devicechange', refreshMediaAvailability);
        }
        refreshMediaAvailability();
        micBtn.addEventListener('click', () => {
          if (!micAvailable || !SR) return;
          if (controller) return;
          if (recognizing) { try { recognition.stop(); } catch (e) { /* ignore */ } return; }
          recogBase = input.value;
          recognition = new SR();
          recognition.lang = navigator.language || 'en-US';
          recognition.interimResults = true;
          recognition.continuous = true;
          recognition.onresult = (ev) => {
            let interim = '';
            let finalText = '';
            for (let i = ev.resultIndex; i < ev.results.length; i++) {
              const r = ev.results[i];
              if (r.isFinal) finalText += r[0].transcript; else interim += r[0].transcript;
            }
            if (finalText) recogBase = (recogBase ? recogBase.replace(/\s*$/, ' ') : '') + finalText;
            input.value = recogBase + interim;
          };
          recognition.onerror = (ev) => {
            mediaHint.textContent = 'Voice input stopped (' + (ev.error || 'error') + ').' + (window.isSecureContext ? ' Check the microphone permission.' : ' Microphone access needs a trusted HTTPS connection.');
            if (ev.error === 'audio-capture') {
              micAvailable = false;
              micBtn.classList.remove('on');
              micBtn.title = 'No microphone detected';
              updateMediaButtonDisabled();
            } else {
              recognizing = false; setMicState();
            }
          };
          recognition.onend = () => { recognizing = false; setMicState(); };
          try { recognition.start(); recognizing = true; setMicState(); input.focus(); }
          catch (e) { recognizing = false; setMicState(); }
        });

        // Camera: preview → capture → downscaled JPEG attached to the next message.
        const camOverlay = document.getElementById('camOverlay');
        const camVideo = document.getElementById('camVideo');
        let camStream = null;
        function stopCam() {
          if (camStream) { camStream.getTracks().forEach((t) => t.stop()); camStream = null; }
          camOverlay.hidden = true;
        }
        camBtn.addEventListener('click', async () => {
          if (!camAvailable || controller) return;
          if (pendingImages.length >= 2) { mediaHint.textContent = 'Up to 2 photos per message, remove one first.'; return; }
          try {
            camStream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' }, audio: false });
            camVideo.srcObject = camStream;
            camOverlay.hidden = false;
            mediaHint.textContent = '';
          } catch (e) {
            if (e && (e.name === 'NotFoundError' || e.name === 'DevicesNotFoundError')) {
              camAvailable = false;
              camBtn.title = 'No camera detected';
              updateMediaButtonDisabled();
            }
            mediaHint.textContent = 'Camera unavailable: ' + (e && e.message ? e.message : e) + (window.isSecureContext ? '' : ' (camera needs a trusted HTTPS connection; trust the Local CA certificate)');
          }
        });
        document.getElementById('camCancel').addEventListener('click', stopCam);
        document.getElementById('camCapture').addEventListener('click', () => {
          try {
            const vw = camVideo.videoWidth || 1280;
            const vh = camVideo.videoHeight || 720;
            const scale = Math.min(1, 1280 / Math.max(vw, vh));
            const canvas = document.createElement('canvas');
            canvas.width = Math.max(1, Math.round(vw * scale));
            canvas.height = Math.max(1, Math.round(vh * scale));
            canvas.getContext('2d').drawImage(camVideo, 0, 0, canvas.width, canvas.height);
            let quality = 0.82;
            let data = canvas.toDataURL('image/jpeg', quality);
            while (data.length > 1900000 && quality > 0.4) { quality -= 0.15; data = canvas.toDataURL('image/jpeg', quality); }
            pendingImages.push(data);
            renderPending();
          } catch (e) {
            mediaHint.textContent = 'Could not capture a photo: ' + (e && e.message ? e.message : e);
          }
          stopCam();
          input.focus();
        });
        form.addEventListener('submit', (ev) => {
          ev.preventDefault();
          // While a reply runs the Send button reads "Stop" and aborts it.
          if (controller) { stopSpeaking(); controller.abort(); return; }
          send();
        });
        input.addEventListener('keydown', (ev) => {
          if (ev.key === 'Enter' && !ev.shiftKey) { ev.preventDefault(); form.requestSubmit(); }
        });
        function clearConversation() {
          if (controller) return;
          stopSpeaking();
          lastReplyText = '';
          pendingImages = [];
          renderPending();
          history = [];
          input.value = '';
          messagesEl.querySelectorAll('.row').forEach((n) => n.remove());
          emptyEl.style.display = '';
          input.focus();
        }
        document.getElementById('clearBtn').addEventListener('click', () => {
          clearConversation();
        });

        // ----- Slash commands (client-side, never sent to the model) -----
        function chatLogUsagePercent() {
          const chars = history.reduce((sum, message) => sum + historyCost(message), 0);
          const charsPercent = MAX_HISTORY_CHARS > 0 ? chars * 100 / MAX_HISTORY_CHARS : 0;
          const countPercent = MAX_HISTORY_MESSAGES > 0 ? history.length * 100 / MAX_HISTORY_MESSAGES : 0;
          return Math.max(0, Math.min(100, Math.round(Math.max(charsPercent, countPercent))));
        }
        function timestampForFile() {
          const d = new Date();
          const pad = (n) => String(n).padStart(2, '0');
          return d.getFullYear() + pad(d.getMonth() + 1) + pad(d.getDate()) + '-' +
                 pad(d.getHours()) + pad(d.getMinutes()) + pad(d.getSeconds());
        }
        function networkHelpText() {
          return [
            'Network chat commands:',
            '• /help — Show this list.',
            '• /export [chat] — Download this conversation as a .txt file.',
            '• /clear — Clear this conversation (alias: /new).',
            '• /status — Show connection, model and chat log usage.',
            '',
            'Macros (/macro, /macros) and host server-log export (/export log, /export all) are only available in desktop chat and quick chat.'
          ].join('\n');
        }
        function exportConversationInBrowser() {
          if (history.length === 0) {
            addBubble('assistant', 'Nothing to export yet.');
            return;
          }
          const lines = [];
          lines.push('Local AI Server network chat export: ' + new Date().toLocaleString());
          lines.push('');
          for (const message of history) {
            lines.push(message.role === 'user' ? 'You:' : 'Assistant:');
            lines.push(plainChatText(message.content || ''));
            if (message.images && message.images.length) lines.push('[photo x' + message.images.length + ']');
            lines.push('');
          }
          const blob = new Blob([lines.join('\n')], { type: 'text/plain;charset=utf-8' });
          const url = URL.createObjectURL(blob);
          const link = document.createElement('a');
          const filename = 'LocalAiServer-network-chat-' + timestampForFile() + '.txt';
          link.href = url;
          link.download = filename;
          document.body.appendChild(link);
          link.click();
          link.remove();
          setTimeout(() => URL.revokeObjectURL(url), 1000);
          addBubble('assistant', 'Downloaded this conversation as ' + filename + '.');
        }
        function statusTextForCommand() {
          const lines = ['Status'];
          if (lastStatus) {
            lines.push('Engine: ' + (lastStatus.running ? 'Ready' : 'Not ready') +
              ' (' + (lastStatus.remote
                ? 'Remote API — ' + (lastStatus.provider || '')
                : 'Local engine — ' + (lastStatus.state || '')) + ')');
            lines.push('Model: ' + (lastStatus.model || 'local'));
            lines.push('Online mode: ' + (lastStatus.onlineMode ? 'on' : 'off'));
            lines.push('Network chat: port ' + (lastStatus.port || '') + (lastStatus.https ? ' (HTTPS)' : ' (HTTP)'));
          } else {
            lines.push('Status not loaded yet; try /status again in a moment.');
          }
          lines.push('Chat log: Log ' + chatLogUsagePercent() + '% full (' + history.length + ' message(s))');
          return lines.join('\n');
        }
        function handleCommand(text) {
          const match = /^\/([A-Za-z][A-Za-z0-9_-]*)(?:\s+([\s\S]*))?$/.exec(text.trim());
          if (!match) return false;
          const rawName = match[1].toLowerCase();
          const command = rawName === 'new' ? 'clear' : rawName;
          const args = (match[2] || '').trim();
          addBubble('user', text.trim());
          if (command === 'help') {
            addBubble('assistant', networkHelpText());
          } else if (command === 'export') {
            if (args && args.toLowerCase() !== 'chat') {
              addBubble('assistant', 'Network chat can only export its own conversation with /export. Server log export (/export log, /export all) is only available in desktop chat.');
            } else {
              exportConversationInBrowser();
            }
          } else if (command === 'clear') {
            clearConversation();
          } else if (command === 'status') {
            addBubble('assistant', statusTextForCommand());
          } else if (command === 'macros' || command === 'macro') {
            addBubble('assistant', 'Macros are only available in desktop chat and quick chat, not in network chat.');
          } else {
            addBubble('assistant', 'Unknown command /' + command + '. Type /help for commands.');
          }
          return true;
        }

        async function send() {
          const text = input.value.trim();
          if ((!text && pendingImages.length === 0) || controller) return;
          if (text.startsWith('/') && handleCommand(text)) {
            input.value = '';
            input.focus();
            return;
          }
          if (recognizing) { try { recognition.stop(); } catch (e) { /* ignore */ } }
          const images = pendingImages.slice();
          const userMessage = { role: 'user', content: text || '(photo)' };
          if (images.length) userMessage.images = images;
          history.push(userMessage);
          trimHistory();
          addBubble('user', (text || '') + (images.length ? '\n[photo x' + images.length + ']' : ''));
          pendingImages = [];
          renderPending();
          input.value = '';
          const bubble = addBubble('assistant', '');
          showThinking(bubble);
          controller = new AbortController();
          sendBtn.textContent = 'Stop';
          sendBtn.classList.add('stop');
          sendBtn.disabled = false;
          let full = '';
          try {
            const resp = await fetch('/api/chat', {
              method: 'POST',
              headers: clientHeaders({ 'Content-Type': 'application/json' }),
              body: JSON.stringify({ messages: history }),
              signal: controller.signal
            });
            if (!resp.ok) {
              let msg = 'HTTP ' + resp.status;
              try { const j = await resp.json(); if (j.error) msg = j.error; } catch (e) { /* keep status text */ }
              clearThinking(bubble);
              bubble.textContent = 'Error: ' + msg;
              bubble.classList.add('error');
              return;
            }
            const reader = resp.body.getReader();
            const decoder = new TextDecoder();
            for (;;) {
              const part = await reader.read();
              if (part.done) break;
              full += decoder.decode(part.value, { stream: true });
              if (full.trim()) {
                clearThinking(bubble);
                renderParagraphs(bubble, full);
              }
              scrollBottom();
            }
            full += decoder.decode();
            if (!full.trim()) full = '(empty response)';
            clearThinking(bubble);
            renderParagraphs(bubble, full);
            const finalText = plainChatText(full);
            history.push({ role: 'assistant', content: finalText });
            trimHistory();
            lastReplyText = finalText;
            speakText(finalText);
          } catch (e) {
            clearThinking(bubble);
            if (e && e.name === 'AbortError') {
              renderParagraphs(bubble, full.trim() ? full + '\n\n[generation stopped]' : '[generation stopped]');
            } else {
              bubble.textContent = 'Error: ' + (e && e.message ? e.message : e);
              bubble.classList.add('error');
            }
          } finally {
            controller = null;
            sendBtn.textContent = 'Send';
            sendBtn.classList.remove('stop');
            sendBtn.disabled = !running;
            input.focus();
            refreshStatus();
          }
        }

        refreshStatus();
        input.focus();
        </script>
        </body>
        </html>
        """;
}
