using Nido.Application.Payments;
using Nido.Application.Payments.Exceptions;

namespace Nido.Application.Tests.Payments;

public sealed class CreateCheckoutPreferenceHandlerTests
{
    [Fact]
    public async Task Handle_FreeHousehold_ReturnsPreferenceIdAndInitPoint()
    {
        var hogarId = Guid.NewGuid();
        var gateway = new FakeMercadoPagoGateway();
        var entitlementService = new FakeEntitlementService(new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null));
        var handler = new CreateCheckoutPreferenceHandler(gateway, entitlementService);

        var result = await handler.Handle(new CreateCheckoutPreferenceCommand(hogarId), CancellationToken.None);

        Assert.Equal("pref-123", result.PreferenceId);
        Assert.Equal("https://mp.test/checkout", result.InitPoint);
        Assert.Equal(hogarId, gateway.LastRequest!.HogarId);
    }

    [Fact]
    public async Task Handle_ActivePaidPremiumHousehold_ThrowsSubscriptionAlreadyActiveWithoutCallingGateway()
    {
        var hogarId = Guid.NewGuid();
        var gateway = new FakeMercadoPagoGateway();
        var entitlementService = new FakeEntitlementService(
            new HouseholdEntitlement(HouseholdPlan.Premium, SubscriptionStatus.Active, null, DateTime.UtcNow.AddDays(20)));
        var handler = new CreateCheckoutPreferenceHandler(gateway, entitlementService);

        var ex = await Assert.ThrowsAsync<SubscriptionAlreadyActiveException>(() =>
            handler.Handle(new CreateCheckoutPreferenceCommand(hogarId), CancellationToken.None));

        Assert.Equal("subscription_already_active", ex.Code);
        Assert.Null(gateway.LastRequest);
    }

    [Fact]
    public async Task Handle_ActiveTrialHousehold_ThrowsSubscriptionAlreadyActiveWithoutCallingGateway()
    {
        var hogarId = Guid.NewGuid();
        var gateway = new FakeMercadoPagoGateway();
        var entitlementService = new FakeEntitlementService(
            new HouseholdEntitlement(HouseholdPlan.Premium, SubscriptionStatus.Active, DateTime.UtcNow.AddDays(5), null));
        var handler = new CreateCheckoutPreferenceHandler(gateway, entitlementService);

        var ex = await Assert.ThrowsAsync<SubscriptionAlreadyActiveException>(() =>
            handler.Handle(new CreateCheckoutPreferenceCommand(hogarId), CancellationToken.None));

        Assert.Equal("subscription_already_active", ex.Code);
        Assert.Null(gateway.LastRequest);
    }

    private sealed class FakeEntitlementService : IEntitlementService
    {
        private readonly HouseholdEntitlement _entitlement;

        public FakeEntitlementService(HouseholdEntitlement entitlement)
        {
            _entitlement = entitlement;
        }

        public Task EnsurePremiumAsync(Guid hogarId, CancellationToken ct) => Task.CompletedTask;

        public Task<HouseholdEntitlement> GetAsync(Guid hogarId, CancellationToken ct)
            => Task.FromResult(_entitlement);
    }

    private sealed class FakeMercadoPagoGateway : IMercadoPagoGateway
    {
        public MercadoPagoCheckoutPreferenceRequest? LastRequest { get; private set; }

        public Task<MercadoPagoCheckoutPreference> CreateCheckoutPreferenceAsync(MercadoPagoCheckoutPreferenceRequest request, CancellationToken ct)
        {
            LastRequest = request;
            return Task.FromResult(new MercadoPagoCheckoutPreference("pref-123", new Uri("https://mp.test/checkout")));
        }

        public Task<MercadoPagoPaymentDetails> GetPaymentAsync(string paymentId, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
