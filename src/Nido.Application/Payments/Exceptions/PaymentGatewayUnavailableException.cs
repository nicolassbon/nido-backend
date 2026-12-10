using Nido.Domain.Exceptions;

namespace Nido.Application.Payments.Exceptions;

public sealed class PaymentGatewayUnavailableException : NidoException
{
    public PaymentGatewayUnavailableException()
        : base("payment_gateway_unavailable", "Mercado Pago is currently unavailable. Please try again later.")
    {
    }
}
