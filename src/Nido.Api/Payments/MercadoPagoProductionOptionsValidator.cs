using Microsoft.Extensions.Options;
using Nido.Application.Payments;

namespace Nido.Api.Payments;

public sealed class MercadoPagoProductionOptionsValidator : IValidateOptions<MercadoPagoOptions>
{
    public ValidateOptionsResult Validate(string? name, MercadoPagoOptions options)
    {
        if (name is not null && name != Options.DefaultName)
        {
            return ValidateOptionsResult.Skip;
        }

        ArgumentNullException.ThrowIfNull(options);

        if (options.Mode == MercadoPagoMode.Disabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.AccessToken))
        {
            failures.Add("MercadoPago:AccessToken is required in Production.");
        }

        if (string.IsNullOrWhiteSpace(options.WebhookSecret))
        {
            failures.Add("MercadoPago:WebhookSecret is required in Production.");
        }

        if (!MercadoPagoOptions.HasValidMode(options))
        {
            failures.Add("MercadoPago:Mode must be explicitly set to Disabled, Sandbox, or Production in Production.");
        }

        if (options.UnitPrice <= 0)
        {
            failures.Add("MercadoPago:UnitPrice must be greater than zero in Production.");
        }

        if (!MercadoPagoOptions.HasApprovedProductionApiBaseUrl(options))
        {
            failures.Add("MercadoPago:ApiBaseUrl must be an absolute HTTPS URL for the approved Mercado Pago API host in Production.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
