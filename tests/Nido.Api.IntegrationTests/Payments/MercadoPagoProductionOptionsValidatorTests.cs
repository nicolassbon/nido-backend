using Microsoft.Extensions.Options;
using Nido.Api.Payments;
using Nido.Application.Payments;

namespace Nido.Api.IntegrationTests.Payments;

public sealed class MercadoPagoProductionOptionsValidatorTests
{
    private readonly MercadoPagoProductionOptionsValidator _validator = new();

    [Fact]
    public void Validate_WhenDisabledWithoutCredentials_Succeeds()
    {
        var result = _validator.Validate(Options.DefaultName, new MercadoPagoOptions
        {
            Mode = MercadoPagoMode.Disabled,
            AccessToken = "",
            WebhookSecret = "",
            UnitPrice = 0m,
            ApiBaseUrl = ""
        });

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(MercadoPagoMode.Sandbox)]
    [InlineData(MercadoPagoMode.Production)]
    public void Validate_WhenEnabledWithCompleteProductionConfiguration_Succeeds(MercadoPagoMode mode)
    {
        var result = _validator.Validate(Options.DefaultName, ValidEnabledOptions(mode));

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData((MercadoPagoMode)999)]
    public void Validate_WhenModeIsMissingOrInvalid_Fails(MercadoPagoMode? mode)
    {
        var result = _validator.Validate(Options.DefaultName, new MercadoPagoOptions
        {
            Mode = mode,
            AccessToken = "token",
            WebhookSecret = "secret",
            UnitPrice = 100m,
            ApiBaseUrl = "https://api.mercadopago.com"
        });

        Assert.True(result.Failed);
        Assert.Equal(
            ["MercadoPago:Mode must be explicitly set to Disabled, Sandbox, or Production in Production."],
            result.Failures);
    }

    [Theory]
    [InlineData(null)]
    [InlineData((MercadoPagoMode)999)]
    public void Validate_WhenModeIsMissingOrInvalidAndOtherSettingsInvalid_ReportsAllFailuresInBaselineOrder(MercadoPagoMode? mode)
    {
        var result = _validator.Validate(Options.DefaultName, new MercadoPagoOptions
        {
            Mode = mode,
            AccessToken = "",
            WebhookSecret = "",
            UnitPrice = 0m,
            ApiBaseUrl = "http://api.mercadopago.com"
        });

        Assert.True(result.Failed);
        Assert.Equal(
            [
                "MercadoPago:AccessToken is required in Production.",
                "MercadoPago:WebhookSecret is required in Production.",
                "MercadoPago:Mode must be explicitly set to Disabled, Sandbox, or Production in Production.",
                "MercadoPago:UnitPrice must be greater than zero in Production.",
                "MercadoPago:ApiBaseUrl must be an absolute HTTPS URL for the approved Mercado Pago API host in Production."
            ],
            result.Failures);
    }

    [Theory]
    [InlineData(MercadoPagoMode.Sandbox)]
    [InlineData(MercadoPagoMode.Production)]
    public void Validate_WhenEnabledAndAllSettingsInvalid_ReportsExactBaselineMessagesInOrder(MercadoPagoMode mode)
    {
        var result = _validator.Validate(Options.DefaultName, new MercadoPagoOptions
        {
            Mode = mode,
            AccessToken = "",
            WebhookSecret = "",
            UnitPrice = 0m,
            ApiBaseUrl = "http://api.mercadopago.com"
        });

        Assert.True(result.Failed);
        Assert.Equal(
            [
                "MercadoPago:AccessToken is required in Production.",
                "MercadoPago:WebhookSecret is required in Production.",
                "MercadoPago:UnitPrice must be greater than zero in Production.",
                "MercadoPago:ApiBaseUrl must be an absolute HTTPS URL for the approved Mercado Pago API host in Production."
            ],
            result.Failures);
    }

