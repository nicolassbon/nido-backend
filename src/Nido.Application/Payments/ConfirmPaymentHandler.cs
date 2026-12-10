using System.Net;
using Microsoft.Extensions.Logging;
using Nido.Application.Payments.Exceptions;

namespace Nido.Application.Payments;

public sealed class ConfirmPaymentHandler
{
    private readonly IMercadoPagoGateway _gateway;
    private readonly IPaymentRepository _repository;
    private readonly IEntitlementService _entitlementService;
    private readonly ILogger<ConfirmPaymentHandler>? _logger;

    public ConfirmPaymentHandler(
        IMercadoPagoGateway gateway,
        IPaymentRepository repository,
        IEntitlementService entitlementService,
        ILogger<ConfirmPaymentHandler>? logger = null)
    {
        _gateway = gateway;
        _repository = repository;
        _entitlementService = entitlementService;
        _logger = logger;
    }

    public async Task<ConfirmPaymentResult> Handle(ConfirmPaymentCommand command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command.PaymentId))
        {
            throw new ArgumentException("paymentId is required.", nameof(command));
        }

        var paymentId = command.PaymentId.Trim();

        MercadoPagoPaymentDetails payment;
        try
        {
            payment = await _gateway.GetPaymentAsync(paymentId, ct);
        }
        catch (MercadoPagoDisabledException)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new PaymentNotFoundException();
        }
        catch (InvalidOperationException ex) when (PaymentTransitionResolver.IsInvalidPaymentMetadataException(ex))
        {
            throw new PaymentNotFoundException();
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(
                ex,
                "Mercado Pago payment confirmation lookup failed for PaymentId {ProviderPaymentId}.",
                paymentId);
            throw new PaymentGatewayUnavailableException();
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            _logger?.LogWarning(
                ex,
                "Mercado Pago payment confirmation lookup timed out for PaymentId {ProviderPaymentId}.",
                paymentId);
            throw new PaymentGatewayUnavailableException();
        }
        catch (InvalidOperationException ex)
        {
            _logger?.LogWarning(
                ex,
                "Mercado Pago payment confirmation failed due to gateway configuration for PaymentId {ProviderPaymentId}.",
                paymentId);
            throw new PaymentGatewayUnavailableException();
        }

        if (payment.HogarId != command.HogarId)
        {
            throw new PaymentNotFoundException();
        }

        if (PaymentTransitionResolver.HasRequiredTimestamps(payment))
        {
            var update = PaymentTransitionResolver.ResolvePlanUpdate(payment);
            await _repository.ApplyPaymentPlanUpdateAsync(update, ct);
        }

        var entitlement = await _entitlementService.GetAsync(command.HogarId, ct);

        return new ConfirmPaymentResult(
            entitlement.Plan.ToResponseString(),
            entitlement.SubscriptionStatus.ToResponseString(entitlement.Plan),
            entitlement.TrialEndsAt,
            entitlement.SubscriptionEndsAt,
            payment.Status);
    }
}

public sealed record ConfirmPaymentCommand(Guid HogarId, string PaymentId);

public sealed record ConfirmPaymentResult(
    string Plan,
    string SubscriptionStatus,
    DateTime? TrialEndsAt,
    DateTime? SubscriptionEndsAt,
    string PaymentStatus);
