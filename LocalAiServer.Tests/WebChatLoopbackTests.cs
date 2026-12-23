using System;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Network chat is always LAN-accessible and HTTPS is on by default. The old
/// loopback-only setting is retained only for JSON compatibility and is ignored
/// by the listener; it never restricts binding to 127.0.0.1.
/// </summary>
public sealed class WebChatLoopbackTests
{
    private static AppSettings LocalSettings(params int[] webPorts) => new()
    {
        AiSource = "Local",
        Port = GetFreePortOtherThan(webPorts),
        // Keep these listener tests HTTP/no-certificate; HTTPS default is covered separately.
        WebChatUseHttps = false
    };

    private static WebChatServer CreateServer(AppSettings settings, Action<string>? log = null) =>
        new(
            settingsProvider: () => settings,
            stateProvider: () => ServerState.Stopped,
            chatTargetProvider: () => new ChatTarget("http://127.0.0.1:0/v1", null, "local", false, "Local"),
            resources: new ResourceStore(),
            log: log ?? (_ => { }));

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

    private static int GetFreePortOtherThan(params int[] excluded)
    {
        while (true)
        {
            var port = GetFreePort();
            if (Array.IndexOf(excluded, port) < 0) return port;
        }
    }

    private static void AssertPortIsFree(int port)
    {
        var probe = new TcpListener(IPAddress.Any, port);
        try
        {
            probe.Start();
        }
        catch (SocketException ex)
        {
            Assert.Fail($"Port {port} should be free: {ex.Message}");
        }
        finally
        {
            try { probe.Stop(); } catch { }
        }
    }

    [Fact]
    public void GetBindAddress_AlwaysBindsAllInterfaces()
    {
        Assert.Equal(IPAddress.Any, WebChatServer.GetBindAddress());
        Assert.Equal(IPAddress.Any, WebChatServer.GetBindAddress(true));
    }

    [Fact]
    public void WebChatLoopbackOnly_SettingIsIgnored_ListenerStillBindsAllInterfaces()
    {
        var port = GetFreePort();
        var settings = LocalSettings(port);
        settings.WebChatLoopbackOnly = true;
        using var server = CreateServer(settings);

        Assert.True(server.TryStart(port, out var error));
        Assert.Equal("", error);
        Assert.True(server.IsRunning);
        Assert.NotEqual("127.0.0.1", server.LanAddress);

        // Something else cannot bind 0.0.0.0:<port>: all interfaces are held.
        var rival = new TcpListener(IPAddress.Any, port);
        var held = false;
        try
        {
            rival.Start();
        }
        catch (SocketException)
        {
            held = true;
        }
        finally
        {
            try { rival.Stop(); } catch { }
        }
        Assert.True(held, "Network chat should bind all interfaces even when the legacy loopback setting is true.");

        server.Stop();
        Assert.False(server.IsRunning);
        AssertPortIsFree(port);
    }

    [Fact]
    public void LegacySettingsFile_ParsesWithoutBreaking()
    {
        const string existingJson =
            """
            {
              "WebChatEnabled": true,
              "WebChatPort": 8081,
              "WebChatUseHttps": false,
              "WebChatLoopbackOnly": true
            }
            """;

        var loaded = JsonSerializer.Deserialize<AppSettings>(
            existingJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(loaded);
        Assert.True(loaded.WebChatEnabled);
        Assert.Equal(8081, loaded.WebChatPort);
    }
}
