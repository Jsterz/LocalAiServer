using System;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Loopback-only network chat (backend). AppSettings.WebChatLoopbackOnly defaults
/// to false and stays false for JSON saved before the property existed, so the
/// existing LAN behavior and existing settings files are backwards compatible.
/// The pure bind-address selection maps the mode to 127.0.0.1 or all interfaces.
/// A real loopback-only TryStart binds a free ephemeral port, reports
/// http://127.0.0.1:&lt;port&gt; while holding only the loopback address (a second
/// loopback address on the same port stays free), and Stop releases everything
/// without mutating the persisted setting. A bind-mode change while running
/// restarts the listener instead of hitting the already-running no-op.
///
/// HTTPS is off in every case (no certificate is ever created) and no
/// connection leaves this machine.
/// </summary>
public sealed class WebChatLoopbackTests
{
    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>Local-mode settings whose engine port never collides with <paramref name="webPorts"/>.</summary>
    private static AppSettings LocalSettings(params int[] webPorts) => new()
    {
        AiSource = "Local",
        Port = GetFreePortOtherThan(webPorts)
    };

    private static WebChatServer CreateServer(AppSettings settings, Action<string>? log = null) =>
        new(
            settingsProvider: () => settings,
            stateProvider: () => ServerState.Stopped,
            chatTargetProvider: () => new ChatTarget("http://127.0.0.1:0/v1", null, "local", false, "Local"),
            resources: new ResourceStore(),
            log: log ?? (_ => { }));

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

    /// <summary>Proves nothing is listening on 127.0.0.1:<paramref name="port"/> anymore: a fresh loopback bind must succeed.</summary>
    private static void AssertLoopbackPortIsFree(int port)
    {
        var probe = new TcpListener(IPAddress.Loopback, port);
        try
        {
            probe.Start();
        }
        catch (SocketException ex)
        {
            Assert.Fail($"Loopback port {port} should be free but is still occupied: {ex.Message}.");
        }
        finally
        {
            try { probe.Stop(); } catch { /* never started */ }
        }
    }

    /// <summary>
    /// Proves the listener on <paramref name="port"/> holds the loopback address
    /// only: a second loopback address (127.0.0.2) can still bind the same port,
    /// which is impossible while a listener holds all interfaces.
    /// </summary>
    private static void AssertSecondLoopbackAddressIsFree(int port)
    {
        var probe = new TcpListener(IPAddress.Parse("127.0.0.2"), port);
        try
        {
            probe.Start();
        }
        catch (SocketException ex)
        {
            Assert.Fail($"127.0.0.2:{port} should stay free in loopback-only mode but is occupied: {ex.Message}.");
        }
        finally
        {
            try { probe.Stop(); } catch { /* never started */ }
        }
    }

    // ---------------------------------------------------------------------
    // The setting defaults to false and existing JSON stays LAN
    // ---------------------------------------------------------------------

    [Fact]
    public void WebChatLoopbackOnly_DefaultsToFalse()
    {
        Assert.False(new AppSettings().WebChatLoopbackOnly);
    }

    [Fact]
    public void WebChatLoopbackOnly_MissingFromExistingJson_LoadsAsFalse()
    {
        // A settings file saved before the property existed (no
        // WebChatLoopbackOnly key) keeps the LAN behavior, exactly like the
        // load path in SettingsService (case-insensitive System.Text.Json).
        const string existingJson =
            """
            {
              "WebChatEnabled": true,
              "WebChatPort": 8081,
              "WebChatUseHttps": false
            }
            """;

        var loaded = JsonSerializer.Deserialize<AppSettings>(
            existingJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(loaded);
        Assert.False(loaded.WebChatLoopbackOnly);
    }

    [Fact]
    public void WebChatLoopbackOnly_TrueRoundTripsThroughJson()
    {
        var settings = new AppSettings { WebChatLoopbackOnly = true };

        var roundTripped = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(settings),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(roundTripped);
        Assert.True(roundTripped.WebChatLoopbackOnly);
    }

    // ---------------------------------------------------------------------
    // Pure bind-address selection
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetBindAddress_MapsModeToLoopbackOrAny(bool loopbackOnly)
    {
        Assert.Equal(
            loopbackOnly ? IPAddress.Loopback : IPAddress.Any,
            WebChatServer.GetBindAddress(loopbackOnly));
    }

    // ---------------------------------------------------------------------
    // A real loopback-only start reports 127.0.0.1 and stops cleanly
    // ---------------------------------------------------------------------

    [Fact]
    public void TryStart_LoopbackOnly_ReportsLoopbackUrlAndStopsCleanly()
    {
        var port = GetFreePort();
        var settings = LocalSettings(port);
        settings.WebChatLoopbackOnly = true;
        using var server = CreateServer(settings);

        Assert.True(server.TryStart(port, out var error));
        Assert.Equal("", error);
        Assert.True(server.IsRunning);
        Assert.Equal(port, server.Port);

        // Loopback mode reports the loopback address instead of the LAN IP;
        // URL scheme and port formatting are unchanged.
        Assert.Equal("127.0.0.1", server.LanAddress);
        Assert.Equal($"http://127.0.0.1:{port}", server.Url);

        // The listener really holds 127.0.0.1 only (not all interfaces).
        AssertSecondLoopbackAddressIsFree(port);

        server.Stop();

        // Stop reset the runtime bind state...
        Assert.False(server.IsRunning);
        Assert.Equal(0, server.Port);
        Assert.Null(server.LanAddress);
        Assert.Null(server.Url);

        // ...without mutating the persisted setting.
        Assert.True(settings.WebChatLoopbackOnly);

        // The listener was released, not abandoned.
        AssertLoopbackPortIsFree(port);
    }

    // ---------------------------------------------------------------------
    // The already-running no-op includes the bind mode
    // ---------------------------------------------------------------------

    [Fact]
    public void TryStart_BindModeChangeWhileRunning_RestartsInsteadOfNoOp()
    {
        var port = GetFreePort();
        var settings = LocalSettings(port);
        settings.WebChatLoopbackOnly = true;
        var logCalls = 0;
        using var server = CreateServer(settings, log: _ => logCalls++);

        // Running loopback-only.
        Assert.True(server.TryStart(port, out _));
        Assert.Equal(1, logCalls);

        // Same port, same mode: a true no-op, no Stop/rebind.
        Assert.True(server.TryStart(port, out var sameError));
        Assert.Equal("", sameError);
        Assert.True(server.IsRunning);
        Assert.Equal(port, server.Port);
        Assert.Equal("127.0.0.1", server.LanAddress);
        Assert.Equal(1, logCalls);

        // Changing the mode through Settings (same port) must restart the
        // listener just like an HTTPS or port change.
        settings.WebChatLoopbackOnly = false;
        Assert.True(server.TryStart(port, out var error));
        Assert.Equal("", error);
        Assert.Equal(2, logCalls); // stopped and rebound
        Assert.True(server.IsRunning);
        Assert.Equal(port, server.Port);
    }
}
