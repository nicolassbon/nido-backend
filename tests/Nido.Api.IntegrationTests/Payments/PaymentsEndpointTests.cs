using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Nido.Api.Controllers;
using Nido.Api.IntegrationTests.Auth;
using Nido.Application.Common.Security;
using Nido.Application.Payments;
using Nido.Infrastructure.Persistence;
using Nido.Tests.Shared;

namespace Nido.Api.IntegrationTests.Payments;

public sealed class PaymentsEndpointTests : IClassFixture<NidoTestWebAppFactory>
{
    private readonly NidoTestWebAppFactory _factory;

    public PaymentsEndpointTests(NidoTestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task CreateCheckout_WhenAuthenticated_ReturnsPreferenceAndUsesCurrentHousehold()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-preference");

        var response = await client.PostAsync("/api/payments/checkout", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CheckoutPreferenceBody>();
        Assert.NotNull(body);
        Assert.Equal("pref_test", body!.PreferenceId);
        Assert.Equal("https://checkout.test.local/init", body.InitPoint);
        Assert.Equal(user.HogarId, gateway.LastCheckoutHogarId);
    }

    [Fact]
    public async Task CreateCheckout_WhenMercadoPagoDisabled_ReturnsStableServiceUnavailableProblemDetails()
    {
        using var factory = _factory.WithConfiguration(new Dictionary<string, string?>
        {
            ["MercadoPago:Mode"] = "Disabled",
            ["MercadoPago:AccessToken"] = null,
            ["MercadoPago:WebhookSecret"] = null,
            ["MercadoPago:PublicKey"] = null
        });
        using var client = factory.CreateClient();
        await AuthenticateAsync(client, "payments-disabled");

        var response = await client.PostAsync("/api/payments/checkout", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(503, problem!.Status);
        Assert.Equal("MERCADO_PAGO_DISABLED", problem.Title);
        Assert.Equal("Mercado Pago payments are disabled in this environment.", problem.Detail);
    }

    [Fact]
    public async Task DevelopmentFixture_WhenAuthenticated_ActivatesAndResetsCurrentHouseholdOnly()
    {
        using var factory = _factory.WithEnvironment("Development");
        using var firstClient = factory.CreateClient();
        var firstUser = await AuthenticateAsync(firstClient, "payments-dev-fixture-first");

        var premiumResponse = await firstClient.PutAsJsonAsync(
            "/api/dev/fixtures/subscription",
            new { plan = "premium", hogarId = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.OK, premiumResponse.StatusCode);
        var premium = await premiumResponse.Content.ReadFromJsonAsync<DevelopmentFixtureBody>();
        Assert.NotNull(premium);
        Assert.Equal("premium", premium!.Plan);
        Assert.Equal("active", premium.SubscriptionStatus);
        Assert.True(premium.SubscriptionEndsAt > DateTime.UtcNow.AddDays(29));
        Assert.Equal(HttpStatusCode.OK, (await firstClient.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true })).StatusCode);

        var firstSubscription = await (await firstClient.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(firstSubscription);
        Assert.Equal("premium", firstSubscription!.Plan);
        Assert.Equal("active", firstSubscription.SubscriptionStatus);
        Assert.Null(firstSubscription.TrialEndsAt);
        Assert.NotNull(firstSubscription.SubscriptionEndsAt);

        using var secondClient = factory.CreateClient();
        var secondUser = await AuthenticateAsync(secondClient, "payments-dev-fixture-second");
        var seededTrialEndsAt = DateTime.UtcNow.AddDays(7);
        var seededSubscriptionEndsAt = DateTime.UtcNow.AddDays(30);
        using (var setupScope = factory.Services.CreateScope())
        {
            var setupDb = setupScope.ServiceProvider.GetRequiredService<NidoDbContext>();
            var hogar = await setupDb.Hogares.SingleAsync(h => h.Id == secondUser.HogarId);
            hogar.Plan = "premium";
            hogar.SubscriptionStatus = "active";
            hogar.TrialEndsAt = seededTrialEndsAt;
            hogar.GracePeriodEndsAt = DateTime.UtcNow.AddDays(3);
            hogar.SuscripcionVenceEl = seededSubscriptionEndsAt;
            hogar.MercadoPagoCustomerId = "customer-fixture";
            hogar.MercadoPagoSubscriptionId = "subscription-fixture";
            hogar.MercadoPagoPaymentId = "payment-fixture";
            hogar.ProviderTransitionAt = DateTime.UtcNow.AddHours(-1);
            await setupDb.SaveChangesAsync();
        }

        var freeResponse = await secondClient.PutAsJsonAsync("/api/dev/fixtures/subscription", new { plan = "free" });

        Assert.Equal(HttpStatusCode.OK, freeResponse.StatusCode);
        var free = await freeResponse.Content.ReadFromJsonAsync<DevelopmentFixtureBody>();
        Assert.NotNull(free);
        Assert.Equal("free", free!.Plan);
        Assert.Equal("free", free.SubscriptionStatus);
        Assert.Null(free.SubscriptionEndsAt);

        var secondSubscription = await (await secondClient.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(secondSubscription);
        Assert.Equal("free", secondSubscription!.Plan);
        Assert.Equal("free", secondSubscription.SubscriptionStatus);
        Assert.Null(secondSubscription.TrialEndsAt);
        Assert.Null(secondSubscription.SubscriptionEndsAt);

        var isolatedFirstSubscription = await (await firstClient.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(isolatedFirstSubscription);
        Assert.Equal("premium", isolatedFirstSubscription!.Plan);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var resetHogar = await db.Hogares.AsNoTracking().SingleAsync(h => h.Id == secondUser.HogarId);
        Assert.Null(resetHogar.TrialEndsAt);
        Assert.Null(resetHogar.GracePeriodEndsAt);
        Assert.Null(resetHogar.SuscripcionVenceEl);
        Assert.Null(resetHogar.MercadoPagoCustomerId);
        Assert.Null(resetHogar.MercadoPagoSubscriptionId);
        Assert.Null(resetHogar.MercadoPagoPaymentId);
        Assert.Null(resetHogar.ProviderTransitionAt);
        Assert.NotNull(resetHogar.PlanUpdatedAt);
        Assert.Equal("premium", (await db.Hogares.AsNoTracking().SingleAsync(h => h.Id == firstUser.HogarId)).Plan);
    }

    [Fact]
    public async Task DevelopmentFixture_WhenMembershipWasRemoved_ReturnsForbiddenAndDoesNotMutateEntitlement()
    {
        using var factory = _factory.WithEnvironment("Development");
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-dev-fixture-removed-member");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            var memberships = await db.MiembrosHogars
                .Where(member => member.UsuarioId == user.UsuarioId && member.HogarId == user.HogarId)
                .ToListAsync();
            db.MiembrosHogars.RemoveRange(memberships);
            await db.SaveChangesAsync();
        }

        var response = await client.PutAsJsonAsync("/api/dev/fixtures/subscription", new { plan = "premium" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var verificationScope = factory.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var hogar = await verificationDb.Hogares.AsNoTracking().SingleAsync(h => h.Id == user.HogarId);
        Assert.Equal("free", hogar.Plan);
        Assert.Equal("none", hogar.SubscriptionStatus);
        Assert.Null(hogar.SuscripcionVenceEl);
    }

    [Fact]
    public async Task DevelopmentFixture_OutsideDevelopment_IsNotMapped()
    {
        using var client = _factory.CreateClient();
        await AuthenticateAsync(client, "payments-dev-fixture-unmapped");

        var response = await client.PutAsJsonAsync("/api/dev/fixtures/subscription", new { plan = "premium" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DevelopmentFixture_WithoutAuthentication_ReturnsUnauthorized()
    {
        using var factory = _factory.WithEnvironment("Development");
        using var client = factory.CreateClient();

        var response = await client.PutAsJsonAsync("/api/dev/fixtures/subscription", new { plan = "premium" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DevelopmentFixture_WithInvalidPlan_ReturnsValidationProblemDetails()
    {
        using var factory = _factory.WithEnvironment("Development");
        using var client = factory.CreateClient();
        await AuthenticateAsync(client, "payments-dev-fixture-invalid");

        var response = await client.PutAsJsonAsync("/api/dev/fixtures/subscription", new { plan = "enterprise" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal("Validation error", problem!.Title);
        Assert.Contains("premium", problem.Detail);
        Assert.Contains("free", problem.Detail);
    }

    [Fact]
    public async Task GetSubscription_WhenAuthenticated_ReturnsCurrentHouseholdPlanState()
    {
        using var client = _factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-subscription");
        var now = UtcNowTruncatedToSeconds();
        var trialEndsAt = now.AddDays(6);
        var subscriptionEndsAt = now.AddDays(36);
        await MakePremiumAsync(user.HogarId, trialEndsAt, subscriptionEndsAt);

        var response = await client.GetAsync("/api/payments/subscription");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(body);
        Assert.Equal("premium", body!.Plan);
        Assert.Equal("active", body.SubscriptionStatus);
        Assert.NotNull(body.TrialEndsAt);
        Assert.NotNull(body.SubscriptionEndsAt);
        Assert.Equal(subscriptionEndsAt, body.SubscriptionEndsAt.Value);
        Assert.Equal(trialEndsAt, body.TrialEndsAt.Value);
    }

    [Fact]
    public async Task ExpiredSubscription_RefreshSubscriptionAndPremiumGateProjectFreeEntitlement()
    {
        using var client = _factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-expired-entitlement");
        await MakePremiumAsync(
            user.HogarId,
            DateTime.UtcNow.AddDays(-2),
            DateTime.UtcNow.AddMinutes(-1));

        var refreshResponse = await client.PostAsync("/api/auth/refresh", null);

        Assert.Equal(HttpStatusCode.OK, refreshResponse.StatusCode);
        var refresh = await refreshResponse.Content.ReadFromJsonAsync<RefreshBody>();
        Assert.NotNull(refresh);
        Assert.Equal("free", refresh!.Plan);
        Assert.Equal("free", refresh.SubscriptionStatus);
        Assert.DoesNotContain(
            new JwtSecurityTokenHandler().ReadJwtToken(refresh.AccessToken).Claims,
            claim => claim.Type == ClaimTypes.SubscriptionEndsAt);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", refresh.AccessToken);
        var subscriptionResponse = await client.GetAsync("/api/payments/subscription");
        var subscription = await subscriptionResponse.Content.ReadFromJsonAsync<SubscriptionBody>();

        Assert.Equal(HttpStatusCode.OK, subscriptionResponse.StatusCode);
        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("free", subscription.SubscriptionStatus);
        Assert.Null(subscription.TrialEndsAt);
        Assert.Null(subscription.SubscriptionEndsAt);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true })).StatusCode);
    }

    [Fact]
    public async Task Webhook_WhenSignatureInvalidAndPayloadMalformed_ReturnsUnauthorized()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/mercadopago?data.id=payment-1")
        {
            Content = new StringContent("{ malformed json")
        };
        request.Headers.Add("x-signature", "ts=1700000000,v1=invalid");
        request.Headers.Add("x-request-id", "request-1");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_WhenMercadoPagoDisabled_AcknowledgesWithoutValidationOrBodyLimitRetries()
    {
        using var factory = _factory.WithConfiguration(new Dictionary<string, string?>
        {
            ["MercadoPago:Mode"] = "Disabled",
            ["MercadoPago:AccessToken"] = "",
            ["MercadoPago:WebhookSecret"] = ""
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/mercadopago")
        {
            Content = new StringContent(new string('x', 64 * 1024 + 1))
        };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_WhenSignatureInvalid_LogsSafeDiagnosticsWithoutSensitiveMaterial()
    {
        const string webhookSecret = "raw-test-webhook-secret-that-must-not-appear-in-logs";
        const string fullSignature = "ts=1700000000,v1=1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef";
        var logCapture = new TestLogCapture();
        using var factory = _factory
            .WithConfiguration(new Dictionary<string, string?>
            {
                ["MercadoPago:WebhookSecret"] = webhookSecret
            })
            .WithLogCapture(logCapture);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/webhooks/mercadopago?data.id=payment-query&id=merchant-order&type=payment")
        {
            Content = new StringContent(
                "{\"id\":\"event-body\",\"type\":\"payment\",\"data\":{\"id\":\"payment-body\"}}",
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("x-signature", fullSignature);
        request.Headers.Add("x-request-id", "request-safe-diagnostics");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var log = Assert.Single(
            logCapture.EntriesForCategoryContaining(nameof(PaymentsWebhookController)),
            entry => entry.Level == LogLevel.Warning);
        Assert.Contains("Unauthorized Mercado Pago webhook", log.Message);
        Assert.DoesNotContain(webhookSecret, log.Message);
        Assert.DoesNotContain(fullSignature, log.Message);
        Assert.DoesNotContain("1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef", log.Message);
        Assert.DoesNotContain("SecretLength", log.Message);
        Assert.DoesNotContain("SecretFingerprint", log.Message);
        Assert.DoesNotContain("ReceivedV1Prefix", log.Message);
        Assert.DoesNotContain("RawSignatureHeader", log.Message);
        Assert.DoesNotContain("CandidateManifestHmacPrefixes", log.Message);
        Assert.Contains("payment-query", log.Message);
        Assert.DoesNotContain("payment-body", log.Message);
    }

    [Fact]
    public async Task Webhook_WhenSignatureInvalid_ReturnsUnauthorized()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        using var request = BuildInvalidWebhookRequest("payment-invalid-default", "request-invalid-default");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(gateway.LastPaymentId);
    }

    [Fact]
    public async Task Webhook_WithValidSignatureAndDataIdQuery_ReturnsOk()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-data-id",
            dataIdForSignature: "payment-data-id",
            requestId: "request-data-id",
            payload: BuildWebhookPayload("event-data-id", "payment-data-id"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("payment-data-id", gateway.LastPaymentId);
    }

    [Fact]
    public async Task Webhook_WithValidSignatureAndFallbackIdQuery_ReturnsOk()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?id=payment-fallback-id",
            dataIdForSignature: "payment-fallback-id",
            requestId: "request-fallback-id",
            payload: BuildWebhookPayload("event-fallback-id", "payment-fallback-id"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("payment-fallback-id", gateway.LastPaymentId);
    }

    [Fact]
    public async Task Webhook_WithDataIdAndIdQueries_UsesDataIdForSignature()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-preferred&id=merchant-order-ignored",
            dataIdForSignature: "payment-preferred",
            requestId: "request-preferred",
            payload: BuildWebhookPayload("event-preferred", "payment-preferred"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("payment-preferred", gateway.LastPaymentId);
    }

    [Fact]
    public async Task Webhook_WhenPaymentLookupFails_ReturnsServiceUnavailableSoMercadoPagoRetries()
    {
        var gateway = new FakeMercadoPagoGateway
        {
            PaymentLookupException = new HttpRequestException("Mercado Pago unavailable", null, HttpStatusCode.BadGateway)
        };
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-retry",
            "payment-retry",
            "request-retry",
            BuildWebhookPayload("event-retry", "payment-retry"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("payment-retry", gateway.LastPaymentId);
    }

    [Fact]
    public async Task Webhook_WithValidPayment_UpdatesSubscriptionAndDuplicateDoesNotCreateSecondEvent()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-webhook-contract");
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-contract",
            user.HogarId,
            "approved",
            null,
            UtcNowTruncatedToSeconds());
        const string payload = "{\"id\":\"event-contract\",\"type\":\"payment\",\"data\":{\"id\":\"payment-contract\"}}";

        using var firstRequest = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-contract",
            "payment-contract",
            "request-contract-1",
            payload);
        var firstResponse = await client.SendAsync(firstRequest);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var subscriptionResponse = await client.GetAsync("/api/payments/subscription");
        var subscription = await subscriptionResponse.Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.Equal(HttpStatusCode.OK, subscriptionResponse.StatusCode);
        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
        Assert.NotNull(subscription.SubscriptionEndsAt);
        Assert.Equal(1, await GetWebhookEventCountAsync(factory, user.HogarId));

        var premiumEndpointResponse = await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true });
        Assert.Equal(HttpStatusCode.OK, premiumEndpointResponse.StatusCode);

        using var duplicateRequest = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-contract",
            "payment-contract",
            "request-contract-2",
            payload);
        var duplicateResponse = await client.SendAsync(duplicateRequest);

        Assert.Equal(HttpStatusCode.OK, duplicateResponse.StatusCode);
        Assert.Equal(1, await GetWebhookEventCountAsync(factory, user.HogarId));
        Assert.Equal(2, gateway.PaymentLookupCount);

        var entitlementAfterDuplicate = await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = false });
        Assert.Equal(HttpStatusCode.OK, entitlementAfterDuplicate.StatusCode);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("rejected")]
    public async Task Webhook_WhenActivePremiumHouseholdReceivesNonActivePayment_PreservesActivePremiumState(string paymentStatus)
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, $"payments-regression-{paymentStatus}");
        await MakePremiumAsync(factory, user.HogarId, DateTime.UtcNow.AddDays(7), DateTime.UtcNow.AddDays(30));
        gateway.PaymentDetails = new MercadoPagoPaymentDetails($"payment-{paymentStatus}", user.HogarId, paymentStatus, null);
        using var request = BuildWebhookRequest(
            $"/api/webhooks/mercadopago?data.id=payment-{paymentStatus}",
            $"payment-{paymentStatus}",
            $"request-{paymentStatus}",
            BuildWebhookPayload($"event-{paymentStatus}", $"payment-{paymentStatus}"));

        var response = await client.SendAsync(request);
        var subscriptionResponse = await client.GetAsync("/api/payments/subscription");
        var subscription = await subscriptionResponse.Content.ReadFromJsonAsync<SubscriptionBody>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
        Assert.Equal(1, await GetWebhookEventCountAsync(factory, user.HogarId));
    }

    [Fact]
    public async Task Webhook_WhenPayloadExceedsLimit_ReturnsPayloadTooLargeBeforeReadingBody()
    {
        using var client = _factory.CreateClient();
        var oversizedPayload = new string('x', 64 * 1024 + 1);
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-oversized",
            "payment-oversized",
            "request-oversized",
            oversizedPayload);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_WhenChunkedPayloadExceedsLimit_ReturnsPayloadTooLargeWithoutLookupOrPersistence()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-chunked-oversized");
        var oversizedPayload = new string('x', 64 * 1024 + 1);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/mercadopago?data.id=payment-chunked-oversized")
        {
            Content = new ChunkedContent(oversizedPayload)
        };
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Add("x-signature", BuildMercadoPagoSignature("payment-chunked-oversized", "request-chunked-oversized", "1700000000", "test-mercadopago-webhook-secret"));
        request.Headers.Add("x-request-id", "request-chunked-oversized");

        Assert.Null(request.Content.Headers.ContentLength);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Null(gateway.LastPaymentId);
        Assert.Equal(0, await GetWebhookEventCountAsync(factory, user.HogarId));
    }

    [Fact]
    public async Task Webhook_WhenPayloadIsExactlyLimit_ReachesWebhookHandler()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var payload = BuildWebhookPayload("event-exact-limit", "payment-exact-limit");
        payload = payload.PadRight(64 * 1024);
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-exact-limit",
            "payment-exact-limit",
            "request-exact-limit",
            payload);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("payment-exact-limit", gateway.LastPaymentId);
    }

    [Fact]
    public async Task Webhook_WhenSignedIdDiffersFromPayloadId_ReturnsOkWithoutLookupOrMutation()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-signed-mismatch");
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-signed",
            user.HogarId,
            "approved",
            "subscription-signed",
            UtcNowTruncatedToSeconds());
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-signed",
            "payment-signed",
            "request-signed-mismatch",
            BuildWebhookPayload("event-signed-mismatch", "payment-body"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(gateway.LastPaymentId);
        Assert.Equal(0, await GetWebhookEventCountAsync(factory, user.HogarId));
    }

