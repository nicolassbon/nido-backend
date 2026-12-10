namespace Nido.Application.Payments;

public static class PaymentTransitionResolver
{
    public static bool HasRequiredTimestamps(MercadoPagoPaymentDetails payment)
        => (!IsActiveStatus(payment.Status) || payment.DateApproved is not null)
            && payment.ProviderTransitionAt is not null;

    public static PaymentPlanUpdate ResolvePlanUpdate(MercadoPagoPaymentDetails payment)
    {
        var normalizedStatus = payment.Status.ToLowerInvariant();
        var status = normalizedStatus switch
        {
            "approved" or "active" or "trialing" => SubscriptionStatus.Active,
            "cancelled" or "canceled" or "refunded" or "charged_back" => SubscriptionStatus.Cancelled,
            "past_due" => SubscriptionStatus.PastDue,
            _ => SubscriptionStatus.Pending
        };

        var requireMatchingPaymentIdOnCancel = normalizedStatus is "refunded" or "charged_back";

        var plan = status == SubscriptionStatus.Active
            ? HouseholdPlan.Premium
            : HouseholdPlan.Free;

        DateTime? subscriptionEndsAt = null;
        if (status == SubscriptionStatus.Active)
        {
            subscriptionEndsAt = payment.DateApproved!.Value.AddDays(30);
        }

        return new PaymentPlanUpdate(
            payment.HogarId,
            plan,
            status,
            payment.ProviderPaymentId,
            payment.ProviderSubscriptionId,
            subscriptionEndsAt,
            payment.ProviderTransitionAt!.Value,
            requireMatchingPaymentIdOnCancel);
    }

    public static bool IsInvalidPaymentMetadataException(InvalidOperationException ex)
        => ex.Message.Contains("Invalid HogarId", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("invalid hogar", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("invalid payment metadata", StringComparison.OrdinalIgnoreCase);

    private static bool IsActiveStatus(string status)
        => status.Equals("approved", StringComparison.OrdinalIgnoreCase)
            || status.Equals("active", StringComparison.OrdinalIgnoreCase)
            || status.Equals("trialing", StringComparison.OrdinalIgnoreCase);
}