    [Theory]
    [InlineData(MercadoPagoMode.Sandbox, "")]
    [InlineData(MercadoPagoMode.Sandbox, "   ")]
    [InlineData(MercadoPagoMode.Production, "")]
    [InlineData(MercadoPagoMode.Production, "   ")]
    public void Validate_WhenEnabledAndAccessTokenMissing_Fails(MercadoPagoMode mode, string accessToken)
    {
        var options = new MercadoPagoOptions
        {
            Mode = mode,
            AccessToken = accessToken,
            WebhookSecret = "secret",
            UnitPrice = 100m,
            ApiBaseUrl = "https://api.mercadopago.com"
        };

        var result = _validator.Validate(Options.DefaultName, options);

        Assert.True(result.Failed);
        Assert.Contains("MercadoPago:AccessToken is required in Production.", result.Failures!);
    }

    [Theory]
    [InlineData(MercadoPagoMode.Sandbox, "")]
    [InlineData(MercadoPagoMode.Sandbox, "   ")]
    [InlineData(MercadoPagoMode.Production, "")]
    [InlineData(MercadoPagoMode.Production, "   ")]
    public void Validate_WhenEnabledAndWebhookSecretMissing_Fails(MercadoPagoMode mode, string webhookSecret)
    {
        var options = new MercadoPagoOptions
        {
            Mode = mode,
            AccessToken = "token",
            WebhookSecret = webhookSecret,
            UnitPrice = 100m,
            ApiBaseUrl = "https://api.mercadopago.com"
        };

        var result = _validator.Validate(Options.DefaultName, options);

        Assert.True(result.Failed);
        Assert.Contains("MercadoPago:WebhookSecret is required in Production.", result.Failures!);
    }

    [Theory]
    [InlineData(MercadoPagoMode.Sandbox, 0)]
    [InlineData(MercadoPagoMode.Sandbox, -1)]
    [InlineData(MercadoPagoMode.Production, 0)]
    [InlineData(MercadoPagoMode.Production, -10.5)]
    public void Validate_WhenEnabledAndUnitPriceIsNotPositive_Fails(MercadoPagoMode mode, decimal unitPrice)
    {
        var options = new MercadoPagoOptions
        {
            Mode = mode,
            AccessToken = "token",
            WebhookSecret = "secret",
            UnitPrice = unitPrice,
            ApiBaseUrl = "https://api.mercadopago.com"
        };

        var result = _validator.Validate(Options.DefaultName, options);

        Assert.True(result.Failed);
        Assert.Contains("MercadoPago:UnitPrice must be greater than zero in Production.", result.Failures!);
    }

    [Theory]
    [InlineData(MercadoPagoMode.Sandbox, "")]
    [InlineData(MercadoPagoMode.Sandbox, "http://api.mercadopago.com")]
    [InlineData(MercadoPagoMode.Sandbox, "https://api.mercadopago.test")]
    [InlineData(MercadoPagoMode.Sandbox, "https://api.mercadopago.com.attacker.test")]
    [InlineData(MercadoPagoMode.Production, "")]
    [InlineData(MercadoPagoMode.Production, "http://api.mercadopago.com")]
    [InlineData(MercadoPagoMode.Production, "https://api.mercadopago.test")]
    [InlineData(MercadoPagoMode.Production, "https://api.mercadopago.com.attacker.test")]
    public void Validate_WhenEnabledAndApiBaseUrlIsUnapproved_Fails(MercadoPagoMode mode, string apiBaseUrl)
    {
        var options = new MercadoPagoOptions
        {
            Mode = mode,
            AccessToken = "token",
            WebhookSecret = "secret",
            UnitPrice = 100m,
            ApiBaseUrl = apiBaseUrl
        };

        var result = _validator.Validate(Options.DefaultName, options);

        Assert.True(result.Failed);
        Assert.Contains(
            "MercadoPago:ApiBaseUrl must be an absolute HTTPS URL for the approved Mercado Pago API host in Production.",
            result.Failures!);
    }

    private static MercadoPagoOptions ValidEnabledOptions(MercadoPagoMode mode)
        => new()
        {
            Mode = mode,
            AccessToken = "token",
            WebhookSecret = "secret",
            UnitPrice = 100m,
            ApiBaseUrl = "https://api.mercadopago.com"
        };
}
