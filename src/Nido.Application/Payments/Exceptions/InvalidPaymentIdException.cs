using Nido.Domain.Exceptions;

namespace Nido.Application.Payments.Exceptions;

public sealed class InvalidPaymentIdException : NidoException
{
    public InvalidPaymentIdException()
        : base("invalid_payment_id", "The provided paymentId is invalid.")
    {
    }
}
