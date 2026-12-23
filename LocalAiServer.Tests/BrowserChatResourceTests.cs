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
/// contract tests for LAN network chat and the Resources folder:
/// search_resources/read_resource are offered and execute through the shared ResourceStore
/// snapshot, read-only PC tools are always offered (their file access is folder-limited in
/// ChatController), and no write/edit/delete/download/open/run/click/type/key tool
/// definition is ever offered to network chat.
/// </summary>
public sealed class BrowserChatResourceTests
{
    private static readonly string[] ForbiddenBrowserChatTools =
    {
        "write_text_file", "edit_text_file", "append_text_file", "create_directory",
        "copy_file", "move_file", "delete_file", "download_file",
        "open_file", "open_application", "run_command", "open_url", "activate_window", "move_window",
        "set_window_state", "set_volume", "set_mute", "media_control", "video_fullscreen",
        "click_at", "mouse_move", "type_text", "key_press", "scroll_at",
        "browser_back", "browser_forward", "wait"
    };

    [Fact]
    public void BrowserChat_AlwaysOffersReadOnlyPcAndResourceAndWebTools_EvenWhenLegacyPcReadFlagIsOff()
    {
        var settings = new AppSettings { AllowBrowserPcRead = false };

        var names = ChatClient.BrowserToolNamesForTests(settings, hasResources: true);

        Assert.Contains("search_resources", names);
        Assert.Contains("read_resource", names);
        Assert.Contains("web_search", names);
        Assert.Contains("web_fetch", names);
        Assert.Contains("screenshot", names);
        Assert.Contains("list_directory", names);
        Assert.Contains("find_files", names);
        Assert.Contains("read_text_file", names);
        Assert.All(names, name => Assert.Contains(name, ChatClient.BrowserReadToolNames
            .Append("search_resources").Append("read_resource").Append("web_search").Append("web_fetch")));
        Assert.All(ForbiddenBrowserChatTools, forbidden =>
            Assert.DoesNotContain(forbidden, names));
    }

    [Fact]
    public void BrowserChat_PcReadOn_StillOffersOnlyReadOnlyPcTools_PlusResourcesAndWeb()
    {
        var settings = new AppSettings { AllowBrowserPcRead = true };

        var names = ChatClient.BrowserToolNamesForTests(settings, hasResources: true);

        Assert.Contains("search_resources", names);
        Assert.Contains("read_resource", names);
        Assert.Contains("web_search", names);
        Assert.Contains("web_fetch", names);
        Assert.Contains("screenshot", names);
        Assert.Contains("list_directory", names);
        Assert.Contains("read_text_file", names);
        Assert.All(names, name => Assert.Contains(name, ChatClient.BrowserReadToolNames
            .Append("search_resources").Append("read_resource").Append("web_search").Append("web_fetch")));
        Assert.All(ForbiddenBrowserChatTools, forbidden =>
            Assert.DoesNotContain(forbidden, names));
    }

    [Fact]
    public void BrowserChat_WithoutResources_StillOffersReadOnlyPcAndWebTools()
    {
        var settings = new AppSettings { AllowBrowserPcRead = false };

        var names = ChatClient.BrowserToolNamesForTests(settings, hasResources: false);

        Assert.Contains("web_search", names);
        Assert.Contains("web_fetch", names);
        Assert.Contains("screenshot", names);
        Assert.Contains("list_directory", names);
        Assert.Contains("read_text_file", names);
        Assert.DoesNotContain("search_resources", names);
        Assert.DoesNotContain("read_resource", names);
        Assert.All(names, name => Assert.Contains(name, ChatClient.BrowserReadToolNames
            .Append("web_search").Append("web_fetch")));
        Assert.All(ForbiddenBrowserChatTools, forbidden =>
            Assert.DoesNotContain(forbidden, names));
    }

    [Fact]
    public async Task BrowserChat_Stream_UsesSharedResourceSnapshot_ForSearchAndRead()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(
            Path.Combine(dir.Path, "field-manual.txt"),
            "Zebra field manual. The secret launch code is 4721.");

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);
        Assert.Single(store.Documents);
        var snapshot = store.Documents;

        var handler = new ScriptedStreamHandler(
            ToolCallSse("call-search", "search_resources", "{\"query\":\"zebra\"}"),
            ToolCallSse("call-read", "read_resource", "{\"path\":\"field-manual.txt\"}"),
            ContentSse("The zebra launch code is 4721."));

        var settings = new AppSettings { AllowBrowserPcRead = false };
        var target = new ChatTarget("http://127.0.0.1:0/v1", null, "local", false, "Local");
        var turns = new[] { new ChatTurn("user", "What is the zebra launch code?", Array.Empty<string>()) };

        using var chat = new ChatClient(store, handler);
        var chunks = new List<string>();
        await foreach (var chunk in chat.StreamBrowserChatAsync(
                           target, turns, settings, log: null, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        // Same ResourceStore snapshot is used before/after: no reload or copy happened.
        Assert.Same(snapshot, store.Documents);
        Assert.Contains("4721", string.Concat(chunks));

        Assert.Equal(3, handler.RequestBodies.Count);

        // Round 1 offered the Resources tools (and no PC/write/action tools) while PC read is off.
        using (var first = JsonDocument.Parse(handler.RequestBodies[0]))
        {
            var tools = first.RootElement.GetProperty("tools");
            var names = tools.EnumerateArray()
                .Select(t => t.GetProperty("function").GetProperty("name").GetString())
                .ToArray();
            Assert.Contains("search_resources", names);
            Assert.Contains("read_resource", names);
            Assert.Contains("screenshot", names);
            Assert.DoesNotContain("write_text_file", names);
            Assert.All(ForbiddenBrowserChatTools, forbidden =>
                Assert.DoesNotContain(forbidden, names));
        }

        // Round 2 carried the search_resources result (search ran against the shared store).
        Assert.Contains("field-manual.txt", handler.RequestBodies[1]);
        Assert.Contains("Reference material matching", handler.RequestBodies[1]);

        // Round 3 carried the read_resource result with the file's actual contents.
        Assert.Contains("The secret launch code is 4721.", handler.RequestBodies[2]);
    }

    [Fact]
    public async Task BrowserChat_Stream_RefusesMutatingToolCalls_EvenIfModelRequestsThem()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "notes.txt"), "Reference notes.");

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var targetFile = Path.Combine(dir.Path, "should-not-be-written.txt");
        var handler = new ScriptedStreamHandler(
            ToolCallSse("call-write", "write_text_file",
                JsonSerializer.Serialize(new { path = targetFile, content = "blocked" })),
            ContentSse("I cannot write files from network chat."));

        var settings = new AppSettings { AllowBrowserPcRead = false };
        var target = new ChatTarget("http://127.0.0.1:0/v1", null, "local", false, "Local");
        var turns = new[] { new ChatTurn("user", "Write a file on the PC.", Array.Empty<string>()) };

        using var chat = new ChatClient(store, handler);
        var chunks = new List<string>();
        await foreach (var chunk in chat.StreamBrowserChatAsync(
                           target, turns, settings, log: null, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Contains("not available in network chat", handler.RequestBodies[1]);
        Assert.False(File.Exists(targetFile));
        Assert.Contains("cannot write", string.Concat(chunks), StringComparison.OrdinalIgnoreCase);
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
