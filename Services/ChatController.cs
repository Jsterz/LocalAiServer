using System;
using System.Collections.Generic;
using System.Globalization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Speech.Synthesis;
using System.Windows;
using System.Windows.Media.Imaging;
using LocalAiServer.Models;
using Harness = LocalAiServer.Services.Harness;

namespace LocalAiServer.Services;

/// <summary>
/// Shared chat state and logic for the main window and the quick-chat popup.
/// Both views bind to the same <see cref="Messages"/>/<see cref="Attachments"/>/
/// <see cref="DraftText"/> instances, so the two windows are exact mirrors:
/// sending from either one shows up live in the other.
/// </summary>
public sealed class ChatController : INotifyPropertyChanged
{
    private const long MaxImageBytes = 25 * 1024 * 1024;

    // Chat retention caps: oldest bubbles are dropped automatically past these limits
    // so the (non-virtualized) message list cannot grow without bound. The message-count
    // cap is the live ChatHistoryMessageLimit setting (20-500, default 120 - see
    // AppSettings), while the text/image caps stay fixed here. Each kept image
    // counts as ImageHistoryChars of text (vision cost is far above plain text), and no
    // more than MaxChatImages data URIs stay alive across the whole log.
    private const int MaxChatTextChars = 500_000;
    private const int MaxChatImages = 12;

    // What one kept image costs when the retention caps are computed (vision is far more
    // expensive than plain text).
    private const int ImageHistoryChars = 1500;

    // Below this much free physical RAM a new request is very likely to hit the
    // engine's own memory guard, so refuse it early with a clear explanation
    // (the draft is kept, nothing is sent). Agent tasks hold screenshots and tool
    // output on top of the model, so this is above the 512 MiB the engine itself wants.
    private const ulong MinFreeRamBytes = 1UL * 1024 * 1024 * 1024;

    private static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"];

    private static readonly string[] TextExtensions =
        [".txt", ".md", ".json", ".cs", ".log", ".xml", ".yaml", ".yml", ".csv", ".ini"];

    private readonly SettingsService _settingsService;
    private readonly EngineServerManager _server;
    private readonly ResourceStore _resources;
    private readonly Harness.IChatModelClient _chat;
    private readonly ChatClient _chatClient;
    private readonly Harness.PolicyGate _policyGate = new();
    private readonly Harness.IArtifactStore _artifactStore;
    private TrainingStore? _trainingStore;

    public void SetTrainingStore(TrainingStore? store) => _trainingStore = store;
    private readonly Func<string> _modelNameForChat;
    private readonly Func<Window?> _ownerProvider;
    private readonly Action<string> _log;
    private readonly Func<string>? _systemLogExportProvider;

    private CancellationTokenSource? _streamCts;
    private string _draftText = "";
    private string _subtitle = "Begin service to start chatting.";
    private bool _isStreaming;
    private bool _isServerRunning;
    private ServerState _serverState = ServerState.Stopped;

    // Session approval for one agent task (one reply): once the user approves the
    // first action tool, the rest of that reply's actions run without asking again,
    // until the task finishes or the agent no-progress timeout stops it. Reset in SendAsync.
    private bool _agentActionsApproved;

    // No-progress deadline for the reply being generated (null when no limit is
    // set): created per send just before streaming starts, disposed when it ends.
    // ChatClient reports progress on it (plan step advanced / action succeeded);
    // ChatView reads it for the countdown above the composer.
    private AgentDeadlineTracker? _agentDeadline;

    // Live agent plan (set_plan/update_plan) for the reply being generated. Rendered
    // into the assistant bubble's Activity line. Displayed live, not stored as history:
    // a carried plan restored into the current reply is rendered again, and BuildHistory
    // may prepend that Activity to the assistant turn (a failed task closes its task
    // context and keeps its one-shot continuation summary, carried plan and compact result).
    private ChatMessage? _currentAssistant;
    private string _planGoal = "";
    private readonly List<string> _planSteps = [];
    private readonly Dictionary<int, string> _planStatuses = [];
    private readonly Dictionary<int, string> _planNotes = [];

    // True when the running reply touched the plan (set_plan/update_plan). Only a plan
    // this reply touched can count as "unfinished", so a carried plan from an earlier
    // attempt never makes a fresh answer look incomplete (see HasUnfinishedTouchedPlan).
    private bool _planTouchedThisReply;

    // One-shot retry state of a failed/incomplete agent task: an explicit continuation
    // (for example "continue") carries a compact summary of the attempt plus its plan
    // checklist exactly once. Any other message automatically ends that task and drops
    // this state so no stale goal, plan or summary leaks into the new request.
    // See BuildContinuationSummary / PrepareContinuationForSend / SendAsync.
    private const int MaxContinuationSummaryChars = 1600;
    private string? _continuationSummary;
    private PlanCarry? _carriedPlan;

    /// <summary>Plan state of a failed attempt, restored into an explicit continuation reply.</summary>
    internal sealed record PlanCarry(
        string Goal,
        List<string> Steps,
        Dictionary<int, string> Statuses,
        Dictionary<int, string> Notes);

    /// <summary>Whether a failed/paused task placed a one-shot continuation summary or plan.</summary>
    internal bool HasContinuationState => _continuationSummary is not null || _carriedPlan is not null || HasActiveCandidateLoop();

    /// <summary>Current one-shot continuation summary (diagnostics/tests).</summary>
    internal string? ContinuationSummary => _continuationSummary;

    /// <summary>Current carried plan (diagnostics/tests).</summary>
    internal PlanCarry? CarriedPlan => _carriedPlan;

    /// <summary>Stores the continuation state of a failed/paused task for an explicit resume.</summary>
    internal void RememberContinuation(string? summary, PlanCarry? plan)
    {
        _continuationSummary = summary;
        _carriedPlan = plan;
    }

    /// <summary>
    /// Decides what happens to a failed/paused task when the next message arrives. An
    /// explicit continuation ("continue", "try again", ...) keeps the one-shot summary,
    /// carried plan and task tab. Any other message ends that task automatically: its
    /// continuation summary and carried plan are cleared so the fresh request cannot show
    /// remnants of the old goal, plan checklist or reply.
    /// </summary>
    internal bool PrepareContinuationForSend(string text)
    {
        if (!LooksLikeContinuation(text))
        {
            _continuationSummary = null;
            _carriedPlan = null;
            return false;
        }

        return _continuationSummary is not null || _carriedPlan is not null || HasActiveCandidateLoop();
    }

    /// <summary>True while the task's candidate loop still has an active candidate to work on.</summary>
    private static bool HasActiveCandidateLoop() =>
        PcTools.HasTaskCandidates && PcTools.GetActiveTaskCandidate() is not null;

    private void ResetTaskTrainingEvidence()
    {
        _taskVerifiedActionCount = 0;
        _taskFinalVerificationPassed = false;
        _taskVerificationSignals.Clear();
        _taskActionTrace.Clear();
        _taskHost = "";
        _taskApp = "";
    }

    /// <summary>Retrieves at most one primary skill plus 1-2 reflections for the request text.</summary>
    internal TrainingInjection RetrieveTrainingContext(string userText) =>
        TrainingIntegration.RetrieveForRequest(_trainingStore, userText, _log);

    private TrainingTaskEvidence SnapshotTrainingEvidence(
        string userText, bool hardFailed, bool incompleteTask, bool wasStopped, string failureReason, ChatMessage assistant)
    {
        return new TrainingTaskEvidence
        {
            UserText = userText,
            Goal = _planGoal,
            Host = _taskHost,
            App = _taskApp,
            UsedTools = _replyUsedTools,
            HardFailed = hardFailed,
            IncompleteTask = incompleteTask,
            WasStopped = wasStopped,
            EngineError = assistant.IsError,
            DeadlinePassed = _agentDeadline is { HasLimit: true } && _agentDeadline.IsPastDeadline,
            FailureReason = failureReason ?? "",
            AssistantText = assistant.Text,
            PlanSteps = new List<string>(_planSteps),
            PlanStatuses = new Dictionary<int, string>(_planStatuses),
            PlanNotes = new Dictionary<int, string>(_planNotes),
            VerifiedActionCount = _taskVerifiedActionCount,
            FinalVerificationPassed = _taskFinalVerificationPassed,
            VerificationSignals = new List<string>(_taskVerificationSignals),
            ActionTrace = new List<TrainingActionTraceStep>(_taskActionTrace)
        };
    }

    // Region/monitor of the most recent screenshot (screenshot tool, or one attached
    // to a wait/click/scroll result) in the current reply. click_at/scroll_at/wait
    // calls that omit their region inherit it instead of defaulting to the primary
    // monitor, so coordinates aimed from a monitor-2 screenshot cannot land on primary.
    private string? _lastScreenshotRegion;
    private AppMonitorSnapshot? _lastAppMonitor;

    // Task epoch: advanced when a tool task ends or the chat is cleared. It drives
    // old image-data release and bookkeeping; ordinary conversation is carried across
    // epochs, while task bubbles are excluded and replaced by a compact result record.
    // Plain conversation keeps a rolling trimmed history so follow-ups work.
    private int _epoch;
    private bool _replyUsedTools;
    private int _streamTextLength;
    private int _lastToolBoundary;
    private bool _hasToolBoundary;

    internal bool HasToolBoundaryForTest => _hasToolBoundary;
    internal int TaskVerifiedActionCountForTest => _taskVerifiedActionCount;
    internal bool TaskFinalVerificationPassedForTest => _taskFinalVerificationPassed;

    // Structured verification evidence captured for the current reply (training store).
    private int _taskVerifiedActionCount;
    private bool _taskFinalVerificationPassed;
    private readonly List<string> _taskVerificationSignals = [];
    private readonly List<TrainingActionTraceStep> _taskActionTrace = [];
    private string _taskHost = "";
    private string _taskApp = "";

    // Compact results of finished tool tasks (one per task; process steps and tool
    // transcripts are never stored). Bounded, sent ahead of the carried conversation by
    // BuildHistory, trimmed to the history budget, and wiped by Clear().
    private const int MaxRememberedTasks = 50;
    private const int MaxTaskGoalChars = 200;
    private const int MaxTaskReplyChars = 500;
    private readonly List<string> _rememberedTasks = [];

    // Desktop text-to-speech (Speak replies). The synthesizer is created on the
    // speech task's thread; CancelSpeech reaches it via this field.
    private volatile SpeechSynthesizer? _activeSynthesizer;

    public ChatController(
        SettingsService settingsService,
        EngineServerManager server,
        ResourceStore resources,
        Func<string> modelNameForChat,
        Func<Window?> ownerProvider,
        Action<string> log,
        TrainingStore? trainingStore = null,
        Func<string>? systemLogExportProvider = null)
    {
        _settingsService = settingsService;
        _server = server;
        _resources = resources;
        _chatClient = new ChatClient(resources);
        _chat = _chatClient;
        _chatClient.ToolDispatcher = DispatchBridgeToolAsync;
        _artifactStore = new Harness.ArtifactStore(_settingsService.Settings.ArtifactsFolder);
        _trainingStore = trainingStore;
        _modelNameForChat = modelNameForChat;
        _ownerProvider = ownerProvider;
        _log = log;
        _systemLogExportProvider = systemLogExportProvider;

        _serverState = _server.State;
        _isServerRunning = _serverState == ServerState.Running;
        _server.StateChanged += (_, state) => SetServerState(state);

        // ESC/ENTER while the input lock is active interrupt the running task.
        InputLock.InterruptRequested += () => _streamCts?.Cancel();
    }

    public ObservableCollection<ChatMessage> Messages { get; } = new();

    public ObservableCollection<PendingImage> Attachments { get; } = new();

    /// <summary>Shared composer text: typing in either window mirrors into the other.</summary>
    public string DraftText
    {
        get => _draftText;
        set
        {
            if (_draftText == value) return;
            _draftText = value;
            OnPropertyChanged(nameof(DraftText));
        }
    }

