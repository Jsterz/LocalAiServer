using System;
using System.Collections.Generic;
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

[Collection("TaskCandidateState")]
public sealed class CandidateStallGuardTests
{
    private static readonly ChatTarget Target =
        new("http://127.0.0.1:0/v1/chat/completions", null, "local", false, "Local");

    [Fact]
    public async Task ActiveCandidate_StallWarnsThenBlocksActions()
    {
        PcTools.ResetTaskCandidateLoop();
        try
        {
            PcTools.SetTaskCandidates(new[] { "siteA", "siteB" });
            var script = new List<string>();
            for (var i = 0; i < 9; i++)
            {
                script.Add(ToolCallSse($"c{i + 1}", "click_at",
                    $"{{\"x\":{400 + i * 25},\"y\":500,\"view_id\":\"v1\"}}"));
            }
            script.Add(AssistantSse("Done."));
            var handler = new ScriptedHandler(script);
            var executed = 0;

            using var chat = new ChatClient(new ResourceStore(), handler);
            await foreach (var chunk in chat.StreamWithToolsAsync(
                               Target,
                               new[] { new ChatTurn("user", "search and play konosuba episode 1", Array.Empty<string>()) },
                               new AppSettings(),
                               (call, token) =>
                               {
                                   executed++;
                                   return Task.FromResult(new ToolResult(
                                       "Clicked (unverified, not settled).",
                                       InputApplied: true, Dispatched: true, Settled: false, ScreenChanged: false));
                               },
                               CancellationToken.None))
            {
            }

            Assert.Equal(6, executed);
            Assert.Contains(handler.RequestBodies, body => body.Contains("CANDIDATE STALL", StringComparison.Ordinal));
            Assert.Contains(handler.RequestBodies,
                body => body.Contains("candidate #1/2 (siteA) is stalled after 6 steps", StringComparison.Ordinal));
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
}
