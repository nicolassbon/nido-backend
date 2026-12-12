using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Nido.Application.Alacena.Exceptions;
using Nido.Application.Auth.Exceptions;
using Nido.Application.CatalogoElectrodomesticos.UploadCatalogImage;
using Nido.Application.Common.Images;
using Nido.Application.Common.OpenAi;
using Nido.Application.Electrodomesticos.Exceptions;
using Nido.Application.Electrodomesticos.UploadElectrodomesticoImage;
using Nido.Application.Hogares.Exceptions;
using Nido.Application.Onboarding.Exceptions;
using Nido.Application.Payments.Exceptions;
using Nido.Application.Preferencias.Exceptions;
using Nido.Application.Productos.Exceptions;
using Nido.Application.Productos.UploadProductImage;
using Nido.Application.Recetas.UploadRecipeImage;
using Nido.Application.Telegram.Exceptions;
using Nido.Domain.Exceptions;

namespace Nido.Api.Errors;

public sealed class ApiExceptionHandler : IExceptionHandler
{
    private readonly IProblemDetailsService _problemDetailsService;
    private readonly ILogger<ApiExceptionHandler> _logger;

    public ApiExceptionHandler(IProblemDetailsService problemDetailsService, ILogger<ApiExceptionHandler> logger)
    {
        _problemDetailsService = problemDetailsService;
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title) = MapException(exception);

        if (exception is NidoException nidoEx)
        {
            title = nidoEx.Code;
        }
        else if (status == StatusCodes.Status500InternalServerError)
        {
            _logger.LogError(exception, "Unhandled exception: {ExceptionType}", exception.GetType().Name);
        }

