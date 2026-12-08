using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Nido.Application.Auth;
using Nido.Application.Auth.Exceptions;
using Nido.Application.Auth.Helpers;
using Nido.Application.Auth.Interfaces;
using Nido.Application.Common.Notifications;
using Nido.Application.Common.ProfileImages;
using Nido.Application.Common.Storage;
using Nido.Application.Payments;

namespace Nido.Application.Auth.Register;

public sealed class RegisterUserHandler
{
    private readonly IAuthRepository _repository;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly IProfileImageProcessor _profileImageProcessor;
    private readonly IFileStorageService _fileStorageService;
    private readonly StorageKeyFactory _storageKeyFactory;
    private readonly IEmailService _emailService;
    private readonly ILogger<RegisterUserHandler> _logger;

    public RegisterUserHandler(
        IAuthRepository repository,
        IPasswordHasher passwordHasher,
        IJwtTokenService jwtTokenService,
        IProfileImageProcessor profileImageProcessor,
        IFileStorageService fileStorageService,
        StorageKeyFactory storageKeyFactory,
        IEmailService emailService,
        ILogger<RegisterUserHandler> logger)
    {
        _repository = repository;
        _passwordHasher = passwordHasher;
        _jwtTokenService = jwtTokenService;
        _profileImageProcessor = profileImageProcessor;
        _fileStorageService = fileStorageService;
        _storageKeyFactory = storageKeyFactory;
        _emailService = emailService;
        _logger = logger;
    }

    public async Task<RegisterUserResult> Handle(RegisterUserCommand command, CancellationToken cancellationToken)
    {
        var totalStart = Stopwatch.GetTimestamp();
        var timings = new RegisterTimings();

        var result = await HandleAsync(command, timings, cancellationToken);

        // Timings only: never log email, password, tokens or names here.
        _logger.LogInformation(
            "Register timing: Outcome={Outcome} EmailLookupMs={EmailLookupMs} PasswordHashMs={PasswordHashMs} PhotoMs={PhotoMs} UserCreateMs={UserCreateMs} TokenMs={TokenMs} TotalMs={TotalMs}",
            result.IsSilentSuccess ? "Duplicate" : "Created",
            timings.EmailLookupMs,
            timings.PasswordHashMs,
            timings.PhotoMs,
            timings.UserCreateMs,
            timings.TokenMs,
            ElapsedMs(totalStart));

        return result;
    }

    private async Task<RegisterUserResult> HandleAsync(
        RegisterUserCommand command,
        RegisterTimings timings,
        CancellationToken cancellationToken)
    {
        ValidateCommand(command);

        var normalizedEmail = EmailNormalizer.Normalize(command.Email);
        var start = Stopwatch.GetTimestamp();
        var existingUser = await _repository.FindByEmailAsync(normalizedEmail, cancellationToken);
        timings.EmailLookupMs = ElapsedMs(start);

        if (existingUser is not null)
        {
            await TrySendDuplicateSignupNoticeAsync(normalizedEmail, cancellationToken);
            return RegisterUserResult.SilentSuccess();
        }

        var usuarioId = Guid.NewGuid();
        start = Stopwatch.GetTimestamp();
        var registration = BuildNewRegistrationData(command, normalizedEmail, usuarioId);
        timings.PasswordHashMs = ElapsedMs(start);

        start = Stopwatch.GetTimestamp();
        var fotoStorageKey = await UploadProfileImageIfPresentAsync(command.Foto, usuarioId, cancellationToken);
        timings.PhotoMs = ElapsedMs(start);

        start = Stopwatch.GetTimestamp();
        try
        {
            await PersistNewUserAsync(registration, fotoStorageKey, cancellationToken);
            timings.UserCreateMs = ElapsedMs(start);
        }
        catch (EmailAlreadyExistsException)
        {
            await CleanupUploadedProfileImageAsync(fotoStorageKey, usuarioId, registration.HogarId);
            await TrySendDuplicateSignupNoticeAsync(normalizedEmail, cancellationToken);
            return RegisterUserResult.SilentSuccess();
        }
        catch
        {
            await CleanupUploadedProfileImageAsync(fotoStorageKey, usuarioId, registration.HogarId);
            throw;
        }

        start = Stopwatch.GetTimestamp();
        var (accessToken, refreshToken) = await AuthTokenHelper.CreateAndPersistRefreshTokenAsync(
            _jwtTokenService,
            _repository,
            registration.UsuarioId,
            registration.HogarId,
            normalizedEmail,
            command.Nombre,
            new HouseholdEntitlement(HouseholdPlan.Free, SubscriptionStatus.None, null),
            cancellationToken);
        timings.TokenMs = ElapsedMs(start);

        return RegisterUserResult.Created(registration.UsuarioId, registration.HogarId, accessToken, refreshToken);
    }

