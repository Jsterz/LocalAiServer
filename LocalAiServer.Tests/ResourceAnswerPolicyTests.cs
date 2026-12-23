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
/// Regression tests for the resource-first answer flow: the offered tools must fit a
/// small local context window (adopted Ollama 4096), a model that writes a known tool
/// call as plain text still executes it, and the prompt states the
/// Resources (including subfolders) -> web search -> "I don't know" policy.
/// </summary>
public sealed class ResourceAnswerPolicyTests
{
    [Fact]
    public async Task SmallContext_OffersResourceAndWebTools_WithoutOverflowingTheWindow()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "manual.txt"), "The zebra launch code is 4721.");
        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var handler = new ScriptedStreamHandler(
            ToolCallSse("call-search", "search_resources", "{\"query\":\"zebra launch code\"}"),
            ContentSse("The zebra launch code is 4721."));
        var settings = new AppSettings { EngineKind = "LlamaCpp" };
        var target = new ChatTarget("http://127.0.0.1:0/v1", null, "qwen3.5:9b", false, "Local");
        var turns = new[] { new ChatTurn("user", "how to program my PTL?", Array.Empty<string>()) };
        var executed = new List<string>();

        using var chat = new ChatClient(store, handler);
        var chunks = new List<string>();
        await foreach (var chunk in chat.StreamWithToolsAsync(
                           target, turns, settings,
                           (call, ct) =>
                           {
                               executed.Add(call.Name);
                               return Task.FromResult<ToolResult>("Reference material matching \"zebra\":\n- manual.txt");
                           },
                           CancellationToken.None,
                           contextTokens: 4096))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(new[] { "search_resources" }, executed);
        Assert.Contains("4721", string.Concat(chunks));
        Assert.Equal(2, handler.RequestBodies.Count);

        using var first = JsonDocument.Parse(handler.RequestBodies[0]);
        var names = first.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()!)
            .ToArray();
        Assert.Contains("search_resources", names);
        Assert.Contains("read_resource", names);
        Assert.Contains("web_search", names);
        Assert.Contains("web_fetch", names);
        // The huge PC tool list must not be sent into the 4096-token window.
        Assert.True(names.Length <= 6, $"expected a small fitted tool set, got {names.Length} tools");
        Assert.True(handler.RequestBodies[0].Length < 20_000);
    }

    [Fact]
    public async Task PlainTextResourceToolCall_IsExecutedInsteadOfEndingTheReply()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "manual.txt"), "The zebra launch code is 4721.");
        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var handler = new ScriptedStreamHandler(
            ContentSse("Let me check.\n\nsearch_resources(\"zebra launch code\")"),
            ContentSse("The zebra launch code is 4721."));
        var settings = new AppSettings { EngineKind = "LlamaCpp" };
        var target = new ChatTarget("http://127.0.0.1:0/v1", null, "qwen3.5:9b", false, "Local");
        var turns = new[] { new ChatTurn("user", "What is the zebra launch code?", Array.Empty<string>()) };
        var executed = new List<ToolCall>();

        using var chat = new ChatClient(store, handler);
        var chunks = new List<string>();
        await foreach (var chunk in chat.StreamWithToolsAsync(
                           target, turns, settings,
                           (call, ct) =>
                           {
                               executed.Add(call);
                               return Task.FromResult<ToolResult>("Reference material matching \"zebra launch code\":\n- manual.txt");
                           },
                           CancellationToken.None,
                           contextTokens: 4096))
        {
            chunks.Add(chunk);
        }

        var call = Assert.Single(executed);
        Assert.Equal("search_resources", call.Name);
        Assert.Contains("zebra launch code", call.Arguments);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Contains("Reference material matching", handler.RequestBodies[1]);
        Assert.Contains("4721", string.Concat(chunks));
    }

    [Fact]
    public void ParseTextToolCalls_ParsesSearchAndReadCalls()
    {
        var tools = new object[]
        {
            new { type = "function", function = new { name = "search_resources", description = "search", parameters = new { type = "object" } } },
            new { type = "function", function = new { name = "read_resource", description = "read", parameters = new { type = "object" } } },
            new { type = "function", function = new { name = "web_search", description = "web", parameters = new { type = "object" } } }
        };

        var calls = ChatClient.ParseTextToolCalls(
            "- search_resources(\"PTL programming configuration setup\")\n- read_resource(\"VMS_Operations_and_Maintenance_Manual.pdf\", 0)",
            tools);

        Assert.Equal(2, calls.Count);
        Assert.Equal("search_resources", calls[0].Name);
        Assert.Equal("PTL programming configuration setup", JsonDocument.Parse(calls[0].Arguments).RootElement.GetProperty("query").GetString());
        Assert.Equal("read_resource", calls[1].Name);
        using var args = JsonDocument.Parse(calls[1].Arguments);
        Assert.Equal("VMS_Operations_and_Maintenance_Manual.pdf", args.RootElement.GetProperty("path").GetString());
        Assert.Equal(0, args.RootElement.GetProperty("offset").GetInt32());
    }

    [Fact]
    public void ToolHint_StatesResourcesThenWebThenDontKnowPolicy()
    {
        var withResources = ChatClient.BuildToolHint(new AppSettings(), hasResources: true);
        Assert.Contains("subfolders", withResources, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("search_resources", withResources);
        Assert.Contains("web_search", withResources);
        Assert.Contains("don't know", withResources, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Never write a tool call as plain text", withResources);

        var withoutResources = ChatClient.BuildToolHint(new AppSettings(), hasResources: false);
        Assert.Contains("web_search", withoutResources);
        Assert.Contains("don't know", withoutResources, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResourceStore_SearchesAndReadsFilesInSubfolders()
    {
        using var dir = new TestDirectory();
        var nested = Path.Combine(dir.Path, "Manuals", "PTL");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "programming.txt"), "PTL programming: hold X while powering on.");

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var document = Assert.Single(store.Documents);
        Assert.Equal("Manuals/PTL/programming.txt", document.RelativePath);

        var search = await store.SearchAsync("PTL programming");
        Assert.Contains("Manuals/PTL/programming.txt", search);
        Assert.Contains("hold X while powering on", search);

        var read = await store.ReadAsync("Manuals/PTL/programming.txt");
        Assert.Contains("hold X while powering on", read);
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

    private static string ContentSse(string content)
    {
        var chunks = new object[]
        {
            new { choices = new object[] { new { delta = new { content } } } },
            new { choices = new object[] { new { delta = new { }, finish_reason = "stop" } } }
        };
        return string.Concat(chunks.Select(c => "data: " + JsonSerializer.Serialize(c) + "\n\n")) + "data: [DONE]\n\n";
    }

    private sealed class ScriptedStreamHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses;

        public ScriptedStreamHandler(params string[] responses)
        {
            _responses = new Queue<string>(responses);
        }

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(body);
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("Unexpected extra chat request.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