        var problemDetails = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = status == StatusCodes.Status500InternalServerError && exception is not ImageStorageConfigurationException
                ? "An unexpected error occurred."
                : exception.Message
        };

        httpContext.Response.StatusCode = status;

        await _problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problemDetails,
            Exception = exception
        });

        return true;
    }

    private static (int Status, string Title) MapException(Exception exception) => exception switch
    {
        // Auth exceptions
        LoginCredentialsMissingException => (StatusCodes.Status400BadRequest, "Validation error"),
        MissingRegistrationFieldsException => (StatusCodes.Status400BadRequest, "Validation error"),
        WeakPasswordException => (StatusCodes.Status400BadRequest, "Validation error"),
        InvalidCredentialsException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
        InvalidGoogleTokenException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
        InvalidRefreshTokenException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
        InvalidResetTokenException => (StatusCodes.Status400BadRequest, "Validation error"),
        InvalidPasswordException => (StatusCodes.Status400BadRequest, "Validation error"),
        EmailAlreadyExistsException => (StatusCodes.Status409Conflict, "Conflict"),
        PasswordAlreadySetException => (StatusCodes.Status409Conflict, "Conflict"),
        AccountAlreadyLinkedException => (StatusCodes.Status409Conflict, "Conflict"),
        AccountLinkRequiredException => (StatusCodes.Status409Conflict, "Conflict"),
        UserNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        UserNotInHouseholdException => (StatusCodes.Status404NotFound, "Not found"),
        TermsNotAcceptedException => (StatusCodes.Status400BadRequest, "Validation error"),

        // Onboarding exceptions
        BoundaryViolationException => (StatusCodes.Status403Forbidden, "Forbidden"),
        HouseholdAccessDeniedException => (StatusCodes.Status403Forbidden, "Forbidden"),

        // Electrodomesticos exceptions
        MissingApplianceFieldException => (StatusCodes.Status400BadRequest, "Validation error"),
        ApplianceCatalogItemNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        HouseholdNotFoundException => (StatusCodes.Status404NotFound, "Not found"),

        // Hogares exceptions
        MissingInvitationTokenException => (StatusCodes.Status400BadRequest, "Validation error"),
        InvitationNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        InvitationAlreadyProcessedException => (StatusCodes.Status409Conflict, "Conflict"),
        InvitationExpiredException => (StatusCodes.Status410Gone, "Gone"),
        MaxMembersExceededException => (StatusCodes.Status409Conflict, "Conflict"),
        AlreadyMemberException => (StatusCodes.Status409Conflict, "Conflict"),
        NotHouseholdOwnerException => (StatusCodes.Status403Forbidden, "Forbidden"),
        NotHouseholdMemberException => (StatusCodes.Status404NotFound, "Not found"),
        CannotRemoveSelfException => (StatusCodes.Status400BadRequest, "Validation error"),
        NotHogarOwnerException => (StatusCodes.Status403Forbidden, "Forbidden"),
        CannotDeleteActiveHogarException => (StatusCodes.Status409Conflict, "Conflict"),
        UltimoHogarException => (StatusCodes.Status409Conflict, "Conflict"),

        // Alacena exceptions
        InvalidStockItemDateException => (StatusCodes.Status400BadRequest, "Validation error"),
        MissingStockItemFieldException => (StatusCodes.Status400BadRequest, "Validation error"),

        // Productos exceptions
        MissingProductFieldException => (StatusCodes.Status400BadRequest, "Validation error"),
        ComparatorUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Service unavailable"),

        // OpenAI / AI exceptions
        OpenAiUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Service unavailable"),
        OpenAiInvalidResponseException => (StatusCodes.Status502BadGateway, "AI response error"),
        ProductImageTargetNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        ElectrodomesticoImageTargetNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        CatalogImageTargetNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        RecipeImageTargetNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        MissingImageFileException => (StatusCodes.Status400BadRequest, "Validation error"),
        UnsupportedImageTypeException => (StatusCodes.Status400BadRequest, "Validation error"),
        ImageSizeExceededException => (StatusCodes.Status413PayloadTooLarge, "Validation error"),
        ImageStorageFailureException => (StatusCodes.Status502BadGateway, "Storage error"),
        ImageStorageConfigurationException => (StatusCodes.Status500InternalServerError, "Configuration error"),

        // Payment plan exceptions
        InvalidPaymentIdException => (StatusCodes.Status400BadRequest, "Validation error"),
        PremiumRequiredException => (StatusCodes.Status403Forbidden, "Forbidden"),
        SubscriptionAlreadyActiveException => (StatusCodes.Status409Conflict, "Conflict"),
        PaymentNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        PaymentGatewayUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Service unavailable"),
        MercadoPagoDisabledException => (StatusCodes.Status503ServiceUnavailable, "Service unavailable"),

        // Preferencias exceptions
        MissingPreferenceFieldException => (StatusCodes.Status400BadRequest, "Validation error"),
        InvalidPreferenceRangeException => (StatusCodes.Status400BadRequest, "Validation error"),
        InvalidThemeModeException => (StatusCodes.Status400BadRequest, "Validation error"),

        // Telegram exceptions
        TelegramChatNotLinkedException => (StatusCodes.Status404NotFound, "Not found"),
        TelegramPairingTokenNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        TelegramPairingCodeNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        TelegramHogarAccessDeniedException => (StatusCodes.Status403Forbidden, "Forbidden"),
        TelegramPairingTokenAlreadyConsumedException => (StatusCodes.Status410Gone, "Gone"),
        TelegramPairingTokenExpiredException => (StatusCodes.Status410Gone, "Gone"),
        TelegramPairingTokenRevokedException => (StatusCodes.Status410Gone, "Gone"),
        TelegramPairingCodeExpiredException => (StatusCodes.Status410Gone, "Gone"),
        TelegramPairingCodeRevokedException => (StatusCodes.Status410Gone, "Gone"),
        TelegramPairingRateLimitExceededException => (StatusCodes.Status429TooManyRequests, "Too many requests"),
        TelegramConfigurationException => (StatusCodes.Status503ServiceUnavailable, "Service unavailable"),
        TelegramPairingCodeUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Service unavailable"),

        // Catch-all for remaining infrastructure-level validation errors
        ArgumentException => (StatusCodes.Status400BadRequest, "Validation error"),

        _ => (StatusCodes.Status500InternalServerError, "Server error")
    };
}
