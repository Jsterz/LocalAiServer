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
using LocalAiServer.Services.Harness;
using LocalAiServer.Services.Harness.ImageGen;
using LocalAiServer.Services.Harness.Tools;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Provider-agnostic generate_image tool and image providers (ComfyUI, OpenAI-compatible
/// images API, Gemini): policy metadata, provider resolution, payloads, error strings,
/// artifacts/summary and settings migration.
/// </summary>
public sealed class GenerateImageToolTests
{
    private const string FixtureWorkflow = """
        {
          "3": {
            "class_type": "KSampler",
            "inputs": {
              "seed": 1,
              "steps": 20,
              "cfg": 7,
              "sampler_name": "euler",
              "scheduler": "normal",
              "positive": ["6", 0],
              "negative": ["7", 0],
              "latent_image": ["5", 0]
            }
          },
          "6": {
            "class_type": "CLIPTextEncode",
            "inputs": {
              "text": "old positive prompt",
              "clip": ["4", 1]
            }
          },
          "7": {
            "class_type": "CLIPTextEncode",
            "inputs": {
              "text": "old negative prompt",
              "clip": ["4", 1]
            }
          },
          "9": {
            "class_type": "SaveImage",
            "inputs": { "filename_prefix": "ComfyUI", "images": ["8", 0] }
          }
        }
        """;

    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<string> RequestBodies { get; } = new();

        public List<string> RequestedUrls { get; } = new();

        public List<string?> AuthorizationHeaders { get; } = new();

        public List<string?> GeminiKeyHeaders { get; } = new();

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri!.ToString());
            AuthorizationHeaders.Add(request.Headers.Authorization?.ToString());
            GeminiKeyHeaders.Add(request.Headers.TryGetValues("x-goog-api-key", out var values)
                ? values.FirstOrDefault()
                : null);
            if (request.Content is not null)
            {
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return _respond(request);
        }
    }

    private static string OpenAiB64Response(byte[] bytes) =>
        JsonSerializer.Serialize(new { data = new[] { new { b64_json = Convert.ToBase64String(bytes) } } });

    private static string GeminiResponse(byte[] bytes, string mime = "image/png") =>
        JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    content = new
                    {
                        parts = new object[]
                        {
                            new { inlineData = new { mimeType = mime, data = Convert.ToBase64String(bytes) } }
                        }
                    }
                }
            }
        });

    private static ToolContext CreateContext(AppSettings settings, IArtifactStore artifacts, Action<string>? log = null) =>
        new(
            confirm: (_, _, _, _) => Task.FromResult(true),
            log: log ?? (_ => { }),
            allowedFolders: null,
            networkReadOnly: false,
            artifacts: artifacts,
            settings: settings);

    private static async Task<LocalAiServer.Services.Harness.ToolResult> RunAsync(
        ITool tool, ToolContext context, string argsJson, CancellationToken cancellationToken = default)
    {
        using var doc = JsonDocument.Parse(argsJson);
        return await tool.ExecuteAsync(doc.RootElement.Clone(), context, cancellationToken);
    }

    private static GenerateImageTool CreateTool(HttpMessageHandler handler) =>
        new(new IImageGenProvider[]
        {
            new ComfyUiImageProvider(new HttpClient(handler), TimeSpan.FromMilliseconds(5)),
            new OpenAiImageProvider(new HttpClient(handler)),
            new GeminiImageProvider(new HttpClient(handler))
        });

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes);

    [Fact]
    public void Metadata_MatchesGenericPolicy()
    {
        var tool = new GenerateImageTool();

        Assert.Equal("generate_image", tool.Name);
        Assert.Equal(RiskLevel.ReadOnly, tool.Risk);
        Assert.False(tool.AlwaysAsk);
        Assert.False(tool.NetworkAvailable);
        Assert.Equal("generate_image", tool.Definition.Name);
        var properties = tool.Definition.Parameters.GetProperty("properties");
        Assert.Equal("string", properties.GetProperty("prompt").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("provider").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("model").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("size").GetProperty("type").GetString());
        Assert.Equal("integer", properties.GetProperty("seed").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("negative_prompt").GetProperty("type").GetString());
        Assert.Equal("prompt", tool.Definition.Parameters.GetProperty("required")[0].GetString());
    }

    [Theory]
    [InlineData("comfy", "comfyui")]
    [InlineData("ComfyUI", "comfyui")]
    [InlineData("openai", "openai")]
    [InlineData("api", "openai")]
    [InlineData("google", "gemini")]
    [InlineData("none", "")]
    [InlineData("", "")]
    [InlineData("midjourney", "midjourney")]
    public void NormalizeProviderId_MapsAliases(string input, string expected)
    {
        Assert.Equal(expected, GenerateImageTool.NormalizeProviderId(input));
    }

    [Fact]
    public async Task Disabled_EmptyProvider_ReturnsRefusedResult()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings();
        var tool = new GenerateImageTool();

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("image generation is not enabled: choose a provider in Settings (☰ → AI)", result.Error);
        Assert.Equal("refused", result.ErrorKind);
    }

    [Fact]
    public async Task UnknownProviderArgument_ReturnsErrorListingSupportedIds()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "openai" };
        var tool = new GenerateImageTool();

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\",\"provider\":\"dalle\"}");

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.Contains("unknown image provider", result.Error);
        Assert.Contains("comfyui, openai, gemini", result.Error);
        Assert.Equal("error", result.ErrorKind);
    }

    [Fact]
    public async Task ProviderOverrideAlias_RoutesToOpenAiProvider()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "" };
        var handler = new StubHandler(request =>
            request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.EndsWith("/images/generations", StringComparison.Ordinal)
                ? StubHandler.Json(OpenAiB64Response(PngBytes))
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\",\"provider\":\"api\"}");

        Assert.True(result.Ok);
        Assert.Null(result.Error);
        Assert.Contains("/images/generations", Assert.Single(handler.RequestedUrls));
    }

    [Fact]
    public void InjectWorkflow_SetsPromptAndSeed()
    {
        var injected = ComfyUiImageProvider.InjectWorkflow(FixtureWorkflow, "a red fox", 42, "blurry");
        using var doc = JsonDocument.Parse(injected);
        var root = doc.RootElement;

        Assert.Equal("a red fox", root.GetProperty("6").GetProperty("inputs").GetProperty("text").GetString());
        Assert.Equal("blurry", root.GetProperty("7").GetProperty("inputs").GetProperty("text").GetString());
        Assert.Equal(42, root.GetProperty("3").GetProperty("inputs").GetProperty("seed").GetInt64());
        Assert.Equal("SaveImage", root.GetProperty("9").GetProperty("class_type").GetString());
    }

    [Fact]
    public async Task ComfyUi_MissingWorkflow_ReturnsRefusedResult()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "comfyui", ComfyUiWorkflowJsonPath = "" };
        var tool = new GenerateImageTool();

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("set ComfyUiWorkflowJsonPath in settings to an API-format workflow export", result.Error);
        Assert.Equal("refused", result.ErrorKind);

        settings.ComfyUiWorkflowJsonPath = Path.Combine(dir.Path, "does-not-exist.json");
        result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("set ComfyUiWorkflowJsonPath in settings to an API-format workflow export", result.Error);
        Assert.Equal("refused", result.ErrorKind);
    }

    [Fact]
    public async Task ComfyUi_HappyPath_InjectsPromptPostsPollsDownloadsAndSavesArtifact()
    {
        using var dir = new TestDirectory();
        var workflowPath = Path.Combine(dir.Path, "workflow.json");
        await File.WriteAllTextAsync(workflowPath, FixtureWorkflow);

        var settings = new AppSettings
        {
            ImageGenProvider = "comfyui",
            ComfyUiBaseUrl = "http://127.0.0.1:8188",
            ComfyUiWorkflowJsonPath = workflowPath
        };
        var artifactsRoot = Path.Combine(dir.Path, "Artifacts");
        var artifacts = new ArtifactStore(artifactsRoot);
        var logs = new List<string>();

        var historyCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/prompt")
            {
                return StubHandler.Json("{\"prompt_id\":\"prompt-1\",\"number\":1}");
            }

            if (request.Method == HttpMethod.Get && path == "/history/prompt-1")
            {
                historyCalls++;
                if (historyCalls == 1)
                {
                    return StubHandler.Json("{\"prompt-1\":{\"outputs\":{}}}");
                }

                return StubHandler.Json(
                    "{\"prompt-1\":{\"outputs\":{\"9\":{\"images\":[{\"filename\":\"ComfyUI_00001_.png\",\"subfolder\":\"\",\"type\":\"output\"}]}},\"status\":{\"completed\":true}}}");
            }

            if (request.Method == HttpMethod.Get && path == "/view")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(PngBytes)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var tool = CreateTool(handler);
        var result = await RunAsync(tool, CreateContext(settings, artifacts, logs.Add),
            "{\"prompt\":\"a sunset over mountains\",\"seed\":1234}");

        Assert.True(result.Ok);
        Assert.Null(result.Error);

        var promptBody = Assert.Single(handler.RequestBodies);
        using (var bodyDoc = JsonDocument.Parse(promptBody))
        {
            var workflow = bodyDoc.RootElement.GetProperty("prompt");
            Assert.Equal("a sunset over mountains",
                workflow.GetProperty("6").GetProperty("inputs").GetProperty("text").GetString());
            Assert.Equal(1234, workflow.GetProperty("3").GetProperty("inputs").GetProperty("seed").GetInt64());
        }

        Assert.Equal(2, historyCalls);
        Assert.Contains(handler.RequestedUrls, url =>
            url.Contains("/view?filename=ComfyUI_00001_.png", StringComparison.Ordinal) &&
            url.Contains("subfolder=", StringComparison.Ordinal) &&
            url.Contains("type=output", StringComparison.Ordinal));

        var savedDir = Path.Combine(artifactsRoot, "image");
        var savedFile = Path.Combine(savedDir, "ComfyUI_00001_.png");
        Assert.True(File.Exists(savedFile));
        Assert.Equal(PngBytes, File.ReadAllBytes(savedFile));
        Assert.Contains("[artifact:", result.Summary);
        Assert.Contains("image/ComfyUI_00001_.png", result.Summary);
        Assert.Contains($"({PngBytes.Length} bytes)", result.Summary);
        Assert.DoesNotContain("base64", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logs, line => line.Contains("generate_image", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ComfyUi_PromptPostErrorResponse_BecomesErrorString()
    {
        using var dir = new TestDirectory();
        var workflowPath = Path.Combine(dir.Path, "workflow.json");
        await File.WriteAllTextAsync(workflowPath, FixtureWorkflow);

        var settings = new AppSettings
        {
            ImageGenProvider = "comfyui",
            ComfyUiBaseUrl = "http://127.0.0.1:8188",
            ComfyUiWorkflowJsonPath = workflowPath
        };
        var handler = new StubHandler(_ => StubHandler.Json("{\"error\":\"workflow invalid\"}", HttpStatusCode.BadRequest));
        var tool = CreateTool(handler);

        var result = await RunAsync(tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.Contains("400", result.Error);
        Assert.Equal("error", result.ErrorKind);
        Assert.Contains("workflow invalid", result.Error);
    }

    [Fact]
    public async Task ComfyUi_HistoryErrorResponse_BecomesErrorString()
    {
        using var dir = new TestDirectory();
        var workflowPath = Path.Combine(dir.Path, "workflow.json");
        await File.WriteAllTextAsync(workflowPath, FixtureWorkflow);

        var settings = new AppSettings
        {
            ImageGenProvider = "comfyui",
            ComfyUiBaseUrl = "http://127.0.0.1:8188",
            ComfyUiWorkflowJsonPath = workflowPath
        };
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/prompt")
            {
                return StubHandler.Json("{\"prompt_id\":\"prompt-2\"}");
            }

            return StubHandler.Json("{\"error\":\"boom\"}", HttpStatusCode.InternalServerError);
        });
        var tool = CreateTool(handler);

        var result = await RunAsync(tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.Contains("500", result.Error);
        Assert.Equal("error", result.ErrorKind);
    }

    [Fact]
    public async Task OpenAi_B64Response_SavesArtifactAndForwardsPayload()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "openai",
            ImageGenBaseUrl = "https://api.example.test/v1/",
            ImageGenModel = "settings-image-model",
            ImageGenApiKeyProtected = RemoteApiKeyProtector.Protect("sk-test")
        };
        var artifactsRoot = Path.Combine(dir.Path, "Artifacts");
        var artifacts = new ArtifactStore(artifactsRoot);
        var logs = new List<string>();
        var handler = new StubHandler(request =>
            request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.EndsWith("/images/generations", StringComparison.Ordinal)
                ? StubHandler.Json(OpenAiB64Response(PngBytes))
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var tool = CreateTool(handler);

        var result = await RunAsync(tool, CreateContext(settings, artifacts, logs.Add),
            "{\"prompt\":\"a fox\",\"seed\":77,\"size\":\"512x512\",\"negative_prompt\":\"blurry\",\"model\":\"override-model\"}");

        Assert.True(result.Ok);
        Assert.Null(result.Error);
        var body = Assert.Single(handler.RequestBodies);
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal("override-model", root.GetProperty("model").GetString());
            var prompt = root.GetProperty("prompt").GetString()!;
            Assert.Contains("a fox", prompt);
            Assert.Contains("blurry", prompt);
            Assert.Equal(1, root.GetProperty("n").GetInt32());
            Assert.Equal("512x512", root.GetProperty("size").GetString());
            Assert.Equal(77, root.GetProperty("seed").GetInt64());
        }

        Assert.Equal("Bearer sk-test", Assert.Single(handler.AuthorizationHeaders));
        var savedFile = Assert.Single(Directory.GetFiles(Path.Combine(artifactsRoot, "image")));
        Assert.Equal(PngBytes, File.ReadAllBytes(savedFile));
        Assert.Contains("[artifact:", result.Summary);
        Assert.Contains("image/", result.Summary);
        Assert.Contains($"({PngBytes.Length} bytes)", result.Summary);
        Assert.DoesNotContain(B64(PngBytes), result.Summary);
        Assert.DoesNotContain("base64", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logs, line => line.Contains("generate_image", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAi_UrlResponse_DownloadsImageWithDefaultModelAndBaseUrl()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "openai" };
        var artifactsRoot = Path.Combine(dir.Path, "Artifacts");
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/images/generations", StringComparison.Ordinal))
            {
                return StubHandler.Json(JsonSerializer.Serialize(new
                {
                    data = new[] { new { url = "https://images.example.test/out.png" } }
                }));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.ToString() == "https://images.example.test/out.png")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PngBytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var tool = CreateTool(handler);

        var result = await RunAsync(tool,
            CreateContext(settings, new ArtifactStore(artifactsRoot)),
            "{\"prompt\":\"a dog\"}");

        Assert.True(result.Ok);
        Assert.Contains("https://api.openai.com/v1/images/generations", handler.RequestedUrls);
        Assert.Contains("https://images.example.test/out.png", handler.RequestedUrls);
        var body = Assert.Single(handler.RequestBodies);
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal("gpt-image-1", root.GetProperty("model").GetString());
            Assert.Equal("a dog", root.GetProperty("prompt").GetString());
            Assert.False(root.TryGetProperty("size", out _));
            Assert.False(root.TryGetProperty("seed", out _));
        }

        var savedFile = Assert.Single(Directory.GetFiles(Path.Combine(artifactsRoot, "image")));
        Assert.Equal(PngBytes, File.ReadAllBytes(savedFile));
        Assert.Contains("[artifact:", result.Summary);
        Assert.DoesNotContain("base64", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAi_HttpError_BecomesErrorStringWithStatus()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "openai",
            ImageGenBaseUrl = "https://api.example.test/v1"
        };
        var handler = new StubHandler(_ =>
            StubHandler.Json("{\"error\":{\"message\":\"bad prompt\"}}", HttpStatusCode.BadRequest));
        var tool = CreateTool(handler);

        var result = await RunAsync(tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.Contains("400", result.Error);
        Assert.Contains("bad prompt", result.Error);
        Assert.Equal("error", result.ErrorKind);
    }

    [Fact]
    public async Task Gemini_HappyPath_SendsPayloadAndSavesInlineImage()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "gemini",
            ImageGenBaseUrl = "https://gemini.example.test/v1beta",
            ImageGenModel = "gemini-test-image",
            ImageGenApiKeyProtected = RemoteApiKeyProtector.Protect("gem-key")
        };
        var artifactsRoot = Path.Combine(dir.Path, "Artifacts");
        var logs = new List<string>();
        var handler = new StubHandler(request =>
            request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath == "/v1beta/models/gemini-test-image:generateContent"
                ? StubHandler.Json(GeminiResponse(PngBytes))
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var tool = CreateTool(handler);

        var result = await RunAsync(tool, CreateContext(settings, new ArtifactStore(artifactsRoot), logs.Add),
            "{\"prompt\":\"a cat\",\"seed\":99,\"negative_prompt\":\"ugly\"}");

        Assert.True(result.Ok);
        Assert.Null(result.Error);
        Assert.Equal("https://gemini.example.test/v1beta/models/gemini-test-image:generateContent",
            Assert.Single(handler.RequestedUrls));
        Assert.Equal("gem-key", Assert.Single(handler.GeminiKeyHeaders));
        var body = Assert.Single(handler.RequestBodies);
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            var text = root.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!;
            Assert.Contains("a cat", text);
            Assert.Contains("ugly", text);
            var generationConfig = root.GetProperty("generationConfig");
            var modalities = generationConfig.GetProperty("responseModalities")
                .EnumerateArray()
                .Select(element => element.GetString())
                .ToArray();
            Assert.Contains("TEXT", modalities);
            Assert.Contains("IMAGE", modalities);
            Assert.Equal(99, generationConfig.GetProperty("seed").GetInt64());
        }

        var savedFile = Assert.Single(Directory.GetFiles(Path.Combine(artifactsRoot, "image")));
        Assert.Equal(PngBytes, File.ReadAllBytes(savedFile));
        Assert.Contains("[artifact:", result.Summary);
        Assert.Contains($"({PngBytes.Length} bytes)", result.Summary);
        Assert.DoesNotContain(B64(PngBytes), result.Summary);
        Assert.DoesNotContain("base64", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logs, line => line.Contains("generate_image", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gemini_MissingKey_ReturnsRefusedResult()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "gemini", ImageGenApiKeyProtected = "" };
        var handler = new StubHandler(_ => StubHandler.Json("{}", HttpStatusCode.InternalServerError));
        var tool = CreateTool(handler);

        var result = await RunAsync(tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("set the image generation API key (Gemini) in settings", result.Error);
        Assert.Equal("refused", result.ErrorKind);
        Assert.Empty(handler.RequestedUrls);
    }

    [Fact]
    public async Task Gemini_HttpError_BecomesErrorStringWithStatus()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "gemini",
            ImageGenBaseUrl = "https://gemini.example.test/v1beta",
            ImageGenApiKeyProtected = RemoteApiKeyProtector.Protect("bad-key")
        };
        var handler = new StubHandler(_ =>
            StubHandler.Json("{\"error\":{\"message\":\"quota exceeded\"}}", (HttpStatusCode)429));
        var tool = CreateTool(handler);

        var result = await RunAsync(tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.Contains("429", result.Error);
        Assert.Contains("quota exceeded", result.Error);
        Assert.Equal("error", result.ErrorKind);
    }

    [Fact]
    public void ImageGenSettings_MigratesLegacyComfyUiAndNormalizesProvider()
    {
        var legacy = new AppSettings { ComfyUiEnabled = true, ImageGenProvider = "" };
        Assert.True(SettingsService.NormalizeImageGenSettings(legacy));
        Assert.Equal("comfyui", legacy.ImageGenProvider);
        Assert.False(legacy.ComfyUiEnabled);
        Assert.False(SettingsService.NormalizeImageGenSettings(legacy));

        // Once migrated, the legacy flag is cleared; choosing Off later stays off on reload.
        legacy.ImageGenProvider = "";
        Assert.False(SettingsService.NormalizeImageGenSettings(legacy));
        Assert.Equal("", legacy.ImageGenProvider);
        Assert.False(SettingsService.NormalizeImageGenSettings(legacy));
        Assert.Equal("", legacy.ImageGenProvider);

        var explicitProvider = new AppSettings { ComfyUiEnabled = true, ImageGenProvider = "openai" };
        Assert.True(SettingsService.NormalizeImageGenSettings(explicitProvider));
        Assert.Equal("openai", explicitProvider.ImageGenProvider);
        Assert.False(explicitProvider.ComfyUiEnabled);

        var casing = new AppSettings
        {
            ImageGenProvider = " OpenAI ",
            ImageGenBaseUrl = " https://api.example.test/v1 ",
            ImageGenModel = " img-model "
        };
        Assert.True(SettingsService.NormalizeImageGenSettings(casing));
        Assert.Equal("openai", casing.ImageGenProvider);
        Assert.Equal("https://api.example.test/v1", casing.ImageGenBaseUrl);
        Assert.Equal("img-model", casing.ImageGenModel);
        Assert.False(SettingsService.NormalizeImageGenSettings(casing));

        var none = new AppSettings { ImageGenProvider = "None" };
        Assert.True(SettingsService.NormalizeImageGenSettings(none));
        Assert.Equal("", none.ImageGenProvider);

        var unknown = new AppSettings { ImageGenProvider = " MidJourney " };
        Assert.True(SettingsService.NormalizeImageGenSettings(unknown));
        Assert.Equal("midjourney", unknown.ImageGenProvider);
        Assert.False(SettingsService.NormalizeImageGenSettings(unknown));
    }

    [Fact]
    public async Task UnknownProviderSetting_ReturnsErrorListingSupportedIds()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "midjourney" };
        var tool = new GenerateImageTool();

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.Contains("unknown image provider", result.Error);
        Assert.Contains("midjourney", result.Error);
        Assert.Contains("comfyui, openai, gemini", result.Error);
        Assert.Equal("error", result.ErrorKind);
    }

    [Fact]
    public async Task CallerCancellation_ReturnsCancelledResult()
    {
        using var dir = new TestDirectory();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var settings = new AppSettings { ImageGenProvider = "openai" };
        var handler = new StubHandler(_ => throw new OperationCanceledException(cts.Token));
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}", cts.Token);

        Assert.False(result.Ok);
        Assert.Equal("cancelled", result.Error);
        Assert.Equal("cancelled", result.ErrorKind);
    }

    [Fact]
    public async Task ComfyUi_DeadlineExpiry_MapsToTimeoutErrorKind()
    {
        using var dir = new TestDirectory();
        var workflowPath = Path.Combine(dir.Path, "workflow.json");
        await File.WriteAllTextAsync(workflowPath, FixtureWorkflow);
        var settings = new AppSettings
        {
            ImageGenProvider = "comfyui",
            ComfyUiBaseUrl = "http://127.0.0.1:8188",
            ComfyUiWorkflowJsonPath = workflowPath
        };
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/prompt")
            {
                return StubHandler.Json("{\"prompt_id\":\"prompt-timeout\"}");
            }

            if (request.Method == HttpMethod.Get && path == "/history/prompt-timeout")
            {
                return StubHandler.Json("{}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var provider = new ComfyUiImageProvider(new HttpClient(handler), TimeSpan.FromMilliseconds(5), maxWaitSeconds: 0);
        var tool = new GenerateImageTool(new IImageGenProvider[]
        {
            provider,
            new OpenAiImageProvider(new HttpClient(handler)),
            new GeminiImageProvider(new HttpClient(handler))
        });

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("timeout", result.ErrorKind);
        Assert.Contains("timed out", result.Error);
    }

    [Theory]
    [InlineData("", "invalid JSON")]
    [InlineData("[]", "no image data")]
    [InlineData("not-json", "invalid JSON")]
    public async Task OpenAi_InvalidResponseBodies_ReturnErrorStrings(string responseBody, string expected)
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "openai" };
        var handler = new StubHandler(_ => StubHandler.Json(responseBody));
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("error", result.ErrorKind);
        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public async Task OpenAi_InvalidBase64Payload_ReturnsErrorString()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings { ImageGenProvider = "openai" };
        var handler = new StubHandler(_ => StubHandler.Json("{\"data\":[{\"b64_json\":\"not*base64\"}]}"));
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("error", result.ErrorKind);
        Assert.Contains("invalid base64", result.Error);
    }

    [Fact]
    public async Task Gemini_InvalidBase64Payload_ReturnsErrorString()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "gemini",
            ImageGenBaseUrl = "https://gemini.example.test/v1beta",
            ImageGenApiKeyProtected = RemoteApiKeyProtector.Protect("gem-key")
        };
        var handler = new StubHandler(_ => StubHandler.Json(
            "{\"candidates\":[{\"content\":{\"parts\":[{\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\"not*base64\"}}]}}]}"));
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("error", result.ErrorKind);
        Assert.Contains("invalid base64", result.Error);
    }

    [Fact]
    public async Task OpenAi_RelativeSameOriginUrlDownload_SendsBearer()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "openai",
            ImageGenBaseUrl = "https://api.example.test/v1",
            ImageGenApiKeyProtected = RemoteApiKeyProtector.Protect("sk-test")
        };
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post &&
                request.RequestUri!.AbsolutePath.EndsWith("/images/generations", StringComparison.Ordinal))
            {
                return StubHandler.Json("{\"data\":[{\"url\":\"/out.png\"}]}");
            }

            if (request.Method == HttpMethod.Get &&
                request.RequestUri!.ToString() == "https://api.example.test/out.png")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PngBytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.True(result.Ok);
        Assert.Contains("https://api.example.test/out.png", handler.RequestedUrls);
        Assert.Equal(2, handler.AuthorizationHeaders.Count);
        Assert.All(handler.AuthorizationHeaders, header => Assert.Equal("Bearer sk-test", header));
    }

    [Fact]
    public async Task OpenAi_ThirdPartyUrlDownload_DoesNotSendBearer()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "openai",
            ImageGenBaseUrl = "https://api.example.test/v1",
            ImageGenApiKeyProtected = RemoteApiKeyProtector.Protect("sk-test")
        };
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post &&
                request.RequestUri!.AbsolutePath.EndsWith("/images/generations", StringComparison.Ordinal))
            {
                return StubHandler.Json("{\"data\":[{\"url\":\"https://images.example.test/out.png\"}]}");
            }

            if (request.Method == HttpMethod.Get &&
                request.RequestUri!.ToString() == "https://images.example.test/out.png")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PngBytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.True(result.Ok);
        var downloadIndex = handler.RequestedUrls.FindIndex(url => url == "https://images.example.test/out.png");
        Assert.True(downloadIndex >= 0);
        Assert.Equal("Bearer sk-test", handler.AuthorizationHeaders[0]);
        Assert.Null(handler.AuthorizationHeaders[downloadIndex]);
    }

    [Fact]
    public async Task OpenAi_InvalidImageUrl_ReturnsClearError()
    {
        using var dir = new TestDirectory();
        var settings = new AppSettings
        {
            ImageGenProvider = "openai",
            ImageGenBaseUrl = "https://api.example.test/v1"
        };
        var handler = new StubHandler(_ =>
            StubHandler.Json("{\"data\":[{\"url\":\"http://[invalid\"}]}"));
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("error", result.ErrorKind);
        Assert.Contains("invalid image URL", result.Error);
    }

    [Fact]
    public async Task ComfyUi_HistoryExecutionError_FailsImmediately()
    {
        using var dir = new TestDirectory();
        var workflowPath = Path.Combine(dir.Path, "workflow.json");
        await File.WriteAllTextAsync(workflowPath, FixtureWorkflow);
        var settings = new AppSettings
        {
            ImageGenProvider = "comfyui",
            ComfyUiBaseUrl = "http://127.0.0.1:8188",
            ComfyUiWorkflowJsonPath = workflowPath
        };
        var historyCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/prompt")
            {
                return StubHandler.Json("{\"prompt_id\":\"prompt-err\"}");
            }

            if (request.Method == HttpMethod.Get && path == "/history/prompt-err")
            {
                historyCalls++;
                return StubHandler.Json(
                    "{\"prompt-err\":{\"status\":{\"status_str\":\"error\",\"messages\":[[\"execution_error\",{\"exception_message\":\"CUDA out of memory\"}]]}}}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("error", result.ErrorKind);
        Assert.Contains("prompt-err", result.Error);
        Assert.Contains("CUDA out of memory", result.Error);
        Assert.Equal(1, historyCalls);
    }

    [Fact]
    public async Task ComfyUi_HistoryInvalidJson_FailsImmediately()
    {
        using var dir = new TestDirectory();
        var workflowPath = Path.Combine(dir.Path, "workflow.json");
        await File.WriteAllTextAsync(workflowPath, FixtureWorkflow);
        var settings = new AppSettings
        {
            ImageGenProvider = "comfyui",
            ComfyUiBaseUrl = "http://127.0.0.1:8188",
            ComfyUiWorkflowJsonPath = workflowPath
        };
        var historyCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/prompt")
            {
                return StubHandler.Json("{\"prompt_id\":\"prompt-bad\"}");
            }

            if (request.Method == HttpMethod.Get && path == "/history/prompt-bad")
            {
                historyCalls++;
                return StubHandler.Json("not-json");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.False(result.Ok);
        Assert.Equal("error", result.ErrorKind);
        Assert.Contains("invalid JSON", result.Error);
        Assert.Contains("prompt-bad", result.Error);
        Assert.Equal(1, historyCalls);
    }

    [Fact]
    public async Task ComfyUi_HistoryEntryMissing_KeepsPollingUntilReady()
    {
        using var dir = new TestDirectory();
        var workflowPath = Path.Combine(dir.Path, "workflow.json");
        await File.WriteAllTextAsync(workflowPath, FixtureWorkflow);
        var settings = new AppSettings
        {
            ImageGenProvider = "comfyui",
            ComfyUiBaseUrl = "http://127.0.0.1:8188",
            ComfyUiWorkflowJsonPath = workflowPath
        };
        var historyCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/prompt")
            {
                return StubHandler.Json("{\"prompt_id\":\"prompt-wait\"}");
            }

            if (request.Method == HttpMethod.Get && path == "/history/prompt-wait")
            {
                historyCalls++;
                if (historyCalls == 1)
                {
                    return StubHandler.Json("{}");
                }

                return StubHandler.Json(
                    "{\"prompt-wait\":{\"outputs\":{\"9\":{\"images\":[{\"filename\":\"img.png\",\"subfolder\":\"\",\"type\":\"output\"}]}}}}");
            }

            if (request.Method == HttpMethod.Get && path == "/view")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PngBytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var tool = CreateTool(handler);

        var result = await RunAsync(
            tool,
            CreateContext(settings, new ArtifactStore(Path.Combine(dir.Path, "Artifacts"))),
            "{\"prompt\":\"a cat\"}");

        Assert.True(result.Ok);
        Assert.Equal(2, historyCalls);
    }
}
