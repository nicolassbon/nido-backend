using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nido.Application.Common.Security;
using Nido.Application.Payments;

namespace Nido.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/payments")]
public sealed class PaymentsController : ControllerBase
{
    private readonly CreateCheckoutPreferenceHandler _createCheckoutPreferenceHandler;
    private readonly ConfirmPaymentHandler _confirmPaymentHandler;
    private readonly GetSubscriptionHandler _getSubscriptionHandler;

    public PaymentsController(
        CreateCheckoutPreferenceHandler createCheckoutPreferenceHandler,
        ConfirmPaymentHandler confirmPaymentHandler,
        GetSubscriptionHandler getSubscriptionHandler)
    {
        _createCheckoutPreferenceHandler = createCheckoutPreferenceHandler;
        _confirmPaymentHandler = confirmPaymentHandler;
        _getSubscriptionHandler = getSubscriptionHandler;
    }

    [HttpPost("checkout")]
    [HttpPost("preferences")]
    public async Task<IActionResult> CreatePreference(
        [FromServices] ICurrentUserContext currentUser,
        CancellationToken ct)
    {
        var result = await _createCheckoutPreferenceHandler.Handle(
            new CreateCheckoutPreferenceCommand(currentUser.HogarId),
            ct);

        return Ok(new CheckoutPreferenceResponse(result.PreferenceId, result.InitPoint));
    }

    [HttpPost("confirm")]
    public async Task<IActionResult> ConfirmPayment(
        [FromBody] ConfirmPaymentRequest request,
        [FromServices] ICurrentUserContext currentUser,
        CancellationToken ct)
    {
        var result = await _confirmPaymentHandler.Handle(
            new ConfirmPaymentCommand(currentUser.HogarId, request.PaymentId ?? string.Empty),
            ct);

        return Ok(new ConfirmPaymentResponse(
            result.Plan,
            result.SubscriptionStatus,
            result.TrialEndsAt,
            result.SubscriptionEndsAt,
            result.PaymentStatus));
    }

    [HttpGet("subscription")]
    public async Task<IActionResult> GetSubscription(
        [FromServices] ICurrentUserContext currentUser,
        CancellationToken ct)
    {
        var result = await _getSubscriptionHandler.Handle(currentUser.HogarId, ct);
        return Ok(new SubscriptionResponse(result.Plan, result.SubscriptionStatus, result.TrialEndsAt, result.SubscriptionEndsAt));
    }

    public sealed record ConfirmPaymentRequest(string? PaymentId);

    private sealed record CheckoutPreferenceResponse(string PreferenceId, string InitPoint);

    private sealed record ConfirmPaymentResponse(
        string Plan,
        string SubscriptionStatus,
        DateTime? TrialEndsAt,
        DateTime? SubscriptionEndsAt,
        string PaymentStatus);

    private sealed record SubscriptionResponse(string Plan, string SubscriptionStatus, DateTime? TrialEndsAt, DateTime? SubscriptionEndsAt);
}
