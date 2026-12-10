using System.Net;
using Nido.Application.Payments;
using Nido.Application.Payments.Exceptions;

namespace Nido.Application.Tests.Payments;

public sealed class ConfirmPaymentHandlerTests
{
    [Fact]
    public async Task Handle_ApprovedPaymentForCallerHousehold_AppliesUpdateAndReturnsEntitlementWithPaymentStatus()
    {
        var hogarId = Guid.NewGuid();
        var approvedAt = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("pay-1", hogarId, "approved", null, approvedAt, approvedAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Premium, SubscriptionStatus.Active, null, approvedAt.AddDays(30)));
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService);

        var result = await handler.Handle(new ConfirmPaymentCommand(hogarId, "pay-1"), CancellationToken.None);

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
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("pay-other", otherHogarId, "approved", null, approvedAt, approvedAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null));
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService);

        var ex = await Assert.ThrowsAsync<PaymentNotFoundException>(() =>
            handler.Handle(new ConfirmPaymentCommand(callerHogarId, "pay-other"), CancellationToken.None));

        Assert.Equal("payment_not_found", ex.Code);
        Assert.Null(repository.LastAppliedUpdate);
    }

    [Fact]
    public async Task Handle_PendingPayment_ReturnsPendingPaymentStatusAndDoesNotActivatePremium()
    {
        var hogarId = Guid.NewGuid();
        var transitionAt = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("pay-pending", hogarId, "pending", null, null, transitionAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null));
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService);

        var result = await handler.Handle(new ConfirmPaymentCommand(hogarId, "pay-pending"), CancellationToken.None);

        Assert.Equal("free", result.Plan);
        Assert.Equal("free", result.SubscriptionStatus);
        Assert.Equal("pending", result.PaymentStatus);
        Assert.Equal(SubscriptionStatus.Pending, repository.LastAppliedUpdate!.SubscriptionStatus);
    }

    [Theory]
    [InlineData("refunded")]
    [InlineData("charged_back")]
    public async Task Handle_RefundedOrChargedBackPayment_AppliesCancelledUpdateAndReturnsFree(string status)
    {
        var hogarId = Guid.NewGuid();
        var transitionAt = DateTime.UtcNow;
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("pay-revoked", hogarId, status, null, null, transitionAt));
        var repository = new FakePaymentRepository();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.Cancelled, null));
        var handler = new ConfirmPaymentHandler(gateway, repository, entitlementService);

        var result = await handler.Handle(new ConfirmPaymentCommand(hogarId, "pay-revoked"), CancellationToken.None);

        Assert.Equal("free", result.Plan);
        Assert.Equal("cancelled", result.SubscriptionStatus);
        Assert.Equal(status, result.PaymentStatus);
        Assert.NotNull(repository.LastAppliedUpdate);
        Assert.Equal(HouseholdPlan.Free, repository.LastAppliedUpdate!.Plan);
        Assert.Equal(SubscriptionStatus.Cancelled, repository.LastAppliedUpdate.SubscriptionStatus);
    }

    [Fact]
    public async Task Handle_GatewayNotFound_ThrowsPaymentNotFound()
    {
        var gateway = new FakeMercadoPagoGateway(new HttpRequestException("Not found", null, HttpStatusCode.NotFound));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        await Assert.ThrowsAsync<PaymentNotFoundException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "pay-missing"), CancellationToken.None));
    }

    [Fact]
    public async Task Handle_GatewayFailure_ThrowsPaymentGatewayUnavailable()
    {
        var gateway = new FakeMercadoPagoGateway(new HttpRequestException("Upstream 502", null, HttpStatusCode.BadGateway));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        var ex = await Assert.ThrowsAsync<PaymentGatewayUnavailableException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "pay-err"), CancellationToken.None));

        Assert.Equal("payment_gateway_unavailable", ex.Code);
    }

    [Fact]
    public async Task Handle_GatewayDisabled_PropagatesMercadoPagoDisabledException()
    {
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoDisabledException());
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        await Assert.ThrowsAsync<MercadoPagoDisabledException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "pay-disabled"), CancellationToken.None));
    }

    [Fact]
    public async Task Handle_BlankPaymentId_ThrowsArgumentException()
    {
        var gateway = new FakeMercadoPagoGateway(new MercadoPagoPaymentDetails("pay-1", Guid.NewGuid(), "approved", null, DateTime.UtcNow, DateTime.UtcNow));
        var handler = new ConfirmPaymentHandler(gateway, new FakePaymentRepository(), new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null)));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            handler.Handle(new ConfirmPaymentCommand(Guid.NewGuid(), "   "), CancellationToken.None));
    }

    private sealed class FakeMercadoPagoGateway : IMercadoPagoGateway
    {
        private readonly MercadoPagoPaymentDetails? _payment;
        private readonly Exception? _exception;

        public FakeMercadoPagoGateway(MercadoPagoPaymentDetails payment) => _payment = payment;
        public FakeMercadoPagoGateway(Exception exception) => _exception = exception;

        public Task<MercadoPagoCheckoutPreference> CreateCheckoutPreferenceAsync(MercadoPagoCheckoutPreferenceRequest request, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<MercadoPagoPaymentDetails> GetPaymentAsync(string paymentId, CancellationToken ct)
            => _exception is not null
                ? Task.FromException<MercadoPagoPaymentDetails>(_exception)
                : Task.FromResult(_payment!);
    }

    private sealed class FakePaymentRepository : IPaymentRepository
    {
        public PaymentPlanUpdate? LastAppliedUpdate { get; private set; }

        public Task<HouseholdEntitlement> GetSubscriptionAsync(Guid hogarId, CancellationToken ct)
            => Task.FromResult(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null));

        public Task<ProcessWebhookOutcome> ProcessWebhookEventAsync(PaymentWebhookEventRecord webhookEvent, PaymentPlanUpdate planUpdate, CancellationToken ct)
            => Task.FromResult(ProcessWebhookOutcome.Processed);

        public Task ApplyPaymentPlanUpdateAsync(PaymentPlanUpdate planUpdate, CancellationToken ct)
        {
            LastAppliedUpdate = planUpdate;
            return Task.CompletedTask;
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
