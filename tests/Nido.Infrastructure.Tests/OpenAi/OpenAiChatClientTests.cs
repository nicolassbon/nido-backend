using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nido.Application.Common.OpenAi;
using Nido.Infrastructure.OpenAi;

namespace Nido.Infrastructure.Tests.OpenAi;

public sealed class OpenAiChatClientTests
{
    [Fact]
    public async Task CompleteChatAsync_TextJsonRequest_SendsExpectedAuthModelAndJsonMode()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse("""{"choices":[{"message":{"content":"{\"recetas\":[]}"}}]}""");
        });

        var client = CreateClient(handler, new OpenAiOptions
        {
            ApiKey = "sk-test-secret",
            Model = "gpt-4o-mini",
            VisionModel = "gpt-4o",
            BaseUrl = "https://api.openai.com/v1"
        });

        var result = await client.CompleteChatAsync(
            new OpenAiChatRequest(
                [OpenAiChatMessage.System("sys"), OpenAiChatMessage.User("hola")],
                Temperature: 0.1,
                JsonMode: true),
            CancellationToken.None);

        Assert.Equal("""{"recetas":[]}""", result);
        Assert.NotNull(capturedRequest);
        Assert.Equal(HttpMethod.Post, capturedRequest!.Method);
        Assert.Equal("https://api.openai.com/v1/chat/completions", capturedRequest.RequestUri!.ToString());
        Assert.Equal("Bearer", capturedRequest.Headers.Authorization?.Scheme);
        Assert.Equal("sk-test-secret", capturedRequest.Headers.Authorization?.Parameter);

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("gpt-4o-mini", root.GetProperty("model").GetString());
        Assert.Equal(0.1, root.GetProperty("temperature").GetDouble(), precision: 3);
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(2, root.GetProperty("messages").GetArrayLength());
        Assert.Equal("sys", root.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("hola", root.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CompleteChatAsync_WhenConfiguredModelIsBlank_SendsDefaultModel(string blankModel)
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse("""{"choices":[{"message":{"content":"ok"}}]}""");
        });

        var client = CreateClient(handler, new OpenAiOptions { ApiKey = "sk-test-secret", Model = blankModel, VisionModel = blankModel });

        await client.CompleteChatAsync(
            new OpenAiChatRequest([OpenAiChatMessage.User("hola")], Temperature: 0.1, JsonMode: false),
            CancellationToken.None);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(OpenAiOptions.DefaultModel, doc.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task CompleteChatAsync_VisionRequest_UsesVisionModelAndBase64DataUrlImagePart()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse("""{"choices":[{"message":{"content":"{\"items\":[]}"}}]}""");
        });

        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var expectedDataUrl = $"data:image/png;base64,{Convert.ToBase64String(imageBytes)}";
        var client = CreateClient(handler, new OpenAiOptions
        {
            ApiKey = "sk-test-secret",
            Model = "gpt-4o-mini",
            VisionModel = "gpt-4o-vision-custom"
        });

        var result = await client.CompleteChatAsync(
            new OpenAiChatRequest(
                [OpenAiChatMessage.UserWithImage("Lee este ticket", imageBytes, "image/png")],
                Temperature: 0.1,
                JsonMode: true,
                UseVisionModel: true),
            CancellationToken.None);

        Assert.Equal("""{"items":[]}""", result);
        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("gpt-4o-vision-custom", root.GetProperty("model").GetString());
        var contentParts = root.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, contentParts.ValueKind);
        Assert.Equal("text", contentParts[0].GetProperty("type").GetString());
        Assert.Equal("Lee este ticket", contentParts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", contentParts[1].GetProperty("type").GetString());
        Assert.Equal(expectedDataUrl, contentParts[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task CompleteChatAsync_WhenApiKeyMissing_ThrowsOpenAiUnavailableExceptionWithoutHttpCall()
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(JsonResponse("{}"));
        });

        var client = CreateClient(handler, new OpenAiOptions { ApiKey = "" });

        var ex = await Assert.ThrowsAsync<OpenAiUnavailableException>(() =>
            client.CompleteChatAsync(new OpenAiChatRequest([OpenAiChatMessage.User("hola")]), CancellationToken.None));

        Assert.Equal("AI_SERVICE_UNAVAILABLE", ex.Code);
        Assert.False(called);
    }

    [Fact]
    public async Task CompleteChatAsync_WhenOpenAiReturnsErrorStatus_ThrowsOpenAiUnavailableException()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"rate limit"}}""", Encoding.UTF8, "application/json")
            }));

        var client = CreateClient(handler, new OpenAiOptions { ApiKey = "sk-test-secret" });

        await Assert.ThrowsAsync<OpenAiUnavailableException>(() =>
            client.CompleteChatAsync(new OpenAiChatRequest([OpenAiChatMessage.User("hola")]), CancellationToken.None));
    }

    [Fact]
    public async Task CompleteChatAsync_WhenRequestTimesOut_ThrowsOpenAiUnavailableException()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Simulated HTTP client timeout."));

        var client = CreateClient(handler, new OpenAiOptions { ApiKey = "sk-test-secret" });

        await Assert.ThrowsAsync<OpenAiUnavailableException>(() =>
            client.CompleteChatAsync(new OpenAiChatRequest([OpenAiChatMessage.User("hola")]), CancellationToken.None));
    }

    [Fact]
    public async Task CompleteChatAsync_WhenResponseHasInvalidShape_ThrowsOpenAiInvalidResponseException()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""{"choices":[]}""")));

        var client = CreateClient(handler, new OpenAiOptions { ApiKey = "sk-test-secret" });

        await Assert.ThrowsAsync<OpenAiInvalidResponseException>(() =>
            client.CompleteChatAsync(new OpenAiChatRequest([OpenAiChatMessage.User("hola")]), CancellationToken.None));
    }

    private static OpenAiChatClient CreateClient(HttpMessageHandler handler, OpenAiOptions options)
    {
        var baseUrl = string.IsNullOrWhiteSpace(options.BaseUrl)
            ? OpenAiOptions.DefaultBaseUrl
            : options.BaseUrl;
        if (!baseUrl.EndsWith('/'))
        {
            baseUrl += "/";
        }

        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl)
        };

        return new OpenAiChatClient(httpClient, Options.Create(options), NullLogger<OpenAiChatClient>.Instance);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _sendAsync;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync)
        {
            _sendAsync = sendAsync;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _sendAsync(request, cancellationToken);
    }
}
