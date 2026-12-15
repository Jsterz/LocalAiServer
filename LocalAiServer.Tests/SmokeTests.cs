using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Smoke tests: prove the project reference to the app and xunit test discovery work end to end.
/// </summary>
public sealed class SmokeTests
{
    [Fact]
    public void ChatTarget_LocalTarget_BuildsChatCompletionsUrl()
    {
        var target = new ChatTarget("http://127.0.0.1:8080/v1", null, "local", false, "Local");

        Assert.Equal("http://127.0.0.1:8080/v1/chat/completions", target.ChatUrl);
    }
}
