using Nido.Domain.Exceptions;

namespace Nido.Application.Payments.Exceptions;

public sealed class SubscriptionAlreadyActiveException : NidoException
{
    public SubscriptionAlreadyActiveException()
        : base("subscription_already_active", "The household already has an active Premium subscription.")
    {
    }
}
