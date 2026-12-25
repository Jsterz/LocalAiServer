using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class ExternalApiServerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RouteDisabledReason_GatesApiAndWebChatIndependently(bool webChat, bool externalApi)
    {
        var settings = new AppSettings
        {
            WebChatEnabled = webChat,
            ExternalApiEnabled = externalApi
        };

        foreach (var path in new[] { "/v1/models", "/v1/chat/completions", "/V1/Models" })
        {
            Assert.Equal(
                externalApi ? null : "External API is disabled.",
                WebChatServer.RouteDisabledReason(settings, path));
        }

        foreach (var path in new[] { "/", "/index.html", "/api/status", "/api/chat", "/API/Chat" })
        {
            Assert.Equal(
                webChat ? null : "Network chat is disabled.",
                WebChatServer.RouteDisabledReason(settings, path));
        }
    }

    [Fact]
    public void RouteDisabledReason_SharedRoutesAreNeverGated()
    {
        var settings = new AppSettings
        {
            WebChatEnabled = false,
            ExternalApiEnabled = false
        };

        foreach (var path in new[] { "/ca.cer", "/local-ca.cer", "/health", "/unknown", "/OPTIONS", "OPTIONS" })
        {
            Assert.Null(WebChatServer.RouteDisabledReason(settings, path));
        }
    }

    [Fact]
    public void ExternalApiEnabled_DefaultsTrue()
    {
        Assert.True(new AppSettings().ExternalApiEnabled);
    }

    [Fact]
    public async Task WriteFinalChunkAsync_WritesTerminatingChunk()
    {
        using var stream = new MemoryStream();

        await WebChatServer.WriteFinalChunkAsync(stream);

        Assert.Equal("0\r\n\r\n", Encoding.ASCII.GetString(stream.ToArray()));
    }
}
