using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace LocalAiServer.Services;

/// <summary>
/// Runs a self-training drill through a single lazy <see cref="ChatController"/>,
/// the same chat path a user would take, with self-training auto-approval on.
/// </summary>
public sealed class SelfTrainingExecutor
{
    private readonly SettingsService _settings;
    private readonly EngineServerManager _server;
    private readonly TrainingStore? _store;
    private readonly Func<string>? _modelNameForChat;
    private readonly Action<string>? _log;
    private ChatController? _controller;

    public SelfTrainingExecutor(
        SettingsService settings,
        EngineServerManager server,
        TrainingStore? store,
        Func<string>? modelNameForChat = null,
        Action<string>? log = null)
    {
        _settings = settings;
        _server = server;
        _store = store;
        _modelNameForChat = modelNameForChat;
        _log = log;
    }

    internal ChatController? Controller => _controller;

    private ChatController GetOrCreateController()
    {
        if (_controller is not null) return _controller;

        var controller = new ChatController(
            _settings,
            _server,
            new ResourceStore(),
            _modelNameForChat ?? (() => "local"),
            () => null,
            line => _log?.Invoke(line),
            _store);
        controller.SelfTrainingAutoApprove = true;
        _controller = controller;
        return controller;
    }

    public async Task<bool> RunDrillAsync(TrainingDrill drill, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var controller = GetOrCreateController();
            if (controller.IsStreaming) return false;

            controller.Clear();
            controller.DraftText = drill.BuildRequest();
            using var reg = cancellationToken.Register(() => controller.Stop());
            await controller.SendAsync();

            var ok = controller.LastTaskSucceeded == true;
            _log?.Invoke($"[app] self-training: executor drill {drill.Id} outcome {(controller.LastTaskSucceeded?.ToString() ?? "none")}");
            return ok;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[app] self-training: executor drill {drill.Id} error: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        if (_controller is null) return;
        _controller.Stop();
    }
}
