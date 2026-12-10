using Nido.Application.Payments.Exceptions;

namespace Nido.Application.Payments;

public sealed class CreateCheckoutPreferenceHandler
{
    private readonly IMercadoPagoGateway _gateway;
    private readonly IEntitlementService _entitlementService;

    public CreateCheckoutPreferenceHandler(
        IMercadoPagoGateway gateway,
        IEntitlementService entitlementService)
    {
        _gateway = gateway;
        _entitlementService = entitlementService;
    }

    public async Task<CreateCheckoutPreferenceResult> Handle(CreateCheckoutPreferenceCommand command, CancellationToken ct)
    {
        var entitlement = await _entitlementService.GetAsync(command.HogarId, ct);
        if (entitlement.Plan == HouseholdPlan.Premium)
        {
            throw new SubscriptionAlreadyActiveException();
        }

        var preference = await _gateway.CreateCheckoutPreferenceAsync(
            new MercadoPagoCheckoutPreferenceRequest(command.HogarId),
            ct);

        return new CreateCheckoutPreferenceResult(preference.PreferenceId, preference.InitPoint.ToString());
    }
}

public sealed record CreateCheckoutPreferenceCommand(Guid HogarId);

public sealed record CreateCheckoutPreferenceResult(string PreferenceId, string InitPoint);
