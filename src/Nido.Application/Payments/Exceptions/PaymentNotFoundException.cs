using Nido.Domain.Exceptions;

namespace Nido.Application.Payments.Exceptions;

public sealed class PaymentNotFoundException : NidoException
{
    public PaymentNotFoundException()
        : base("payment_not_found", "The requested payment was not found for this household.")
    {
    }
}