    /// <summary>Chat header subtitle (the shared state message: begin/starting/ready), set by the main window.</summary>
    public string Subtitle
    {
        get => _subtitle;
        set
        {
            if (_subtitle == value) return;
            _subtitle = value;
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>True only while the server is actually running (not starting/stopped/failed).</summary>
    public bool IsServerRunning
    {
        get => _isServerRunning;
        private set
        {
            if (_isServerRunning == value) return;
            _isServerRunning = value;
            OnPropertyChanged(nameof(IsServerRunning));
            OnPropertyChanged(nameof(IsChatAvailable));
        }
    }

    /// <summary>Current local engine state (Stopped/Starting/Running/Failed); unused in remote mode.</summary>
    public ServerState ServerState => _serverState;

    /// <summary>True while the local server is starting (model loading); chat is not available yet.</summary>
    public bool IsServerStarting => _serverState == ServerState.Starting;

    private void SetServerState(ServerState state)
    {
        if (_serverState == state) return;
        _serverState = state;
        IsServerRunning = state == ServerState.Running;
        OnPropertyChanged(nameof(ServerState));
        OnPropertyChanged(nameof(IsServerStarting));
    }

    /// <summary>True when the AI source is the remote API (no local engine needed to chat).</summary>
    public bool IsRemoteMode => _settingsService.Settings.IsRemoteMode;

    /// <summary>Chat can be sent: remote mode is always available; local mode needs the server running.</summary>
    public bool IsChatAvailable => IsRemoteMode || _isServerRunning;

    /// <summary>Read desktop assistant replies aloud when a reply finishes.</summary>
    public bool SpeakReplies
    {
        get => _settingsService.Settings.SpeakReplies;
        set
        {
            if (SpeakReplies == value) return;
            _settingsService.Settings.SpeakReplies = value;
            _settingsService.Save();
            OnPropertyChanged(nameof(SpeakReplies));
            if (!value) CancelSpeech();
        }
    }

    /// <summary>Run agent actions without Allow/Deny confirmations (Settings → General). Read live; off by default.</summary>
    public bool BypassToolConfirmations => _settingsService.Settings.BypassToolConfirmations;

    /// <summary>When set (self-training mode), non-destructive actions auto-approve and destructive/always-ask ones are refused.</summary>
    internal bool SelfTrainingAutoApprove { get; set; }

    /// <summary>Outcome of the last tool-using task reply (true only for verified success); null otherwise or for non-tool replies.</summary>
    internal bool? LastTaskSucceeded { get; private set; }

    private static readonly string[] SelfTrainingRefusedActions = { "Run command", "Delete file", "Lock workstation", "Delete reminder", "Move window", "Set window state", "Set volume", "Set mute", "Media control", "Video fullscreen" };

    /// <summary>Re-raises availability properties after the AI source / remote profile changes in Settings.</summary>
    public void RefreshAvailability()
    {
        OnPropertyChanged(nameof(IsRemoteMode));
        OnPropertyChanged(nameof(IsChatAvailable));
        OnPropertyChanged(nameof(ServerState));
        OnPropertyChanged(nameof(IsServerStarting));
        OnPropertyChanged(nameof(SpeakReplies));
        OnPropertyChanged(nameof(BypassToolConfirmations));
    }

    public bool IsStreaming
    {
        get => _isStreaming;
        private set
        {
            if (_isStreaming == value) return;
            _isStreaming = value;
            OnPropertyChanged(nameof(IsStreaming));
        }
    }

    /// <summary>True while the running reply has a finite no-progress timeout (its countdown is shown in chat).</summary>
    public bool HasAgentDeadline => _agentDeadline is { HasLimit: true };

    /// <summary>Time left before the running task times out for lack of progress (zero when there is no deadline).</summary>
    public TimeSpan AgentDeadlineRemaining => _agentDeadline?.Remaining ?? TimeSpan.Zero;

    /// <summary>True while the no-progress timeout countdown is paused (for example while a confirmation dialog is open).</summary>
    public bool AgentDeadlinePaused => _agentDeadline?.IsPaused == true;

    /// <summary>Raised whenever a view should scroll its message list to the end.</summary>
    public event Action? ScrollRequested;

    /// <summary>Raised by the desktop chat window to handle /train status|start|stop.</summary>
    public event Action<string>? SelfTrainingCommand;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void RequestScroll() => ScrollRequested?.Invoke();

    // ---------------------------------------------------------------------
    // Sending / streaming
    // ---------------------------------------------------------------------

    public async Task SendAsync()
    {
        if (_streamCts is not null) return;

        // A new reply is a new task: action confirmations start fresh (the first
        // action of the reply asks again, whenever it happens), and only a plan this
        // reply touches can count as unfinished.
        _agentActionsApproved = false;
        _replyUsedTools = false;
        _planTouchedThisReply = false;
        ResetTaskTrainingEvidence();
        LastTaskSucceeded = null;

        var text = DraftText.Trim();
        if (text.Length == 0 && Attachments.Count == 0) return;

        // Slash commands run locally (no model call) and work even when the engine is stopped.
        if (ChatCommands.TryParse(text, out _, out _))
        {
            await HandleSlashCommandAsync(text);
            return;
        }

        var unavailable = ChatTargetResolver.UnavailableReason(
            _settingsService.Settings, _server.State == ServerState.Running);
        if (unavailable is not null)
        {
            AddSystemMessage(unavailable);
            return;
        }

        // Local engine only: refuse outright when free RAM is critically low instead of
        // letting the engine's guard kill the request mid-task. Remote mode runs in the
        // cloud, so this PC's RAM does not gate it.
        if (!_settingsService.Settings.IsRemoteMode && TryGetFreeRamBytes(out var freeRam) && freeRam < MinFreeRamBytes)
        {
            AddSystemMessage(
                $"Not enough free RAM to start this task ({freeRam / (1024 * 1024):N0} MiB free). " +
                "Close some other programs (a fullscreen video/browser uses a lot), then send again - " +
                "your draft is kept. Clearing the chat (Clear button) also drops this app's remembered context.");
            return;
        }

        CancelSpeech();

        // A new request gets its own dedicated browser tab; only an explicit resume/retry
        // of a paused/failed task keeps the tab it was already working in. Any other
        // message ends that task: its stale summary/plan are dropped here so they cannot
        // leak into this reply.
        var resumePreviousTask = PrepareContinuationForSend(text);
        PcTools.BeginAgentTask(continuing: resumePreviousTask);
        PcTools.NoteTaskObservedText(text);

        // Epoch at send time: if Clear() runs while this reply is ending, the epoch moves
        // and the finally must not add a remembered task outcome back after Clear wiped it.
        var sendEpoch = _epoch;

        var userMessage = new ChatMessage(ChatRole.User, text, _epoch);
        foreach (var attachment in Attachments.ToList())
        {
            userMessage.Images.Add(new ChatImage(attachment.DataUri, attachment.Thumbnail));
        }

        Messages.Add(userMessage);

        DraftText = "";
        Attachments.Clear();

        var assistant = new ChatMessage(ChatRole.Assistant, "", _epoch, isThinking: true);
        _currentAssistant = assistant;

        // A carried plan (the failed attempt this reply explicitly continues) is restored
        // so the checklist and the plan-incomplete nudge work on the real plan; otherwise
        // the plan starts empty.
        if (resumePreviousTask && _carriedPlan is { } carried)
        {
            _planGoal = carried.Goal;
            _planSteps.Clear();
            _planSteps.AddRange(carried.Steps);
            _planStatuses.Clear();
            foreach (var (step, status) in carried.Statuses) _planStatuses[step] = status;
            _planNotes.Clear();
            foreach (var (step, note) in carried.Notes) _planNotes[step] = note;
            _carriedPlan = null;
        }
        else
        {
            _carriedPlan = null;
            _planGoal = "";
            _planSteps.Clear();
            _planStatuses.Clear();
            _planNotes.Clear();
        }

        _lastScreenshotRegion = null;
        _lastAppMonitor = null;
        Messages.Add(assistant);
        RenderPlanActivity(); // no-op unless a carried plan was restored
        PruneOldMessages();
        RequestScroll();

        var cancellation = new CancellationTokenSource();
        _streamCts = cancellation;
        IsStreaming = true;

        var builder = new StringBuilder();
        _streamTextLength = 0;
        _lastToolBoundary = 0;
        _hasToolBoundary = false;

        // Why this reply failed, for the compact continuation summary (set in the catches;
        // inferred from the plan/deadline state otherwise).
        string? failureReason = null;

        // True when the engine rejected the request for context size (see the catch below).
        // Kept outside the catch so the finally can exclude even a plain (tool-free)
        // oversized message, which has no transcript worth resending.
        bool overflowed = false;

        // True when the user pressed Stop for this reply; kept so a stopped tool task is
        // remembered as stopped/paused rather than reported as succeeded.
        bool wasStopped = false;

        // True when ChatClient's loop circuit-breaker stopped this reply after a run of
        // failed/refused tool calls with no progress; treated as a hard failure so the
        // task keeps its continuation summary and is not reported as a success.
        bool stalled = false;

        try
        {
            var history = BuildHistory(assistant);

            var currentSettings = _settingsService.Settings;

            // Reference material first: make sure the Resources index is up to date, then
            // inject the excerpts most relevant to this conversation into the system prompt.
            await _resources.EnsureLoadedAsync(currentSettings.ResourcesFolder, _log);
            var resourceQuery = string.Join("\n", Messages
                .Where(m => !ReferenceEquals(m, assistant) && !m.IsError && !m.IsTaskBubble && !m.IsNotice)
                .TakeLast(4)
                .Select(m => m.Text));
            var resourceContext = await _resources.BuildPromptContextAsync(
                resourceQuery, Math.Clamp(EffectiveContextTokens() / 2, 1500, 8000), cancellation.Token);
            // The continuation summary is inserted after trimming and is not trimmed itself,
            // so reserve its tokens up front: the transcript is trimmed to the normal budget
            // minus the summary, and the prompt as sent still fits. Only an explicit
            // continuation carries it; an unrelated message never sees the old task's summary.
            var continuationSummary = resumePreviousTask ? _continuationSummary : null;
            var summaryReserve = string.IsNullOrEmpty(continuationSummary)
                ? 0
                : ChatClient.EstimateTurnTokens(continuationSummary.Length, 0);
            TrimHistory(history, summaryReserve);

            // A failed/paused attempt's compact summary rides on top of the trimmed history
            // for exactly one explicit continuation (so a retry knows what was tried without
            // resending the transcript). Inserted after trimming so it can never be dropped,
            // and consumed only once the request is actually under way (see below): an
            // exception during target resolution or the environment probe leaves it for
            // the next send.
            if (!string.IsNullOrEmpty(continuationSummary))
            {
                history.Insert(0, new ChatTurn("user", continuationSummary, new List<string>()));
            }

            LogContextSize(history, summaryReserve);

            var modelNameForChat = _modelNameForChat();
            var target = ChatTargetResolver.Resolve(currentSettings, _server.Port, modelNameForChat);
            // PC tools are always offered on desktop chat (local and remote alike);
            // confirmations still apply per tool.
            var includePcTools = true;
            var environmentContext = includePcTools
                ? await Task.Run(() => EnvironmentProbe.Summary(), cancellation.Token)
                : null;

            // No-progress deadline for this reply (none when the setting is 0):
            // starts now that generation is about to begin, and ChatClient resets
            // it whenever the task makes progress (a plan step changes status or
            // an action tool succeeds), so it bounds time without progress rather
            // than the task's total runtime.
            _agentDeadline = currentSettings.AgentTaskTimeLimitSeconds > 0
                ? new AgentDeadlineTracker(currentSettings.AgentTaskTimeLimitSeconds, cancellation.Token)
                : null;
            OnPropertyChanged(nameof(HasAgentDeadline));

            var trainingInjection = RetrieveTrainingContext(text);
            var trainingContext = TrainingIntegration.BuildInjectionContext(trainingInjection);

            var stream = _chat.StreamWithToolsAsync(
                target, history, currentSettings, (call, token) => ExecuteToolAsync(call, token), cancellation.Token,
                resourceContext: resourceContext, agentDeadline: _agentDeadline,
                includePcTools: includePcTools, environmentContext: environmentContext,
                contextTokens: EffectiveContextTokens(), planIncomplete: HasActionableTouchedPlan,
                log: _log, trainingContext: trainingContext);

            // The request is now under way: consume the one-shot summary. Doing this after
            // the stream is created (not right after inserting it) means an exception in
            // target resolution or the environment probe still leaves it for the next send.
            _continuationSummary = null;

            var lastPaint = System.Diagnostics.Stopwatch.StartNew();
            await foreach (var chunk in stream)
            {
                if (chunk.Length == 0) continue;
                builder.Append(NormalizeDashCharacters(chunk));
                _streamTextLength = builder.Length;
                if (lastPaint.ElapsedMilliseconds < 50) continue;   // ~20 fps max
                assistant.Text = FormatAssistantDisplay(builder.ToString());
                RequestScroll();
                lastPaint.Restart();
            }

            stalled = _chatClient.LastReplyStalled;

            // Final paint shows the full result (not the 2-sentence progress preview).
            assistant.Text = FormatAssistantFinalDisplay(builder.ToString());
            RequestScroll();

            if (builder.Length == 0)
            {
                assistant.Text = "(empty response)";
            }
            else if (SpeakReplies)
            {
                SpeakAssistantText(assistant.Text);
            }
        }
        catch (OperationCanceledException)
        {
            wasStopped = true;

            // Flush any coalesced tail that had not reached the 50 ms paint yet,
            // so stopping keeps everything received so far (as per-token publishing did).
            if (builder.Length > 0)
            {
                assistant.Text = FormatAssistantFinalDisplay(builder.ToString());
            }

            assistant.Text = string.IsNullOrEmpty(assistant.Text)
                ? "[generation stopped]"
                : assistant.Text + "\n\n[generation stopped]";
        }
        catch (Exception ex)
        {
            assistant.IsError = true;

            if (ChatClient.IsContextOverflowError(ex.Message))
            {
                // The per-round budget and compaction normally prevent this; reaching it
                // means even the tool-history-free prompt no longer fits (very small
                // context or configured values). Say what to do, keep the raw text in the log.
                _log("[app] context overflow: " + ex.Message);
                overflowed = true;
                failureReason = "context window exceeded";

                // Only an agent task leaves a continuation summary worth carrying; a plain
                // oversized message has no plan/status, so it is simply dropped and must be
                // shortened instead of promising a summary that does not exist.
                assistant.Text = _replyUsedTools
                    ? "The task outgrew the model's context window. I kept a compact summary: " +
                      "type a short instruction (for example \"continue\") and press Send, or press Clear " +
                      "for a fresh start. Raising Max context (or lowering Max tokens) in Settings gives " +
                      "the task more room."
                    : "That message was too large for the model's context window, so it was not sent. " +
                      "Shorten it (fewer images or less text) and press Send, or press Clear for a fresh start.";
            }
            else
            {
                failureReason = "engine error: " + FirstLine(ex.Message, 120);
                assistant.Text = "Error: " + ex.Message;
            }
        }
        finally
        {
            // Classify before the per-reply state is cleared. A HARD failure is an engine
            // error, the inactivity deadline passing, a loop circuit-breaker stop, or a plan
            // step this reply marked failed/blocked. A task that merely stopped while its
            // plan still had pending/in_progress steps (for example the model asked a
            // question) is NOT failed: its countdown still had time left, so it is reported
            // as paused and resumed from its compact summary instead.
            if (stalled && failureReason is null)
            {
                failureReason = "stuck in a loop: repeated failed or refused actions without progress";
            }
            var hardFailed = _replyUsedTools && (stalled || TaskFailedHard(assistant));
            var incompleteTask = _replyUsedTools && !hardFailed && (HasUnfinishedTouchedPlan() || HasActiveCandidateLoop());

            // Capture the retry state while the plan/deadline/status still exist: a
            // hard-failed or paused task carries a one-shot summary plus its plan into the
            // next epoch. Pure string work, no model call, and no await between classify
            // and capture.
            var failureSummaryReason = "";
            var carriedPlanDone = 0;
            var carriedPlanTotal = 0;
            if (hardFailed || incompleteTask)
            {
                failureSummaryReason = incompleteTask
                    ? "plan steps unfinished"
                    : failureReason ?? InferFailureReason();
                carriedPlanDone = _planStatuses.Values.Count(s => s == "done");
                carriedPlanTotal = _planSteps.Count;
                _carriedPlan = new PlanCarry(
                    _planGoal,
                    new List<string>(_planSteps),
                    new Dictionary<int, string>(_planStatuses),
                    new Dictionary<int, string>(_planNotes));
                RememberContinuation(BuildContinuationSummary(assistant, text, failureSummaryReason), _carriedPlan);
            }

            // One compact result record for this tool task, built while the plan/status
            // still exist. The task's own bubbles leave model history; ordinary chat stays.
            string? taskRecord = null;
            if (_replyUsedTools && _epoch == sendEpoch)
            {
                var outcome = hardFailed ? "failed"
                    : incompleteTask ? "paused"
                    : wasStopped ? "stopped"
                    : "succeeded";
                LastTaskSucceeded = outcome == "succeeded";
                taskRecord = BuildTaskOutcomeRecord(assistant, text, outcome);
                var (candDone, candTotal, candAttempts) = PcTools.GetTaskCandidateProgress();
                _log($"[app] task outcome: {outcome}; verified actions={_taskVerifiedActionCount}; final verification={(_taskFinalVerificationPassed ? "passed" : "not passed")}; plan={_planStatuses.Values.Count(s => s == "done")}/{_planSteps.Count}; candidates={candDone}/{candTotal}; candidate attempts={candAttempts}");
            }

            // Automatic training outcome recording from structured task evidence (plan
            // statuses, verified actions, URL/address checks, read-backs, settle result).
            // Hints only: the store learns from verified success and actionable failures.
            if (_trainingStore is not null && _replyUsedTools && _epoch == sendEpoch)
            {
                var evidence = SnapshotTrainingEvidence(
                    text, hardFailed, incompleteTask, wasStopped, failureReason ?? "", assistant);
                TrainingIntegration.RecordTaskOutcome(_trainingStore, evidence, _log);
            }

            ResetTaskTrainingEvidence();

            // A paused task gets a non-error info bubble instead of a red "failed" banner.
            // It is flagged IsNotice so BuildHistory never sends it to the model.
            if (incompleteTask)
            {
                AddInfoMessage(
                    "This task paused with steps unfinished. I kept a compact summary of the goal, plan and " +
                    "last action, so type \"continue\" to resume, or press Clear for a fresh start.");
            }

            _currentAssistant = null;
            _agentDeadline?.Dispose();
            _agentDeadline = null;
            OnPropertyChanged(nameof(HasAgentDeadline));

            // Restore any browser layout the task changed (e.g. the bookmarks sidebar) so the
            // browser ends in the state it had before the task started. Best-effort cleanup,
            // done before the reply is marked idle so a new request cannot race it.
            try
            {
                await PcTools.RestoreTaskLayoutAsync();
            }
            catch (Exception ex)
            {
                _log($"[app] task layout cleanup failed: {ex.Message}");
            }

            // Close the extra site tabs a browsing task left behind (one per failed candidate
            // site), keeping the final page open. Only tabs that appeared after the task tab
            // was adopted, on hosts the task itself visited, are touched; the user's existing
            // tabs and unrelated tabs stay.
            try
            {
                var closedTaskTabs = await PcTools.CloseLeftoverTaskTabsAsync(CancellationToken.None);
                if (closedTaskTabs > 0)
                {
                    _log($"[app] closed {closedTaskTabs} leftover task tab(s)");
                }
            }
            catch (Exception ex)
            {
                _log($"[app] leftover task tab cleanup failed: {ex.Message}");
            }

            _streamCts = null;
            cancellation.Dispose();
            IsStreaming = false;

            // Task bookkeeping is per-reply: drop it now (the plan checklist stays visible
            // as text on the finished bubble, and a failure kept its own copy above) so no
            // screenshot region/approval leaks into the next task.
            _agentActionsApproved = false;
            _planGoal = "";
            _planSteps.Clear();
            _planStatuses.Clear();
            _planNotes.Clear();
            _planTouchedThisReply = false;
            _lastScreenshotRegion = null;
            _lastAppMonitor = null;

            if (_replyUsedTools || overflowed)
            {
                // A tool task (finished or not) or an oversized turn the engine rejected:
                // its prompt/reply stay visible but are flagged off the model history. For a
                // tool task the compact result record above is remembered instead; a
                // failed/paused task still continues from _continuationSummary / _carriedPlan.
                userMessage.IsTaskBubble = true;
                assistant.IsTaskBubble = true;

                if (taskRecord is not null && _epoch == sendEpoch)
                {
                    AddRememberedTask(taskRecord);
                    _log($"[app] memory: task outcome kept ({taskRecord.Length} chars), " +
                         $"{_rememberedTasks.Count} record(s) retained");
                }

                _epoch++;

                // Old-epoch bubbles' base64 image data is no longer sent (only the newest
                // user turn keeps images), so release it right away. The thumbnails stay
                // (the bubble keeps showing and exporting its image count), only the heavy
                // data URI is dropped.
                foreach (var message in Messages)
                {
                    if (message.Epoch == _epoch) continue;
                    for (var i = 0; i < message.Images.Count; i++)
                    {
                        var image = message.Images[i];
                        if (image.DataUri.Length == 0) continue;
                        message.Images[i] = new ChatImage(string.Empty, image.Thumbnail);
                    }
                }

                ReleaseMemory();
            }

            if (hardFailed)
            {
                _log($"[app] task failed: compact summary kept ({failureSummaryReason}); task context closed");
                _log($"[app] continuation: {_continuationSummary?.Length ?? 0} chars, " +
                     $"plan {carriedPlanDone}/{carriedPlanTotal} done");

                // The assistant bubble already shows the error (engine error / overflow), so
                // only a task that stopped without an error bubble gets the banner - one red
                // bubble, never two. An error bubble that does not mention the summary yet
                // gets the follow-up appended instead.
                if (!assistant.IsError)
                {
                    AddSystemMessage(
                        "This task failed and was stopped. A compact summary of the goal, plan and last verified " +
                        "step was kept for an explicit retry: type \"continue\" (or \"try again\") to retry from it, " +
                        "or send a new request. Clear starts a fresh conversation.");
                }
                else if (!assistant.Text.Contains("summary", StringComparison.OrdinalIgnoreCase))
                {
                    assistant.Text +=
                        "\n\nI kept a compact summary of this attempt; type \"continue\" to retry from it, " +
                        "or send a new request.";
                }
            }
            else if (incompleteTask)
            {
                // Not a failure: no red banner. The info bubble above already explains how to
                // resume; only the log records that a summary was carried.
                _log("[app] task incomplete: compact summary kept (plan steps unfinished); task context closed");
                _log($"[app] continuation: {_continuationSummary?.Length ?? 0} chars, " +
                     $"plan {carriedPlanDone}/{carriedPlanTotal} done");
            }

            // The reply is over (text/streaming already hid the indicator in the
            // usual paths); make sure a finished bubble never keeps it.
            assistant.IsThinking = false;
            RequestScroll();
        }
    }

    // ---------------------------------------------------------------------
    // Slash commands (local, never sent to the model)
    // ---------------------------------------------------------------------

    private async Task HandleSlashCommandAsync(string text)
    {
        if (!ChatCommands.TryParse(text, out var rawName, out var args)) return;
        var command = ChatCommands.Resolve(rawName);

        // Command exchanges stay visible but are flagged IsNotice so BuildHistory never
        // sends them to the model. The command text is still cleared from the composer.
        Messages.Add(new ChatMessage(ChatRole.User, text, _epoch) { IsNotice = true });
        DraftText = "";
        PruneOldMessages();
        RequestScroll();

        if (command is null)
        {
            AddSystemMessage(ChatCommands.UnknownCommandText(rawName));
            return;
        }

        try
        {
            switch (command)
            {
                case "help":
                    AddInfoMessage(ChatCommands.HelpText(networkChat: false));
                    break;
                case "export":
                    ExportFromCommand(args);
                    break;
                case "clear":
                    Clear();
                    AddInfoMessage("Conversation cleared. Type /help for commands.");
                    break;
                case "status":
                    AddInfoMessage(BuildStatusSummary());
                    break;
                case "macros":
                    AddInfoMessage(ToolMacros.CatalogText());
                    break;
                case "macro":
                    await RunMacroFromCommandAsync(args);
                    break;
                case "train":
                {
                    var arg = (args ?? "").Trim().ToLowerInvariant();
                    if (arg is not ("" or "start" or "stop" or "status"))
                    {
                        AddSystemMessage("Usage: /train [status|start|stop]");
                        break;
                    }
                    if (SelfTrainingCommand is null)
                    {
                        AddInfoMessage("Self-training is only available in the desktop chat window.");
                        break;
                    }
                    var normalized = arg.Length == 0 ? "status" : arg;
                    _log($"[app] command /train {normalized}");
                    SelfTrainingCommand(normalized);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _log($"[app] command /{command} failed: {ex.Message}");
            AddSystemMessage($"/{command} failed: {ex.Message}");
        }
    }

    private void ExportFromCommand(string args)
    {
        var mode = (args ?? "").Trim().ToLowerInvariant();
        var doChat = mode is "" or "chat" or "conversation";
        var doServer = mode is "log" or "server" or "system" or "serverlog";
        var doAll = mode == "all";
        if (!doChat && !doServer && !doAll)
        {
            AddSystemMessage("Usage: /export [chat|log|all] — for example /export chat or /export log.");
            return;
        }

        var folder = ExportFolder;
        var exported = new List<string>();
        var errors = new List<string>();
        var now = DateTime.Now;

        if (doChat || doAll)
        {
            var chatBase = Path.GetFileNameWithoutExtension(LocalAiServer.AppInfo.ChatExportFileName);
            if (ChatCommands.TryWriteUniqueFile(folder, chatBase, ".txt", BuildExportText(), now, out var chatPath, out var chatError))
            {
                exported.Add("Chat log exported to: " + chatPath);
                _log($"[app] Exported chat log to {chatPath}");
            }
            else
            {
                errors.Add("chat log: " + chatError);
            }
        }

        if (doServer || doAll)
        {
            if (_systemLogExportProvider is null)
            {
                errors.Add("server log: not available in this view.");
            }
            else
            {
                var serverBase = Path.GetFileNameWithoutExtension(LocalAiServer.AppInfo.SystemLogExportFileName);
                var content = _systemLogExportProvider() ?? "";
                if (ChatCommands.TryWriteUniqueFile(folder, serverBase, ".log", content, now, out var serverPath, out var serverError))
                {
                    exported.Add("Server log exported to: " + serverPath);
                    _log($"[app] Exported server log to {serverPath}");
                }
                else
                {
                    errors.Add("server log: " + serverError);
                }
            }
        }

        if (errors.Count > 0) AddSystemMessage("Export failed: " + string.Join("; ", errors));
        if (exported.Count > 0) AddInfoMessage(string.Join("\n", exported));
    }

    private string BuildStatusSummary()
    {
        var settings = _settingsService.Settings;
        var builder = new StringBuilder();
        builder.AppendLine("Status");
        builder.AppendLine($"Chat log: Log {ChatLogFillPercent}% full ({Messages.Count} message(s))");
        builder.AppendLine("Log folder: " + ExportFolder);

        if (settings.IsRemoteMode)
        {
            var target = ChatTargetResolver.Resolve(settings, _server.Port, _modelNameForChat());
            var reason = ChatTargetResolver.UnavailableReason(settings, _server.State == ServerState.Running);
            builder.AppendLine("AI source: Remote API — " + target.ProviderName);
            builder.AppendLine("Model: " + (string.IsNullOrWhiteSpace(target.Model) ? "(none picked)" : target.Model));
            builder.AppendLine("Ready: " + (reason ?? "Yes"));
        }
        else
        {
            var descriptor = EngineCatalog.Get(settings.EngineKindValue);
            var model = _modelNameForChat();
            builder.AppendLine("AI source: Local engine — " + descriptor.DisplayName);
            builder.AppendLine("Server: " + _server.State + (_server.Port > 0 ? $" (port {_server.Port})" : ""));
            if (!string.IsNullOrWhiteSpace(_server.LastError)) builder.AppendLine("Last error: " + _server.LastError);
            builder.AppendLine("Model: " + (string.IsNullOrWhiteSpace(model) ? "(none selected)" : model));
            builder.AppendLine($"Context budget: {_server.EffectiveContextTokens(settings):N0} tokens " +
                               $"(Temp {settings.Temperature:0.#}, Max {(settings.MaxTokens < 0 ? "auto" : settings.MaxTokens.ToString("N0"))})");
        }

        var token = AppStatusService.LastTokensPerSecond;
        builder.AppendLine("Token: " + (token is { } rate && rate > 0 ? $"{rate:0.0} tok/s (last known)" : "not measured yet"));
        return builder.ToString().TrimEnd();
    }

    private async Task RunMacroFromCommandAsync(string args)
    {
        var trimmed = (args ?? "").Trim();
        if (trimmed.Length == 0)
        {
            AddSystemMessage("Usage: /macro <name> [json] — call /macros for the list. " +
                             "Example: /macro play_playlist {\"name\":\"anime\",\"site\":\"youtube\"}");
            return;
        }

        var jsonStart = trimmed.IndexOfAny(new[] { '{', '[' });
        string macroName;
        string argsJson;
        if (jsonStart >= 0)
        {
            macroName = trimmed[..jsonStart].Trim();
            argsJson = trimmed[jsonStart..].Trim();
        }
        else
        {
            var space = trimmed.IndexOf(' ');
            macroName = space < 0 ? trimmed : trimmed[..space].Trim();
            argsJson = space < 0 ? "" : trimmed[(space + 1)..].Trim();
        }

        if (macroName.Length == 0)
        {
            AddSystemMessage("Usage: /macro <name> [json] — call /macros for the list.");
            return;
        }

        var canonical = ToolMacros.TryGet(macroName, out var definition) ? definition.Name : "";
        // Never log the raw arguments (they may contain clipboard text or other user data).
        _log(canonical.Length > 0 ? $"[app] command /macro {canonical}" : "[app] command /macro (unknown macro)");
        PcTools.BeginAgentTask(continuing: false);

        var result = await RunMacroCoreAsync(
            macroName,
            argsJson,
            CreateMacroContext(),
            async (macro, parsedArgs) =>
            {
                if (!MacroNeedsConfirmation(macro)) return true;
                var detail = DescribeMacroAction(macro, parsedArgs);
                var approved = await ConfirmToolAsync("Run macro " + macro.Name, detail, alwaysAsk: MacroAlwaysAsks(macro));
                if (!approved) _log($"[app] macro {macro.Name}: denied");
                return approved;
            },
            _log,
            CancellationToken.None);

        if (ChatClient.IsErrorText(result.Text) || result.Text.StartsWith("Error:", StringComparison.Ordinal))
        {
            AddSystemMessage(result.Text);
        }
        else
        {
            AddInfoMessage(result.Text);
        }
    }

    public void Stop()
    {
        _streamCts?.Cancel();
        CancelSpeech();
    }

    /// <summary>Reads a finished reply aloud (desktop TTS); failures are logged, never shown as chat errors.</summary>
    private void SpeakAssistantText(string text)
    {
        var spoken = MessageTextConverter.ToPlainText(text).Trim();
        if (spoken.Length == 0) return;
        if (spoken.Length > 4000) spoken = spoken[..4000];
        CancelSpeech();
        _ = Task.Run(() => SpeakCoreAsync(spoken));
    }

    private async Task SpeakCoreAsync(string spoken)
    {
        SpeechSynthesizer? synthesizer = null;
        try
        {
            synthesizer = new SpeechSynthesizer { Volume = 100, Rate = 0 };
            _activeSynthesizer = synthesizer;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            synthesizer.SpeakCompleted += (_, _) => completed.TrySetResult();
            synthesizer.SpeakAsync(spoken);
            await completed.Task;
        }
        catch (Exception ex)
        {
            _log("[app] Speak replies failed (no speech voice available?): " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_activeSynthesizer, synthesizer)) _activeSynthesizer = null;
            synthesizer?.Dispose();
        }
    }

    private void CancelSpeech()
    {
        try { _activeSynthesizer?.SpeakAsyncCancelAll(); } catch { /* already finished */ }
    }

    /// <summary>
    /// Hard reset of the conversation: stops any running reply, clears the message log
    /// (which is also the exact history sent to the model on the next request), the
    /// composer draft, any attachments, and all per-task state (plan, screenshot
    /// region, approvals, deadline) - then compacts memory so the dropped strings,
    /// data URIs and thumbnails are actually released. Shared by both windows, so
    /// clearing in one clears the context in the other too.
    /// Does not touch the server log or settings.
    /// </summary>
    public void Clear()
    {
        _streamCts?.Cancel();
        CancelSpeech();

        _agentDeadline?.Dispose();
        _agentDeadline = null;
        OnPropertyChanged(nameof(HasAgentDeadline));

        foreach (var message in Messages) message.Images.Clear();
        Messages.Clear();

        _epoch++;
        _replyUsedTools = false;
        _agentActionsApproved = false;
        _currentAssistant = null;
        _planGoal = "";
        _planSteps.Clear();
        _planStatuses.Clear();
        _planNotes.Clear();
        _planTouchedThisReply = false;
        _continuationSummary = null;
        _carriedPlan = null;
        _lastScreenshotRegion = null;
        _lastAppMonitor = null;
        _rememberedTasks.Clear();

        // The next conversation must not steer its browser into this conversation's task tab.
        PcTools.ForgetTaskTab();
        PcTools.ForgetLastOpenedTaskTab();
        PcTools.ResetTaskPageHistory();
        PcTools.ResetTaskCandidateLoop();
        // Clear stops the reply; still put back any browser layout the stopped task changed.
        _ = PcTools.RestoreTaskLayoutAsync();

        DraftText = "";
        Attachments.Clear();

        // Forget LAN browser sessions too; open browser pages see the bumped clear
        // epoch on their next status poll and drop their own history.
        AppStatusService.ClearWebSessions();
        // The Status context gauge is the last request's total prompt size (including
        // system prompt/tools), not just conversation history. Reset it so Clear visibly
        // drops the old conversation's reading instead of showing it until the next send.
        AppStatusService.ResetLastTokenUsage();

        ReleaseMemory();
    }

    /// <summary>
    /// Forces a compacting collection so large dropped allocations (base64 screenshots,
    /// payload copies) leave the working set instead of lingering until pressure ends.
    /// Only called at task boundaries / on Clear, never mid-stream.
    /// </summary>
    internal static void ReleaseMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    private static bool TryGetFreeRamBytes(out ulong freeBytes)
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            freeBytes = status.AvailPhys;
            return true;
        }

        freeBytes = 0;
        return false;
    }

    /// <summary>Writes a line to the server log (for views reporting actions like downloads).</summary>
    public void WriteLog(string line) => _log(line);

    /// <summary>
    /// Red, error-styled assistant bubble (an engine/tool failure the user must act on).
    /// Error bubbles are skipped when history is rebuilt for the model (see BuildHistory).
    /// </summary>
    public void AddSystemMessage(string text)
    {
        Messages.Add(new ChatMessage(ChatRole.Assistant, text, _epoch) { IsError = true });
        PruneOldMessages();
        RequestScroll();
    }

    /// <summary>
    /// Informational (non-error, not red) assistant bubble, e.g. the "task paused" notice.
    /// Unlike <see cref="AddSystemMessage"/> it stays in the visible transcript, but it is
    /// flagged <see cref="ChatMessage.IsNotice"/> so BuildHistory never sends it to the model.
    /// </summary>
    public void AddInfoMessage(string text)
    {
        Messages.Add(new ChatMessage(ChatRole.Assistant, text, _epoch) { IsNotice = true });
        PruneOldMessages();
        RequestScroll();
    }

    /// <summary>
    /// Drops the oldest messages while the count or total text length is over the retention
    /// caps. The message-count cap is the live <c>ChatHistoryMessageLimit</c> setting
    /// (20-500, default 120; a lowered value applies here, on the next added message -
    /// there is no timer or background prune), while the 500,000-character cap below and
    /// the image cap stay fixed. Each kept image counts as <see cref="ImageHistoryChars"/>
    /// of text, and at most <see cref="MaxChatImages"/> data URIs stay alive (cleared from
    /// the oldest bubbles first; the bubble text stays). The newest two entries are always
    /// kept, so the exchange that triggered pruning (just-sent user message + its pending
    /// reply, or a new system message) is never deleted or stripped of its images.
    /// Pruned messages leave the display, the export, and the history sent to the model alike.
    /// </summary>
    private void PruneOldMessages()
    {
        var maxMessages = _settingsService.Settings.ChatHistoryMessageLimit;
        var totalChars = Messages.Sum(m => m.Text.Length + m.Images.Count * ImageHistoryChars);
        while (Messages.Count > 2 &&
               (Messages.Count > maxMessages || totalChars > MaxChatTextChars))
        {
            totalChars -= Messages[0].Text.Length + Messages[0].Images.Count * ImageHistoryChars;
            Messages.RemoveAt(0);
        }

        // Image cap: evict the vision cost of the oldest bubbles that still carry images.
        var imageCount = Messages.Sum(m => m.Images.Count);
        for (var i = 0; i < Messages.Count - 2 && imageCount > MaxChatImages; i++)
        {
            if (Messages[i].Images.Count == 0) continue;
            imageCount -= Messages[i].Images.Count;
            Messages[i].Images.Clear();
        }
    }

    /// <summary>Default destination folder for exported logs (the Settings → Directory "Log folder").</summary>
    public string ExportFolder => SettingsService.EnsureLogFolder(_settingsService.Settings.LogFolder);

    /// <summary>Chat log fullness 0-100%: the larger of text retention and message-count retention.</summary>
    internal static int ComputeChatLogFillPercent(int messageCount, int totalChars, int messageLimit)
    {
        var charsPercent = totalChars <= 0 ? 0 : totalChars * 100.0 / MaxChatTextChars;
        var countPercent = messageLimit <= 0 ? 0 : messageCount * 100.0 / messageLimit;
        return (int)Math.Clamp(Math.Round(Math.Max(charsPercent, countPercent)), 0, 100);
    }

    /// <summary>Fullness at which the chat log label turns red (normally muted gray).</summary>
    internal const int ChatLogFullWarningPercent = 80;

    internal static bool IsChatLogNearlyFull(int percent) => percent >= ChatLogFullWarningPercent;

    public int ChatLogFillPercent
    {
        get
        {
            var totalChars = 0;
            foreach (var message in Messages)
            {
                totalChars += message.Text.Length + message.Images.Count * ImageHistoryChars;
            }
            return ComputeChatLogFillPercent(Messages.Count, totalChars, _settingsService.Settings.ChatHistoryMessageLimit);
        }
    }

    public string BuildExportText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Local AI Server chat export: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();

        foreach (var message in Messages)
        {
            sb.AppendLine($"[{message.Time}] {message.DisplayName}:");
            if (message.Images.Count > 0)
            {
                sb.AppendLine($"[image ×{message.Images.Count}]");
            }

            sb.AppendLine(MessageTextConverter.ToPlainText(message.Text));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Context tokens the engine will actually honor, as tracked by the server manager.
    /// </summary>
    private int EffectiveContextTokens() =>
        _server.EffectiveContextTokens(_settingsService.Settings);

    /// <summary>
    /// Drops the oldest history turns when the conversation outgrows its share of the
    /// context budget (a fraction of the window, leaving room for the system prompt,
    /// tool definitions and the answer), so the system prompt is never pushed out.
    /// Costs are tokens: text at the conservative chars-per-token ratio and each image
    /// at the fixed vision cost. The newest turn is always kept.
    /// <paramref name="reserveTokens"/> is room kept for a turn inserted after trimming
    /// (the one-shot continuation summary), so the final prompt still fits the budget.
    /// </summary>
    internal void TrimHistory(List<ChatTurn> turns, int reserveTokens = 0)
    {
        var budget = Math.Max(2000,
            (int)(EffectiveContextTokens() * ChatClient.HistoryBudgetFractionFor(IsRemoteMode)) - reserveTokens);
        var total = 0;
        var keepFrom = turns.Count;
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var cost = ChatClient.EstimateTurnTokens(turns[i].Text.Length, turns[i].Images);
            if (total + cost > budget && i < turns.Count - 1) break;
            total += cost;
            keepFrom = i;
        }

        if (keepFrom > 0) turns.RemoveRange(0, keepFrom);
    }

    /// <summary>
    /// Whether the reply that just finished was a HARD-failed agent task: the engine errored
    /// (including a context overflow), the inactivity deadline passed, or one of its plan
    /// steps ended failed/blocked. A task that merely stopped with pending/in_progress steps
    /// is not hard-failed (see HasUnfinishedTouchedPlan / the incomplete branch in SendAsync).
    /// Must be called before the per-reply plan state and deadline are cleared.
    /// </summary>
    /// <summary>
    /// Guidance for the next action after a plan step is marked failed: the lowest step that is
    /// neither done nor failed, else the active task candidate, else a request to report the outcome.
    /// </summary>
    private string NextPlanStepHint()
    {
        for (var k = 1; k <= _planSteps.Count; k++)
        {
            if (!_planStatuses.TryGetValue(k, out var stepStatus) || stepStatus is not ("done" or "failed"))
            {
                return $"Continue with step {k}: {_planSteps[k - 1]}";
            }
        }

        if (PcTools.GetActiveTaskCandidate() is { } cand)
        {
            return cand.Target is { Length: > 0 } t
                ? $"All plan steps are finished; continue with the active candidate: {cand.Label} (open_url {{\"url\":\"{t}\"}} first)"
                : $"All plan steps are finished; continue with the active candidate: {cand.Label}";
        }

        return "All plan steps are finished: report the verified outcome";
    }

    private bool TaskFailedHard(ChatMessage assistant)
    {
        if (assistant.IsError) return true;
        if (_agentDeadline is { HasLimit: true } && _agentDeadline.IsPastDeadline) return true;
        // Only a plan this reply touched can count: a carried plan the model never modified
        // must not fail every later reply.
        return _planTouchedThisReply && _planStatuses.Values.Any(status => status is "failed" or "blocked");
    }

    /// <summary>
    /// Whether this reply's own plan is unfinished. A plan carried over from a failed attempt
    /// does not count until this reply touches it, so a fresh answer is never nudged about it.
    /// </summary>
    private bool HasUnfinishedTouchedPlan() => _planTouchedThisReply && PlanIncomplete();

    /// <summary>
    /// Whether this reply's own plan still has ACTIONABLE steps (pending/in_progress) - the
    /// condition ChatClient polls to nudge/force a tool call. Steps already done, failed or
    /// blocked are settled, so a model that closes every remaining step as failed/blocked
    /// (and asks the user) is never force-nudged into another tool call.
    /// </summary>
    private bool HasActionableTouchedPlan() => _planTouchedThisReply && PlanHasActionableSteps();

    /// <summary>
    /// Whether the current reply's plan has at least one step that is not done/failed/blocked
    /// (a missing status means pending). Tolerant of Clear() racing it (returns false).
    /// </summary>
    private bool PlanHasActionableSteps()
    {
        try
        {
            if (_planSteps.Count == 0) return false;
            for (var stepNumber = 1; stepNumber <= _planSteps.Count; stepNumber++)
            {
                var status = _planStatuses.TryGetValue(stepNumber, out var value) ? value : "pending";
                if (status is not ("done" or "failed" or "blocked")) return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the current reply's plan still has steps that are not done. Polled (via
    /// <see cref="HasUnfinishedTouchedPlan"/>) by ChatController when classifying a finished
    /// reply as incomplete; tolerant of Clear() racing it (returns false on any surprise).
    /// </summary>
    private bool PlanIncomplete()
    {
        try
        {
            return _planSteps.Count > 0 &&
                   _planStatuses.Values.Count(status => status == "done") < _planSteps.Count;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Best-effort reason a failed agent task stopped, for the compact continuation summary.
    /// Must be called before the per-reply plan state and deadline are cleared.
    /// </summary>
    private string InferFailureReason()
    {
        if (_currentAssistant is not { } assistant) return "the task did not finish";
        if (assistant.IsError)
        {
            return assistant.Text.Contains("context", StringComparison.OrdinalIgnoreCase)
                ? "context window exceeded"
                : "engine error";
        }

        if (_agentDeadline is { HasLimit: true } && _agentDeadline.IsPastDeadline)
        {
            return "no progress before the inactivity timeout";
        }

        if (_planTouchedThisReply && _planStatuses.Values.Any(status => status is "failed" or "blocked"))
        {
            return "a plan step failed or blocked";
        }

        return "plan steps unfinished";
    }

    /// <summary>
    /// Compact, one-shot description of an unfinished attempt (goal, plan checklist, last
    /// action and reply, reason) sent as a single user turn on the next request instead of
    /// the whole transcript. Built from strings only - never a model call - and hard-capped
    /// at <see cref="MaxContinuationSummaryChars"/>.
    /// </summary>
    private string BuildContinuationSummary(ChatMessage assistant, string userText, string reason)
    {
        var goal = string.IsNullOrWhiteSpace(_planGoal) ? userText.Trim() : _planGoal.Trim();
        if (goal.Length > 200) goal = goal[..200].TrimEnd() + "…";
        if (goal.Length == 0) goal = "(not recorded)";

        // Same markers/notes as RenderPlanActivity so the model reads the checklist it wrote.
        var planLines = new List<string>();
        for (var i = 0; i < _planSteps.Count; i++)
        {
            var stepNumber = i + 1;
            var status = _planStatuses.TryGetValue(stepNumber, out var value) ? value : "pending";
            var marker = status switch
            {
                "done" => "[x]",
                "failed" => "[!]",
                "blocked" => "[!]",
                "in_progress" => "[~]",
                _ => "[ ]"
            };
            var note = _planStatuses.ContainsKey(stepNumber) &&
                       _planNotes.TryGetValue(stepNumber, out var noteText) && noteText.Length > 0
                ? $" ({noteText})"
                : "";
            planLines.Add($"{marker} {_planSteps[i]}{note}");
        }

        var lastReply = MessageTextConverter.ToPlainText(assistant.Text).Trim();
        if (lastReply.Length == 0) lastReply = "(no reply text)";
        if (lastReply.Length > 400) lastReply = lastReply[..400].TrimEnd() + "…";

        var sb = new StringBuilder();
        sb.AppendLine("[app] Summary of the previous unfinished attempt (continue from this state):");
        sb.AppendLine("Goal: " + goal);
        if (planLines.Count == 0)
        {
            sb.AppendLine("Plan: (no plan was recorded)");
        }
        else
        {
            sb.AppendLine("Plan:");
            foreach (var line in planLines) sb.AppendLine(line);
        }

        var candidateLedger = PcTools.DescribeTaskCandidateLedger();
        if (candidateLedger.Length > 0)
        {
            sb.AppendLine(candidateLedger);
            var activeCandidate = PcTools.GetActiveTaskCandidate();
            if (activeCandidate is not null)
            {
                var candidateTotal = PcTools.SnapshotTaskCandidates().Length;
                sb.AppendLine($"Resume candidate #{PcTools.ActiveTaskCandidateIndex + 1}/{candidateTotal}: {activeCandidate.Label} " +
                              "(same candidate index; do not restart finished candidates; call candidate_result to advance).");
            }
        }

        sb.AppendLine("Last action: " + (string.IsNullOrWhiteSpace(assistant.Status) ? "unknown" : assistant.Status));
        sb.AppendLine("Last reply: " + lastReply);
        sb.AppendLine("Reason: " + reason);
        sb.Append("Continue from this state: verify before acting, do not repeat an action that showed no change, " +
                  "and try a different approach if the last one failed.");

        var summary = sb.ToString();
        return summary.Length <= MaxContinuationSummaryChars
            ? summary
            : summary[..MaxContinuationSummaryChars].TrimEnd() + "…";
    }

    /// <summary>Compact result record for one finished tool task, using the plan state still in memory.</summary>
    private string BuildTaskOutcomeRecord(ChatMessage assistant, string userText, string outcome)
    {
        var goal = string.IsNullOrWhiteSpace(_planGoal) ? userText : _planGoal;
        var planDone = _planStatuses.Values.Count(status => status == "done");
        var planTotal = _planSteps.Count;
        return FormatTaskOutcomeRecord(goal, outcome, assistant.Text, planDone, planTotal);
    }

    /// <summary>
    /// Formats one remembered task result: goal (200 chars max), outcome, final reply
    /// (500 chars max) and optional plan progress, single-line and plain text.
    /// </summary>
    internal static string FormatTaskOutcomeRecord(
        string? goal, string outcome, string? reply, int planDone, int planTotal)
    {
        var cleanGoal = CollapseWhitespace(goal);
        if (cleanGoal.Length == 0) cleanGoal = "(not recorded)";
        if (cleanGoal.Length > MaxTaskGoalChars) cleanGoal = cleanGoal[..MaxTaskGoalChars].TrimEnd() + "…";

        var cleanReply = CollapseWhitespace(MessageTextConverter.ToPlainText(reply));
        if (cleanReply.Length == 0) cleanReply = "(no reply text)";
        if (cleanReply.Length > MaxTaskReplyChars) cleanReply = cleanReply[..MaxTaskReplyChars].TrimEnd() + "…";

        var plan = planTotal > 0
            ? $" (plan {Math.Clamp(planDone, 0, planTotal)}/{planTotal} done)"
            : "";
        return $"Task: \"{cleanGoal}\" - Result: {outcome} - {cleanReply}{plan}";
    }

    internal void AddRememberedTask(string record)
    {
        if (string.IsNullOrWhiteSpace(record)) return;
        _rememberedTasks.Add(record);
        while (_rememberedTasks.Count > MaxRememberedTasks) _rememberedTasks.RemoveAt(0);
    }

    /// <summary>
    /// Display text while the reply is streaming. Plain chat and the current (post-tool)
    /// result round stream in full. Before/after a tool call, the 2-sentence preview is
    /// used as the task-progress indicator so step-by-step narration cannot grow.
    /// </summary>
    private string FormatAssistantDisplay(string text) =>
        FormatAssistantDisplayText(text, _replyUsedTools, _hasToolBoundary, _lastToolBoundary, _currentAssistant?.Text);

    /// <summary>
    /// Display text while a reply streams. Plain chat returns the raw partial text.
    /// For a tool task only complete sentences of the current round (after the last
    /// tool boundary) are shown; an incomplete fragment keeps the previous display.
    /// </summary>
    internal static string FormatAssistantDisplayText(string? text, bool usedTools, bool hasToolBoundary, int lastToolBoundary, string? previousText)
    {
        if (!usedTools && !hasToolBoundary) return text ?? "";

        if (hasToolBoundary && text is not null && lastToolBoundary < text.Length)
        {
            var current = text[lastToolBoundary..].TrimStart('\r', '\n', '\u001E');
            var currentComplete = TrimToLatestCompleteSentences(current);
            if (currentComplete.Length > 0) return currentComplete;
        }

        if (!hasToolBoundary)
        {
            return TrimToLatestCompleteSentences(text);
        }

        return previousText ?? "";
    }

    /// <summary>
    /// Keeps only complete sentences of a streaming reply, dropping any trailing
    /// incomplete fragment, then returns the newest <paramref name="maxSentences"/>
    /// of them. Paragraph breaks also separate sentences, but a trailing paragraph
    /// without sentence-ending punctuation is not complete.
    /// </summary>
    internal static string TrimToLatestCompleteSentences(string? text, int maxSentences = 2)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (maxSentences < 1) maxSentences = 1;
        var trimmed = MessageTextConverter.ToPlainText(text).Trim();
        if (trimmed.Length == 0) return "";

        var sentences = new List<(int Start, int End)>();
        var segmentStart = 0;
        var i = 0;
        while (i < trimmed.Length)
        {
            var ch = trimmed[i];
            if (ch is '.' or '!' or '?' or '…')
            {
                var j = i + 1;
                while (j < trimmed.Length &&
                       trimmed[j] is '.' or '!' or '?' or '…' or '"' or '\'' or '”' or '’' or ')' or ']' or '}')
                {
                    j++;
                }

                if (j >= trimmed.Length || char.IsWhiteSpace(trimmed[j]))
                {
                    sentences.Add((segmentStart, j));
                    var next = j;
                    while (next < trimmed.Length && char.IsWhiteSpace(trimmed[next])) next++;
                    i = next;
                    segmentStart = next;
                    continue;
                }
            }
            else if (ch == '\n')
            {
                // A blank line ends an unterminated paragraph; the next one starts fresh.
                var j = i + 1;
                while (j < trimmed.Length && trimmed[j] != '\n' && char.IsWhiteSpace(trimmed[j])) j++;
                if (j < trimmed.Length && trimmed[j] == '\n')
                {
                    while (j < trimmed.Length && char.IsWhiteSpace(trimmed[j])) j++;
                    i = j;
                    segmentStart = j;
                    continue;
                }
            }

            i++;
        }

        if (sentences.Count == 0) return "";
        var take = Math.Min(maxSentences, sentences.Count);
        var first = sentences.Count - take;
        var sb = new StringBuilder();
        for (var k = first; k < sentences.Count; k++)
        {
            if (k > first)
            {
                var gap = trimmed[sentences[k - 1].End..sentences[k].Start];
                var newlines = 0;
                foreach (var g in gap)
                {
                    if (g == '\n') newlines++;
                }
                sb.Append(newlines >= 2 ? "\n\n" : " ");
            }
            sb.Append(trimmed[sentences[k].Start..sentences[k].End].Trim());
        }
        return sb.ToString();
    }

    /// <summary>Display text once the reply finishes: always the full result, never the
    /// two-sentence progress preview. For a tool task this is the final round's response
    /// (everything after the last tool execution).</summary>
    private string FormatAssistantFinalDisplay(string text) =>
        FormatFinalAssistantText(text, _replyUsedTools, _lastToolBoundary);

    /// <summary>
    /// Full final result text. Plain chat is returned untouched; a tool task returns the
    /// complete text produced after its last tool execution (falling back to the whole
    /// stream if that final part is empty).
    /// </summary>
    internal static string FormatFinalAssistantText(string? text, bool usedTools, int lastToolBoundary)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!usedTools) return text;

        if (lastToolBoundary > 0 && lastToolBoundary < text.Length)
        {
            var finalText = text[lastToolBoundary..].TrimStart('\r', '\n', '\u001E');
            if (finalText.Length > 0) return finalText;
        }

        return text;
    }

    /// <summary>Replaces em/en dash characters with plain hyphens; model replies never show them.</summary>
    internal static string NormalizeDashCharacters(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace('\u2014', '-').Replace('\u2013', '-');

    /// <summary>
    /// Keeps only the newest <paramref name="maxSentences"/> sentences of a streaming
    /// reply (including the still-incomplete final sentence). Paragraph breaks also count
    /// as sentence boundaries. Used while a tool task narrates its rounds.
    /// </summary>
    internal static string TrimToLatestSentences(string? text, int maxSentences = 2)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (maxSentences < 1) maxSentences = 1;
        var trimmed = MessageTextConverter.ToPlainText(text).Trim();
        if (trimmed.Length == 0) return "";

        var starts = new List<int> { 0 };
        var lastStart = 0;
        var i = 0;
        while (i < trimmed.Length)
        {
            var ch = trimmed[i];
            if (ch is '.' or '!' or '?' or '…')
            {
                var j = i + 1;
                while (j < trimmed.Length &&
                       trimmed[j] is '.' or '!' or '?' or '…' or '"' or '\'' or '”' or '’' or ')' or ']' or '}')
                {
                    j++;
                }

                if (j >= trimmed.Length || char.IsWhiteSpace(trimmed[j]))
                {
                    var next = j;
                    while (next < trimmed.Length && char.IsWhiteSpace(trimmed[next])) next++;
                    if (next < trimmed.Length && next > lastStart)
                    {
                        starts.Add(next);
                        lastStart = next;
                    }
                    i = j;
                    continue;
                }
            }
            else if (ch == '\n')
            {
                // A blank line (paragraph break) starts a new sentence even without punctuation.
                var j = i + 1;
                while (j < trimmed.Length && trimmed[j] != '\n' && char.IsWhiteSpace(trimmed[j])) j++;
                if (j < trimmed.Length && trimmed[j] == '\n')
                {
                    while (j < trimmed.Length && char.IsWhiteSpace(trimmed[j])) j++;
                    if (j < trimmed.Length && j > lastStart)
                    {
                        starts.Add(j);
                        lastStart = j;
                    }
                    i = j;
                    continue;
                }
            }

            i++;
        }

        if (starts.Count <= maxSentences) return trimmed;
        return trimmed[starts[starts.Count - maxSentences]..].Trim();
    }

    private static string CollapseWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace && sb.Length > 0) sb.Append(' ');
            pendingSpace = false;
            sb.Append(ch);
        }

        return sb.ToString();
    }

