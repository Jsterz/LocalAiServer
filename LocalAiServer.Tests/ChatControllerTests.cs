using System;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for cancellation propagation through
/// <see cref="ChatController.ExecuteToolAsync"/>: a Stop must surface as an
/// OperationCanceledException instead of being converted into a tool result
/// whose text starts with "Error:". Only a pre-cancelled token is used, so no
/// tool (and no live network or desktop action) ever runs.
/// </summary>
public sealed class ChatControllerTests
{
    private static ChatController CreateController(EngineServerManager server) =>
        new(
            new SettingsService(),
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });

    [Fact]
    public async Task MouseMove_MissingViewId_IsRefusedWithoutConfirmation()
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        var call = new ToolCall("call-1", "mouse_move", "{\"x\":10,\"y\":20}");

        var result = await controller.ExecuteToolAsync(call, CancellationToken.None);

        Assert.Contains("view_id", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no screenshot/action view", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(true, result.Dispatched);
    }

    [Theory]
    [InlineData("web_search", "{\"query\":\"test\"}")]
    [InlineData("web_fetch", "{\"url\":\"https://example.com\"}")]
    [InlineData("system_info", "{}")]
    [InlineData("download_file", "{\"url\":\"https://example.com/file.bin\",\"destination\":\"file.bin\"}")]
    public async Task ExecuteToolAsync_PreCancelledToken_ThrowsInsteadOfReturningErrorText(
        string toolName, string arguments)
    {
        using var server = new EngineServerManager();
        var controller = CreateController(server);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var call = new ToolCall("call-1", toolName, arguments);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.ExecuteToolAsync(call, cts.Token));
    }
}
