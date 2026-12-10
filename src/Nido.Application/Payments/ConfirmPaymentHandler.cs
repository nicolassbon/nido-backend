using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Nido.Application.Payments.Exceptions;

namespace Nido.Application.Payments;

public sealed class ConfirmPaymentHandler
{
    private static readonly Regex CanonicalPaymentIdPattern = new(@"^[1-9][0-9]{0,19}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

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
        if (string.IsNullOrEmpty(command.PaymentId) || !CanonicalPaymentIdPattern.IsMatch(command.PaymentId))
        {
            throw new InvalidPaymentIdException();
        }

        var paymentId = command.PaymentId;

        MercadoPagoPaymentDetails payment;
        try
        {
            payment = await _gateway.GetPaymentAsync(paymentId, ct);
        }
        catch (MercadoPagoDisabledException)
        {
            throw;
        }
        catch (HttpRequestException ex) when (IsClientNotFoundStatus(ex.StatusCode))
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
            var applied = await _repository.ApplyPaymentPlanUpdateAsync(update, ct);

            if (applied)
            {
                _logger?.LogInformation(
                    "Confirmed Mercado Pago payment transition. HogarId: {HogarId}, PaymentId: {PaymentId}, Status: {Status}, Source: {Source}",
                    command.HogarId,
                    payment.ProviderPaymentId,
                    payment.Status,
                    "confirm");
            }
        }
        else
        {
            _logger?.LogWarning(
                "Skipped Mercado Pago payment confirmation because required transition timestamps were missing. HogarId: {HogarId}, PaymentId: {PaymentId}, Status: {Status}, Source: {Source}",
                command.HogarId,
                payment.ProviderPaymentId,
                payment.Status,
                "confirm");
        }

        var entitlement = await _entitlementService.GetAsync(command.HogarId, ct);

        return new ConfirmPaymentResult(
            entitlement.Plan.ToResponseString(),
            entitlement.SubscriptionStatus.ToResponseString(entitlement.Plan),
            entitlement.TrialEndsAt,
            entitlement.SubscriptionEndsAt,
            payment.Status);
    }

    private static bool IsClientNotFoundStatus(HttpStatusCode? statusCode)
        => statusCode is { } code
            && (int)code is >= 400 and <= 499
            && code != HttpStatusCode.Unauthorized
            && code != HttpStatusCode.Forbidden
            && code != HttpStatusCode.RequestTimeout
            && code != HttpStatusCode.TooManyRequests;
}

public sealed record ConfirmPaymentCommand(Guid HogarId, string PaymentId);

public sealed record ConfirmPaymentResult(
    string Plan,
    string SubscriptionStatus,
    DateTime? TrialEndsAt,
    DateTime? SubscriptionEndsAt,
    string PaymentStatus);