    internal List<ChatTurn> BuildHistory(ChatMessage? pendingAssistant)
    {
        var turns = new List<ChatTurn>();

        // Compact outcomes of earlier tool tasks ride ahead of the carried conversation;
        // their process (tool calls, screenshots, narration) is never stored.
        foreach (var record in _rememberedTasks)
        {
            turns.Add(new ChatTurn("user", record, new List<string>()));
        }

        foreach (var message in Messages)
        {
            if (message.IsTaskBubble || message.IsNotice) continue; // task process / app notices
            if (pendingAssistant is not null && ReferenceEquals(message, pendingAssistant)) continue;
            if (message.IsError) continue;
            if (message.Role == ChatRole.User && string.IsNullOrWhiteSpace(message.Text) && message.Images.Count == 0) continue;

            // A failed task closes its epoch but keeps two things for the next attempt: a
            // one-shot continuation summary (inserted as a single user turn) and the plan
            // itself (_carriedPlan). A carried plan restored into the current epoch is
            // rendered into this bubble's Activity line, and its done/failed/blocked state
            // tells the next attempt which methods were already tried; so BuildHistory may
            // prepend that Activity here.
            var text = message.Text;
            if (message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.Activity))
            {
                text = "Plan status from the previous attempt:\n" + message.Activity + "\n\n" + text;
            }

            if (message.Role == ChatRole.Assistant && string.IsNullOrWhiteSpace(text)) continue;

            turns.Add(new ChatTurn(
                message.RoleName,
                text,
                message.Images.Select(i => i.DataUri).ToList()));
        }

