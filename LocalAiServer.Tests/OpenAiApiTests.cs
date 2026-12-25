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
    public void BuildPayload_ForwardsStandardFields_AndMapsMaxCompletionTokens()
    {
        const string request =
            "{\"model\":\"caller-model\",\"stream\":false,\"stream_options\":{\"include_usage\":true}," +
            "\"temperature\":1.25,\"max_completion_tokens\":512," +
            "\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]," +
            "\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"caller_tool\"}}]," +
            "\"tool_choice\":\"auto\",\"parallel_tool_calls\":false," +
            "\"response_format\":{\"type\":\"json_object\"},\"stop\":[\"END\",\"STOP\"]," +
            "\"top_p\":0.9,\"seed\":42,\"presence_penalty\":0.3,\"frequency_penalty\":-0.2," +
            "\"logit_bias\":{\"123\":1},\"user\":\"caller-1\",\"reasoning_effort\":\"high\"}";
        using var document = JsonDocument.Parse(request);
        var payload = OpenAiApiHandler.BuildPayload(
            document.RootElement, Target(), new AppSettings { Temperature = 0.7, MaxTokens = 8192 });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var root = json.RootElement;

        Assert.Equal("active-model", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal(1.25, root.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(512, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(2, root.GetProperty("stop").GetArrayLength());
        Assert.Equal("END", root.GetProperty("stop")[0].GetString());
        Assert.Equal(0.9, root.GetProperty("top_p").GetDouble(), 3);
        Assert.Equal(42, root.GetProperty("seed").GetInt32());
        Assert.Equal(0.3, root.GetProperty("presence_penalty").GetDouble(), 3);
        Assert.Equal(-0.2, root.GetProperty("frequency_penalty").GetDouble(), 3);
        Assert.Equal(1, root.GetProperty("logit_bias").GetProperty("123").GetInt32());
        Assert.Equal("caller-1", root.GetProperty("user").GetString());
        Assert.Equal("high", root.GetProperty("reasoning_effort").GetString());
        Assert.Equal(1, root.GetProperty("tools").GetArrayLength());
        Assert.Equal(1, root.GetProperty("messages").GetArrayLength());
        Assert.False(root.TryGetProperty("stream_options", out _));
        Assert.False(root.TryGetProperty("max_completion_tokens", out _));
    }

    [Fact]
    public void BuildPayload_InvalidTemperature_FallsBackToSettings()
    {
        foreach (var rawTemperature in new[] { "-0.5", "2.5", "\"hot\"", "null" })
        {
            var request = "{\"temperature\":" + rawTemperature +
                          ",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";
            using var document = JsonDocument.Parse(request);
            var payload = OpenAiApiHandler.BuildPayload(
                document.RootElement, Target(), new AppSettings { Temperature = 0.6, MaxTokens = 1024 });
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
            Assert.Equal(0.6, json.RootElement.GetProperty("temperature").GetDouble(), 3);
            Assert.Equal(1024, json.RootElement.GetProperty("max_tokens").GetInt32());
        }
    }

    [Fact]
    public void BuildPayload_StreamTrue_ForwardsStreamOptions()
    {
        const string request =
            "{\"stream\":true,\"stream_options\":{\"include_usage\":true}," +
            "\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";
        using var document = JsonDocument.Parse(request);
        var payload = OpenAiApiHandler.BuildPayload(document.RootElement, Target(), new AppSettings());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        Assert.True(json.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public void BuildPayload_PositiveMaxTokens_OverridesMaxCompletionTokens()
    {
        const string request =
            "{\"max_tokens\":111,\"max_completion_tokens\":222," +
            "\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";
        using var document = JsonDocument.Parse(request);
        var payload = OpenAiApiHandler.BuildPayload(
            document.RootElement, Target(), new AppSettings { MaxTokens = 8192 });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        Assert.Equal(111, json.RootElement.GetProperty("max_tokens").GetInt32());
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
    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    [Fact]
    public async Task StreamOpenAiRawAsync_PreservesToolCallChunks_AndStopsAtDone()
    {
        const string delta1 = """{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"Hel"}}]}""";
        const string delta2 = """{"id":"c1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"read_text_file","arguments":"{\"pa"}}]}}]}""";
        const string delta3 = """{"id":"c1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"th\":\"a.txt\"}"}}]}}]}""";
        var sse = "data: " + delta1 + "\n\n" +
                  "data: " + delta2 + "\n\n" +
                  "data: " + delta3 + "\n\n" +
                  "data: [DONE]\n\n" +
                  "data: {\"id\":\"after-done\",\"choices\":[]}\n\n";
        var fake = new FakeHttpHandler((_, _) => SseResponse(sse));
        using var chat = new ChatClient(new ResourceStore(), fake);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = "active-model",
            ["stream"] = true,
            ["messages"] = new[] { new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hi" } }
        };

        var events = new List<string>();
        await foreach (var raw in chat.StreamOpenAiRawAsync(Target(), payload, null, CancellationToken.None))
        {
            events.Add(raw);
        }

        Assert.Equal(new[] { delta1, delta2, delta3 }, events);
        Assert.Contains("\"arguments\":\"{\\\"pa\"", events[1]);
        Assert.Contains("th\\\":\\\"a.txt\\\"}", events[2]);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task StreamOpenAiRawAsync_UnwrapsJsonArrayElements_AndStopsAtDone()
    {
        const string element1 = """{"id":"a1","choices":[{"index":0,"delta":{"content":"A"}}]}""";
        const string element2 = """{"id":"a2","choices":[{"index":0,"delta":{"content":"B"}}]}""";
        var sse = "data: [" + element1 + "," + element2 + "]\n\n" +
                  "data: [DONE]\n\n" +
                  "data: {\"id\":\"never\",\"choices\":[]}\n\n";
        var fake = new FakeHttpHandler((_, _) => SseResponse(sse));
        using var chat = new ChatClient(new ResourceStore(), fake);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = "active-model",
            ["stream"] = true,
            ["messages"] = new[] { new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hi" } }
        };

        var events = new List<string>();
        await foreach (var raw in chat.StreamOpenAiRawAsync(Target(), payload, null, CancellationToken.None))
        {
            events.Add(raw);
        }

        Assert.Equal(new[] { element1, element2 }, events);
    }

    [Fact]
    public async Task CompleteOpenAiAsync_SurfacesFinishReasonAndTokenUsage()
    {
        const string sse =
            "data: {\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}]}\n\n" +
            "data: {\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":5,\"total_tokens\":17}}\n\n" +
            "data: [DONE]\n\n";
        var fake = new FakeHttpHandler((_, _) => SseResponse(sse));
        using var chat = new ChatClient(new ResourceStore(), fake);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = "active-model",
            ["stream"] = true,
            ["messages"] = new[] { new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hi" } }
        };

        var completion = await chat.CompleteOpenAiAsync(Target(), payload, null, CancellationToken.None);

        Assert.Equal("Hello", completion.Text);
        Assert.Empty(completion.ToolCalls);
        Assert.Equal("stop", completion.FinishReason);
        Assert.Equal(12L, completion.PromptTokens!.Value);
        Assert.Equal(5L, completion.CompletionTokens!.Value);
    }

    private static async Task<(OpenAiApiHandler.OpenAiResult? Result, int HeaderWrites, string Sse)> InvokeStreamAsync(
        OpenAiApiHandler handler,
        byte[] body,
        CancellationToken cancellationToken = default)
    {
        var headers = 0;
        var chunks = new List<byte[]>();
        Func<CancellationToken, Task> writeHeaders = _ =>
        {
            headers++;
            return Task.CompletedTask;
        };
        Func<byte[], CancellationToken, Task> writeChunk = (bytes, _) =>
        {
            chunks.Add(bytes);
            return Task.CompletedTask;
        };

        var result = await handler.StreamChatCompletionsAsync(
            body, null, new AppSettings(), Target(), null,
            writeHeaders, writeChunk, cancellationToken);
        var sse = string.Concat(chunks.Select(Encoding.UTF8.GetString));
        return (result, headers, sse);
    }

    [Fact]
    public async Task StreamChatCompletions_ForwardsToolCallDeltas_AndEndsOnce()
    {
        const string delta1 = """{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"Hel"}}]}""";
        const string delta2 = """{"id":"c1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"read_text_file","arguments":"{\"pa"}}]}}]}""";
        const string delta3 = """{"id":"c1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"th\":\"a.txt\"}"}}]},"finish_reason":"tool_calls"}]}""";
        var upstream = "data: " + delta1 + "\n\n" +
                       "data: " + delta2 + "\n\n" +
                       "data: " + delta3 + "\n\n" +
                       "data: [DONE]\n\n";
        var fake = new FakeHttpHandler((_, _) => SseResponse(upstream));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"active-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        var (result, headerWrites, output) = await InvokeStreamAsync(handler, body);

        Assert.Null(result);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(1, headerWrites);
        Assert.Contains("\"arguments\":\"{\\\"pa", output);
        Assert.Contains("th\\\":\\\"a.txt\\\"}", output);
        Assert.Contains("\"finish_reason\":\"tool_calls\"", output);
        Assert.DoesNotContain("\"finish_reason\":\"stop\"", output);
        Assert.DoesNotContain("\"delta\":{}", output);
        Assert.Equal(1, output.Split("data: [DONE]").Length - 1);

        var frames = output.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, frames.Length);
        Assert.Equal("data: " + delta1, frames[0]);
        Assert.Equal("data: " + delta2, frames[1]);
        Assert.Equal("data: " + delta3, frames[2]);
        Assert.Equal("data: [DONE]", frames[3]);
    }

    [Fact]
    public async Task StreamChatCompletions_EmptyUpstream_WritesStopChunkAndDone()
    {
        var fake = new FakeHttpHandler((_, _) => SseResponse("data: [DONE]\n\n"));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"active-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        var (result, headerWrites, output) = await InvokeStreamAsync(handler, body);

        Assert.Null(result);
        Assert.Equal(1, headerWrites);
        var frames = output.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, frames.Length);
        Assert.Equal("data: [DONE]", frames[1]);
        Assert.StartsWith("data: ", frames[0]);

        using var json = JsonDocument.Parse(frames[0]["data: ".Length..]);
        var root = json.RootElement;
        Assert.StartsWith("chatcmpl-", root.GetProperty("id").GetString());
        Assert.Equal("chat.completion.chunk", root.GetProperty("object").GetString());
        Assert.True(root.GetProperty("created").GetInt64() > 0);
        Assert.Equal("active-model", root.GetProperty("model").GetString());
        var choice = root.GetProperty("choices")[0];
        Assert.Equal(0, choice.GetProperty("index").GetInt32());
        Assert.Equal("assistant", choice.GetProperty("delta").GetProperty("role").GetString());
        Assert.Equal("", choice.GetProperty("delta").GetProperty("content").GetString());
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task ChatCompletions_UsesUpstreamFinishReasonAndUsage()
    {
        const string response =
            "{\"id\":\"up-1\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"remote\"," +
            "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Cut off\"},\"finish_reason\":\"length\"}]," +
            "\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":7,\"total_tokens\":18}}";
        var fake = new FakeHttpHandler((_, _) => JsonResponse(response));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        var result = await handler.ChatCompletionsAsync(
            body, null, new AppSettings(), Target(), null, CancellationToken.None);

        Assert.Equal(200, result.Status);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Payload));
        var root = json.RootElement;
        Assert.Equal("length", root.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        var usage = root.GetProperty("usage");
        Assert.Equal(11L, usage.GetProperty("prompt_tokens").GetInt64());
        Assert.Equal(7L, usage.GetProperty("completion_tokens").GetInt64());
        Assert.Equal(18L, usage.GetProperty("total_tokens").GetInt64());
    }

    [Fact]
    public async Task StreamChatCompletions_UnexpectedPreHeaderException_Returns502Json()
    {
        var fake = new FakeHttpHandler((_, _) => throw new TimeoutException("upstream timeout"));
        using var handler = new OpenAiApiHandler(fake);
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"active-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        var (result, headerWrites, output) = await InvokeStreamAsync(handler, body);

        Assert.NotNull(result);
        Assert.Equal(502, result!.Status);
        Assert.Equal(0, headerWrites);
        Assert.Equal("", output);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Payload));
        Assert.Contains("upstream timeout", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task StreamChatCompletions_PreCancelledToken_WritesNoSuccessStream()
    {
        var fake = new FakeHttpHandler((_, _) => SseResponse(
            "data: {\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hi\"}}]}\n\ndata: [DONE]\n\n"));
        using var handler = new OpenAiApiHandler(fake);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var headers = 0;
        var chunks = new List<byte[]>();
        var body = Encoding.UTF8.GetBytes(
            "{\"model\":\"active-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.StreamChatCompletionsAsync(
            body, null, new AppSettings(), Target(), null,
            _ => { headers++; return Task.CompletedTask; },
            (bytes, _) => { chunks.Add(bytes); return Task.CompletedTask; },
            cts.Token));

        Assert.Equal(0, headers);
        Assert.Empty(chunks);
    }
}