    private static void ValidateCommand(RegisterUserCommand command)
    {
        var missingFields = new List<string>();
        if (string.IsNullOrWhiteSpace(command.Nombre)) missingFields.Add(nameof(command.Nombre));
        if (string.IsNullOrWhiteSpace(command.Email)) missingFields.Add(nameof(command.Email));
        if (string.IsNullOrWhiteSpace(command.Password)) missingFields.Add(nameof(command.Password));
        if (string.IsNullOrWhiteSpace(command.Sexo)) missingFields.Add(nameof(command.Sexo));

        if (missingFields.Any())
        {
            throw new MissingRegistrationFieldsException(missingFields);
        }

        if (!PasswordRules.IsValid(command.Password))
        {
            throw new WeakPasswordException();
        }

        if (!command.AceptaTerminos)
        {
            throw new TermsNotAcceptedException();
        }
    }

    private NewUserRegistrationData BuildNewRegistrationData(RegisterUserCommand command, string normalizedEmail, Guid usuarioId)
    {
        return new NewUserRegistrationData(
            usuarioId,
            Guid.NewGuid(),
            command.Nombre.Trim(),
            normalizedEmail,
            _passwordHasher.Hash(command.Password),
            command.Sexo.Trim(),
            command.AceptaTerminos);
    }

    private async Task<string?> UploadProfileImageIfPresentAsync(
        RegistrationProfileImageUpload? foto,
        Guid usuarioId,
        CancellationToken cancellationToken)
    {
        if (foto is null)
        {
            return null;
        }

        var processed = await _profileImageProcessor.ProcessAsync(foto, cancellationToken);
        var storageKey = _storageKeyFactory.ForAvatar(usuarioId);

        await using var stream = new MemoryStream(processed.Content);
        await _fileStorageService.UploadAsync(stream, storageKey, processed.ContentType, cancellationToken);

        return storageKey;
    }

    private Task PersistNewUserAsync(
        NewUserRegistrationData registration,
        string? fotoStorageKey,
        CancellationToken cancellationToken)
    {
        return _repository.CreateUserWithPasswordAsync(
            registration.UsuarioId,
            registration.HogarId,
            registration.Nombre,
            registration.Email,
            registration.PasswordHash,
            registration.Sexo,
            fotoStorageKey,
            registration.AceptaTerminos,
            cancellationToken);
    }

    private async Task TrySendDuplicateSignupNoticeAsync(string normalizedEmail, CancellationToken cancellationToken)
    {
        try
        {
            await _emailService.SendDuplicateSignupNoticeEmailAsync(normalizedEmail, cancellationToken);
        }
        catch (Exception emailEx)
        {
            _logger.LogError(emailEx, "Duplicate signup notice email failed for {Email}", normalizedEmail);
        }
    }

    private async Task CleanupUploadedProfileImageAsync(
        string? uploadedStorageKey,
        Guid usuarioId,
        Guid hogarId)
    {
        if (uploadedStorageKey is null)
        {
            return;
        }

        try
        {
            await _fileStorageService.DeleteAsync(uploadedStorageKey, CancellationToken.None);
        }
        catch (Exception cleanupEx)
        {
            _logger.LogError(
                cleanupEx,
                "Profile image cleanup failed for usuarioId {UsuarioId}, hogarId {HogarId}, storageKey {StorageKey}",
                usuarioId,
                hogarId,
                uploadedStorageKey);
        }
    }

    private static long ElapsedMs(long startTimestamp)
        => (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    private sealed class RegisterTimings
    {
        public long EmailLookupMs { get; set; }
        public long PasswordHashMs { get; set; }
        public long PhotoMs { get; set; }
        public long UserCreateMs { get; set; }
        public long TokenMs { get; set; }
    }

    private sealed record NewUserRegistrationData(
        Guid UsuarioId,
        Guid HogarId,
        string Nombre,
        string Email,
        string PasswordHash,
        string Sexo,
        bool AceptaTerminos);
}