        // Only the newest user turn keeps its images: earlier attachments cost the same
        // vision budget at every request but the model has already answered them. Tool and
        // screenshot images come from the transcript text, not from ChatMessage.Images.
        // The newest user turn may be text-only, in which case no user turn keeps images.
        var newestUser = turns.FindLastIndex(t => t.Role == "user");
        for (var i = 0; i < turns.Count; i++)
        {
            if (i == newestUser || turns[i].Role != "user" || turns[i].Images.Count == 0) continue;
            turns[i] = turns[i] with { Images = new List<string>() };
        }

        return turns;
    }

    /// <summary>
    /// Logs the exact prompt size about to be sent (epoch, turns, ~tokens, budget, images).
    /// <paramref name="reservedTokens"/> is the room kept for a turn inserted after trimming
    /// (the continuation summary), shown next to the budget.
    /// Best-effort: logging must never break a send.
    /// </summary>
    private void LogContextSize(List<ChatTurn> history, int reservedTokens = 0)
    {
        try
        {
            var tokens = history.Sum(turn => ChatClient.EstimateTurnTokens(turn.Text.Length, turn.Images));
            var images = history.Sum(turn => turn.Images.Count);
            var budget = Math.Max(2000, (int)(EffectiveContextTokens() * ChatClient.HistoryBudgetFractionFor(IsRemoteMode)));
            _log($"[app] context: epoch {_epoch}, {history.Count} turn(s), ~{tokens} tokens " +
                 $"(budget {budget}, reserve {reservedTokens}, {images} image(s))");
        }
        catch
        {
            // Size logging is diagnostics only.
        }
    }

    // ---------------------------------------------------------------------
    // Tools (identical for both windows; confirmations attach to whichever
    // chat window is currently visible)
    // ---------------------------------------------------------------------

    private static string NormalizeRegion(string? region) =>
        string.IsNullOrWhiteSpace(region) ? "primary" : region.Trim();

    /// <summary>Explicit region argument if given, else the last screenshot's region (see _lastScreenshotRegion).</summary>
    private string? ResolveRegion(string? explicitRegion) =>
        !string.IsNullOrWhiteSpace(explicitRegion) ? explicitRegion.Trim() : _lastScreenshotRegion;

    /// <summary>Remembers the screen region of the most recent result image for default region arguments.</summary>
    private void RememberScreenshotRegion(string? region, ToolResult result)
    {
        if (!string.IsNullOrEmpty(result.ImageDataUri) || result.Images is { Count: > 0 })
        {
            _lastScreenshotRegion = NormalizeRegion(region);
        }
    }

    /// <summary>Parses optional crop_x/crop_y/crop_width/crop_height tool arguments (none given = full monitor).</summary>
    private static bool TryParseScreenshotCrop(ToolCall call, out PcTools.ScreenshotCrop? crop, out string error)
    {
        crop = null;
        error = "";
        double? Num(string name)
        {
            var value = GetNumberArg(call.Arguments, name, double.NaN);
            return double.IsFinite(value) ? value : null;
        }
        var x = Num("crop_x");
        var y = Num("crop_y");
        var width = Num("crop_width");
        var height = Num("crop_height");
        if (x is null && y is null && width is null && height is null) return true;
        if (!PcTools.ScreenshotCrop.TryNormalize(x, y, width, height, out var parsed, out error)) return false;
        crop = parsed;
        return true;
    }

    /// <summary>Parses optional focus_x/focus_y/focus_width/focus_height arguments (none given = full monitor).</summary>
    private static bool TryParseScreenshotBlocksFocus(ToolCall call, out PcTools.ScreenshotCrop? focus, out string error)
    {
        focus = null;
        error = "";
        double? Num(string name)
        {
            var value = GetNumberArg(call.Arguments, name, double.NaN);
            return double.IsFinite(value) ? value : null;
        }
        var x = Num("focus_x");
        var y = Num("focus_y");
        var width = Num("focus_width");
        var height = Num("focus_height");
        if (x is null && y is null && width is null && height is null) return true;
        if (!PcTools.ScreenshotCrop.TryNormalize(x, y, width, height, out var parsed, out error)) return false;
        focus = parsed;
        return true;
    }

    /// <summary>Builds the multi-image tool result for a block scan (legacy single fields stay unset).</summary>
    internal static ToolResult BuildScreenshotBlocksResult(PcTools.ScreenshotScan scan)
    {
        if (scan.Images.Count == 0) return new ToolResult(scan.Text);
        var images = new List<ToolImage>(scan.Images.Count);
        foreach (var image in scan.Images)
        {
            images.Add(new ToolImage(image.ImageDataUri, image.Width, image.Height, image.ImageTokens));
        }
        return new ToolResult(scan.Text, Images: images);
    }

    /// <summary>
    /// Attaches a fresh task-window screenshot to a browser-chrome refusal so the model can aim
    /// at page content instead. Falls back to text only when no screenshot was captured.
    /// </summary>
    internal static ToolResult AttachChromeRefusalView(string conflict, PcTools.WindowCapture shot)
    {
        if (shot.ImageDataUri is null) return new ToolResult(conflict);
        return new ToolResult(conflict) with
        {
            Text = conflict + "\nThe input was NOT sent. The screenshot of the task window is attached: aim at page content below the red-hatched browser-controls band (if shown) with view_id=\"" + shot.ViewId + "\".",
            ImageDataUri = shot.ImageDataUri,
            ViewId = shot.ViewId,
            ImageWidth = shot.Width,
            ImageHeight = shot.Height,
        };
    }

    /// <summary>
    /// Logs the structured outcome of an action (target HWND/tab identity, view id,
    /// focus kind, address classification, input/submit status, semantic verification and
    /// the observational pixel/title hints). Logs lengths/statuses, never field values.
    /// </summary>
    private void LogActionOutcome(ToolCall call, ToolResult result)
    {
        var tool = call.Name;
        if (result.ScreenChanged is null && result.Navigated is null && result.PageTitle is null &&
            result.Settled is null && result.InputApplied is null && result.SubmitAttempted is null &&
            result.SubmitBlocked is null && result.AddressClass is null && result.ViewId is null &&
            result.NavigationVerified is null && result.Dispatched is null)
        {
            return;
        }

        static string Bool(bool? value) => value is null ? "-" : value.Value ? "true" : "false";
        static string Text(string? value) => string.IsNullOrEmpty(value) ? "-" : value;
        _log($"[app] {tool} result: {PcTools.DescribeTaskTargetForDiagnostics()}" +
             $" view={Text(result.ViewId)} focus={Text(result.FocusKind)} address={Text(result.AddressClass)} exact={Bool(result.AddressMatch)}" +
             $" input={Bool(result.InputApplied)} submit_attempted={Bool(result.SubmitAttempted)} submit_blocked={Bool(result.SubmitBlocked)}" +
             $" dispatched={Bool(result.Dispatched)} nav_verified={Bool(result.NavigationVerified)}" +
             $" semantic_verified={(ChatClient.IsActionSemanticallyVerified(call, result) ? "true" : "false")}" +
             $" hint_changed={Bool(result.ScreenChanged)} hint_navigated={Bool(result.Navigated)} settled={Bool(result.Settled)}" +
             (string.IsNullOrEmpty(result.PageTitle) ? "" : $" title_len={result.PageTitle.Length}"));
    }

    // Status lines are display-only (never model history) and stay short: one line, ~140 chars.
    private const int MaxStatusLength = 140;

    /// <summary>Writes the factual action status line onto the current assistant bubble (display-only).</summary>
    private void SetActionStatus(string status)
    {
        var assistant = _currentAssistant;
        if (assistant is null) return;
        var bounded = Shorten(NormalizeDashCharacters(status));
        if (assistant.Status == bounded) return;
        assistant.Status = bounded;
        RequestScroll();
    }

    /// <summary>Describes a tool result factually and shows it as the bubble's status line.</summary>
    /// <param name="overrideStatus">When set, shown instead of <see cref="DescribeActionStatus"/>.</param>
    private ToolResult WithStatus(string tool, ToolResult result, string? overrideStatus = null)
    {
        SetActionStatus(overrideStatus ?? DescribeActionStatus(tool, result));
        RecordTrainingActionEvidence(tool, result);
        return result;
    }

    internal void RecordTrainingActionEvidence(string tool, ToolResult result, bool successIsVerified = false)
    {
        var before = _taskVerificationSignals.Count;
        TrainingIntegration.AddActionEvidence(tool, result, _taskVerificationSignals);
        var succeeded = result.SubmitBlocked != true && !ChatClient.IsErrorText(result.Text);
        var passiveObservation = tool is "wait" or "screenshot" or "screenshot_blocks" or "mouse_move";
        if (passiveObservation)
        {
            if (result.SubmitBlocked == true || ChatClient.IsErrorText(result.Text))
            {
                _taskFinalVerificationPassed = false;
            }
            else if (TrainingIntegration.IsVerifiedAction(result))
            {
                _taskVerifiedActionCount++;
            }

            return;
        }

        if (successIsVerified && succeeded)
        {
            if (_taskVerificationSignals.Count == before)
            {
                _taskVerificationSignals.Add($"{tool}: completed");
            }

            _taskVerifiedActionCount++;
            _taskFinalVerificationPassed = true;
            return;
        }

        if (TrainingIntegration.IsVerifiedAction(result))
        {
            _taskVerifiedActionCount++;
            _taskFinalVerificationPassed = TrainingIntegration.IsFinalVerification(result);
        }
        else if (result.SubmitBlocked == true || ChatClient.IsErrorText(result.Text))
        {
            _taskFinalVerificationPassed = false;
        }
    }

    /// <summary>
    /// Like <see cref="WithStatus"/> for browser actions: the status line is derived from
    /// the action result itself, then the task's page/candidate history is prepended to
    /// the text shown to the model (so it survives truncation and lists what was tried).
    /// </summary>
    private ToolResult WithStatusAndPageHistory(string tool, ToolResult result, string? overrideStatus = null)
    {
        SetActionStatus(overrideStatus ?? DescribeActionStatus(tool, result));
        RecordTrainingActionEvidence(tool, result);
        // Error/refused results must stay recognizable to the loop guards (they start
        // with "Error"/"Refused"), so only successful browser action results get the
        // page/candidate history prepended.
        return ChatClient.IsErrorText(result.Text)
            ? result
            : result with { Text = PcTools.PrependTaskPageHistory(result.Text) };
    }

    /// <summary>
    /// Load gate for browser click/key/submit actions: if the task tab still reports
    /// loading after about-1-second checks (extended while loading up to a bounded wait),
    /// the action is NOT sent (pressing/clicking a moving page could mis-click); a fresh
    /// screenshot is returned so the model waits and re-aims from the new view_id.
    /// Returns null when it is safe to act.
    /// </summary>
    private async Task<ToolResult?> BrowserLoadingGateAsync(
        string tool, string? region, CancellationToken cancellationToken)
    {
        var block = await PcTools.BrowserLoadingBlockAsync(cancellationToken);
        if (block is null) return null;

        _log($"[app] {tool} deferred: task tab still loading");
        string? image = null;
        string? viewId = null;
        try
        {
            var shot = await PcTools.TakeScreenshotAsync(region);
            image = shot.ImageDataUri;
            viewId = shot.ViewId;
        }
        catch (OperationCanceledException) { throw; }
        catch { /* the block message still explains */ }

        var text = block + (image is not null
            ? $" A fresh screenshot of the page now is attached (view_id=\"{viewId}\"); wait until it reports loaded, then re-aim from this image."
            : "");
        var result = new ToolResult(text, image, ViewId: viewId,
            Dispatched: false, InputApplied: false, Settled: false);
        RememberScreenshotRegion(region, result);
        return WithStatus(tool, result, $"⚠ {tool}: page still loading - action not sent (wait first)");
    }

    /// <summary>
    /// True for a Ctrl+L address-bar focus (bare or as "control + l"), which is expected to
    /// barely change the screen and so must not be reported as a failed/unverified navigation.
    /// </summary>
    private static bool IsAddressBarFocusKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var normalized = value.Trim().Replace(" ", "").ToLowerInvariant().Replace("control", "ctrl");
        return normalized == "ctrl+l";
    }

    /// <summary>
    /// One-line, factual status from a tool result only (no guesses). Empty results text may
    /// still describe what the settle poll observed.
    /// </summary>
    private static string DescribeActionStatus(string tool, ToolResult result)
    {
        var text = result.Text ?? "";
        if (text.StartsWith("Error", StringComparison.Ordinal))
        {
            // The ✗ line already labels the failure, so drop a leading "Error:" label
            // from the message (most tools return their errors that way) instead of
            // rendering it twice as "✗ tool: Error: ...".
            return Shorten($"✗ {tool}: {WithoutErrorLabel(FirstLine(text, 120))}");
        }
        if (text.StartsWith("Refused", StringComparison.Ordinal))
        {
            return Shorten($"✗ {tool}: {FirstLine(text, 120)}");
        }

        switch (tool)
        {
            case "open_url":
            {
                if (result.AddressClass == "Exact")
                {
                    var exactSettle = result.Settled == true ? "settled" : "may still be loading";
                    return Shorten($"✓ open_url: exact requested URL verified ({exactSettle}){TitleSuffix(result.PageTitle)}");
                }
                if (result.AddressClass == "Redirect")
                {
                    return Shorten($"✓ open_url: observed redirect (final URL verified, not exact requested URL){TitleSuffix(result.PageTitle)}");
                }
                if (result.AddressClass == "Unknown")
                {
                    return "⚠ open_url: address unreadable/unknown — page not verified";
                }
                if (text.Contains("does NOT match", StringComparison.OrdinalIgnoreCase))
                {
                    return "⚠ open_url: address does not match — page not verified";
                }

                // Only the failure sentence ("no existing window matched") means no
                // window was located; the success reuse text also mentions that no new
                // window appeared, so matching that phrase misreported loaded pages.
                if (text.Contains("no existing window matched", StringComparison.OrdinalIgnoreCase))
                {
                    return "⚠ open_url: no browser window located — verify";
                }

                // Title/pixel observations are neutral hints only (never proof).
                if (result.Navigated == true && result.Settled == true)
                {
                    return Shorten($"… open_url: title changed (hint only, URL not verified){TitleSuffix(result.PageTitle)}");
                }

                if (result.Navigated == true)
                {
                    return "… open_url: title changed — hint only; may still be loading";
                }

                if (result.ScreenChanged == true && result.Settled == true)
                {
                    return Shorten($"… open_url: screen changed and settled (pixel hint only, URL not verified){TitleSuffix(result.PageTitle)}");
                }

                if (result.ScreenChanged == true)
                {
                    return "… open_url: page still loading — waiting for it to settle";
                }

                if (result.ScreenChanged is null)
                {
                    return "… open_url: result could not be observed — verify with a screenshot";
                }

                return "⚠ open_url: no visible page change";
            }
            case "click_at":
            case "browser_back":
            case "browser_forward":
            case "type_text":
            case "key_press":
            case "scroll_at":
            case "video_fullscreen":
            {
                if (result.SubmitBlocked == true)
                {
                    return Shorten($"⚠ {tool}: submit blocked — field/submit not verified, Enter not pressed or input rejected");
                }
                if (result.NavigationVerified == true)
                {
                    var settle = result.Settled == true ? "settled" : "loading";
                    return Shorten($"✓ {tool}: navigation verified from full URL ({settle})");
                }
                if (result.InputApplied == true && result.SubmitAttempted == true)
                {
                    return Shorten($"… {tool}: field verified and Enter dispatched — verify results/address");
                }
                if (result.InputApplied == true && tool == "type_text")
                {
                    return $"✓ type_text: input verified (not submitted)";
                }
                if (result.Navigated == true)
                {
                    var title = string.IsNullOrWhiteSpace(result.PageTitle) ? "unknown" : result.PageTitle;
                    var settle = result.Settled == true ? "settled" : "loading";
                    return Shorten($"… {tool}: title changed (hint only, not proof of navigation; {settle})");
                }

                if (result.ScreenChanged == true && result.Settled == true)
                {
                    return $"… {tool}: screen changed and settled (hint only — verify the target result)";
                }

                if (result.ScreenChanged == true && result.Settled != true)
                {
                    return $"… {tool}: screen still changing (loading)";
                }

                if (result.ScreenChanged == false)
                {
                    return $"⚠ {tool}: no visible pixel change (hint only, not proof of failure) — verify with a screenshot";
                }

                return $"… {tool}: result could not be observed — verify";
            }
            case "wait":
                if (text.Contains("STILL reports loading", StringComparison.Ordinal))
                    return "⚠ wait: browser still loading - do not click or press yet";
                if (text.Contains("loading finished", StringComparison.OrdinalIgnoreCase))
                    return "✓ wait: browser loaded";
                if (text.Contains("extended by", StringComparison.OrdinalIgnoreCase))
                    return "✓ wait: extended while loading, screen settled";
                if (result.ScreenChanged == true) return "✓ wait: screen changed/settled";
                if (result.ScreenChanged == false) return "✓ wait: screen already stable";
                return "… wait: could not observe the screen";
            case "set_volume":
                return "✓ volume set (read back)";
            case "set_window_state":
                return Shorten($"✓ set_window_state: {FirstLine(text, 100)}");
            case "activate_window":
                return text.Contains("kept focus elsewhere", StringComparison.OrdinalIgnoreCase)
                    ? "⚠ activate_window: Windows kept focus elsewhere"
                    : Shorten($"✓ activate_window: {FirstLine(text, 100)}");
            case "open_application":
                return Shorten($"✓ open_application: {FirstLine(text, 100)}");
            default:
                return Shorten($"✓ {tool}: {FirstLine(text, 100)}");
        }
    }

    /// <summary>
    /// True for a short resume request after a paused/failed task, which keeps that task's
    /// browser tab. Any other message is a fresh request and starts a fresh task tab.
    /// </summary>
    internal static bool LooksLikeContinuation(string text)
    {
        var value = (text ?? "").Trim().ToLowerInvariant();
        if (value.Length == 0) return false;
        return value.Contains("continue", StringComparison.Ordinal) ||
               value.Contains("resume", StringComparison.Ordinal) ||
               value.Contains("go on", StringComparison.Ordinal) ||
               value.Contains("keep going", StringComparison.Ordinal) ||
               value.Contains("carry on", StringComparison.Ordinal) ||
               value.Contains("try again", StringComparison.Ordinal) ||
               value.Contains("retry", StringComparison.Ordinal) ||
               value.Contains("pick up", StringComparison.Ordinal);
    }

    /// <summary>First non-empty line of a result text, truncated for a one-line status.</summary>
    private static string FirstLine(string text, int maxChars)
    {
        var line = text;
        var newline = line.IndexOfAny(new[] { '\r', '\n' });
        if (newline >= 0) line = line[..newline];
        line = line.Trim();
        return line.Length <= maxChars ? line : line[..maxChars].TrimEnd() + "…";
    }

    /// <summary>Drops a leading "Error:" label (with an optional space) from a status message.</summary>
    private static string WithoutErrorLabel(string line)
    {
        const string label = "Error:";
        if (!line.StartsWith(label, StringComparison.OrdinalIgnoreCase)) return line;
        var rest = line[label.Length..].TrimStart();
        return rest.Length == 0 ? line : rest;
    }

    private static string TitleSuffix(string? pageTitle) =>
        string.IsNullOrWhiteSpace(pageTitle) ? "" : $" - {pageTitle.Trim()}";

    private static string Shorten(string status) =>
        status.Length <= MaxStatusLength ? status : status[..MaxStatusLength].TrimEnd() + "…";

    /// <summary>
    /// Read-only tool execution for LAN network chat: only the PC-read/screen-read tools
    /// (see <see cref="ChatClient.BrowserReadToolNames"/>) may run. PC read access is
    /// always on for network chat, but file listing/search/reading is restricted to the
    /// configured Models, Engines, Resources and Training folders (and their subfolders).
    /// Everything else - write/edit/delete/download, open/run, click/type/key, window/volume
    /// changes - is refused here even if a client somehow calls it directly. The shared
    /// screenshot-region state is saved and restored so a browser screenshot cannot redirect
    /// a later desktop click.
    /// </summary>
    public async Task<ToolResult> ExecuteBrowserReadToolAsync(ToolCall call, CancellationToken cancellationToken)
    {
        if (!ChatClient.BrowserReadToolNames.Contains(call.Name) &&
            _chatClient.Registry.Get(call.Name) is not { NetworkAvailable: true })
        {
            _log($"[app] {call.Name} (browser) refused: network chat is read-only");
            return $"Error: tool \"{call.Name}\" is not available in network chat. Network chat is read-only: " +
                   "it cannot write, edit, delete, download, open, run or click anything. Use desktop chat for that.";
        }

        var savedRegion = _lastScreenshotRegion;
        var savedReplyToolFlag = _replyUsedTools;
        try
        {
            _log($"[app] {call.Name} (browser, read-only)");
            var allowedFolders = NetworkChatReadableFolders(_settingsService.Settings);
            return await ExecuteToolAsync(call, cancellationToken, recordDesktopReplyState: false,
                allowedFolders: allowedFolders);
        }
        finally
        {
            _lastScreenshotRegion = savedRegion;
            _replyUsedTools = savedReplyToolFlag;
        }
    }

    /// <summary>Folders network chat may read (recursively) through the read-only PC file tools.</summary>
    internal static string[] NetworkChatReadableFolders(AppSettings settings)
    {
        static string? Resolve(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            try { return SettingsService.ResolveRuntimePath(folder); }
            catch { return null; }
        }

        var folders = new List<string>();
        foreach (var folder in new[]
                 {
                     settings.ModelsFolder,
                     settings.EnginesFolder,
                     settings.ResourcesFolder,
                     settings.TrainingFolder
                 })
        {
            var resolved = Resolve(folder);
            if (resolved is not null) folders.Add(resolved);
        }

        return PcTools.NormalizeAllowedRoots(folders).ToArray();
    }

    internal async Task<ToolResult> ExecuteToolAsync(
        ToolCall call,
        CancellationToken cancellationToken,
        bool recordDesktopReplyState = true,
        IReadOnlyList<string>? allowedFolders = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = await ExecuteThroughPolicyGateAsync(call, cancellationToken, recordDesktopReplyState, allowedFolders);
        if (recordDesktopReplyState)
        {
            if (call.Name == "run_macro" && result.SubmitBlocked != true && !ChatClient.IsErrorText(result.Text))
            {
                var (macroTool, _) = TrainingIntegration.DescribeTraceAction(call.Name, call.Arguments);
                RecordTrainingActionEvidence(macroTool, result, successIsVerified: true);
            }

            TrainingIntegration.RecordActionTrace(_taskActionTrace, call.Name, call.Arguments, result);
            result = AppendAppMonitorChanges(result);
        }

        return result;
    }

    private ToolResult AppendAppMonitorChanges(ToolResult result)
    {
        try
        {
            var current = SystemAppMonitor.Capture(PcTools.ResolveTaskWindowHandle());
            var delta = _lastAppMonitor is { } before ? SystemAppMonitor.FormatDelta(before, current) : "";
            _lastAppMonitor = current;
            if (delta.Length == 0) return result;
            return result with { Text = result.Text + "\n" + delta };
        }
        catch { return result; }
    }

    private sealed record BridgeInvocation(bool RecordDesktopReplyState, IReadOnlyList<string>? AllowedFolders);

    private static readonly AsyncLocal<BridgeInvocation?> CurrentBridgeInvocation = new();

    /// <summary>
    /// Legacy switch cases that still perform their own ConfirmToolAsync call (with
    /// argument-specific details and pre-confirmation validation) this slice. The policy
    /// gate defers to those cases instead of prompting twice; names leave this set as
    /// they become real ITool implementations in later slices.
    /// </summary>
    private static readonly HashSet<string> SwitchSelfConfirmingTools = new(StringComparer.Ordinal)
    {
        "open_application",
        "open_url", "run_command", "mouse_move", "click_at", "type_text", "key_press",
        "browser_back", "browser_forward", "scroll_at", "activate_window", "move_window",
        "set_window_state", "video_fullscreen", "set_volume", "set_mute", "media_control",
        "run_macro", "clipboard_read"
    };

    private async Task<ToolResult> DispatchBridgeToolAsync(
        ToolCall call,
        CancellationToken cancellationToken,
        bool recordDesktopReplyState)
    {
        var allowedFolders = CurrentBridgeInvocation.Value?.AllowedFolders;
        return await ExecuteToolCoreAsync(call, cancellationToken, recordDesktopReplyState, allowedFolders);
    }

    private Task<bool> ConfirmFromPolicyGateAsync(
        string toolName,
        string action,
        string detail,
        bool alwaysAsk,
        CancellationToken cancellationToken)
    {
        if (SwitchSelfConfirmingTools.Contains(toolName) &&
            string.Equals(action, toolName, StringComparison.Ordinal))
        {
            // Legacy self-confirming switch cases: the gate's own pre-confirmation is
            // skipped because the case asks with its own argument-specific detail.
            // A migrated tool (run_macro) calls context.ConfirmAsync with the resolved
            // action text, which is intentionally not bypassed.
            return Task.FromResult(true);
        }

        return ConfirmToolAsync(action, detail, alwaysAsk);
    }

    private static JsonElement ParseToolArguments(string? arguments)
    {
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            try
            {
                using var document = JsonDocument.Parse(arguments);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return document.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                // Malformed arguments are reported by the tool/switch as before.
            }
        }

        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    private Harness.ITool ResolveBridgeTool(ToolCall call)
    {
        var registered = _chatClient.Registry.Get(call.Name);
        if (registered is not null)
        {
            return registered;
        }

        // Unknown names still flow through the gate and then the legacy switch, which
        // returns today's "unknown tool" error text.
        var definition = new Harness.ToolDefinition(call.Name, "", ParseToolArguments("{}"));
        return new Harness.GenericTool(definition, Harness.RiskLevel.ReadOnly, false, true, async (_, context, ct) =>
        {
            var original = Harness.BridgeCallStates.GetCall(context) ?? call;
            var rich = await DispatchBridgeToolAsync(original, ct, Harness.BridgeCallStates.GetRecordDesktopReplyState(context));
            Harness.BridgeCallStates.SetResult(context, rich);
            return new Harness.ToolResult(true, rich.Text);
        });
    }

    private async Task<ToolResult> ExecuteThroughPolicyGateAsync(
        ToolCall call,
        CancellationToken cancellationToken,
        bool recordDesktopReplyState,
        IReadOnlyList<string>? allowedFolders)
    {
        if (recordDesktopReplyState)
        {
            // Any tool call marks this reply as an agent task: when it finishes the epoch
            // closes (see SendAsync) so its context is not carried into the next task.
            _replyUsedTools = true;
            _lastToolBoundary = _streamTextLength;
            _hasToolBoundary = true;
            if (_currentAssistant is not null)
            {
                // Keep only complete sentences as the progress preview while tools run;
                // a dangling fragment is removed (the status lines still show activity).
                _currentAssistant.Text = TrimToLatestCompleteSentences(_currentAssistant.Text);
            }
        }

        var tool = ResolveBridgeTool(call);
        var arguments = ParseToolArguments(call.Arguments);
        var context = new Harness.ToolContext(
            confirm: (action, detail, alwaysAsk, ct) => ConfirmFromPolicyGateAsync(tool.Name, action, detail, alwaysAsk, ct),
            log: _log,
            allowedFolders: allowedFolders,
            networkReadOnly: false,
            artifacts: _artifactStore,
            settings: _settingsService.Settings);
        Harness.BridgeCallStates.SetCall(context, call);
        Harness.BridgeCallStates.SetRecordDesktopReplyState(context, recordDesktopReplyState);

        var previous = CurrentBridgeInvocation.Value;
        CurrentBridgeInvocation.Value = new BridgeInvocation(recordDesktopReplyState, allowedFolders);
        var previousScreenshotHook = Harness.Tools.SystemTools.ScreenshotRegionHook.Value;
        Harness.Tools.SystemTools.ScreenshotRegionHook.Value = (region, result) => RememberScreenshotRegion(region, result);
        var previousMacroContextFactory = Harness.Tools.MacroTools.MacroContextFactory.Value;
        Harness.Tools.MacroTools.MacroContextFactory.Value = CreateMacroContext;
        Harness.ToolResult gateResult;
        try
        {
            gateResult = await _policyGate.GateAsync(tool, arguments, context, cancellationToken);
        }
        finally
        {
            Harness.Tools.MacroTools.MacroContextFactory.Value = previousMacroContextFactory;
            Harness.Tools.SystemTools.ScreenshotRegionHook.Value = previousScreenshotHook;
            CurrentBridgeInvocation.Value = previous;
        }

        if (gateResult.Ok && Harness.BridgeCallStates.TryGetResult(context, out var rich))
        {
            return rich;
        }

        if (gateResult.ErrorKind == "cancelled" || cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ToolResult("Error: cancelled.");
        }

        if (gateResult.ErrorKind == "denied")
        {
            return ToolDenied(call.Name);
        }

        if (!gateResult.Ok)
        {
            if (gateResult.ErrorKind == "refused")
            {
                return new ToolResult("Error: " + (gateResult.Error ?? "refused"));
            }

            _log($"[app] {call.Name} failed: {gateResult.Error}");
            if (recordDesktopReplyState) SetActionStatus($"✗ {call.Name}: {gateResult.Error}");
            return new ToolResult($"Error: {call.Name} failed: {gateResult.Error}");
        }

        return new ToolResult(gateResult.Summary);
    }

    private async Task<ToolResult> ExecuteToolCoreAsync(
        ToolCall call,
        CancellationToken cancellationToken,
        bool recordDesktopReplyState,
        IReadOnlyList<string>? allowedFolders)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            switch (call.Name)
            {
                case "list_bookmarks":
                {
                    var query = GetStringArg(call.Arguments, "query");
                    var limit = GetNumberArg(call.Arguments, "limit", 100);
                    _log($"[app] list_bookmarks: \"{query}\" limit={limit:0}");
                    var bookmarks = PcTools.ListBookmarks(query, (int)Math.Clamp(limit <= 0 ? 100 : limit, 1, 300));
                    PcTools.NoteTaskObservedText(bookmarks);
                    return bookmarks;
                }
                case "list_history":
                {
                    var query = GetStringArg(call.Arguments, "query");
                    var limit = GetNumberArg(call.Arguments, "limit", 30);
                    var mediaOnly = GetBoolArg(call.Arguments, "media_only");
                    _log($"[app] list_history: \"{query}\" media_only={mediaOnly} limit={limit:0}");
                    var history = PcTools.ListHistory(query, (int)Math.Clamp(limit <= 0 ? 30 : limit, 1, 300), mediaOnly);
                    PcTools.NoteTaskObservedText(history);
                    return history;
                }
                case "open_application":
                {
                    var name = GetStringArg(call.Arguments, "name");
                    var arguments = GetStringArg(call.Arguments, "arguments");
                    if (!await ConfirmToolAsync("Open application", $"Application: {name}\nArguments: {arguments}"))
                    {
                        _log($"[app] open_application: {name} (denied)");
                        return ToolDenied(call.Name);
                    }

                    _log($"[app] open_application: {name}");
                    if (!string.IsNullOrWhiteSpace(name)) _taskApp = name.Trim();
                    var openedApp = await PcTools.OpenApplicationAndLocateAsync(name, arguments, cancellationToken);
                    if (openedApp.Region is not null)
                    {
                        RememberScreenshotRegion(openedApp.Region, openedApp.Result);
                        _log($"[app] open_application: located window on {PcTools.DescribeRegion(openedApp.Region)}");
                    }
                    return WithStatus("open_application", openedApp.Result);
                }
                case "open_url":
                {
                    var url = GetStringArg(call.Arguments, "url");
                    var browser = GetStringArg(call.Arguments, "browser");
                    var newWindow = GetBoolArg(call.Arguments, "new_window");
                    var guessedSearchConflict = PcTools.GuessedSearchUrlConflict(url);
                    if (guessedSearchConflict is not null)
                    {
                        _log($"[app] open_url refused: guessed search/filter URL {url}");
                        return WithStatus("open_url", guessedSearchConflict, "open_url: refused - guessed search/filter URL");
                    }
                    var detail = url +
                                 (newWindow ? "\n(in a new browser window)" : "") +
                                 (!string.IsNullOrWhiteSpace(browser) ? $"\nBrowser: {browser}" : "");
                    if (!await ConfirmToolAsync("Open URL", detail))
                    {
                        _log($"[app] open_url: {url} (denied)");
                        return ToolDenied(call.Name);
                    }

                    _log($"[app] open_url: {url} browser={browser} new_window={newWindow}");
                    PcTools.NoteTaskObservedUrl(url);
                    var openHost = TrainingIntegration.ExtractHost(url);
                    if (openHost.Length > 0) _taskHost = openHost;
                    SetActionStatus("… open_url: loading " + url);
                    var openedUrl = await PcTools.OpenUrlInBrowserAndLocateAsync(url, browser, newWindow, cancellationToken);
                    if (openedUrl.Region is not null)
                    {
                        RememberScreenshotRegion(openedUrl.Region, openedUrl.Result);
                        _log($"[app] open_url: located window on {PcTools.DescribeRegion(openedUrl.Region)}");
                    }
                    LogActionOutcome(call, openedUrl.Result);
                    return WithStatusAndPageHistory("open_url", openedUrl.Result);
                }
                case "run_command":
                {
                    var command = GetStringArg(call.Arguments, "command");
                    var browserCloseConflict = PcTools.BrowserCloseCommandConflict(command);
                    if (browserCloseConflict is not null)
                    {
                        _log("[app] run_command refused: browser window/tab close script");
                        return WithStatus("run_command", browserCloseConflict,
                            "? run_command: refused - use key_press ctrl+w for the task tab");
                    }
                    if (!await ConfirmToolAsync("Run command", Truncate(command, 4000)))
                    {
                        _log("[app] run_command (denied): {Truncate(command, 200)}");
                        return ToolDenied(call.Name);
                    }

                    _log($"[app] run_command: {Truncate(command, 200)}");
                    return WithStatus("run_command", await PcTools.RunCommandAsync(command, cancellationToken));
                }
                case "wait":
                {
                    var seconds = GetNumberArg(call.Arguments, "seconds", -1);
                    var monitor = GetStringArg(call.Arguments, "monitor");
                    var region = ResolveRegion(!string.IsNullOrWhiteSpace(monitor)
                        ? monitor
                        : GetStringArg(call.Arguments, "region"));

                    // Keep the wait inside the remaining inactivity budget (with a 2s
                    // safety margin): a long wait that outlasts the countdown would be
                    // cancelled mid-sleep and look like a failed task instead of progress.
                    var effectiveSeconds = seconds;
                    string? capNote = null;
                    double? hardCapSeconds = null;
                    if (_agentDeadline is { HasLimit: true } && seconds > 0)
                    {
                        var budget = Math.Max(0, _agentDeadline.Remaining.TotalSeconds - 2);
                        hardCapSeconds = budget;
                        if (seconds > budget)
                        {
                            effectiveSeconds = budget;
                            capNote = $" (Requested {seconds:0.#} seconds was capped to {effectiveSeconds:0.#} seconds so the wait stays within the agent inactivity timeout.)";
                        }
                    }

                    _log($"[app] wait: {effectiveSeconds:0.#} seconds (polling {NormalizeRegion(region)} screen)" +
                         (capNote is null ? "" : $" (requested {seconds:0.#}, capped to the inactivity budget)"));
                    SetActionStatus($"… wait: {effectiveSeconds:0.#}s");
                    // The wait polls about once per second and extends by another second
                    // while the browser still reports loading, bounded by the remaining
                    // inactivity budget (never past it).
                    var waitResult = await PcTools.WaitAsync(
                        effectiveSeconds, region, cancellationToken, hardCapSeconds);
                    if (capNote is not null) waitResult = waitResult with { Text = waitResult.Text + capNote };
                    RememberScreenshotRegion(region, waitResult);
                    return WithStatus("wait", waitResult);
                }
                case "screenshot_blocks":
                {
                    if (!TryParseScreenshotBlocksFocus(call, out var focus, out var focusError))
                    {
                        _log($"[app] screenshot_blocks: invalid focus_* ({focusError})");
                        return WithStatus("screenshot_blocks",
                            $"Error: invalid focus_* values: {focusError} Omit focus_* for a full-monitor scan.");
                    }
                    var monitor = GetStringArg(call.Arguments, "monitor");
                    var region = !string.IsNullOrWhiteSpace(monitor)
                        ? monitor
                        : GetStringArg(call.Arguments, "region");
                    var cols = (int)Math.Round(GetNumberArg(call.Arguments, "cols", 2));
                    var rows = (int)Math.Round(GetNumberArg(call.Arguments, "rows", 2));
                    var overlap = GetNumberArg(call.Arguments, "overlap", PcTools.DefaultBlockOverlapPercent);
                    var detailMaxSide = (int)Math.Round(GetNumberArg(call.Arguments, "detail_max_side",
                        PcTools.DefaultBlockDetailMaxSide));
                    var requestedCapRaw = GetNumberArg(call.Arguments, "max_total_image_tokens",
                        PcTools.DefaultMaxTotalImageTokens);
                    var requestedCap = double.IsFinite(requestedCapRaw)
                        ? (int)Math.Round(requestedCapRaw)
                        : PcTools.DefaultMaxTotalImageTokens;
                    var contextTokens = ChatClient.ResolveContextTokens(_settingsService.Settings, null);
                    var effectiveCap = PcTools.BlockTokenBudgetForContext(requestedCap, contextTokens);
                    var manifestOnly = effectiveCap <= 0;
                    var scan = await PcTools.CaptureScreenshotBlocksAsync(
                        region,
                        focus,
                        cols,
                        rows,
                        overlap,
                        detailMaxSide,
                        manifestOnly ? PcTools.DefaultMaxTotalImageTokens : effectiveCap,
                        PcTools.DefaultMaxBlocks,
                        cancellationToken,
                        manifestOnly);
                    var blockResult = BuildScreenshotBlocksResult(scan);
                    _log($"[app] screenshot_blocks: {scan.Blocks.Count} blocks, image_tokens={scan.TotalImageTokens}, " +
                         $"region={scan.Region}, grid={cols}x{rows}, detail_max_side={PcTools.NormalizeBlockDetailMaxSide(detailMaxSide)}" +
                         (scan.BudgetReduced ? $", budget={scan.BudgetNote}" : "") +
                         (manifestOnly ? " (manifest only: tight context)" : ""));
                    if (scan.Images.Count > 0)
                    {
                        RememberScreenshotRegion(scan.Region, blockResult);
                    }
                    return WithStatus("screenshot_blocks", blockResult);
                }
                case "mouse_move":
                {
                    var mx = GetNumberArg(call.Arguments, "x", -1);
                    var my = GetNumberArg(call.Arguments, "y", -1);
                    if (double.IsNaN(mx) || double.IsNaN(my) || mx < 0 || mx > 1000 || my < 0 || my > 1000)
                    {
                        _log("[app] mouse_move: invalid coordinates");
                        return WithStatus("mouse_move",
                            "Error: x and y must be numbers between 0 and 1000 (normalized screenshot coordinates). Take a screenshot first.");
                    }

                    if (!TryParseScreenshotCrop(call, out var crop, out var cropError))
                    {
                        _log($"[app] mouse_move: invalid crop_* ({cropError})");
                        return WithStatus("mouse_move",
                            $"Error: invalid crop_* values: {cropError} Omit crop_* to move in the full screenshot.");
                    }

                    var moveViewId = GetStringArg(call.Arguments, "view_id");
                    System.Drawing.Rectangle moveBounds = default;
                    // Same view identity contract as click_at/scroll_at: stale/missing
                    // view ids and conflicting region/crop values are refused.
                    if (!PcTools.TryResolveViewPoint(
                            moveViewId, GetStringArg(call.Arguments, "region"), crop,
                            mx, my, out var px, out var py, out var moveView, out moveBounds, out var viewError))
                    {
                        _log($"[app] mouse_move refused: {viewError}");
                        return WithStatus("mouse_move", viewError, "⚠ mouse_move: stale/ambiguous view");
                    }
                    var region = moveView.Region;

                    var moveConflict = PcTools.InputTargetConflictAtPoint(px, py);
                    if (moveConflict is not null)
                    {
                        _log("[app] mouse_move refused: foreground browser is not the task tab");
                        return WithStatus("mouse_move", moveConflict, "⚠ mouse_move: refused — not the task tab");
                    }

                    var moveOwnWindowConflict = PcTools.OwnWindowConflictAtPoint(px, py);
                    if (moveOwnWindowConflict is not null)
                    {
                        _log("[app] mouse_move refused: target is this chat window");
                        return WithStatus("mouse_move", moveOwnWindowConflict, "⚠ mouse_move: refused — target is this chat window");
                    }

                    var moveChromeConflict = await PcTools.BrowserChromeConflictAtPointAsync(
                        px, py, cancellationToken);
                    if (moveChromeConflict is not null)
                    {
                        _log($"[app] mouse_move refused: browser chrome at screen ({px},{py})");
                        var refusalShot = await PcTools.CaptureWindowViewAsync(null, null, null, cancellationToken);
                        return WithStatus("mouse_move", AttachChromeRefusalView(moveChromeConflict, refusalShot), "⚠ mouse_move: refused — browser chrome");
                    }

                    var detail =
                        $"Move mouse cursor to normalized ({mx:0}, {my:0}) = screen ({px}, {py}) on the {NormalizeRegion(region)} monitor (no click)." +
                        (moveView.Crop is { } zoomedMove ? $"\nAimed inside the zoomed view ({PcTools.DescribeCrop(zoomedMove)}); coordinates are across that zoomed image." : "") +
                        "\n\nApprove only if the latest screenshot shows that position is the intended target.";
                    // Capture the intended target window BEFORE the confirmation dialog;
                    // reactivate/revalidate it after approval before moving the cursor.
                    var intendedMoveHandle = PcTools.ResolvePointInputHandle(moveView, px, py);
                    if (!await ConfirmToolAsync("Move mouse", detail))
                    {
                        _log($"[app] mouse_move ({mx:0},{my:0}) denied");
                        return ToolDenied(call.Name);
                    }

                    var moveTargetRestore = await PcTools.RestoreAndRevalidateInputTargetAsync(
                        intendedMoveHandle, cancellationToken);
                    if (moveTargetRestore is not null)
                    {
                        _log($"[app] mouse_move refused: target not revalidated after confirmation: {moveTargetRestore}");
                        return WithStatus("mouse_move", moveTargetRestore, "⚠ mouse_move: refused — target not revalidated");
                    }

                    var moveLateConflict = await PcTools.InputTargetConflictAtPointAsync(
                        px, py, cancellationToken);
                    if (moveLateConflict is not null)
                    {
                        _log("[app] mouse_move refused: target browser is not the task tab");
                        return WithStatus("mouse_move", moveLateConflict, "⚠ mouse_move: refused — not the task tab");
                    }

                    var moveLateOwnWindow = PcTools.OwnWindowConflictAtPoint(px, py);
                    if (moveLateOwnWindow is not null)
                    {
                        _log("[app] mouse_move refused: target is this chat window (late check)");
                        return WithStatus("mouse_move", moveLateOwnWindow, "⚠ mouse_move: refused — target is this chat window");
                    }

                    var moveLateChrome = await PcTools.BrowserChromeConflictAtPointAsync(
                        px, py, cancellationToken);
                    if (moveLateChrome is not null)
                    {
                        _log($"[app] mouse_move refused: browser chrome at screen ({px},{py}) (late check)");
                        return WithStatus("mouse_move", moveLateChrome, "⚠ mouse_move: refused — browser chrome");
                    }

                    // Revalidate the view identity right before dispatching: the view must
                    // still be the current view for this task/tab.
                    if (!PcTools.TryResolveViewPoint(
                            moveViewId, GetStringArg(call.Arguments, "region"), crop,
                            mx, my, out px, out py, out moveView, out moveBounds, out var lateMoveViewError))
                    {
                        _log($"[app] mouse_move refused: {lateMoveViewError}");
                        return WithStatus("mouse_move", lateMoveViewError, "⚠ mouse_move: stale/ambiguous view");
                    }

                    _log($"[app] mouse_move: normalized ({mx:0},{my:0}) region={NormalizeRegion(moveView.Region)} view={moveView.ViewId}" +
                         (moveView.Crop is { } zoomedMoveLog ? $" {PcTools.DescribeCrop(zoomedMoveLog)}" : ""));
                    var moveResult = await PcTools.MoveCursorAsync(
                        mx, my, moveView.Region, cancellationToken, moveView.Crop, moveBounds,
                        moveView.WindowScoped ? moveView.WindowHandle : IntPtr.Zero);
                    RememberScreenshotRegion(moveView.Region, moveResult);
                    LogActionOutcome(call, moveResult);
                    return WithStatus("mouse_move", moveResult);
                }
                case "click_at":
                {
                    var cx = GetNumberArg(call.Arguments, "x", -1);
                    var cy = GetNumberArg(call.Arguments, "y", -1);
                    if (double.IsNaN(cx) || double.IsNaN(cy) || cx < 0 || cx > 1000 || cy < 0 || cy > 1000)
                    {
                        _log("[app] click_at: invalid coordinates");
                        return WithStatus("click_at",
                            "Error: x and y must be numbers between 0 and 1000 (normalized screenshot coordinates). Take a screenshot first.");
                    }

                    if (!TryParseScreenshotCrop(call, out var crop, out var cropError))
                    {
                        _log($"[app] click_at: invalid crop_* ({cropError})");
                        return WithStatus("click_at",
                            $"Error: invalid crop_* values: {cropError} Omit crop_* to click in the full screenshot.");
                    }

                    var button = GetStringArg(call.Arguments, "button");
                    var doubleClick = GetBoolArg(call.Arguments, "double_click");
                    var clickViewId = GetStringArg(call.Arguments, "view_id");
                    System.Drawing.Rectangle clickBounds = default;
                    // Consume the view identity the coordinates were aimed from: stale/older
                    // view ids, missing view ids and conflicting region/crop values are
                    // rejected instead of silently reusing the latest mutable crop.
                    if (!PcTools.TryResolveViewPoint(
                            clickViewId, GetStringArg(call.Arguments, "region"), crop,
                            cx, cy, out var px, out var py, out var clickView, out clickBounds, out var viewError))
                    {
                        _log($"[app] click_at refused: {viewError}");
                        return WithStatus("click_at", viewError, "✗ click_at: stale/ambiguous view");
                    }
                    var region = clickView.Region;
                    var effectiveCrop = clickView.Crop;

                    // Do not click a page that still reports loading: the layout can shift
                    // under the aimed coordinates. The gate checks about once per second
                    // and, if still loading, returns a fresh screenshot instead of pressing.
                    var clickLoadingBlock = await BrowserLoadingGateAsync("click_at", region, cancellationToken);
                    if (clickLoadingBlock is not null) return clickLoadingBlock;

                    // Input lands in whatever window is foreground: never let it reach the
                    // user's browser tab, and never click the browser's own chrome (tab strip,
                    // bookmarks/address bar). Stale crop coordinates mapped to the top of the
                    // window and opened an unrelated HP bookmark in a real task. Both are
                    // checked before asking the user to confirm an input that must not be sent.
                    var clickConflict = PcTools.InputTargetConflictAtPoint(px, py);
                    if (clickConflict is not null)
                    {
                        _log($"[app] click_at refused: foreground browser is not the task tab");
                        return WithStatus("click_at", clickConflict, "✗ click_at: refused — not the task tab");
                    }

                    var ownWindowConflict = PcTools.OwnWindowConflictAtPoint(px, py);
                    if (ownWindowConflict is not null)
                    {
                        _log($"[app] click_at refused: target is this chat window");
                        return WithStatus("click_at", ownWindowConflict, "✗ click_at: refused — target is this chat window");
                    }

                    var chromeConflict = await PcTools.BrowserChromeConflictAtPointAsync(
                        px, py, cancellationToken);
                    if (chromeConflict is not null)
                    {
                        _log($"[app] click_at refused: browser chrome at screen ({px},{py})");
                        var refusalShot = await PcTools.CaptureWindowViewAsync(null, null, null, cancellationToken);
                        return WithStatus("click_at", AttachChromeRefusalView(chromeConflict, refusalShot), "✗ click_at: refused — browser chrome");
                    }

                    var detail =
                        $"{(doubleClick ? "Double-click" : "Click")} ({(string.IsNullOrWhiteSpace(button) ? "left" : button)}) at normalized ({cx:0}, {cy:0}) = screen ({px}, {py}) on the {NormalizeRegion(region)} monitor." +
                        (effectiveCrop is { } zoomedClick ? $"\nAimed inside the zoomed view ({PcTools.DescribeCrop(zoomedClick)}); coordinates are across that zoomed image." : "") +
                        "\n\nApprove only if the latest screenshot shows that position is the intended target.";
                    // Capture the intended click target window BEFORE the confirmation
                    // dialog; reactivate/revalidate it after approval before dispatching.
                    var intendedClickHandle = PcTools.ResolvePointInputHandle(clickView, px, py);
                    if (!await ConfirmToolAsync("Click screen", detail))
                    {
                        _log($"[app] click_at ({cx:0},{cy:0}) denied");
                        return ToolDenied(call.Name);
                    }

                    var clickTargetRestore = await PcTools.RestoreAndRevalidateInputTargetAsync(
                        intendedClickHandle, cancellationToken);
                    if (clickTargetRestore is not null)
                    {
                        _log($"[app] click_at refused: target not revalidated after confirmation: {clickTargetRestore}");
                        return WithStatus("click_at", clickTargetRestore, "✗ click_at: refused — target not revalidated");
                    }

                    // Re-check right before sending: the approval interval may have let the
                    // user switch to another tab/browser.
                    var clickLateConflict = await PcTools.InputTargetConflictAtPointAsync(
                        px, py, cancellationToken);
                    if (clickLateConflict is not null)
                    {
                        _log("[app] click_at refused: target browser is not the task tab");
                        return WithStatus("click_at", clickLateConflict, "✗ click_at: refused — not the task tab");
                    }

                    // The chat window can regain the foreground while the confirmation is open.
                    var clickLateOwnWindow = PcTools.OwnWindowConflictAtPoint(px, py);
                    if (clickLateOwnWindow is not null)
                    {
                        _log("[app] click_at refused: target is this chat window (late check)");
                        return WithStatus("click_at", clickLateOwnWindow, "✗ click_at: refused — target is this chat window");
                    }

                    // Re-check the page rectangle too: the approval interval or a reflow may
                    // have moved the chrome, and a click must not land on browser controls.
                    var clickLateChrome = await PcTools.BrowserChromeConflictAtPointAsync(
                        px, py, cancellationToken);
                    if (clickLateChrome is not null)
                    {
                        _log($"[app] click_at refused: browser chrome at screen ({px},{py}) (late check)");
                        return WithStatus("click_at", clickLateChrome, "✗ click_at: refused — browser chrome");
                    }

                    // Revalidate the view identity right before dispatching: the view must
                    // still be the current view for this task/tab.
                    if (!PcTools.TryResolveViewPoint(
                            clickViewId, GetStringArg(call.Arguments, "region"), crop,
                            cx, cy, out px, out py, out clickView, out clickBounds, out var lateViewError))
                    {
                        _log($"[app] click_at refused: {lateViewError}");
                        return WithStatus("click_at", lateViewError, "✗ click_at: stale/ambiguous view");
                    }
                    // A window-scoped view follows its window, so report the monitor the
                    // window is on now (later default-region screenshots/waits use it too).
                    var clickRegion = clickView.WindowScoped ? (PcTools.RegionForBounds(clickBounds) ?? region) : region;

                    _log($"[app] click_at: normalized ({cx:0},{cy:0}) button={button} double={doubleClick} region={NormalizeRegion(clickRegion)} view={clickView.ViewId}" +
                         (effectiveCrop is { } zoomedLog ? $" {PcTools.DescribeCrop(zoomedLog)}" : ""));
                    var windowsBefore = WindowTools.SnapshotHandles();
                    var clickResult = await PcTools.ClickAtAsync(
                        cx, cy, button, doubleClick, clickRegion, cancellationToken, effectiveCrop, clickBounds,
                        clickView.WindowScoped ? clickView.WindowHandle : IntPtr.Zero);
                    await PcTools.NoteTaskTabAddressAsync(
                        WindowTools.ForegroundHandle(), cancellationToken);
                    RememberScreenshotRegion(clickRegion, clickResult);
                    LogActionOutcome(call, clickResult);
                    var popupNote = WindowTools.NewWindowNote(windowsBefore);
                    // Lead with the bounded factual list of pages/candidates this task already
                    // tried so it survives tool-result truncation and the model picks the next
                    // untried candidate instead of clicking the same one again.
                    return WithStatusAndPageHistory("click_at", clickResult with
                    {
                        Text = clickResult.Text + popupNote
                    });
                }
                case "type_text":
                {
                    var text = GetStringArg(call.Arguments, "text");
                    // submit=true types the text and presses Enter in the same round, so a
                    // search box / address bar is actually submitted (an unsubmitted query
                    // was read as "no results" in a real log).
                    var submit = GetBoolArg(call.Arguments, "submit");
                    if (!PcTools.TryParseTypingTarget(
                            GetStringArg(call.Arguments, "target"), out var typingTarget, out var targetError))
                    {
                        _log($"[app] type_text refused: {targetError}");
                        return WithStatus("type_text", targetError);
                    }
                    // Shortcut notation reaches the key handler in TypeTextAndObserveAsync;
                    // label the confirmation by what will actually happen.
                    var shortcutText = PcTools.IsShortcutNotation(text);
                    if (PcTools.IsLayoutShortcut(text))
                    {
                        _log("[app] type_text refused: browser layout shortcut");
                        return WithStatus("type_text",
                            "Refused: do not change the browser's layout (bookmarks/history sidebar or bookmarks toolbar); " +
                            "the user's browser layout must stay as it was.");
                    }
                    // Never type into the user's browser tab (Ctrl+T to create the task tab
                    // is the one allowed shortcut).
                    var typeConflict = PcTools.InputTargetConflict(WindowTools.ForegroundHandle());
                    if (typeConflict is not null && !PcTools.IsTabCreateShortcut(text))
                    {
                        _log("[app] type_text refused: foreground browser is not the task tab");
                        return WithStatus("type_text", typeConflict);
                    }
                    if (PcTools.IsTabCreateShortcut(text) && PcTools.HasLiveTaskTab())
                    {
                        _log("[app] type_text refused: task tab already exists");
                        return WithStatus("type_text",
                            "Refused: the task already has its own browser tab. Reuse it (open_url) or activate its window instead of opening another tab.");
                    }
                    if (shortcutText && IsAddressBarFocusKey(text) && PcTools.HasLiveTaskTab())
                    {
                        _log("[app] type_text refused: address-bar shortcut during browser task");
                        return WithStatus("type_text",
                            "Refused: never use the browser address bar for searches or navigation. Use the site's visible search box with type_text target=\"page_field\" or open_url with a known URL.");
                    }
                    if (!shortcutText && typingTarget == BrowserTypingTarget.PageField)
                    {
                        var repeatedSearch = PcTools.TaskSiteSearchConflict(text);
                        if (repeatedSearch is not null)
                        {
                            _log("[app] type_text refused: repeated site search");
                            return WithStatus("type_text", repeatedSearch, "type_text: refused - search already ran on this site");
                        }
                    }
                    // Typing a URL into a site search box (or a site query into the browser
                    // address bar) cannot work: check what actually has focus first.
                    if (!shortcutText)
                    {
                        var browserTextConflict = await PcTools.BrowserTextInputConflictAsync(text, typingTarget, cancellationToken);
                        if (browserTextConflict is not null)
                        {
                            _log("[app] type_text refused: wrong/unreadable browser field focus");
                            return WithStatus("type_text", browserTextConflict);
                        }
                    }
                    // A bare Ctrl+L focuses the address bar and barely changes the screen: label
                    // it as a focused address bar instead of a failed/no-change navigation.
                    var typeStatusOverride = IsAddressBarFocusKey(text)
                        ? "… type_text: address bar focused — never search via the address bar; use the site's visible search bar or open_url"
                        : null;
                    var typeDetail = shortcutText
                        ? $"Press: {text.Trim()} (keyboard shortcut - sent as a key press, not typed as text)"
                        : $"Type at the current cursor position:\n\n{Truncate(text, 2000)}";
                    if (submit && !shortcutText) typeDetail += "\nThen press Enter to submit.";
                    // Typing into a page field or submitting Enter while the page still
                    // reports loading can land in the wrong place: gate it like a press.
                    var typeRegionForGate = ResolveRegion(GetStringArg(call.Arguments, "region"));
                    var typeNeedsLoadGate = submit ||
                        (shortcutText && PcTools.NeedsBrowserLoadGateForKeys(text)) ||
                        (!shortcutText && typingTarget != BrowserTypingTarget.AddressBar);
                    if (typeNeedsLoadGate)
                    {
                        var typeLoadingBlock = await BrowserLoadingGateAsync("type_text", typeRegionForGate, cancellationToken);
                        if (typeLoadingBlock is not null) return typeLoadingBlock;
                    }
                    // Capture the intended target BEFORE the modal confirmation: closing
                    // the dialog can leave the chat/owner window foreground.
                    var intendedTypeHandle = PcTools.ResolveIntendedInputHandle(WindowTools.ForegroundHandle());
                    if (!await ConfirmToolAsync(shortcutText ? "Press key" : "Type text", typeDetail))
                    {
                        _log("[app] type_text denied");
                        return ToolDenied(call.Name);
                    }

                    // Reactivate the captured target and revalidate the browser tab/selected
                    // tab immediately before input; the typing flow revalidates focus again
                    // right before typing and again right before Enter.
                    var typeLateConflict = await PcTools.RestoreAndRevalidateInputTargetAsync(
                        intendedTypeHandle, cancellationToken,
                        skipBrowserConflict: PcTools.IsTabCreateShortcut(text) && !PcTools.HasLiveTaskTab());
                    if (typeLateConflict is not null)
                    {
                        _log("[app] type_text refused: target browser/field not revalidated after confirmation");
                        return WithStatus("type_text", typeLateConflict, typeStatusOverride);
                    }

                    _log($"[app] type_text: length={text.Length}" + (shortcutText ? " shortcut=true" : "") +
                         (submit ? " submit=True" : "") + $" target={typingTarget}" +
                         $" {PcTools.DescribeTaskTargetForDiagnostics()}");
                    var typeRegion = ResolveRegion(GetStringArg(call.Arguments, "region"));
                    var typeForeground = WindowTools.ForegroundHandle();
                    var typeTabBefore = PcTools.IsTabCreateShortcut(text)
                        ? await PcTools.SnapshotBrowserTabAsync(typeForeground, cancellationToken)
                        : null;
                    var typeResult = await PcTools.TypeTextAndObserveAsync(text, typeRegion, cancellationToken, submit, typingTarget);
                    if (shortcutText)
                    {
                        await PcTools.NoteKeyPressedAsync(
                            text, typeForeground, typeTabBefore, typeResult.Text, cancellationToken);
                        if (!typeResult.Text.StartsWith("Error", StringComparison.Ordinal))
                        {
                            PcTools.NoteLayoutToggle(text, typeForeground);
                        }
                    }
                    await PcTools.NoteTaskTabAddressAsync(
                        WindowTools.ForegroundHandle(), cancellationToken);
                    if (!shortcutText && typingTarget == BrowserTypingTarget.PageField &&
                        !typeResult.Text.StartsWith("Error", StringComparison.Ordinal) &&
                        typeResult.InputApplied == true)
                    {
                        if (submit && typeResult.SubmitAttempted == true && typeResult.SubmitBlocked != true)
                        {
                            PcTools.NoteTaskSiteSearch(text);
                        }
                        else
                        {
                            PcTools.NotePageFieldTyped(text);
                        }
                    }
                    RememberScreenshotRegion(typeRegion, typeResult);
                    LogActionOutcome(call, typeResult);
                    return WithStatusAndPageHistory("type_text", typeResult, typeStatusOverride);
                }
                case "key_press":
                case "browser_back":
                case "browser_forward":
                {
                    var isHistoryTool = call.Name is "browser_back" or "browser_forward";
                    var keys = call.Name switch
                    {
                        "browser_back" => "alt+left",
                        "browser_forward" => "alt+right",
                        _ => GetStringArg(call.Arguments, "keys")
                    };
                    var keyCombo = keys.Replace(" ", "").Replace("control", "ctrl", StringComparison.OrdinalIgnoreCase)
                        .ToLowerInvariant();
                    if (keyCombo == "ctrl+l")
                    {
                        _log("[app] key_press refused: address bar shortcut (never use address bar for searches)");
                        return WithStatus(call.Name,
                            "Refused: never use the browser address bar to search or navigate (Ctrl+L is refused). Use the site's visible search box with type_text target=\"page_field\" or open_url with a known URL.");
                    }
                    // A follow-up like "close the tab" starts a fresh request, so no
                    // current task tab exists even though the assistant opened one in the
                    // previous task. Close ONLY that remembered exact tab by identity;
                    // never fall through to the user's active tab or to PowerShell.
                    var closesLastOpenedTab = !isHistoryTool &&
                        PcTools.IsTabCloseShortcut(keys) &&
                        !PcTools.HasLiveTaskTab() &&
                        PcTools.HasLastOpenedTaskTab;
                    if (closesLastOpenedTab)
                    {
                        if (!await ConfirmToolAsync("Close task tab",
                                "Close ONLY the tab this assistant opened earlier (pinpointed by exact tab identity). Other tabs and windows stay open."))
                        {
                            _log($"[app] {call.Name} denied: {keys} (remembered task tab)");
                            return ToolDenied(call.Name);
                        }

                        _log($"[app] {call.Name}: {keys} (closing the exact previously opened task tab) " +
                             PcTools.DescribeTaskTargetForDiagnostics());
                        var closedLastTab = await PcTools.CloseLastOpenedTaskTabAsync(cancellationToken);
                        if (!string.IsNullOrEmpty(closedLastTab.Region))
                        {
                            RememberScreenshotRegion(closedLastTab.Region, closedLastTab.Result);
                        }
                        LogActionOutcome(call, closedLastTab.Result);
                        return WithStatus(call.Name, closedLastTab.Result);
                    }
                    if (isHistoryTool && !PcTools.HasLiveTaskTab())
                    {
                        _log($"[app] {call.Name} refused: no task browser tab");
                        return WithStatus(call.Name,
                            $"Refused: {call.Name} needs this task's own browser tab, and no task tab exists yet. " +
                            "Create it with open_url.");
                    }
                    if (PcTools.IsLayoutShortcut(keys))
                    {
                        _log($"[app] {call.Name} refused: browser layout shortcut");
                        return WithStatus(call.Name,
                            "Refused: do not change the browser's layout (bookmarks/history sidebar or bookmarks toolbar); " +
                            "the user's browser layout must stay as it was.");
                    }
                    var keyConflict = PcTools.InputTargetConflict(WindowTools.ForegroundHandle());
                    if (keyConflict is not null && !PcTools.IsTabCreateShortcut(keys))
                    {
                        _log($"[app] {call.Name} refused: foreground browser is not the task tab");
                        return WithStatus(call.Name, keyConflict);
                    }
                    if (PcTools.IsTabCreateShortcut(keys) && PcTools.HasLiveTaskTab())
                    {
                        _log($"[app] {call.Name} refused: task tab already exists");
                        return WithStatus(call.Name,
                            "Refused: the task already has its own browser tab. Reuse it (open_url) or activate its window instead of opening another tab.");
                    }
                    // Confirm the task tab finished loading before a press that acts on the
                    // page (Enter submit, reload, back/forward): pressing mid-load can hit
                    // the wrong thing. If still loading, no key is sent and a fresh
                    // screenshot is returned so the model waits and re-aims.
                    if (PcTools.NeedsBrowserLoadGateForKeys(keys))
                    {
                        var keyRegionForGate = ResolveRegion(GetStringArg(call.Arguments, "region"));
                        var keyLoadingBlock = await BrowserLoadingGateAsync(call.Name, keyRegionForGate, cancellationToken);
                        if (keyLoadingBlock is not null) return keyLoadingBlock;
                    }
                    // Capture the intended target BEFORE the modal confirmation so closing
                    // the dialog cannot leave keys going to the chat/owner window.
                    var intendedKeyHandle = PcTools.ResolveIntendedInputHandle(WindowTools.ForegroundHandle());
                    var keyConfirmAction = call.Name switch
                    {
                        "browser_back" => "Browser back",
                        "browser_forward" => "Browser forward",
                        _ => "Press key"
                    };
                    var keyConfirmDetail = isHistoryTool
                        ? $"Press: {keys} (browser history navigation in the task tab)"
                        : $"Press: {keys}";
                    if (!await ConfirmToolAsync(keyConfirmAction, keyConfirmDetail))
                    {
                        _log($"[app] {call.Name} denied: {keys}");
                        return ToolDenied(call.Name);
                    }

                    // Reactivate the captured target and revalidate the browser tab/selected
                    // tab immediately before the key is sent. Ctrl+T with no task tab yet is
                    // the one bypass for the tab guard.
                    var keyLateConflict = await PcTools.RestoreAndRevalidateInputTargetAsync(
                        intendedKeyHandle, cancellationToken,
                        skipBrowserConflict: PcTools.IsTabCreateShortcut(keys) && !PcTools.HasLiveTaskTab());
                    if (keyLateConflict is not null)
                    {
                        _log($"[app] {call.Name} refused: target browser not revalidated after confirmation");
                        return WithStatus(call.Name, keyLateConflict);
                    }

                    _log($"[app] {call.Name}: {keys} target={PcTools.DescribeTaskTargetForDiagnostics()}");
                    var windowsBefore = WindowTools.SnapshotHandles();
                    var keyRegion = ResolveRegion(GetStringArg(call.Arguments, "region"));
                    var keyForeground = WindowTools.ForegroundHandle();
                    var keyTabBefore = PcTools.IsTabCreateShortcut(keys)
                        ? await PcTools.SnapshotBrowserTabAsync(keyForeground, cancellationToken)
                        : null;
                    var keyResult = await PcTools.PressKeyAndObserveAsync(keys, keyRegion, cancellationToken);
                    await PcTools.NoteKeyPressedAsync(
                        keys, keyForeground, keyTabBefore, keyResult.Text, cancellationToken);
                    if (!keyResult.Text.StartsWith("Error", StringComparison.Ordinal))
                    {
                        PcTools.NoteLayoutToggle(keys, keyForeground);
                    }
                    var keyIsHistoryNavigation = isHistoryTool ||
                        keyCombo is "alt+left" or "alt+right";
                    await PcTools.NoteTaskTabAddressAsync(
                        WindowTools.ForegroundHandle(), cancellationToken,
                        // Going back/forward returns to the list page; updating the task URI
                        // must not count the list itself as a newly tried candidate.
                        recordPageAttempt: !keyIsHistoryNavigation);
                    if (keyCombo is "enter" or "return" &&
                        !keyResult.Text.StartsWith("Error", StringComparison.Ordinal) &&
                        keyResult.SubmitBlocked != true && keyResult.InputApplied == true)
                    {
                        PcTools.NotePendingPageFieldSubmitted();
                    }
                    RememberScreenshotRegion(keyRegion, keyResult);
                    LogActionOutcome(call, keyResult);
                    var popupNote = WindowTools.NewWindowNote(windowsBefore);
                    // A bare Ctrl+L focus barely changes the screen; say what it was.
                    var keyStatusOverride = IsAddressBarFocusKey(keys)
                        ? "… key_press: address bar focused — use use the site's visible search bar; never search via the address bar"
                        : null;
                    return WithStatusAndPageHistory(call.Name,
                        popupNote.Length == 0 ? keyResult : keyResult with { Text = keyResult.Text + popupNote },
                        keyStatusOverride);
                }
                case "scroll_at":
                {
                    var sx = GetNumberArg(call.Arguments, "x", -1);
                    var sy = GetNumberArg(call.Arguments, "y", -1);
                    var delta = GetNumberArg(call.Arguments, "delta_y", 0);
                    if (double.IsNaN(sx) || double.IsNaN(sy) || sx < 0 || sx > 1000 || sy < 0 || sy > 1000)
                    {
                        _log("[app] scroll_at: invalid coordinates");
                        return WithStatus("scroll_at",
                            "Error: x and y must be numbers between 0 and 1000 (normalized screenshot coordinates). Take a screenshot first.");
                    }

                    if (!TryParseScreenshotCrop(call, out var crop, out var cropError))
                    {
                        _log($"[app] scroll_at: invalid crop_* ({cropError})");
                        return WithStatus("scroll_at",
                            $"Error: invalid crop_* values: {cropError} Omit crop_* to scroll in the full screenshot.");
                    }

                    var scrollViewId = GetStringArg(call.Arguments, "view_id");
                    System.Drawing.Rectangle scrollBounds = default;
                    if (!PcTools.TryResolveViewPoint(
                            scrollViewId, GetStringArg(call.Arguments, "region"), crop,
                            sx, sy, out var px, out var py, out var scrollView, out scrollBounds, out var scrollViewError))
                    {
                        _log($"[app] scroll_at refused: {scrollViewError}");
                        return WithStatus("scroll_at", scrollViewError, "✗ scroll_at: stale/ambiguous view");
                    }
                    var region = scrollView.Region;
                    var effectiveCrop = scrollView.Crop;
                    var scrollConflict = PcTools.InputTargetConflictAtPoint(px, py);
                    if (scrollConflict is not null)
                    {
                        _log("[app] scroll_at refused: foreground browser is not the task tab");
                        return WithStatus("scroll_at", scrollConflict);
                    }
                    var detail = $"Scroll {(delta > 0 ? "down" : "up")} {Math.Abs(delta):0} wheel click(s) at normalized ({sx:0}, {sy:0}) = screen ({px}, {py}) on the {NormalizeRegion(region)} monitor." +
                                 (effectiveCrop is { } zoomedScroll ? $" Aimed inside the zoomed view ({PcTools.DescribeCrop(zoomedScroll)})." : "");
                    var intendedScrollHandle = PcTools.ResolvePointInputHandle(scrollView, px, py);
                    if (!await ConfirmToolAsync("Scroll screen", detail))
                    {
                        _log($"[app] scroll_at ({sx:0},{sy:0}) denied");
                        return ToolDenied(call.Name);
                    }

                    var scrollTargetRestore = await PcTools.RestoreAndRevalidateInputTargetAsync(
                        intendedScrollHandle, cancellationToken);
                    if (scrollTargetRestore is not null)
                    {
                        _log($"[app] scroll_at refused: target not revalidated after confirmation: {scrollTargetRestore}");
                        return WithStatus("scroll_at", scrollTargetRestore, "✗ scroll_at: refused — target not revalidated");
                    }

                    var scrollLateConflict = await PcTools.InputTargetConflictAtPointAsync(
                        px, py, cancellationToken);
                    if (scrollLateConflict is not null)
                    {
                        _log("[app] scroll_at refused: target browser is not the task tab");
                        return WithStatus("scroll_at", scrollLateConflict);
                    }

                    if (!PcTools.TryResolveViewPoint(
                            scrollViewId, GetStringArg(call.Arguments, "region"), crop,
                            sx, sy, out px, out py, out scrollView, out scrollBounds, out var lateScrollViewError))
                    {
                        _log($"[app] scroll_at refused: {lateScrollViewError}");
                        return WithStatus("scroll_at", lateScrollViewError, "✗ scroll_at: stale/ambiguous view");
                    }

                    _log($"[app] scroll_at: normalized ({sx:0},{sy:0}) delta_y={delta:0} region={NormalizeRegion(region)} view={scrollView.ViewId}" +
                         (effectiveCrop is { } zoomedScrollLog ? $" {PcTools.DescribeCrop(zoomedScrollLog)}" : ""));
                    var scrollResult = await PcTools.ScrollAtAsync(
                        sx, sy, delta, region, cancellationToken, effectiveCrop, scrollBounds,
                        scrollView.WindowScoped ? scrollView.WindowHandle : IntPtr.Zero);
                    RememberScreenshotRegion(region, scrollResult);
                    LogActionOutcome(call, scrollResult);
                    return WithStatusAndPageHistory("scroll_at", scrollResult);
                }
                case "search_training":
                {
                    var query = GetStringArg(call.Arguments, "query");
                    _log($"[app] search_training: \"{query}\"");
                    return TrainingIntegration.SearchTrainingText(_trainingStore, query, _log);
                }
                case "set_plan":
                {
                    var goal = GetStringArg(call.Arguments, "goal");
                    var steps = GetStringArrayArg(call.Arguments, "steps");
                    if (steps.Count == 0) steps = GetStringArrayArg(call.Arguments, "plan");
                    if (steps.Count == 0) return "Error: set_plan needs at least one step (argument 'steps': an array of step strings).";
                    _planGoal = goal.Trim();
                    _planSteps.Clear();
                    _planSteps.AddRange(steps.Select(s => s.Trim()).Where(s => s.Length > 0));
                    _planStatuses.Clear();
                    _planNotes.Clear();
                    _log($"[app] set_plan: {_planSteps.Count} step(s)" +
                         (string.IsNullOrWhiteSpace(_planGoal) ? "" : $", {_planGoal}"));
                    _planTouchedThisReply = true;
                    RenderPlanActivity();
                    return $"Plan recorded ({_planSteps.Count} steps) and shown to the user. " +
                           "Now execute step 1 (the first action tool will ask the user to confirm).";
                }
                case "update_plan":
                {
                    var stepNumber = (int)Math.Round(GetNumberArg(call.Arguments, "step", -1));
                    var status = GetStringArg(call.Arguments, "status").Trim().ToLowerInvariant();
                    var note = GetStringArg(call.Arguments, "note").Trim();
                    if (stepNumber < 1 || stepNumber > _planSteps.Count)
                    {
                        return _planSteps.Count == 0
                            ? "Error: no plan exists yet. Call set_plan first."
                            : $"Error: step {stepNumber} is out of range (the plan has {_planSteps.Count} steps, numbered 1-{_planSteps.Count}).";
                    }
                    if (status is not ("pending" or "in_progress" or "in progress" or "done" or "failed" or "blocked"))
                    {
                        return $"Error: unknown plan status '{status}' (use in_progress, done, failed or blocked).";
                    }
                    if (status == "in progress") status = "in_progress";
                    if (status != "failed" &&
                        _planStatuses.TryGetValue(stepNumber, out var currentStatus) &&
                        currentStatus == "failed")
                    {
                        _log($"[app] update_plan refused: step {stepNumber} is already failed");
                        return $"Error: step {stepNumber} is already failed and cannot be reopened. Call set_plan with the revised remaining steps to try a different approach, or continue with the next step.";
                    }
                    _planStatuses[stepNumber] = status;
                    if (note.Length > 0) _planNotes[stepNumber] = note;
                    _log($"[app] update_plan: step {stepNumber} -> {status}" +
                         (note.Length > 0 ? $" ({note})" : ""));
                    _planTouchedThisReply = true;
                    RenderPlanActivity();
                    if (status == "blocked")
                    {
                        return $"Step {stepNumber} marked blocked. Explain the blocker to the user and ask how to proceed; do not guess past it.";
                    }
                    if (status == "failed")
                    {
                        var hint = NextPlanStepHint();
                        return $"Step {stepNumber} marked failed. {(hint.EndsWith('.') ? hint : hint + ".")}";
                    }
                    return $"Step {stepNumber} marked {status}. Continue with the next step.";
                }
                case "set_candidates":
                {
                    var scope = GetStringArg(call.Arguments, "scope").Trim().ToLowerInvariant();
                    if (scope is not ("" or "replace" or "push"))
                    {
                        return $"Error: unknown candidate scope '{scope}' (use replace or push).";
                    }
                    var goal = GetStringArg(call.Arguments, "goal").Trim();
                    var labels = GetStringArrayArg(call.Arguments, "candidates");
                    if (labels.Count == 0)
                    {
                        return "Error: set_candidates needs at least one candidate (argument 'candidates': an array of candidate labels/sites).";
                    }
                    string? parentLabel = null;
                    if (scope == "push")
                    {
                        var current = PcTools.GetActiveTaskCandidate();
                        if (current is null)
                        {
                            return "Error: no active candidate list to push under; call set_candidates without scope='push' first.";
                        }
                        parentLabel = current.Label;
                        if (!PcTools.PushTaskCandidates(labels))
                        {
                            return "Error: could not start a sub-list under the current candidate.";
                        }
                    }
                    else
                    {
                        PcTools.SetTaskCandidates(labels.Select(ToTaskCandidateItem).ToList());
                    }
                    var entries = PcTools.SnapshotTaskCandidates();
                    var active = PcTools.GetActiveTaskCandidate();
                    if (entries.Length == 0 || active is null)
                    {
                        return "Error: set_candidates needs at least one non-empty candidate label.";
                    }
                    _log($"[app] set_candidates: {entries.Length} candidate(s)" + (goal.Length > 0 ? $", {goal}" : ""));
                    RenderPlanActivity();
                    var ledger = PcTools.DescribeTaskCandidateLedger();
                    return $"{ledger}\nActive candidate #1/{entries.Length}: {active.Label}" +
                           (string.IsNullOrEmpty(active.Hint) ? "" : $" ({active.Hint})") +
                           (string.IsNullOrEmpty(active.Target) ? "" : $" [target: {active.Target}]") +
                           (string.IsNullOrEmpty(active.Target) ? "" : $"\nFirst action: call open_url with {{\"url\":\"{active.Target}\"}} to load this candidate's site before searching or clicking.") +
                           "\nWork on this candidate only: try it, verify from the result whether it succeeded, then call " +
                           "candidate_result(status='success', note=...) if it worked, or candidate_result(status='failed', note=...) " +
                           "to advance to the next candidate. Do not retry a candidate that failed." +
                           (parentLabel is null ? "" :
                            $"\nSub-list started under '{parentLabel}'; the parent list is saved. " +
                            "Fail/block/skip each sub-candidate with candidate_result; when every sub-candidate is finished " +
                            "the parent candidate is marked failed and the next pending parent becomes active.");
                }
                case "candidate_result":
                {
                    var status = GetStringArg(call.Arguments, "status").Trim().ToLowerInvariant();
                    var note = GetStringArg(call.Arguments, "note").Trim();
                    if (!PcTools.HasTaskCandidates)
                    {
                        return "Error: no candidate list exists yet. Call set_candidates first.";
                    }
                    PcTools.TaskCandidateStatus? parsedStatus = status switch
                    {
                        "success" or "succeeded" or "done" => PcTools.TaskCandidateStatus.Succeeded,
                        "failed" or "fail" => PcTools.TaskCandidateStatus.Failed,
                        "blocked" => PcTools.TaskCandidateStatus.Blocked,
                        "skipped" or "skip" => PcTools.TaskCandidateStatus.Skipped,
                        _ => null
                    };
                    if (parsedStatus is null)
                    {
                        return $"Error: unknown candidate status '{status}' (use success, failed, blocked or skipped).";
                    }
                    var entries = PcTools.SnapshotTaskCandidates();
                    var total = entries.Length;
                    var finishedIndex = PcTools.ActiveTaskCandidateIndex;
                    var active = PcTools.GetActiveTaskCandidate();
                    if (active is null)
                    {
                        return PcTools.IsTaskCandidateLoopComplete
                            ? "Error: the candidate loop is already complete (a candidate succeeded). Report the verified result; call set_candidates only if the user asks to try a new list."
                            : "Error: all candidates exhausted — do not retry, report what was tried. " + PcTools.DescribeTaskCandidateLedger();
                    }
                    var finishedLabel = active.Label;
                    if (parsedStatus == PcTools.TaskCandidateStatus.Succeeded)
                    {
                        PcTools.MarkActiveTaskCandidateSucceeded(note);
                        _log($"[app] candidate_result: #{finishedIndex + 1}/{total} {finishedLabel} -> success" +
                             (note.Length > 0 ? $" ({note})" : ""));
                        RecordTrainingActionEvidence("candidate_result",
                            new ToolResult($"Candidate #{finishedIndex + 1}/{total} ({finishedLabel}) succeeded"),
                            successIsVerified: true);
                        RenderPlanActivity();
                        return $"Candidate #{finishedIndex + 1}/{total} ({finishedLabel}) succeeded" +
                               (note.Length > 0 ? $": {note}" : "") +
                               ". Loop complete — no further candidates. " + PcTools.DescribeTaskCandidateLedger() +
                               "\nReport the verified result to the user.";
                    }
                    var depthBefore = PcTools.TaskCandidateDepth;
                    var parentLabelBefore = PcTools.GetActiveParentTaskCandidateLabel();
                    var next = PcTools.MarkActiveTaskCandidate(parsedStatus.Value, note);
                    var depthAfter = PcTools.TaskCandidateDepth;
                    _log($"[app] candidate_result: #{finishedIndex + 1}/{total} {finishedLabel} -> {status}" +
                         (note.Length > 0 ? $" ({note})" : ""));
                    RenderPlanActivity();
                    var ledgerAfter = PcTools.DescribeTaskCandidateLedger();
                    if (next is null)
                    {
                        return "Error: all candidates exhausted — do not retry, report what was tried. " + ledgerAfter;
                    }
                    var entriesAfter = PcTools.SnapshotTaskCandidates();
                    var totalAfter = entriesAfter.Length;
                    var nextNumber = PcTools.ActiveTaskCandidateIndex + 1;
                    var returnedToParent = depthAfter < depthBefore
                        ? $"All options in the finished sub-list were tried; its parent candidate '{parentLabelBefore ?? finishedLabel}' was marked failed and the loop returned to the parent list.\n"
                        : "";
                    return $"Candidate #{finishedIndex + 1}/{total} ({finishedLabel}) marked {status}" +
                           (note.Length > 0 ? $": {note}" : "") +
                           $". {ledgerAfter}\n" + returnedToParent +
                           $"Active candidate #{nextNumber}/{totalAfter}: {next.Label}" +
                           (string.IsNullOrEmpty(next.Hint) ? "" : $" ({next.Hint})") +
                           (string.IsNullOrEmpty(next.Target) ? "" : $" [target: {next.Target}]") +
                           (string.IsNullOrEmpty(next.Target) ? "" : $"\nNext required action: call open_url with {{\"url\":\"{next.Target}\"}} now to load candidate #{nextNumber}; do not keep using the previous candidate's page.") +
                           "\nTry this candidate now; do not retry finished candidates. Verify success or call candidate_result again.";
                }
                case "activate_window":
                {
                    var window = GetStringArg(call.Arguments, "window");

                    // Resolve before confirming so the dialog can say whether this minimized
                    // browser will also get a dedicated task tab (the user's page is untouched).
                    var target = WindowTools.FindWindow(window);
                    var wasMinimized = target is not null && WindowTools.IsWindowMinimized(target.Handle);
                    var opensTaskTab = wasMinimized && target is not null &&
                                       PcTools.IsBrowserProcess(target.ProcessName) &&
                                       !PcTools.TaskTabIsElsewhere(target.Handle) &&
                                       !PcTools.IsTaskTabWindow(target.Handle);
                    var activateDetail = $"Window: {window}" + (opensTaskTab
                        ? "\n\nThis minimized browser will also get a NEW TAB for the task; the tab that was already open is left untouched."
                        : "");
                    if (!await ConfirmToolAsync("Activate window", activateDetail))
                    {
                        _log($"[app] activate_window denied: {window}");
                        return ToolDenied(call.Name);
                    }

                    _log($"[app] activate_window: {window}" + (wasMinimized ? " (was minimized)" : ""));
                    var activationText = target is not null
                        ? WindowTools.ActivateWindowByHandle(target.Handle)
                        : WindowTools.ActivateWindow(window);
                    var activationResult = new ToolResult(activationText);
                    string? tabStatusOverride = null;
                    if (target is not null)
                    {
                        PcTools.NoteTaskTargetWindow(target.Handle);
                        var tabNote = await PcTools.PrepareBrowserWindowForTaskAsync(
                            target, createTab: wasMinimized, cancellationToken);
                        if (tabNote is not null)
                        {
                            _log($"[app] activate_window browser tab: {FirstLine(tabNote.TrimStart(), 120)}");
                            activationResult = activationResult with { Text = activationText + tabNote };
                            if (tabNote.Contains("WARNING", StringComparison.OrdinalIgnoreCase) ||
                                tabNote.Contains("could not", StringComparison.OrdinalIgnoreCase))
                            {
                                tabStatusOverride = "⚠ activate_window: task tab not verified — use open_url or key_press 'ctrl+t'";
                            }
                        }
                        var winShot = await PcTools.CaptureWindowViewAsync(null, null, null, cancellationToken, explicitHandle: target.Handle);
                        activationResult = activationResult with
                        {
                            Text = activationResult.Text + "\n" + winShot.Text,
                            ImageDataUri = winShot.ImageDataUri,
                            ViewId = winShot.ViewId,
                            ImageWidth = winShot.ImageDataUri is not null ? winShot.Width : null,
                            ImageHeight = winShot.ImageDataUri is not null ? winShot.Height : null
                        };
                    }
                    return WithStatus("activate_window", activationResult, tabStatusOverride);
                }
                case "move_window":
                {
                    var window = GetStringArg(call.Arguments, "window");
                    var monitor = GetStringArg(call.Arguments, "monitor");
                    if (!await ConfirmToolAsync("Move window", $"Window: {window}\nMonitor: {monitor}", alwaysAsk: true))
                    {
                        _log($"[app] move_window denied: {window} -> {monitor}");
                        return ToolDenied(call.Name);
                    }
                    _log($"[app] move_window: {window} -> {monitor}");
                    var moveResult = WindowTools.MoveWindow(window, monitor);
                    PcTools.InvalidateBrowserLayoutCaches();
                    return WithStatus("move_window", moveResult);
                }
                case "set_window_state":
                {
                    var window = GetStringArg(call.Arguments, "window");
                    var state = GetStringArg(call.Arguments, "state");
                    if (!await ConfirmToolAsync("Set window state", $"Window: {window}\nState: {state}", alwaysAsk: true))
                    {
                        _log($"[app] set_window_state denied: {window} -> {state}");
                        return ToolDenied(call.Name);
                    }
                    _log($"[app] set_window_state: {window} -> {state}");
                    var stateResult = WindowTools.SetWindowState(window, state);
                    PcTools.InvalidateBrowserLayoutCaches();
                    return WithStatus("set_window_state", stateResult);
                }
                case "video_fullscreen":
                {
                    var window = GetStringArg(call.Arguments, "window");
                    var detail = (string.IsNullOrWhiteSpace(window)
                                     ? "Active window"
                                     : $"Window: {window}") +
                                 "\nToggle the video player's OWN fullscreen (the 'f' player shortcut), " +
                                 "so the video itself fills the screen - not the browser window.";
                    // Capture the playing window BEFORE confirmation so the 'f' key is
                    // reactivated/revalidated to it, never sent to the chat/owner window.
                    var intendedVideoHandle = PcTools.ResolveVideoFullscreenTargetHandle(window);
                    if (!await ConfirmToolAsync("Fullscreen video", detail, alwaysAsk: true))
                    {
                        _log($"[app] video_fullscreen denied: {(string.IsNullOrWhiteSpace(window) ? "(active window)" : window)}");
                        return ToolDenied(call.Name);
                    }

                    var videoRestore = await PcTools.RestoreAndRevalidateInputTargetAsync(
                        intendedVideoHandle, cancellationToken);
                    if (videoRestore is not null)
                    {
                        _log("[app] video_fullscreen refused: target not revalidated after confirmation");
                        return WithStatus("video_fullscreen", videoRestore, "✗ video_fullscreen: refused — target not revalidated");
                    }

                    _log($"[app] video_fullscreen: {(string.IsNullOrWhiteSpace(window) ? "(active window)" : window)}");
                    var fullscreenRegion = ResolveRegion(GetStringArg(call.Arguments, "region"));
                    var fullscreenResult = await PcTools.VideoFullscreenAndObserveAsync(
                        window, fullscreenRegion, cancellationToken, intendedVideoHandle);
                    PcTools.InvalidateBrowserLayoutCaches();
                    RememberScreenshotRegion(fullscreenRegion, fullscreenResult);
                    LogActionOutcome(call, fullscreenResult);
                    return WithStatus("video_fullscreen", fullscreenResult);
                }
                case "set_volume":
                {
                    var percent = GetNumberArg(call.Arguments, "percent", double.NaN);
                    if (double.IsNaN(percent)) return WithStatus("set_volume", "Error: set_volume needs a numeric 'percent' (0-100).");
                    var clamped = Math.Clamp(percent, 0, 100);
                    if (!await ConfirmToolAsync("Set volume", $"Set the default audio output volume to {clamped:0}%.", alwaysAsk: true))
                    {
                        _log($"[app] set_volume denied: {clamped:0}%");
                        return ToolDenied(call.Name);
                    }
                    _log($"[app] set_volume: {clamped:0}%");
                    var volume = await Task.Run(() => AudioControl.SetVolumePercent(clamped), cancellationToken);
                    return WithStatus("set_volume", FormatVolume(volume));
                }
                case "set_mute":
                {
                    var muted = GetBoolArg(call.Arguments, "muted");
                    if (!await ConfirmToolAsync(muted ? "Mute audio" : "Unmute audio",
                            muted ? "Mute the default audio output?" : "Unmute the default audio output?", alwaysAsk: true))
                    {
                        _log($"[app] set_mute denied: muted={muted}");
                        return ToolDenied(call.Name);
                    }
                    _log($"[app] set_mute: muted={muted}");
                    var volume = await Task.Run(() => AudioControl.SetMuted(muted), cancellationToken);
                    return WithStatus("set_mute", FormatVolume(volume));
                }
                case "media_control":
                {
                    var action = GetStringArg(call.Arguments, "action").Trim().ToLowerInvariant();
                    var key = action switch
                    {
                        "play_pause" or "playpause" or "play" or "pause" or "toggle" => "playpause",
                        "next" or "next_track" or "nexttrack" => "nexttrack",
                        "previous" or "prev" or "previous_track" or "prevtrack" => "prevtrack",
                        "stop" => "mediastop",
                        _ => ""
                    };
                    if (key.Length == 0)
                    {
                        return WithStatus("media_control",
                            $"Error: unknown media action '{action}' (use play_pause, next, previous or stop).");
                    }
                    if (!await ConfirmToolAsync("Media control", $"Media key: {action}", alwaysAsk: true))
                    {
                        _log($"[app] media_control denied: {action}");
                        return ToolDenied(call.Name);
                    }
                    _log($"[app] media_control: {action}");
                    return WithStatus("media_control", PcTools.KeyPress(key));
                }
                default:
                    return $"Error: unknown tool \"{call.Name}\".";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"[app] {call.Name} failed: {ex.Message}");
            if (recordDesktopReplyState) SetActionStatus($"✗ {call.Name}: {ex.Message}");
            return $"Error: {call.Name} failed: {ex.Message}";
        }
    }

    internal static bool MacroNeedsConfirmation(MacroDefinition macro) =>
        macro.Mutating || macro.NeedsConfirmationEveryTime;

    internal static bool MacroAlwaysAsks(MacroDefinition macro) => macro.NeedsConfirmationEveryTime;

    /// <summary>Human-readable confirmation text for a macro call (never raw JSON or clipboard contents).</summary>
    internal static string DescribeMacroAction(MacroDefinition macro, JsonElement args)
    {
        var lines = new List<string> { macro.Summary };
        if (args.ValueKind != JsonValueKind.Object) return string.Join("\n", lines);
        foreach (var property in args.EnumerateObject())
        {
            var value = property.Value;
            string rendered;
            if (macro.Name == "clipboard_copy" && string.Equals(property.Name, "text", StringComparison.OrdinalIgnoreCase))
            {
                rendered = value.ValueKind == JsonValueKind.String
                    ? $"({(value.GetString() ?? "").Length} character(s), contents hidden)"
                    : "(contents hidden)";
            }
            else if (value.ValueKind == JsonValueKind.String)
            {
                rendered = value.GetString() ?? "";
            }
            else
            {
                rendered = value.GetRawText();
            }
            rendered = rendered.Replace("\r", " ").Replace("\n", " ");
            if (rendered.Length > 160) rendered = rendered[..157] + "...";
            lines.Add($"{property.Name}: {rendered}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Resolves, validates and (when required) confirms a macro before executing it through
    /// <see cref="MacroContext"/>. Shared by the dispatcher and tests so confirmation policy
    /// can be verified without a live confirmation dialog.
    /// </summary>
    internal static async Task<ToolResult> RunMacroCoreAsync(
        string macroName,
        string? argumentsJson,
        MacroContext context,
        Func<MacroDefinition, JsonElement, Task<bool>> confirm,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var trimmedName = (macroName ?? "").Trim();
        if (!ToolMacros.TryGet(trimmedName, out var macro))
        {
            log($"[app] macro {trimmedName}: unknown (call list_macros)");
            return new ToolResult(ToolMacros.UnknownMacroMessage(trimmedName));
        }

        if (!ToolMacros.TryParseArguments(argumentsJson, out var args, out var error))
        {
            log($"[app] macro {macro.Name}: error (invalid arguments)");
            return new ToolResult(
                $"Error: run_macro arguments for \"{macro.Name}\" were invalid: {error} Call list_macros for argument hints.");
        }

        if (MacroNeedsConfirmation(macro))
        {
            var approved = await confirm(macro, args);
            if (!approved)
            {
                return new ToolResult(
                    $"Error: the user declined the {macro.Name} operation in the confirmation dialog. " +
                    "Do not retry it; explain what you wanted to do and ask how to proceed.");
            }
        }

        return await ToolMacros.ExecuteAsync(macro.Name, args, context, cancellationToken);
    }

    private MacroContext CreateMacroContext()
    {
        return new MacroContext
        {
            Log = line => _log(line),
            OpenUrlAsync = async (url, ct) =>
            {
                var opened = await PcTools.OpenUrlInBrowserAndLocateAsync(url, browser: null, newWindow: false, ct);
                var host = TrainingIntegration.ExtractHost(url);
                if (host.Length > 0) _taskHost = host;
                return new MacroOpenOutcome(opened.Result, opened.Region);
            },
            RememberRegion = (region, result) =>
            {
                if (!string.IsNullOrWhiteSpace(region)) RememberScreenshotRegion(region, result);
            }
        };
    }

    private static string GetRawJsonArg(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
                if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
                return value.GetRawText();
            }
        }
        catch
        {
            // Malformed arguments: the macro layer reports an actionable error.
        }

        return "";
    }

    private async Task<bool> ConfirmToolAsync(string action, string detail, bool alwaysAsk = false)
    {
        // Settings bypass: the user opted out of permission prompts entirely, so every
        // action runs immediately (the log still records each one).
        if (_settingsService.Settings.BypassToolConfirmations)
        {
            _log($"[app] {action} auto-approved (permission bypass is on in Settings)");
            _agentActionsApproved = true;
            return true;
        }

        if (SelfTrainingAutoApprove)
        {
            if (!alwaysAsk && !SelfTrainingRefusedActions.Contains(action, StringComparer.Ordinal))
            {
                _log($"[app] {action} auto-approved (self-training mode)");
                return true;
            }
            _log($"[app] {action} refused (self-training mode: action not allowed)");
            return false;
        }

        // One approval covers the rest of this task: the first action the user
        // approves in a reply auto-approves the remaining actions of that reply
        // (until it finishes or the agent no-progress timeout stops it). A denial approves
        // nothing, the next action asks again. Side-effect tools (volume, mute, fullscreen,
        // window move/state, media keys) pass alwaysAsk=true: those are never auto-approved,
        // so an unrequested layout/audio change is always visible to the user.
        if (_agentActionsApproved && !alwaysAsk)
        {
            _log($"[app] {action} auto-approved (first action already confirmed for this task)");
            return true;
        }

        var owner = _ownerProvider();
        // The quick-chat popup hides on focus loss; don't let it vanish under this dialog.
        (owner as QuickChatWindow)?.BeginModal();
        bool approved;
        // Pause the no-progress countdown while the user is deciding; the dialog is modal.
        _agentDeadline?.Pause();
        try
        {
            var choice = await Application.Current.Dispatcher.InvokeAsync(() => ConfirmDialog.Ask(owner!, action, detail));
            approved = choice == ConfirmResult.Approve;
        }
        finally
        {
            _agentDeadline?.Resume();
            (owner as QuickChatWindow)?.EndModal();
        }

        if (approved && !alwaysAsk)
        {
            _agentActionsApproved = true;
        }

        return approved;
    }

    /// <summary>Renders the current plan (and candidate loop ledger) into the assistant bubble's activity line (display-only).</summary>
    private void RenderPlanActivity()
    {
        if (_currentAssistant is null) return;
        var candidateLedger = PcTools.DescribeTaskCandidateLedger();
        if (_planSteps.Count == 0 && candidateLedger.Length == 0) return;
        var lines = new List<string>();
        if (_planSteps.Count > 0)
        {
            var done = _planStatuses.Values.Count(s => s == "done");
            lines.Add(string.IsNullOrWhiteSpace(_planGoal)
                ? $"Plan ({done}/{_planSteps.Count} done):"
                : $"Plan: {_planGoal} ({done}/{_planSteps.Count} done):");
            lines.Add("");
            for (var i = 0; i < _planSteps.Count; i++)
            {
                var stepNumber = i + 1;
                var status = _planStatuses.TryGetValue(stepNumber, out var value) ? value : "pending";
                var marker = status switch
                {
                    "done" => "[x]",
                    "failed" => "[!]",
                    "blocked" => "[!]",
                    "in_progress" => "[~]",
                    _ => "[ ]"
                };
                var note = _planStatuses.TryGetValue(stepNumber, out _) &&
                           _planNotes.TryGetValue(stepNumber, out var noteText) && noteText.Length > 0
                    ? $" ({noteText})"
                    : "";
                lines.Add($"{marker} {_planSteps[i]}{note}");
            }
        }
        if (candidateLedger.Length > 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(candidateLedger);
        }
        _currentAssistant.Activity = string.Join("\n", lines);
        RequestScroll();
    }

    private static string FormatVolume(AudioControl.VolumeState volume) =>
        volume.Success
            ? $"{volume.Device}: volume {volume.Percent:0}%, {(volume.Muted ? "muted" : "not muted")}."
            : $"Error: audio control failed ({volume.Error}). The volume could not be read/changed; continue without it or use run_command.";

    /// <summary>Result for a declined confirmation: also shows the denial as the bubble's status line.</summary>
    private string ToolDenied(string name)
    {
        SetActionStatus($"✗ {name}: the user declined");
        return $"Error: the user declined the {name} operation in the confirmation dialog. " +
               "Do not retry it; explain what you wanted to do and ask how to proceed.";
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars] + "\n…[truncated]";

    /// <summary>Finds the first http/https URL in a candidate label, trimmed of trailing punctuation.</summary>
    internal static string ExtractCandidateTarget(string? label)
    {
        if (string.IsNullOrEmpty(label)) return "";
        var start = -1;
        foreach (var prefix in new[] { "https://", "http://" })
        {
            var index = label.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (index >= 0 && (start < 0 || index < start)) start = index;
        }
        if (start < 0) return "";
        var end = start;
        while (end < label.Length && !char.IsWhiteSpace(label[end]) &&
               label[end] is not (')' or ']' or '>' or '"' or '\'' or ','))
        {
            end++;
        }
        return label[start..end].TrimEnd('.', ';', ':');
    }

    internal static PcTools.TaskCandidateItem ToTaskCandidateItem(string label)
    {
        var target = ExtractCandidateTarget(label);
        return new PcTools.TaskCandidateItem(label.Trim(), null, target.Length > 0 ? target : null);
    }

    private static string GetStringArg(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
            {
                return value.GetString() ?? "";
            }
        }
        catch
        {
            // Malformed arguments: treat as empty; the tool itself reports the problem.
        }

        return "";
    }

    /// <summary>Reads a string-array tool argument (also accepts a newline-separated string).</summary>
    private static List<string> GetStringArrayArg(string json, string name)
    {
        var results = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var text = item.GetString()?.Trim() ?? "";
                            if (text.Length > 0) results.Add(text);
                        }
                    }
                }
                else if (value.ValueKind == JsonValueKind.String)
                {
                    foreach (var line in (value.GetString() ?? "").Split('\n'))
                    {
                        var text = line.Trim().TrimStart('•', '-', '*', ' ').Trim();
                        if (text.Length > 0) results.Add(text);
                    }
                }
            }
        }
        catch
        {
            // Malformed arguments: treat as empty; the tool itself reports the problem.
        }

        return results;
    }

    private static double GetNumberArg(string json, string name, double fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
                {
                    return number;
                }
                if (value.ValueKind == JsonValueKind.String &&
                    double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Malformed arguments: fall back; the tool itself reports the problem.
        }

        return fallback;
    }

    private static bool GetBoolArg(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.True) return true;
                if (value.ValueKind == JsonValueKind.String &&
                    bool.TryParse(value.GetString(), out var parsed))
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Malformed arguments: treat as false.
        }

        return false;
    }

    // ---------------------------------------------------------------------
    // Composer / attachments
    // ---------------------------------------------------------------------

    /// <summary>Attaches a dropped/pasted file: images become attachments, text files are appended to the draft.</summary>
    public bool AttachFile(string path, bool showErrors)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();

        if (ImageExtensions.Contains(extension))
        {
            return TryAddImage(path);
        }

        if (TextExtensions.Contains(extension))
        {
            try
            {
                var content = ReadTextAttachment(path);

                var draft = DraftText;
                if (draft.Length > 0 && !draft.EndsWith('\n'))
                {
                    draft += Environment.NewLine;
                }

                DraftText = draft + content;
                return true;
            }
            catch (Exception ex)
            {
                if (showErrors) AddSystemMessage($"Could not read {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        else if (showErrors)
        {
            AddSystemMessage($"Ignored unsupported file: {Path.GetFileName(path)}");
        }

        return false;
    }

    /// <summary>Reads at most the first 100,000 chars of a text attachment without loading the whole file.</summary>
    internal static string ReadTextAttachment(string path)
    {
        const int MaxChars = 100_000;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[8192];
        var result = new StringBuilder(Math.Min(MaxChars, buffer.Length));
        var remaining = MaxChars;
        while (remaining > 0)
        {
            var read = reader.Read(buffer, 0, Math.Min(buffer.Length, remaining));
            if (read == 0) break;
            result.Append(buffer, 0, read);
            remaining -= read;
        }
        return result.ToString();
    }

    public bool TryAddImage(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new FileNotFoundException($"Could not find file '{path}'.", path);
            }
            if (info.Length == 0)
            {
                throw new InvalidDataException("File is empty.");
            }
            if (info.Length > MaxImageBytes)
            {
                AddSystemMessage($"{Path.GetFileName(path)} is too large (max 25 MB).");
                return false;
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > MaxImageBytes)
            {
                AddSystemMessage($"{Path.GetFileName(path)} is too large (max 25 MB).");
                return false;
            }

            var extension = Path.GetExtension(path).ToLowerInvariant();
            string dataUri;

            if (extension is ".png" or ".jpg" or ".jpeg")
            {
                var mime = extension == ".png" ? "image/png" : "image/jpeg";
                dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            }
            else
            {
                // Re-encode everything else as PNG so Basalt can decode it.
                var png = EncodePng(LoadBitmap(bytes));
                dataUri = "data:image/png;base64," + Convert.ToBase64String(png);
            }

            Attachments.Add(new PendingImage
            {
                DataUri = dataUri,
                Thumbnail = LoadBitmap(bytes),
                Name = Path.GetFileName(path)
            });

            return true;
        }
        catch (Exception ex)
        {
            AddSystemMessage($"Could not load {Path.GetFileName(path)}: {ex.Message}");
            return false;
        }
    }

    /// <returns>true when an image was taken from the clipboard.</returns>
    public bool TryAddClipboardImage()
    {
        try
        {
            if (!Clipboard.ContainsImage()) return false;

            var source = Clipboard.GetImage();
            if (source is null) return false;

            var png = EncodePng(source);
            Attachments.Add(new PendingImage
            {
                DataUri = "data:image/png;base64," + Convert.ToBase64String(png),
                Thumbnail = LoadBitmap(png),
                Name = "clipboard.png"
            });

            return true;
        }
        catch
        {
            // Clipboard access can fail if another app is holding the image.
            return false;
        }
    }

    public void RemoveAttachment(PendingImage image) => Attachments.Remove(image);

    internal static BitmapImage LoadBitmap(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    internal static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