    [Fact]
    public async Task Webhook_WhenOlderCancellationArrivesAfterNewApproval_PreservesCurrentPremiumEntitlement()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-stale-cancellation");

        var approvedAt = UtcNowTruncatedToSeconds();
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-new",
            user.HogarId,
            "approved",
            "subscription-new",
            approvedAt);
        using var approval = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-new",
            "payment-new",
            "request-new",
            BuildWebhookPayload("event-new", "payment-new"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-old",
            user.HogarId,
            "cancelled",
            "subscription-old",
            null,
            approvedAt.AddHours(-1));
        using var cancellation = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-old",
            "payment-old",
            "request-old",
            BuildWebhookPayload("event-old", "payment-old"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(cancellation)).StatusCode);

        var subscriptionResponse = await client.GetAsync("/api/payments/subscription");
        var subscription = await subscriptionResponse.Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
        Assert.Equal(2, await GetWebhookEventCountAsync(factory, user.HogarId));
    }

    [Fact]
    public async Task Webhook_WhenOldPaymentCancellationHasLaterTransition_PreservesNewerPremiumEntitlement()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-mismatched-later-cancellation");

        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-newer", user.HogarId, "approved", null,
            approvedAt);
        using var approval = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-newer", "payment-newer", "request-newer",
            BuildWebhookPayload("event-newer", "payment-newer"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-old", user.HogarId, "cancelled", null, null,
            approvedAt.AddHours(1));
        using var cancellation = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-old", "payment-old", "request-old-later",
            BuildWebhookPayload("event-old-later", "payment-old"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(cancellation)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();

        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_LegacyFeedApprovalThenCancellationWithoutEventId_RevokesPremium()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-legacy-feed-transitions");
        const string paymentId = "payment-legacy-feed-transitions";
        const string payload = "{\"resource\":\"payment-legacy-feed-transitions\",\"topic\":\"payment\"}";

        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            paymentId, user.HogarId, "approved", null,
            approvedAt);
        using var approval = BuildWebhookRequest(
            $"/api/webhooks/mercadopago?data.id={paymentId}", paymentId, "request-legacy-feed-approval", payload);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            paymentId, user.HogarId, "cancelled", null, null,
            approvedAt.AddHours(1));
        using var cancellation = BuildWebhookRequest(
            $"/api/webhooks/mercadopago?data.id={paymentId}", paymentId, "request-legacy-feed-cancellation", payload);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(cancellation)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();

        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("cancelled", subscription.SubscriptionStatus);
        Assert.Equal(2, await GetWebhookEventCountAsync(factory, user.HogarId));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true })).StatusCode);
    }

    [Fact]
    public async Task Webhook_WhenCancellationSharesSubscriptionButHasOlderPayment_PreservesCurrentPremiumEntitlement()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-same-subscription-stale-cancellation");

        var approvedAt = UtcNowTruncatedToSeconds();
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-current",
            user.HogarId,
            "approved",
            "subscription-shared",
            approvedAt);
        using var approval = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-current",
            "payment-current",
            "request-current",
            BuildWebhookPayload("event-current", "payment-current"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-old",
            user.HogarId,
            "cancelled",
            "subscription-shared",
            null,
            approvedAt.AddHours(-1));
        using var cancellation = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-old",
            "payment-old",
            "request-old-shared-subscription",
            BuildWebhookPayload("event-old-shared-subscription", "payment-old"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(cancellation)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();

        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_WhenCurrentPaymentIsCancelled_RevokesPremiumAndPremiumEndpointReturnsForbidden()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-current-cancellation");

        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-current-cancellation",
            user.HogarId,
            "approved",
            "subscription-current-cancellation",
            approvedAt);
        using var approval = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-current-cancellation",
            "payment-current-cancellation",
            "request-current-cancellation-approval",
            BuildWebhookPayload("event-current-cancellation-approval", "payment-current-cancellation"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true })).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-current-cancellation",
            user.HogarId,
            "cancelled",
            "subscription-current-cancellation",
            null,
            approvedAt.AddHours(1));
        using var cancellation = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-current-cancellation",
            "payment-current-cancellation",
            "request-current-cancellation-revocation",
            BuildWebhookPayload("event-current-cancellation-revocation", "payment-current-cancellation"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(cancellation)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();

        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("cancelled", subscription.SubscriptionStatus);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = false })).StatusCode);
    }

    [Fact]
    public async Task Webhook_WhenSameSignedEventArrivesConcurrently_StoresOneEventAndKeepsCorrectEntitlement()
    {
        var gateway = new FakeMercadoPagoGateway { ConcurrentLookupParticipantCount = 2 };
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var authenticatedClient = factory.CreateClient();
        var user = await AuthenticateAsync(authenticatedClient, "payments-concurrent-duplicate");
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-concurrent-duplicate",
            user.HogarId,
            "approved",
            "subscription-concurrent-duplicate",
            UtcNowTruncatedToSeconds());
        const string payload = "{\"id\":\"event-concurrent-duplicate\",\"type\":\"payment\",\"data\":{\"id\":\"payment-concurrent-duplicate\"}}";

        using var firstClient = factory.CreateClient();
        using var secondClient = factory.CreateClient();
        var responses = await Task.WhenAll(
            SendWebhookAsync(firstClient, "request-concurrent-duplicate-1", payload),
            SendWebhookAsync(secondClient, "request-concurrent-duplicate-2", payload));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(1, await GetWebhookEventCountAsync(factory, user.HogarId));

        var subscription = await (await authenticatedClient.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_WhenStaleApprovalArrivesAfterCancellation_PreservesCancelledEntitlement()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-stale-approval");

        var staleApprovedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-cancelled", user.HogarId, "cancelled", "subscription-1", null,
            staleApprovedAt.AddHours(1));
        using var cancellation = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-cancelled", "payment-cancelled", "request-cancelled",
            BuildWebhookPayload("event-cancelled", "payment-cancelled"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(cancellation)).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "payment-stale", user.HogarId, "approved", "subscription-1",
            staleApprovedAt,
            staleApprovedAt);
        using var approval = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-stale", "payment-stale", "request-stale",
            BuildWebhookPayload("event-stale", "payment-stale"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("cancelled", subscription.SubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_WhenDistinctTransitionsArriveConcurrently_PersistsNewestProviderTransition()
    {
        var gateway = new FakeMercadoPagoGateway { ConcurrentLookupParticipantCount = 2 };
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-concurrent-transitions");
        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        gateway.PaymentDetailsById = new Dictionary<string, MercadoPagoPaymentDetails>
        {
            ["payment-approved"] = new("payment-current", user.HogarId, "approved", "subscription-1", approvedAt, approvedAt),
            ["payment-cancelled"] = new("payment-current", user.HogarId, "cancelled", "subscription-1", null, approvedAt.AddHours(1))
        };

        async Task<HttpResponseMessage> SendAsync(string paymentId, string eventId)
        {
            using var request = BuildWebhookRequest(
                $"/api/webhooks/mercadopago?data.id={paymentId}", paymentId, $"request-{eventId}",
                BuildWebhookPayload(eventId, paymentId));
            return await client.SendAsync(request);
        }

        var responses = await Task.WhenAll(
            SendAsync("payment-approved", "event-concurrent-approved"),
            SendAsync("payment-cancelled", "event-concurrent-cancelled"));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("cancelled", subscription.SubscriptionStatus);
    }

    [Fact]
    public void WebhookSignatureManifestDataId_PrefersDataIdQueryAndFallsBackToIdQuery()
    {
        var dataIdOnly = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["data.id"] = "payment-1",
            ["id"] = "merchant-order-1"
        });
        var idOnly = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["id"] = "payment-2"
        });

        Assert.Equal("payment-1", PaymentsWebhookController.ResolveSignatureManifestDataId(dataIdOnly));
        Assert.Equal("payment-2", PaymentsWebhookController.ResolveSignatureManifestDataId(idOnly));
    }

    [Fact]
    public async Task CreateCheckout_WhenHouseholdHasActivePaidPremium_ReturnsConflictWithSubscriptionAlreadyActive()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-checkout-paid-premium");
        await MakePremiumAsync(factory, user.HogarId, DateTime.UtcNow.AddDays(-5), DateTime.UtcNow.AddDays(25));

        var response = await client.PostAsync("/api/payments/checkout", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(409, problem!.Status);
        Assert.Equal("subscription_already_active", problem.Title);
        Assert.Null(gateway.LastCheckoutHogarId);
    }

    [Fact]
    public async Task CreateCheckout_WhenHouseholdHasActiveTrial_ReturnsConflictWithSubscriptionAlreadyActive()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-checkout-active-trial");
        await MakePremiumAsync(factory, user.HogarId, DateTime.UtcNow.AddDays(7), null);

        var response = await client.PostAsync("/api/payments/checkout", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(409, problem!.Status);
        Assert.Equal("subscription_already_active", problem.Title);
        Assert.Null(gateway.LastCheckoutHogarId);
    }

    [Fact]
    public async Task ConfirmPayment_WhenApproved_ActivatesPremiumAndReturnsContractBody()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-approved");
        var approvedAt = UtcNowTruncatedToSeconds();
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "100001",
            user.HogarId,
            "approved",
            null,
            approvedAt,
            approvedAt);

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "100001" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(body);
        Assert.Equal("premium", body!.Plan);
        Assert.Equal("active", body.SubscriptionStatus);
        Assert.Null(body.TrialEndsAt);
        Assert.Equal(approvedAt.AddDays(30), body.SubscriptionEndsAt);
        Assert.Equal("approved", body.PaymentStatus);
        Assert.Equal("100001", gateway.LastPaymentId);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true })).StatusCode);
    }

    [Fact]
    public async Task ConfirmPayment_WhenPending_ReturnsPendingStatusWithoutActivatingPremium()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-pending");
        var transitionAt = UtcNowTruncatedToSeconds();
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "100002",
            user.HogarId,
            "pending",
            null,
            null,
            transitionAt);

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "100002" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(body);
        Assert.Equal("free", body!.Plan);
        Assert.Equal("free", body.SubscriptionStatus);
        Assert.Null(body.SubscriptionEndsAt);
        Assert.Equal("pending", body.PaymentStatus);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true })).StatusCode);
    }

    [Fact]
    public async Task ConfirmPayment_WhenPaymentBelongsToAnotherHousehold_ReturnsNotFoundWithoutStateChange()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-other-hogar");
        var approvedAt = UtcNowTruncatedToSeconds();
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "100003",
            Guid.NewGuid(),
            "approved",
            null,
            approvedAt,
            approvedAt);

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "100003" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(404, problem!.Status);
        Assert.Equal("payment_not_found", problem.Title);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("free", subscription.SubscriptionStatus);
    }

    [Fact]
    public async Task ConfirmPayment_ThenWebhook_IsIdempotentWithoutDoubleApplying()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-then-webhook");
        var approvedAt = UtcNowTruncatedToSeconds();
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "100004",
            user.HogarId,
            "approved",
            null,
            approvedAt,
            approvedAt);

        var confirmResponse = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "100004" });
        Assert.Equal(HttpStatusCode.OK, confirmResponse.StatusCode);
        var confirmBody = await confirmResponse.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(confirmBody);
        Assert.Equal(approvedAt.AddDays(30), confirmBody!.SubscriptionEndsAt);

        using var webhookRequest = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=100004",
            "100004",
            "request-confirm-first",
            BuildWebhookPayload("event-confirm-first", "100004"));
        var webhookResponse = await client.SendAsync(webhookRequest);
        Assert.Equal(HttpStatusCode.OK, webhookResponse.StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
        Assert.Equal(approvedAt.AddDays(30), subscription.SubscriptionEndsAt);
        Assert.Equal(1, await GetWebhookEventCountAsync(factory, user.HogarId));
    }

    [Fact]
    public async Task Webhook_ThenConfirmPayment_IsIdempotentWithoutDoubleApplying()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-webhook-then-confirm");
        var approvedAt = UtcNowTruncatedToSeconds();
        gateway.PaymentDetails = new MercadoPagoPaymentDetails(
            "100005",
            user.HogarId,
            "approved",
            null,
            approvedAt,
            approvedAt);

        using var webhookRequest = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=100005",
            "100005",
            "request-webhook-first",
            BuildWebhookPayload("event-webhook-first", "100005"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(webhookRequest)).StatusCode);

        var confirmResponse = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "100005" });
        Assert.Equal(HttpStatusCode.OK, confirmResponse.StatusCode);
        var confirmBody = await confirmResponse.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(confirmBody);
        Assert.Equal("premium", confirmBody!.Plan);
        Assert.Equal("active", confirmBody.SubscriptionStatus);
        Assert.Equal(approvedAt.AddDays(30), confirmBody.SubscriptionEndsAt);
        Assert.Equal("approved", confirmBody.PaymentStatus);
        Assert.Equal(1, await GetWebhookEventCountAsync(factory, user.HogarId));
    }

    [Fact]
    public async Task ConfirmPayment_WhenGatewayFails_ReturnsServiceUnavailable()
    {
        var gateway = new FakeMercadoPagoGateway
        {
            PaymentLookupException = new HttpRequestException("Mercado Pago unavailable", null, HttpStatusCode.BadGateway)
        };
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        await AuthenticateAsync(client, "payments-confirm-gateway-failure");

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "100006" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(503, problem!.Status);
        Assert.Equal("payment_gateway_unavailable", problem.Title);
    }

    [Fact]
    public async Task ConfirmPayment_WhenMercadoPagoDisabled_ReturnsServiceUnavailableProblemDetails()
    {
        using var factory = _factory.WithConfiguration(new Dictionary<string, string?>
        {
            ["MercadoPago:Mode"] = "Disabled",
            ["MercadoPago:AccessToken"] = null,
            ["MercadoPago:WebhookSecret"] = null,
            ["MercadoPago:PublicKey"] = null
        });
        using var client = factory.CreateClient();
        await AuthenticateAsync(client, "payments-confirm-disabled");

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "100007" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(503, problem!.Status);
        Assert.Equal("MERCADO_PAGO_DISABLED", problem.Title);
        Assert.Equal("Mercado Pago payments are disabled in this environment.", problem.Detail);
    }

    [Theory]
    [InlineData("refunded")]
    [InlineData("charged_back")]
    public async Task Webhook_WhenCurrentPaymentIsRefundedOrChargedBack_RevokesPremiumImmediately(string paymentStatus)
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, $"payments-webhook-{paymentStatus}");
        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        var paymentId = $"payment-webhook-{paymentStatus}";

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(paymentId, user.HogarId, "approved", null, approvedAt, approvedAt);
        using var approval = BuildWebhookRequest(
            $"/api/webhooks/mercadopago?data.id={paymentId}",
            paymentId,
            $"request-approve-{paymentStatus}",
            BuildWebhookPayload($"event-approve-{paymentStatus}", paymentId));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(paymentId, user.HogarId, paymentStatus, null, null, approvedAt.AddHours(1));
        using var refund = BuildWebhookRequest(
            $"/api/webhooks/mercadopago?data.id={paymentId}",
            paymentId,
            $"request-revoke-{paymentStatus}",
            BuildWebhookPayload($"event-revoke-{paymentStatus}", paymentId));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(refund)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("cancelled", subscription.SubscriptionStatus);
        Assert.Null(subscription.SubscriptionEndsAt);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync("/api/finanzas/modo-ahorro", new { activo = true })).StatusCode);
    }

    [Theory]
    [InlineData("refunded")]
    [InlineData("charged_back")]
    public async Task ConfirmPayment_WhenCurrentPaymentIsRefundedOrChargedBack_RevokesPremiumImmediately(string paymentStatus)
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, $"payments-confirm-{paymentStatus}");
        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        var paymentId = paymentStatus == "refunded" ? "100008" : "100009";

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(paymentId, user.HogarId, "approved", null, approvedAt, approvedAt);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId })).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(paymentId, user.HogarId, paymentStatus, null, null, approvedAt.AddHours(1));
        var refundResponse = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId });
        Assert.Equal(HttpStatusCode.OK, refundResponse.StatusCode);
        var body = await refundResponse.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(body);
        Assert.Equal("free", body!.Plan);
        Assert.Equal("cancelled", body.SubscriptionStatus);
        Assert.Null(body.SubscriptionEndsAt);
        Assert.Equal(paymentStatus, body.PaymentStatus);
    }

    [Fact]
    public async Task Webhook_WhenDifferentPaymentIsRefunded_DoesNotDowngradeCurrentPremium()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-refund-other-payment");
        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails("payment-active-current", user.HogarId, "approved", null, approvedAt, approvedAt);
        using var approval = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-active-current",
            "payment-active-current",
            "request-active-current",
            BuildWebhookPayload("event-active-current", "payment-active-current"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approval)).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails("payment-previous-other", user.HogarId, "refunded", null, null, approvedAt.AddHours(1));
        using var refund = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-previous-other",
            "payment-previous-other",
            "request-refund-other",
            BuildWebhookPayload("event-refund-other", "payment-previous-other"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(refund)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
    }

    [Fact]
    public async Task ConfirmPayment_WhenStaleTransitionArrivesAfterNewerRefund_PreservesCancelledState()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-stale");
        var approvedAt = UtcNowTruncatedToSeconds().AddHours(-1);
        const string paymentId = "100010";

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(paymentId, user.HogarId, "approved", null, approvedAt, approvedAt);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId })).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(paymentId, user.HogarId, "refunded", null, null, approvedAt.AddHours(1));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId })).StatusCode);

        gateway.PaymentDetails = new MercadoPagoPaymentDetails(paymentId, user.HogarId, "approved", null, approvedAt, approvedAt);
        var staleResponse = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId });
        Assert.Equal(HttpStatusCode.OK, staleResponse.StatusCode);
        var body = await staleResponse.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(body);
        Assert.Equal("free", body!.Plan);
        Assert.Equal("cancelled", body.SubscriptionStatus);
        Assert.Equal("approved", body.PaymentStatus);
    }

    [Theory]
    [InlineData("refunded", null, "premium")]
    [InlineData("charged_back", null, "premium")]
    [InlineData("refunded", "111", "premium")]
    [InlineData("charged_back", "111", "premium")]
    [InlineData("refunded", "222", "free")]
    [InlineData("charged_back", "222", "free")]
    [InlineData("cancelled", null, "free")]
    [InlineData("cancelled", "111", "premium")]
    public async Task ConfirmPayment_RefundChargebackCancelled_RevokeOnlyPerCurrentPaymentRules(string status, string? currentPaymentId, string expectedPlan)
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-revoke-rules");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            var hogar = await db.Hogares.SingleAsync(x => x.Id == user.HogarId);
            hogar.Plan = "premium";
            hogar.SubscriptionStatus = "active";
            hogar.TrialEndsAt = null;
            hogar.SuscripcionVenceEl = DateTime.UtcNow.AddDays(30);
            hogar.MercadoPagoPaymentId = currentPaymentId;
            hogar.PlanUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        gateway.PaymentDetails = new MercadoPagoPaymentDetails("222", user.HogarId, status, null, null, UtcNowTruncatedToSeconds());
        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "222" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var subscription = await (await client.GetAsync("/api/payments/subscription")).Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal(expectedPlan, subscription.Plan);
    }

    [Theory]
    [InlineData("0123")]
    [InlineData("abc")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("0")]
    [InlineData(" 123")]
    [InlineData("123 ")]
    [InlineData("123\n")]
    [InlineData("1e5")]
    [InlineData("１２３")]
    [InlineData("0193419397451")]
    [InlineData("123456789012345678901")]
    public async Task ConfirmPayment_WithNonCanonicalPaymentId_ReturnsBadRequestWithoutGatewayCall(string invalidPaymentId)
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        await AuthenticateAsync(client, "payments-confirm-invalid-id");

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = invalidPaymentId });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(400, problem!.Status);
        Assert.Equal("invalid_payment_id", problem.Title);
        Assert.Equal(0, gateway.PaymentLookupCount);
    }

    [Fact]
    public async Task ConfirmPayment_WhenGatewayReturns400_ReturnsNotFound()
    {
        var gateway = new FakeMercadoPagoGateway
        {
            PaymentLookupException = new HttpRequestException("Bad request", null, HttpStatusCode.BadRequest)
        };
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        await AuthenticateAsync(client, "payments-confirm-mp-400");

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "123456789" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(404, problem!.Status);
        Assert.Equal("payment_not_found", problem.Title);
    }

    [Fact]
    public async Task ConfirmPayment_WhenGatewayReturns401_ReturnsServiceUnavailable()
    {
        var gateway = new FakeMercadoPagoGateway
        {
            PaymentLookupException = new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized)
        };
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        await AuthenticateAsync(client, "payments-confirm-mp-401");

        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "123456789" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(503, problem!.Status);
        Assert.Equal("payment_gateway_unavailable", problem.Title);
    }

    [Fact]
    public async Task Webhook_WhenPremiumHasNullPaymentIdAndRefundArrives_PreservesPremium()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-webhook-null-id-refund");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            var hogar = await db.Hogares.SingleAsync(x => x.Id == user.HogarId);
            hogar.Plan = "premium";
            hogar.SubscriptionStatus = "active";
            hogar.TrialEndsAt = null;
            hogar.SuscripcionVenceEl = DateTime.UtcNow.AddDays(30);
            hogar.MercadoPagoPaymentId = null;
            hogar.PlanUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        gateway.PaymentDetails = new MercadoPagoPaymentDetails("99887766", user.HogarId, "refunded", null, null, UtcNowTruncatedToSeconds());
        using var refund = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=99887766",
            "99887766",
            "request-null-id-refund",
            BuildWebhookPayload("event-null-id-refund", "99887766"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(refund)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("premium", subscription!.Plan);
        Assert.Equal("active", subscription.SubscriptionStatus);
    }

    [Fact]
    public async Task ConfirmPayment_WhenPremiumHasNullPaymentIdAndRefundArrives_PreservesPremium()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-null-id-refund");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            var hogar = await db.Hogares.SingleAsync(x => x.Id == user.HogarId);
            hogar.Plan = "premium";
            hogar.SubscriptionStatus = "active";
            hogar.TrialEndsAt = null;
            hogar.SuscripcionVenceEl = DateTime.UtcNow.AddDays(30);
            hogar.MercadoPagoPaymentId = null;
            hogar.PlanUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        gateway.PaymentDetails = new MercadoPagoPaymentDetails("99887755", user.HogarId, "refunded", null, null, UtcNowTruncatedToSeconds());
        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "99887755" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(body);
        Assert.Equal("premium", body!.Plan);
        Assert.Equal("active", body.SubscriptionStatus);
        Assert.Equal("refunded", body.PaymentStatus);
    }

    [Fact]
    public async Task ConfirmPayment_WhenApprovedMissingDateApproved_SkipsUpdateAndLogsWarning()
    {
        var logCapture = new TestLogCapture();
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory
            .WithStorageOverride(services =>
            {
                services.RemoveAll<IMercadoPagoGateway>();
                services.AddSingleton<IMercadoPagoGateway>(gateway);
            })
            .WithLogCapture(logCapture);
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-confirm-missing-date");

        gateway.PaymentDetails = new MercadoPagoPaymentDetails("77665544", user.HogarId, "approved", null, null, UtcNowTruncatedToSeconds());
        var response = await client.PostAsJsonAsync("/api/payments/confirm", new { paymentId = "77665544" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ConfirmPaymentBody>();
        Assert.NotNull(body);
        Assert.Equal("free", body!.Plan);
        Assert.Equal("approved", body.PaymentStatus);

        var warning = Assert.Single(
            logCapture.EntriesForCategoryContaining(nameof(ConfirmPaymentHandler)),
            entry => entry.Level == LogLevel.Warning);
        Assert.Contains(user.HogarId.ToString(), warning.Message);
        Assert.Contains("77665544", warning.Message);
        Assert.Contains("approved", warning.Message);
        Assert.Contains("confirm", warning.Message);
    }

    [Fact]
    public async Task Webhook_WhenPremiumHasNullPaymentIdAndPlainCancelledArrives_StillDowngradesToFree()
    {
        var gateway = new FakeMercadoPagoGateway();
        using var factory = _factory.WithStorageOverride(services =>
        {
            services.RemoveAll<IMercadoPagoGateway>();
            services.AddSingleton<IMercadoPagoGateway>(gateway);
        });
        using var client = factory.CreateClient();
        var user = await AuthenticateAsync(client, "payments-webhook-null-id-cancelled");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            var hogar = await db.Hogares.SingleAsync(x => x.Id == user.HogarId);
            hogar.Plan = "premium";
            hogar.SubscriptionStatus = "active";
            hogar.TrialEndsAt = null;
            hogar.SuscripcionVenceEl = DateTime.UtcNow.AddDays(30);
            hogar.MercadoPagoPaymentId = null;
            hogar.PlanUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        gateway.PaymentDetails = new MercadoPagoPaymentDetails("99887744", user.HogarId, "cancelled", null, null, UtcNowTruncatedToSeconds());
        using var cancelled = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=99887744",
            "99887744",
            "request-null-id-cancelled",
            BuildWebhookPayload("event-null-id-cancelled", "99887744"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(cancelled)).StatusCode);

        var subscription = await (await client.GetAsync("/api/payments/subscription"))
            .Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.NotNull(subscription);
        Assert.Equal("free", subscription!.Plan);
        Assert.Equal("cancelled", subscription.SubscriptionStatus);
    }

    private static DateTime UtcNowTruncatedToSeconds()
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, DateTimeKind.Utc);
    }

    private async Task<RegisterBody> AuthenticateAsync(HttpClient client, string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@test.com";
        using var registerContent = RegisterMultipartRequest.Create("Test User", email, "Password123!", "U");
        var register = await client.PostAsync("/api/auth/register", registerContent);
        var body = await register.Content.ReadFromJsonAsync<RegisterBody>();
        Assert.NotNull(body);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body!.AccessToken);

        return body;
    }

    private async Task MakePremiumAsync(Guid hogarId, DateTime trialEndsAt, DateTime? subscriptionEndsAt = null)
        => await MakePremiumAsync(_factory, hogarId, trialEndsAt, subscriptionEndsAt);

    private static async Task MakePremiumAsync(NidoTestWebAppFactory factory, Guid hogarId, DateTime trialEndsAt, DateTime? subscriptionEndsAt = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var hogar = await db.Hogares.SingleAsync(x => x.Id == hogarId);
        hogar.Plan = "premium";
        hogar.SubscriptionStatus = "active";
        hogar.TrialEndsAt = trialEndsAt;
        hogar.SuscripcionVenceEl = subscriptionEndsAt;
        hogar.PlanUpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private static async Task<int> GetWebhookEventCountAsync(NidoTestWebAppFactory factory, Guid hogarId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
        return await db.PaymentWebhookEvents.CountAsync(eventRecord => eventRecord.HogarId == hogarId);
    }

    private static HttpRequestMessage BuildWebhookRequest(string requestUri, string dataIdForSignature, string requestId, string payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-signature", BuildMercadoPagoSignature(dataIdForSignature, requestId, "1700000000", "test-mercadopago-webhook-secret"));
        request.Headers.Add("x-request-id", requestId);

        return request;
    }

    private static HttpRequestMessage BuildInvalidWebhookRequest(string dataId, string requestId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/webhooks/mercadopago?data.id={dataId}")
        {
            Content = new StringContent(BuildWebhookPayload($"event-{dataId}", dataId), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-signature", "ts=1700000000,v1=invalid");
        request.Headers.Add("x-request-id", requestId);

        return request;
    }

    private static async Task<HttpResponseMessage> SendWebhookAsync(HttpClient client, string requestId, string payload)
    {
        using var request = BuildWebhookRequest(
            "/api/webhooks/mercadopago?data.id=payment-concurrent-duplicate",
            "payment-concurrent-duplicate",
            requestId,
            payload);
        return await client.SendAsync(request);
    }

    private static string BuildWebhookPayload(string eventId, string dataId)
        => $"{{\"id\":\"{eventId}\",\"type\":\"payment\",\"data\":{{\"id\":\"{dataId}\"}}}}";

    private static string BuildMercadoPagoSignature(string dataId, string requestId, string timestamp, string secret)
    {
        var manifest = $"id:{dataId};request-id:{requestId};ts:{timestamp};";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(manifest));
        return $"ts={timestamp},v1={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private sealed class FakeMercadoPagoGateway : IMercadoPagoGateway
    {
        private readonly TaskCompletionSource _concurrentLookupBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _concurrentLookupCount;

        public Guid? LastCheckoutHogarId { get; private set; }
        public string? LastPaymentId { get; private set; }
        public int PaymentLookupCount { get; private set; }
        public int ConcurrentLookupParticipantCount { get; init; }
        public MercadoPagoPaymentDetails? PaymentDetails { get; set; }
        public IReadOnlyDictionary<string, MercadoPagoPaymentDetails>? PaymentDetailsById { get; set; }
        public Exception? PaymentLookupException { get; set; }

        public Task<MercadoPagoCheckoutPreference> CreateCheckoutPreferenceAsync(MercadoPagoCheckoutPreferenceRequest request, CancellationToken ct)
        {
            LastCheckoutHogarId = request.HogarId;
            return Task.FromResult(new MercadoPagoCheckoutPreference(
                "pref_test",
                new Uri("https://checkout.test.local/init")));
        }

        public async Task<MercadoPagoPaymentDetails> GetPaymentAsync(string paymentId, CancellationToken ct)
        {
            LastPaymentId = paymentId;
            PaymentLookupCount++;
            if (ConcurrentLookupParticipantCount > 0)
            {
                if (Interlocked.Increment(ref _concurrentLookupCount) == ConcurrentLookupParticipantCount)
                {
                    _concurrentLookupBarrier.TrySetResult();
                }

                await _concurrentLookupBarrier.Task.WaitAsync(ct);
            }

            if (PaymentLookupException is not null)
            {
                throw PaymentLookupException;
            }

            var defaultApprovedAt = UtcNowTruncatedToSeconds();
            var payment = PaymentDetailsById?.GetValueOrDefault(paymentId) ?? PaymentDetails ?? new MercadoPagoPaymentDetails(
                paymentId,
                Guid.NewGuid(),
                "approved",
                null,
                defaultApprovedAt,
                defaultApprovedAt);
            return payment.ProviderTransitionAt.HasValue
                ? payment
                : payment with { ProviderTransitionAt = payment.DateApproved ?? defaultApprovedAt };
        }
    }

    private sealed class ChunkedContent : HttpContent
    {
        private readonly byte[] _payload;

        public ChunkedContent(string payload)
        {
            _payload = Encoding.UTF8.GetBytes(payload);
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(_payload).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed record RegisterBody(Guid UsuarioId, Guid HogarId, string AccessToken);
    private sealed record CheckoutPreferenceBody(string PreferenceId, string InitPoint);
    private sealed record SubscriptionBody(string Plan, string SubscriptionStatus, DateTime? TrialEndsAt, DateTime? SubscriptionEndsAt);
    private sealed record ConfirmPaymentBody(string Plan, string SubscriptionStatus, DateTime? TrialEndsAt, DateTime? SubscriptionEndsAt, string PaymentStatus);
    private sealed record RefreshBody(string AccessToken, string Plan, string SubscriptionStatus, DateTime? TrialEndsAt);
    private sealed record ProblemDetailsBody(int Status, string? Title, string? Detail);
    private sealed record DevelopmentFixtureBody(string Plan, string SubscriptionStatus, DateTime? SubscriptionEndsAt);
}
