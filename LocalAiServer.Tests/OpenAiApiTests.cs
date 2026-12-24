using System;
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
/// Slice 10 tests for the OpenAI-compatible API surface: non-streaming
/// /v1/chat/completions response shape, verbatim caller-tool pass-through,
/// tool_calls surfacing, bearer-token auth, and 400 on malformed JSON.
/// </summary>
public sealed class OpenAiApiTests
{
    private const string HappyResponse =
        "{\"id\":\"up-1\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"remote\"," +
        "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Hello from engine\"},\"finish_reason\":\"stop\"}]}";

    private static ChatTarget Target() =>
        new("http://127.0.0.1:8080/v1", null, "active-model", false, "Local");

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public FakeHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public int Calls { get; private set; }
        public string? LastRequestUri { get; private set; }
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequestUri = request.RequestUri?.ToString();
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return _responder(request, LastRequestBody ?? "");
        }
    }

    [Fact]
    public async Task ChatCompletions_NonStreamHappyPath_ReturnsCompletionWithAssistantText()
    {
        var fake = new FakeHttpHandler((_, _) => JsonResponse(HappyResponse));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"active-model\",\"stream\":false,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        var result = await handler.ChatCompletionsAsync(
            body, null, new AppSettings(), Target(), null, CancellationToken.None);

        Assert.Equal(200, result.Status);
        Assert.Equal(1, fake.Calls);
        Assert.Equal("/v1/chat/completions", new Uri(fake.LastRequestUri!).AbsolutePath);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Payload));
        var root = json.RootElement;
        Assert.StartsWith("chatcmpl-", root.GetProperty("id").GetString());
        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.True(root.GetProperty("created").GetInt64() > 0);
        Assert.Equal("active-model", root.GetProperty("model").GetString());

        var choice = root.GetProperty("choices")[0];
        Assert.Equal(0, choice.GetProperty("index").GetInt32());
        Assert.Equal("assistant", choice.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("Hello from engine", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task ChatCompletions_ForwardsCallerToolsVerbatim_WithoutDesktopToolset()
    {
        const string callerTools =
            "[{\"type\":\"function\",\"function\":{\"name\":\"caller_tool\",\"description\":\"Caller tool\"," +
            "\"parameters\":{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}}}]";
        var requestBody =
            "{\"model\":\"ignored-model\",\"stream\":false,\"temperature\":0.2,\"max_tokens\":321," +
            "\"messages\":[{\"role\":\"system\",\"content\":\"be brief\"},{\"role\":\"user\",\"content\":\"hello\"}]," +
            "\"tools\":" + callerTools + "}";
        var fake = new FakeHttpHandler((_, _) => JsonResponse(HappyResponse));
        using var handler = new OpenAiApiHandler(fake);
        var settings = new AppSettings { Temperature = 0.7, MaxTokens = 8192 };

        var result = await handler.ChatCompletionsAsync(
            Encoding.UTF8.GetBytes(requestBody), null, settings, Target(), null, CancellationToken.None);

        Assert.Equal(200, result.Status);
        Assert.Equal(1, fake.Calls);

        using var sent = JsonDocument.Parse(fake.LastRequestBody!);
        var root = sent.RootElement;
        Assert.Equal("active-model", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal(0.2, root.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(321, root.GetProperty("max_tokens").GetInt32());

        var tools = root.GetProperty("tools");
        Assert.Equal(1, tools.GetArrayLength());
        var function = tools[0].GetProperty("function");
        Assert.Equal("caller_tool", function.GetProperty("name").GetString());
        Assert.Equal("Caller tool", function.GetProperty("description").GetString());
        Assert.True(function.GetProperty("parameters").GetProperty("properties").TryGetProperty("path", out _));

        var toolNames = tools.EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToArray();
        Assert.DoesNotContain("screenshot", toolNames);
        Assert.DoesNotContain("run_command", toolNames);

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("be brief", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("hello", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task ChatCompletions_ModelToolCalls_SurfaceInOpenAiFormat()
    {
        const string toolCallResponse =
            "{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"\"," +
            "\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"caller_tool\"," +
            "\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}";
        var fake = new FakeHttpHandler((_, _) => JsonResponse(toolCallResponse));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"read a.txt\"}]}");

        var result = await handler.ChatCompletionsAsync(
            body, null, new AppSettings(), Target(), null, CancellationToken.None);

        Assert.Equal(200, result.Status);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Payload));
        var choice = json.RootElement.GetProperty("choices")[0];
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        var call = choice.GetProperty("message").GetProperty("tool_calls")[0];
        Assert.Equal("call_1", call.GetProperty("id").GetString());
        Assert.Equal("function", call.GetProperty("type").GetString());
        Assert.Equal("caller_tool", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"path\":\"a.txt\"}", call.GetProperty("function").GetProperty("arguments").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer wrong-token")]
    [InlineData("Basic secret-token")]
    [InlineData("secret-token")]
    public async Task ChatCompletions_WithTokenSet_MissingOrBadHeaderReturns401(string? authorization)
    {
        var settings = new AppSettings { LocalApiToken = "secret-token" };
        var fake = new FakeHttpHandler((_, _) => JsonResponse(HappyResponse));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        var result = await handler.ChatCompletionsAsync(
            body, authorization, settings, Target(), null, CancellationToken.None);

        Assert.Equal(401, result.Status);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task ChatCompletions_WithMatchingBearerToken_Returns200()
    {
        var settings = new AppSettings { LocalApiToken = "secret-token" };
        var fake = new FakeHttpHandler((_, _) => JsonResponse(HappyResponse));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        var result = await handler.ChatCompletionsAsync(
            body, "Bearer secret-token", settings, Target(), null, CancellationToken.None);

        Assert.Equal(200, result.Status);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task ChatCompletions_BadJson_Returns400WithoutCallingModel()
    {
        var fake = new FakeHttpHandler((_, _) => JsonResponse(HappyResponse));
        using var handler = new OpenAiApiHandler(fake);

        var result = await handler.ChatCompletionsAsync(
            Encoding.UTF8.GetBytes("{not valid json"), null, new AppSettings(), Target(), null, CancellationToken.None);

        Assert.Equal(400, result.Status);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public void ListModels_ReturnsSingleResolvedModel()
    {
        using var handler = new OpenAiApiHandler(new FakeHttpHandler((_, _) => JsonResponse(HappyResponse)));

        var result = handler.ListModels(null, new AppSettings(), "resolved-model");

        Assert.Equal(200, result.Status);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Payload));
        var root = json.RootElement;
        Assert.Equal("list", root.GetProperty("object").GetString());
        var data = root.GetProperty("data");
        Assert.Equal(1, data.GetArrayLength());
        Assert.Equal("resolved-model", data[0].GetProperty("id").GetString());
        Assert.Equal("model", data[0].GetProperty("object").GetString());
        Assert.Equal("local-ai-server", data[0].GetProperty("owned_by").GetString());
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("Bearer wrong", 401)]
    [InlineData("Bearer secret-token", 200)]
    public void ListModels_HonorsBearerToken(string? authorization, int expectedStatus)
    {
        using var handler = new OpenAiApiHandler(new FakeHttpHandler((_, _) => JsonResponse(HappyResponse)));
        var settings = new AppSettings { LocalApiToken = "secret-token" };

        var result = handler.ListModels(authorization, settings, "resolved-model");

        Assert.Equal(expectedStatus, result.Status);
    }
}
