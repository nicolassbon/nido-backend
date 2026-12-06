using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Nido.Api.IntegrationTests.Middleware;

[Collection(EnvironmentVariableCollection.Name)]
public sealed class ForwardedHeadersTests : IClassFixture<NidoTestWebAppFactory>
{
    private const string ProxyPeerIp = "100.64.0.10";
    private const string InspectPath = "/test-forwarded-headers";
    private const string TelegramWebhookEndpoint = "/api/webhooks/telegram";
    private const string TelegramWebhookSecret = "forwarded-headers-test-secret";

    private readonly NidoTestWebAppFactory _factory;

    public ForwardedHeadersTests(NidoTestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task WhenDisabledByDefault_ForwardedHeadersAreIgnored()
    {
        using var factory = CreateInspectionFactory(extraConfiguration: null);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, InspectPath);
        request.Headers.Add("X-Forwarded-For", "203.0.113.50");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<ForwardedHeadersInspection>();
        Assert.NotNull(payload);
        Assert.Equal("http", payload!.Scheme);
        Assert.False(payload.IsHttps);
        Assert.Equal(ProxyPeerIp, payload.RemoteIp);
    }

    [Fact]
    public async Task WhenEnabled_HonorsXForwardedForAndXForwardedProtoFromNonLoopbackProxy()
    {
        using var factory = CreateInspectionFactory(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true"
        });
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, InspectPath);
        request.Headers.Add("X-Forwarded-For", "203.0.113.50");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<ForwardedHeadersInspection>();
        Assert.NotNull(payload);
        Assert.Equal("https", payload!.Scheme);
        Assert.True(payload.IsHttps);
        Assert.Equal("203.0.113.50", payload.RemoteIp);
    }

    [Fact]
    public async Task WhenEnabled_WithSpoofedAndRealXForwardedFor_UsesLastHopOnly()
    {
        using var factory = CreateInspectionFactory(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true"
        });
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, InspectPath);
        request.Headers.Add("X-Forwarded-For", "198.51.100.1, 203.0.113.50");
        request.Headers.Add("X-Forwarded-Proto", "http, https");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<ForwardedHeadersInspection>();
        Assert.NotNull(payload);
        Assert.Equal("https", payload!.Scheme);
        Assert.True(payload.IsHttps);
        Assert.Equal("203.0.113.50", payload.RemoteIp);
    }

    [Fact]
    public async Task WhenEnabledViaEnvironmentVariable_HonorsForwardedHeaders()
    {
        const string environmentVariable = "ForwardedHeaders__Enabled";
        var originalValue = Environment.GetEnvironmentVariable(environmentVariable);
        Environment.SetEnvironmentVariable(environmentVariable, "true");

        try
        {
            using var factory = CreateInspectionFactory(extraConfiguration: null);
            using var client = factory.CreateClient();

            using var request = new HttpRequestMessage(HttpMethod.Get, InspectPath);
            request.Headers.Add("X-Forwarded-For", "198.51.100.1, 203.0.113.77");
            request.Headers.Add("X-Forwarded-Proto", "https");

            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var payload = await response.Content.ReadFromJsonAsync<ForwardedHeadersInspection>();
            Assert.NotNull(payload);
            Assert.Equal("https", payload!.Scheme);
            Assert.Equal("203.0.113.77", payload.RemoteIp);
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentVariable, originalValue);
        }
    }

    [Fact]
    public async Task WhenEnabled_RateLimiterPartitionsByLastForwardedIpBeforeLimiting()
    {
        using var factory = _factory
            .WithBeforeAppConfiguration(SimulateNonLoopbackProxyPeer)
            .WithTelegramWebhookConfig(
                secret: TelegramWebhookSecret,
                maxPayloadBytes: 65_536,
                rateLimitPermitPerWindow: 1,
                rateLimitWindowSeconds: 60)
            .WithConfiguration(new Dictionary<string, string?>
            {
                ["ForwardedHeaders:Enabled"] = "true"
            });
        using var client = factory.CreateClient();

        var firstClientA = await PostTelegramWebhookAsync(client, updateId: 91_001L, xForwardedFor: "203.0.113.10");
        Assert.Equal(HttpStatusCode.OK, firstClientA.StatusCode);

        var spoofedClientA = await PostTelegramWebhookAsync(client, updateId: 91_002L, xForwardedFor: "198.51.100.99, 203.0.113.10");
        Assert.Equal(HttpStatusCode.TooManyRequests, spoofedClientA.StatusCode);

        var firstClientB = await PostTelegramWebhookAsync(client, updateId: 91_003L, xForwardedFor: "203.0.113.20");
        Assert.Equal(HttpStatusCode.OK, firstClientB.StatusCode);
    }

    [Fact]
    public async Task WhenDisabledByDefault_RateLimiterIgnoresXForwardedForHeader()
    {
        using var factory = _factory
            .WithBeforeAppConfiguration(SimulateNonLoopbackProxyPeer)
            .WithTelegramWebhookConfig(
                secret: TelegramWebhookSecret,
                maxPayloadBytes: 65_536,
                rateLimitPermitPerWindow: 1,
                rateLimitWindowSeconds: 60);
        using var client = factory.CreateClient();

        var firstRequest = await PostTelegramWebhookAsync(client, updateId: 92_001L, xForwardedFor: "203.0.113.10");
        Assert.Equal(HttpStatusCode.OK, firstRequest.StatusCode);

        var secondRequestDifferentForwardedIp = await PostTelegramWebhookAsync(client, updateId: 92_002L, xForwardedFor: "203.0.113.20");
        Assert.Equal(HttpStatusCode.TooManyRequests, secondRequestDifferentForwardedIp.StatusCode);
    }

    [Fact]
    public async Task WhenEnabled_AppliesForwardedHeadersBeforeAuthentication()
    {
        ForwardedHeadersInspection? observedDuringAuth = null;

        using var factory = _factory
            .WithBeforeAppConfiguration(SimulateNonLoopbackProxyPeer)
            .WithConfiguration(new Dictionary<string, string?>
            {
                ["ForwardedHeaders:Enabled"] = "true"
            })
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    {
                        var existing = options.Events?.OnMessageReceived;
                        options.Events ??= new JwtBearerEvents();
                        options.Events.OnMessageReceived = async context =>
                        {
                            observedDuringAuth = new ForwardedHeadersInspection(
                                context.Request.Scheme,
                                context.Request.IsHttps,
                                context.HttpContext.Connection.RemoteIpAddress?.ToString());

                            if (existing is not null)
                            {
                                await existing(context);
                            }
                        };
                    });
                });
            });
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/hogares");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-valid-jwt");
        request.Headers.Add("X-Forwarded-For", "198.51.100.1, 203.0.113.50");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotNull(observedDuringAuth);
        Assert.Equal("https", observedDuringAuth!.Scheme);
        Assert.True(observedDuringAuth.IsHttps);
        Assert.Equal("203.0.113.50", observedDuringAuth.RemoteIp);
    }

    private NidoTestWebAppFactory CreateInspectionFactory(IReadOnlyDictionary<string, string?>? extraConfiguration)
    {
        var configured = _factory
            .WithBeforeAppConfiguration(SimulateNonLoopbackProxyPeer)
            .WithAfterAppConfiguration(app =>
            {
                app.Use(async (context, next) =>
                {
                    if (context.Request.Path.Equals(InspectPath, StringComparison.Ordinal))
                    {
                        await context.Response.WriteAsJsonAsync(new ForwardedHeadersInspection(
                            context.Request.Scheme,
                            context.Request.IsHttps,
                            context.Connection.RemoteIpAddress?.ToString()));
                        return;
                    }

                    await next(context);
                });
            });

        return extraConfiguration is null
            ? configured
            : configured.WithConfiguration(extraConfiguration);
    }

    private static void SimulateNonLoopbackProxyPeer(IApplicationBuilder app)
    {
        app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(ProxyPeerIp);
            return next(context);
        });
    }

    private static Task<HttpResponseMessage> PostTelegramWebhookAsync(
        HttpClient client,
        long updateId,
        string xForwardedFor)
    {
        var body = $"{{\"update_id\":{updateId},\"message\":{{\"message_id\":1,\"date\":1700000000,\"text\":\"ping\",\"chat\":{{\"id\":12345,\"type\":\"private\"}}}}}}";
        var request = new HttpRequestMessage(HttpMethod.Post, TelegramWebhookEndpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Telegram-Bot-Api-Secret-Token", TelegramWebhookSecret);
        request.Headers.Add("X-Forwarded-For", xForwardedFor);
        request.Headers.Add("X-Forwarded-Proto", "https");
        return client.SendAsync(request);
    }

    private sealed record ForwardedHeadersInspection(string Scheme, bool IsHttps, string? RemoteIp);
}
