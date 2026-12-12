using System.Net;
using Microsoft.Extensions.Logging;
using Nido.Application.Payments;
using Nido.Application.Payments.Exceptions;
using Nido.Domain.Exceptions;

namespace Nido.Application.Tests.Payments;

public sealed class ConfirmPaymentHandlerTests
{
    [Fact]
    public async Task Handle_ApprovedPaymentForCallerHousehold_AppliesUpdateAndReturnsEntitlementWithPaymentStatus()
    {
        var hogarId = Guid.NewGuid();
        var approvedAt = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("100001", hogarId, "approved", null, approvedAt, approvedAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Premium, SubscriptionStatus.Active, null, approvedAt.AddDays(30)));
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService);

        var result = await handler.Handle(new ConfirmPaymentCommand(hogarId, "100001"), CancellationToken.None);

        Assert.Equal("premium", result.Plan);
        Assert.Equal("active", result.SubscriptionStatus);
        Assert.Equal(approvedAt.AddDays(30), result.SubscriptionEndsAt);
        Assert.Equal("approved", result.PaymentStatus);
        Assert.NotNull(repository.LastAppliedUpdate);
        Assert.Equal(HouseholdPlan.Premium, repository.LastAppliedUpdate!.Plan);
        Assert.Equal(SubscriptionStatus.Active, repository.LastAppliedUpdate.SubscriptionStatus);
    }

    [Fact]
    public async Task Handle_PaymentForAnotherHousehold_ThrowsPaymentNotFoundWithoutApplyingUpdate()
    {
        var callerHogarId = Guid.NewGuid();
        var otherHogarId = Guid.NewGuid();
        var approvedAt = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("100002", otherHogarId, "approved", null, approvedAt, approvedAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null));
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService);

        var ex = await Assert.ThrowsAsync<PaymentNotFoundException>(() =>
            handler.Handle(new ConfirmPaymentCommand(callerHogarId, "100002"), CancellationToken.None));

        Assert.Equal("payment_not_found", ex.Code);
        Assert.Null(repository.LastAppliedUpdate);
    }

    [Fact]
    public async Task Handle_PendingPayment_ReturnsPendingPaymentStatusAndDoesNotActivatePremium()
    {
        var hogarId = Guid.NewGuid();
        var transitionAt = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("100003", hogarId, "pending", null, null, transitionAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null));
        var logger = new RecordingLogger<ConfirmPaymentHandler>();
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService, logger);

        var result = await handler.Handle(new ConfirmPaymentCommand(hogarId, "100003"), CancellationToken.None);

        Assert.Equal("free", result.Plan);
        Assert.Equal("free", result.SubscriptionStatus);
        Assert.Equal("pending", result.PaymentStatus);
        Assert.Equal(SubscriptionStatus.Pending, repository.LastAppliedUpdate!.SubscriptionStatus);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Information);
    }

    [Theory]
    [InlineData("refunded")]
    [InlineData("charged_back")]
    public async Task Handle_RefundedOrChargedBackPayment_AppliesCancelledUpdateAndReturnsFree(string status)
    {
        var hogarId = Guid.NewGuid();
        var transitionAt = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("100004", hogarId, status, null, null, transitionAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.Cancelled, null));
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService);

        var result = await handler.Handle(new ConfirmPaymentCommand(hogarId, "100004"), CancellationToken.None);

        Assert.Equal("free", result.Plan);
        Assert.Equal("cancelled", result.SubscriptionStatus);
        Assert.Equal(status, result.PaymentStatus);
        Assert.NotNull(repository.LastAppliedUpdate);
        Assert.Equal(HouseholdPlan.Free, repository.LastAppliedUpdate!.Plan);
        Assert.Equal(SubscriptionStatus.Cancelled, repository.LastAppliedUpdate.SubscriptionStatus);
        Assert.True(repository.LastAppliedUpdate.RequireMatchingPaymentIdOnCancel);
    }

    [Fact]
    public async Task Handle_GatewayNotFound_ThrowsPaymentNotFound()
    {
        var gateway = new FakeMercadoPagoGateway(new HttpRequestException("Not found", null, HttpStatusCode.NotFound));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        await Assert.ThrowsAsync<PaymentNotFoundException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "100005"), CancellationToken.None));
    }

    [Fact]
    public async Task Handle_GatewayFailure_ThrowsPaymentGatewayUnavailable()
    {
        var gateway = new FakeMercadoPagoGateway(new HttpRequestException("Upstream 502", null, HttpStatusCode.BadGateway));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        var ex = await Assert.ThrowsAsync<PaymentGatewayUnavailableException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "100006"), CancellationToken.None));

        Assert.Equal("payment_gateway_unavailable", ex.Code);
    }

    [Fact]
    public async Task Handle_GatewayDisabled_PropagatesMercadoPagoDisabledException()
    {
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoDisabledException());
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        await Assert.ThrowsAsync<MercadoPagoDisabledException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "100007"), CancellationToken.None));
    }

    [Theory]
    [InlineData("0123")]
    [InlineData("abc")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("123456789012345678901")]
    [InlineData("123\n")]
    public async Task Handle_NonCanonicalPaymentId_ThrowsInvalidPaymentIdWithoutCallingGateway(string invalidPaymentId)
    {
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("123456", Guid.NewGuid(), "approved", null, DateTime.UtcNow, DateTime.UtcNow));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        var ex = await Assert.ThrowsAsync<InvalidPaymentIdException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), invalidPaymentId), CancellationToken.None));

        Assert.Equal("invalid_payment_id", ex.Code);
        Assert.Equal(0, gateway.LookupCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Handle_Gateway4xxOtherThanAuth_ThrowsPaymentNotFound(HttpStatusCode statusCode)
    {
        var gateway = new FakeMercadoPagoGateway(new HttpRequestException("Client error", null, statusCode));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        var ex = await Assert.ThrowsAsync<PaymentNotFoundException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "123456"), CancellationToken.None));

        Assert.Equal("payment_not_found", ex.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Handle_GatewayAuthOrServerFailure_ThrowsPaymentGatewayUnavailable(HttpStatusCode statusCode)
    {
        var gateway = new FakeMercadoPagoGateway(new HttpRequestException("Gateway error", null, statusCode));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        var ex = await Assert.ThrowsAsync<PaymentGatewayUnavailableException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "123456"), CancellationToken.None));

        Assert.Equal("payment_gateway_unavailable", ex.Code);
    }

    [Fact]
    public async Task Handle_WhenApprovedMissingDateApproved_SkipsUpdateAndLogsWarning()
    {
        var hogarId = Guid.NewGuid();
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("123456", hogarId, "approved", null, null, DateTime.UtcNow));
        var repository = new FakePaymentRepository();
        var logger = new RecordingLogger<ConfirmPaymentHandler>();
        var handler = new ConfirmPaymentHandler(
            gateway,
            repository,
            new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)),
            logger);

        await handler.Handle(new ConfirmPaymentCommand(hogarId, "123456"), CancellationToken.None);

        Assert.Null(repository.LastAppliedUpdate);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(hogarId.ToString(), warning.Message);
        Assert.Contains("123456", warning.Message);
        Assert.Contains("approved", warning.Message);
        Assert.Contains("confirm", warning.Message);
    }

    [Fact]
    public async Task Handle_WhenMissingTransitionTimestamp_SkipsUpdateAndLogsWarning()
    {
        var hogarId = Guid.NewGuid();
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("123456", hogarId, "refunded", null, null, null));
        var repository = new FakePaymentRepository();
        var logger = new RecordingLogger<ConfirmPaymentHandler>();
        var handler = new ConfirmPaymentHandler(
            gateway,
            repository,
            new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Premium, SubscriptionStatus.Active, null)),
            logger);

        await handler.Handle(new ConfirmPaymentCommand(hogarId, "123456"), CancellationToken.None);

        Assert.Null(repository.LastAppliedUpdate);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(hogarId.ToString(), warning.Message);
        Assert.Contains("123456", warning.Message);
        Assert.Contains("refunded", warning.Message);
        Assert.Contains("confirm", warning.Message);
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("refunded")]
    public async Task Handle_WhenGrantOrRevokeApplied_LogsInformation(string status)
    {
        var hogarId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("123456", hogarId, status, null, status == "approved" ? now : null, now));
        var repository = new FakePaymentRepository();
        var logger = new RecordingLogger<ConfirmPaymentHandler>();
        var handler = new ConfirmPaymentHandler(
            gateway,
            repository,
            new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)),
            logger);

        await handler.Handle(new ConfirmPaymentCommand(hogarId, "123456"), CancellationToken.None);

        Assert.NotNull(repository.LastAppliedUpdate);
        var info = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains(hogarId.ToString(), info.Message);
        Assert.Contains("123456", info.Message);
        Assert.Contains(status, info.Message);
        Assert.Contains("confirm", info.Message);
    }

    [Fact]
    public async Task Handle_WhenRepositoryDoesNotApplyTransition_DoesNotLogGrantOrRevoke()
    {
        var hogarId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("123456", hogarId, "refunded", null, null, now));
        var repository = new FakePaymentRepository { Applies = false };
        var logger = new RecordingLogger<ConfirmPaymentHandler>();
        var handler = new ConfirmPaymentHandler(
            gateway,
            repository,
            new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Premium, SubscriptionStatus.Active, now.AddDays(10))),
            logger);

        await handler.Handle(new ConfirmPaymentCommand(hogarId, "123456"), CancellationToken.None);

        Assert.NotNull(repository.LastAppliedUpdate);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Information);
    }

    private sealed class FakeMercadoPagoGateway : IMercadoPagoGateway
    {
        private readonly MercadoPagoPaymentDetails? _payment;
        private readonly Exception? _exception;

        public int LookupCount { get; private set; }

        public FakeMercadoPagoGateway(MercadoPagoPaymentDetails payment) => _payment = payment;
        public FakeMercadoPagoGateway(Exception exception) => _exception = exception;

        public Task<MercadoPagoCheckoutPreference> CreateCheckoutPreferenceAsync(MercadoPagoCheckoutPreferenceRequest request, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<MercadoPagoPaymentDetails> GetPaymentAsync(string paymentId, CancellationToken ct)
        {
            LookupCount++;
            return _exception is not null
                ? Task.FromException<MercadoPagoPaymentDetails>(_exception)
                : Task.FromResult(_payment!);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class FakePaymentRepository : IPaymentRepository
    {
        public PaymentPlanUpdate? LastAppliedUpdate { get; private set; }

        public Task<HouseholdEntitlement> GetSubscriptionAsync(Guid hogarId, CancellationToken ct)
            => Task.FromResult(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null));

        public Task<ProcessWebhookOutcome> ProcessWebhookEventAsync(PaymentWebhookEventRecord webhookEvent, PaymentPlanUpdate planUpdate, CancellationToken ct)
            => Task.FromResult(ProcessWebhookOutcome.Processed);

        public bool Applies { get; set; } = true;

        // Mirrors PaymentRepository: only Active and Cancelled write the household row.
        public Task<bool> ApplyPaymentPlanUpdateAsync(PaymentPlanUpdate planUpdate, CancellationToken ct)
        {
            LastAppliedUpdate = planUpdate;
            var writes = planUpdate.SubscriptionStatus is SubscriptionStatus.Active or SubscriptionStatus.Cancelled;
            return Task.FromResult(Applies && writes);
        }
    }

    private sealed class FakeEntitlementService : IEntitlementService
    {
        private readonly HouseholdEntitlement _entitlement;

        public FakeEntitlementService(HouseholdEntitlement entitlement) => _entitlement = entitlement;

        public Task EnsurePremiumAsync(Guid hogarId, CancellationToken ct) => Task.CompletedTask;

        public Task<HouseholdEntitlement> GetAsync(Guid hogarId, CancellationToken ct)
            => Task.FromResult(_entitlement);
    }
}
