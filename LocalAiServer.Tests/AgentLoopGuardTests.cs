using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Covers the agent loop circuit-breaker (repeated identical observations, consecutive
/// refused/failed actions) and the tight-context tool-schema budget that frees room for
/// screenshots/thinking on 16k-window models.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class AgentLoopGuardTests
{
    private static readonly ChatTarget Target =
        new("http://127.0.0.1:0/v1/chat/completions", null, "local", false, "Local");

    [Fact]
    public void TightContext_ShortensToolSchemas_AndKeepsEveryTool()
    {
        var allTools = ChatClient.AllToolDefinitionsForTests();
        var fullTokens = ChatClient.EstimatePromptTokens(allTools);

        var fitted16k = ChatClient.FitToolsToContext(
            allTools, contextTokens: 16384, fullPromptTokens: 1700, compactPromptTokens: 1200,
            userQuery: "play my anime playlist");
        Assert.Equal(allTools.Length, fitted16k.Length);
        var fittedTokens = ChatClient.EstimatePromptTokens(fitted16k);
        Assert.True(fittedTokens < fullTokens, $"expected shortened schemas, got {fittedTokens} vs {fullTokens}");
        Assert.True(fittedTokens <= (long)(16384 * 0.35) + 1);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(fitted16k));
        var names = doc.RootElement.EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        foreach (var expected in new[] { "open_url", "screenshot", "click_at", "type_text", "list_bookmarks", "list_windows" })
        {
            Assert.Contains(expected, names);
        }

        // A 32k window keeps the full verbose descriptions.
        var fitted32k = ChatClient.FitToolsToContext(
            allTools, contextTokens: 32768, fullPromptTokens: 2400, compactPromptTokens: 1600,
            userQuery: "play my anime playlist");
        Assert.Equal(fullTokens, ChatClient.EstimatePromptTokens(fitted32k));
    }

    [Fact]
    public void RepeatSignature_IgnoresBookmarkAndHistoryPagingLimit()
    {
        var a = new ToolCall("1", "list_bookmarks", "{\"query\":\"Disney\",\"limit\":100}");
        var b = new ToolCall("2", "list_bookmarks", "{\"query\":\"disney\",\"limit\":20}");
        Assert.Equal(ChatClient.RepeatCallSignature(a), ChatClient.RepeatCallSignature(b));

        var c = new ToolCall("3", "list_history", "{\"query\":\"disney\",\"media_only\":true,\"limit\":30}");
        var d = new ToolCall("4", "list_history", "{\"query\":\"disney\",\"media_only\":false,\"limit\":50}");
        Assert.Equal(ChatClient.RepeatCallSignature(c), ChatClient.RepeatCallSignature(d));

        var differentQuery = new ToolCall("5", "list_bookmarks", "{\"query\":\"anime\",\"limit\":100}");
        Assert.NotEqual(ChatClient.RepeatCallSignature(a), ChatClient.RepeatCallSignature(differentQuery));

        Assert.True(ChatClient.IsConsecutiveObservationGuarded("list_windows"));
        Assert.True(ChatClient.IsConsecutiveObservationGuarded("screenshot"));
        Assert.False(ChatClient.IsConsecutiveObservationGuarded("wait"));
        Assert.False(ChatClient.IsConsecutiveObservationGuarded("click_at"));
    }

    [Fact]
    public async Task RepeatedIdenticalObservation_IsBlocked_AndStopsInsteadOfLoopingForever()
    {
        var handler = new AlwaysToolHandler("list_windows", "{}");
        var executed = 0;
        var chunks = new List<string>();

        using var chat = new ChatClient(new ResourceStore(), handler);
        await foreach (var chunk in chat.StreamWithToolsAsync(
                           Target,
                           new[] { new ChatTurn("user", "play my disney playlist", Array.Empty<string>()) },
                           new AppSettings(),
                           (call, token) =>
                           {
                               executed++;
                               return Task.FromResult(new ToolResult("Windows:\n[1] \"Firefox\" (firefox)"));
                           },
                           CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.True(executed <= 3, $"list_windows should be refused after repeats, executed {executed}");
        Assert.True(handler.Requests <= 10, $"loop should stop early, made {handler.Requests} requests");
        Assert.True(chat.LastReplyStalled);
        var output = string.Concat(chunks);
        Assert.Contains("stuck in a loop", output);
        Assert.Contains(handler.RequestBodies, body => body.Contains("STALL WARNING", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConsecutiveRefusedActions_WarnThenStopTheTask()
    {
        var handler = new AlwaysToolHandler("click_at", "{\"x\":870,\"y\":100,\"view_id\":\"v4\"}");
        var executed = 0;
        var chunks = new List<string>();

        using var chat = new ChatClient(new ResourceStore(), handler);
        await foreach (var chunk in chat.StreamWithToolsAsync(
                           Target,
                           new[] { new ChatTurn("user", "click the play button", Array.Empty<string>()) },
                           new AppSettings(),
                           (call, token) =>
                           {
                               executed++;
                               return Task.FromResult(new ToolResult(
                                   "Refused: target not revalidated after confirmation. No input was sent.",
                                   Dispatched: false));
                           },
                           CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.True(executed <= 5, $"refused loop should stop at the stall threshold, executed {executed}");
        Assert.True(chat.LastReplyStalled);
        var output = string.Concat(chunks);
        Assert.Contains("Agent stopped", output);
        Assert.Contains("STALL WARNING", handler.RequestBodies.LastOrDefault() ?? "");
    }

    [Fact]
    public void TrainingSkill_DoesNotMatchADifferentSubjectSharingGenericWords()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc));
        store.RecordOutcome(new TaskOutcome
        {
            Kind = OutcomeKind.VerifiedSuccess,
            IntentKey = "www-youtube-com-play-my-anime-playlist",
            Site = "www.youtube.com",
            Host = "www.youtube.com",
            Title = "play my anime playlist",
            TaskPattern = "play my anime playlist",
            Tags = new List<string> { "youtube", "anime", "playlist" },
            ExampleRequests = new List<string> { "play my anime playlist" },
            Steps = new List<SkillStep> { new() { Tool = "plan", VisibleLabel = "Open the anime playlist", ExpectedState = "Opened" } },
            Verifier = new List<string> { "Playlist playing" }
        });

        var exact = store.Retrieve("play my anime playlist");
        Assert.NotNull(exact.PrimarySkill);

        var other = store.Retrieve("play my disney playlist");
        Assert.Null(other.PrimarySkill);
        Assert.False(other.HasInjection);
    }

    [Fact]
    public async Task CandidateLoopGuard_ExhaustedCandidates_BlocksNavigationAndWebFetch()
    {
        PcTools.ResetTaskCandidateLoop();
        try
        {
            PcTools.SetTaskCandidates(new[] { "siteA", "siteB" });
            PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Failed, "no result");
            PcTools.MarkActiveTaskCandidate(PcTools.TaskCandidateStatus.Blocked, "login wall");
            Assert.True(PcTools.IsTaskCandidateLoopExhausted);

            var handler = new AlwaysToolHandler("web_fetch", "{\"url\":\"https://sitea.example/page\"}");
            var executed = 0;
            var chunks = new List<string>();
            using var chat = new ChatClient(new ResourceStore(), handler);
            await foreach (var chunk in chat.StreamWithToolsAsync(
                               Target,
                               new[] { new ChatTurn("user", "play my anime playlist from my bookmarks", Array.Empty<string>()) },
                               new AppSettings(),
                               (call, token) =>
                               {
                                   executed++;
                                   return Task.FromResult(new ToolResult("Content: ok"));
                               },
                               CancellationToken.None))
            {
                chunks.Add(chunk);
            }

            Assert.Equal(0, executed);
            Assert.True(chat.LastReplyStalled);
            Assert.Contains(handler.RequestBodies,
                body => body.Contains("all candidates exhausted", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(handler.RequestBodies,
                body => body.Contains("No further navigation or web_fetch attempts", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            PcTools.ResetTaskCandidateLoop();
        }
    }

    [Fact]
    public async Task CandidateLoopGuard_SameHostBudget_BlocksAndAdvancingCandidateResetsIt()
    {
        PcTools.ResetTaskCandidateLoop();
        try
        {
            PcTools.SetTaskCandidates(new[] { "siteA", "siteB" });
            var handler = new ScriptedHandler(new[]
            {
                ToolCallSse("c1", "web_fetch", "{\"url\":\"https://sitea.example/page1\"}"),
                ToolCallSse("c2", "web_fetch", "{\"url\":\"https://sitea.example/page2\"}"),
                ToolCallSse("c3", "web_fetch", "{\"url\":\"https://sitea.example/page3\"}"),
                ToolCallSse("c4", "web_fetch", "{\"url\":\"https://sitea.example/page4\"}"),
                ToolCallSse("c5", "candidate_result", "{\"status\":\"failed\",\"note\":\"no match\"}"),
                ToolCallSse("c6", "web_fetch", "{\"url\":\"https://sitea.example/page4\"}"),
                AssistantSse("Done.")
            });
            var fetches = 0;
            var candidateResults = 0;
            var chunks = new List<string>();
            using var chat = new ChatClient(new ResourceStore(), handler);
            await foreach (var chunk in chat.StreamWithToolsAsync(
                               Target,
                               new[] { new ChatTurn("user", "play my anime playlist from my bookmarks", Array.Empty<string>()) },
                               new AppSettings(),
                               (call, token) =>
                               {
                                   if (call.Name == "candidate_result")
                                   {
                                       candidateResults++;
                                       var next = PcTools.MarkActiveTaskCandidate(
                                           PcTools.TaskCandidateStatus.Failed, "no match");
                                       return Task.FromResult(new ToolResult(
                                           $"Candidate #1/2 (siteA) marked failed. Active candidate #2/2: {next?.Label}"));
                                   }

                                   fetches++;
                                   return Task.FromResult(new ToolResult($"Content of {call.Arguments}: ok", Dispatched: true));
                               },
                               CancellationToken.None))
            {
                chunks.Add(chunk);
            }

            Assert.Equal(4, fetches);
            Assert.Equal(1, candidateResults);
            Assert.Equal(1, PcTools.ActiveTaskCandidateIndex);
            var entries = PcTools.SnapshotTaskCandidates();
            Assert.Equal(PcTools.TaskCandidateStatus.Failed, entries[0].Status);
            Assert.Equal(PcTools.TaskCandidateStatus.Active, entries[1].Status);
            Assert.Contains(handler.RequestBodies,
                body => body.Contains("already 3 web/site attempts", StringComparison.OrdinalIgnoreCase));
            Assert.False(chat.LastReplyStalled);
        }
        finally
        {
            PcTools.ResetTaskCandidateLoop();
        }
    }

    private static string ToolCallSse(string id, string name, string argumentsJson)
    {
        var chunks = new object[]
        {
            new
            {
                choices = new object[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new object[]
                            {
                                new
                                {
                                    index = 0,
                                    id,
                                    type = "function",
                                    function = new { name, arguments = argumentsJson }
                                }
                            }
                        }
                    }
                }
            },
            new { choices = new object[] { new { delta = new { }, finish_reason = "tool_calls" } } }
        };
        return string.Concat(chunks.Select(c => "data: " + JsonSerializer.Serialize(c) + "\n\n")) + "data: [DONE]\n\n";
    }

    private static string AssistantSse(string content)
    {
        var chunks = new object[]
        {
            new { choices = new object[] { new { delta = new { content }, finish_reason = (string?)null } } },
            new { choices = new object[] { new { delta = new { }, finish_reason = "stop" } } }
        };
        return string.Concat(chunks.Select(c => "data: " + JsonSerializer.Serialize(c) + "\n\n")) + "data: [DONE]\n\n";
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses;

        public ScriptedHandler(IEnumerable<string> responses)
        {
            _responses = new Queue<string>(responses);
        }

        public int Requests { get; private set; }

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(body);
            Requests++;
            var sse = _responses.Count > 1 ? _responses.Dequeue() : _responses.Peek();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class AlwaysToolHandler : HttpMessageHandler
    {
        private readonly string _name;
        private readonly string _arguments;

        public AlwaysToolHandler(string name, string arguments)
        {
            _name = name;
            _arguments = arguments;
        }

        public int Requests { get; private set; }

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(body);
            Requests++;
            var sse = ToolCallSse($"call-{Requests}", _name, _arguments);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
