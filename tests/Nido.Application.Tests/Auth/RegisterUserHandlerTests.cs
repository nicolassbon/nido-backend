using Nido.Application.Auth.Register;
using Nido.Application.Auth.ResetPassword;
using Nido.Application.Auth;
using Nido.Application.Auth.Helpers;
using Nido.Application.Auth.Interfaces;
using Nido.Application.Auth.RefreshToken;
using Nido.Application.Auth.Exceptions;
using Nido.Application.Common.Notifications;
using Nido.Application.Common.ProfileImages;
using Nido.Application.Common.Storage;
using Nido.Application.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nido.Application.Tests.Auth;

public sealed class RegisterUserHandlerTests
{
    [Fact]
    public async Task Handle_CreatesUserAndReturnsToken()
    {
        var repo = new FakeAuthRepository();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), new FakeEmailService(), NullLogger<RegisterUserHandler>.Instance);

        var result = await handler.Handle(new RegisterUserCommand("Nico", "nico@mail.com", "Password1", "M", null, true), CancellationToken.None);

        Assert.NotEqual(Guid.Empty, result.UsuarioId);
        Assert.NotEqual(Guid.Empty, result.HogarId);
        Assert.Equal("token", result.AccessToken);
        Assert.Equal("hashed:Password1", repo.StoredHash);
        Assert.Equal(HouseholdPlan.Free, result.Plan);
        Assert.Equal(SubscriptionStatus.None, result.SubscriptionStatus);
        Assert.Null(result.TrialEndsAt);
    }

    [Fact]
    public async Task Handle_DuplicateEmail_ReturnsSilentSuccess()
    {
        var repo = new FakeAuthRepository
        {
            ExistingUser = new User(Guid.NewGuid(), "Test", "nico@mail.com", "hashed:Old", null, null)
        };
        var emailService = new FakeEmailService();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), emailService, NullLogger<RegisterUserHandler>.Instance);

        var result = await handler.Handle(new RegisterUserCommand("Nico", "nico@mail.com", "Password1", "M", null, true), CancellationToken.None);

        Assert.True(result.IsSilentSuccess);
        Assert.Null(result.UsuarioId);
        Assert.Null(result.HogarId);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RefreshToken);
        Assert.Equal("nico@mail.com", emailService.LastDuplicateSignupNoticeEmail);
    }

    [Fact]
    public async Task Handle_GoogleOnlyUser_ReturnsSilentSuccess()
    {
        var repo = new FakeAuthRepository
        {
            ExistingUser = new User(Guid.NewGuid(), "Test", "nico@mail.com", null, "google", "google-id-1")
        };
        var emailService = new FakeEmailService();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), emailService, NullLogger<RegisterUserHandler>.Instance);

        var result = await handler.Handle(new RegisterUserCommand("Nico", "nico@mail.com", "Password1", "M", null, true), CancellationToken.None);

        Assert.True(result.IsSilentSuccess);
        Assert.Null(repo.LastUpdatedUser);
        Assert.Null(repo.StoredRefreshTokenHash);
        Assert.Equal("nico@mail.com", emailService.LastDuplicateSignupNoticeEmail);
    }

    [Fact]
    public async Task Handle_MissingFields_ThrowsMissingRegistrationFields()
    {
        var repo = new FakeAuthRepository();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), new FakeEmailService(), NullLogger<RegisterUserHandler>.Instance);

        var ex = await Assert.ThrowsAsync<MissingRegistrationFieldsException>(() =>
            handler.Handle(new RegisterUserCommand("", "nico@mail.com", "Password1", "M", null, true), CancellationToken.None));

        Assert.Equal("MISSING_REGISTRATION_FIELDS", ex.Code);
        Assert.Contains("Nombre", ex.Message);
    }

    [Fact]
    public async Task Handle_WeakPassword_ThrowsWeakPassword()
    {
        var repo = new FakeAuthRepository();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), new FakeEmailService(), NullLogger<RegisterUserHandler>.Instance);

        var ex = await Assert.ThrowsAsync<WeakPasswordException>(() =>
            handler.Handle(new RegisterUserCommand("Nico", "nico@mail.com", "short", "M", null, true), CancellationToken.None));

        Assert.Equal("WEAK_PASSWORD", ex.Code);
    }

    [Fact]
    public async Task Handle_WithProfileImage_UploadsBeforePersistingMetadata()
    {
        var repo = new FakeAuthRepository();
        var storage = new FakeFileStorageService();
        var processor = new FakeProfileImageProcessor();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), processor, storage, new StorageKeyFactory(), new FakeEmailService(), NullLogger<RegisterUserHandler>.Instance);

        var foto = new RegistrationProfileImageUpload("avatar.png", "image/png", [1, 2, 3, 4]);
        var result = await handler.Handle(new RegisterUserCommand("Nico", "foto@mail.com", "Password1", "M", foto, true), CancellationToken.None);

        Assert.NotEqual(Guid.Empty, result.UsuarioId);
        Assert.Equal(1, storage.UploadCalls);
        Assert.NotNull(repo.LastFotoStorageKey);
        Assert.StartsWith("avatars/", repo.LastFotoStorageKey, StringComparison.Ordinal);
        Assert.EndsWith(".webp", repo.LastFotoStorageKey, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Handle_WhenUploadFails_DoesNotCreateUser()
    {
        var repo = new FakeAuthRepository();
        var storage = new FakeFileStorageService { ThrowOnUpload = true };
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), storage, new StorageKeyFactory(), new FakeEmailService(), NullLogger<RegisterUserHandler>.Instance);

        var foto = new RegistrationProfileImageUpload("avatar.png", "image/png", [1, 2, 3, 4]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.Handle(new RegisterUserCommand("Nico", "upload-fail@mail.com", "Password1", "M", foto, true), CancellationToken.None));

        Assert.Equal(0, repo.CreateCalls);
        Assert.Equal(0, storage.DeleteCalls);
    }

    [Fact]
    public async Task Handle_WhenPersistenceFailsAfterUpload_DeletesUploadedObject()
    {
        var repo = new FakeAuthRepository { ThrowOnCreate = true };
        var storage = new FakeFileStorageService();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), storage, new StorageKeyFactory(), new FakeEmailService(), NullLogger<RegisterUserHandler>.Instance);

        var foto = new RegistrationProfileImageUpload("avatar.png", "image/png", [1, 2, 3, 4]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.Handle(new RegisterUserCommand("Nico", "persist-fail@mail.com", "Password1", "M", foto, true), CancellationToken.None));

        Assert.Equal(1, storage.UploadCalls);
        Assert.Equal(1, storage.DeleteCalls);
        Assert.Equal(storage.LastUploadedStorageKey, storage.LastDeletedStorageKey);
    }

    [Fact]
    public async Task Handle_WhenDeleteFailsAfterPersistenceFailure_RethrowsOriginalPersistenceError()
    {
        var repo = new FakeAuthRepository { ThrowOnCreate = true };
        var storage = new FakeFileStorageService { ThrowOnDelete = true };
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), storage, new StorageKeyFactory(), new FakeEmailService(), NullLogger<RegisterUserHandler>.Instance);

        var foto = new RegistrationProfileImageUpload("avatar.png", "image/png", [1, 2, 3, 4]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.Handle(new RegisterUserCommand("Nico", "cleanup-fail@mail.com", "Password1", "M", foto, true), CancellationToken.None));

        Assert.Equal("persistence failed", exception.Message);
        Assert.Equal(1, storage.DeleteCalls);
    }

    private static readonly string[] TimingFields =
        ["EmailLookupMs", "PasswordHashMs", "PhotoMs", "UserCreateMs", "TokenMs", "TotalMs"];

    [Fact]
    public async Task Handle_Created_LogsOneTimingEntryWithNonNegativeStepsAndNoPersonalData()
    {
        var logger = new CapturingLogger<RegisterUserHandler>();
        var handler = new RegisterUserHandler(new FakeAuthRepository(), new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), new FakeEmailService(), logger);

        var result = await handler.Handle(new RegisterUserCommand("Nicolas Secreto", "nico@mail.com", "Password1", "M", null, true), CancellationToken.None);

        Assert.Equal("token", result.AccessToken);
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        Assert.StartsWith("Nido.", typeof(RegisterUserHandler).FullName, StringComparison.Ordinal);
        AssertTimingFields(entry);
        Assert.Equal("Created", entry.Fields["Outcome"]);
        Assert.Equal(0L, entry.Fields["PhotoMs"]);
        AssertNoPersonalData(entry, "nico@mail.com", "Nicolas", "Secreto", "Password1", "hash:refresh");
    }

    [Fact]
    public async Task Handle_CreatedWithPhoto_LogsOneTimingEntry()
    {
        var logger = new CapturingLogger<RegisterUserHandler>();
        var handler = new RegisterUserHandler(new FakeAuthRepository(), new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), new FakeEmailService(), logger);
        var foto = new RegistrationProfileImageUpload("avatar.png", "image/png", [1, 2, 3, 4]);

        await handler.Handle(new RegisterUserCommand("Nico", "foto@mail.com", "Password1", "M", foto, true), CancellationToken.None);

        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        AssertTimingFields(entry);
        Assert.Equal("Created", entry.Fields["Outcome"]);
    }

    [Fact]
    public async Task Handle_DuplicateEmail_LogsOneTimingEntryAndKeepsSilentSuccess()
    {
        var logger = new CapturingLogger<RegisterUserHandler>();
        var repo = new FakeAuthRepository
        {
            ExistingUser = new User(Guid.NewGuid(), "Test", "nico@mail.com", "hashed:Old", null, null)
        };
        var emailService = new FakeEmailService();
        var handler = new RegisterUserHandler(repo, new FakeHasher(), new FakeJwt(), new FakeProfileImageProcessor(), new FakeFileStorageService(), new StorageKeyFactory(), emailService, logger);

        var result = await handler.Handle(new RegisterUserCommand("Nico", "nico@mail.com", "Password1", "M", null, true), CancellationToken.None);

        Assert.True(result.IsSilentSuccess);
        Assert.Equal(0, repo.CreateCalls);
        Assert.Null(repo.StoredRefreshTokenHash);
        Assert.Equal("nico@mail.com", emailService.LastDuplicateSignupNoticeEmail);
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        AssertTimingFields(entry);
        Assert.Equal("Duplicate", entry.Fields["Outcome"]);
        AssertNoPersonalData(entry, "nico@mail.com", "Password1");
    }

    private static void AssertTimingFields(CapturedLog entry)
    {
        foreach (var field in TimingFields)
        {
            var value = Assert.IsType<long>(entry.Fields[field]);
            Assert.True(value >= 0, $"{field} must be non-negative");
        }
    }

    private static void AssertNoPersonalData(CapturedLog entry, params string[] forbidden)
    {
        var text = entry.Message + " " + string.Join(" ", entry.Fields.Select(f => $"{f.Key}={f.Value}"));
        foreach (var value in forbidden)
        {
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed record CapturedLog(LogLevel Level, string Message, Dictionary<string, object?> Fields);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<CapturedLog> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = (state as IEnumerable<KeyValuePair<string, object?>>)?
                .ToDictionary(p => p.Key, p => p.Value) ?? [];
            Entries.Add(new CapturedLog(logLevel, formatter(state, exception), fields));
        }
    }

    private sealed class FakeAuthRepository : IAuthRepository
    {
        public User? ExistingUser { get; set; }
        public string StoredHash { get; private set; } = string.Empty;
        public Guid? HogarId { get; set; }
        public User? LastUpdatedUser { get; private set; }
        public string? StoredRefreshTokenHash { get; private set; }
        public int CreateCalls { get; private set; }
        public bool ThrowOnCreate { get; set; }
        public string? LastFotoStorageKey { get; private set; }

        public Task<bool> EmailExistsAsync(string email, CancellationToken cancellationToken) => Task.FromResult(ExistingUser is not null);

        public Task<(Guid UsuarioId, Guid HogarId)> CreateUserWithGoogleAsync(CreateOAuthUserData data, CancellationToken cancellationToken)
            => Task.FromResult((Guid.NewGuid(), Guid.NewGuid()));

        public Task<(Guid UsuarioId, Guid HogarId)> CreateUserWithPasswordAsync(Guid usuarioId, Guid hogarId, string nombre, string email, string passwordHash, string sexo, string? fotoStorageKey, bool aceptaTerminos, CancellationToken cancellationToken)
        {
            CreateCalls++;
            LastFotoStorageKey = fotoStorageKey;
            if (ThrowOnCreate)
            {
                throw new InvalidOperationException("persistence failed");
            }

            StoredHash = passwordHash;
            return Task.FromResult((usuarioId, hogarId));
        }

        public Task<User?> FindByEmailAsync(string email, CancellationToken cancellationToken) => Task.FromResult(ExistingUser);

        public Task<User?> FindByGoogleIdAsync(string googleId, CancellationToken cancellationToken) => Task.FromResult<User?>(null);

        public Task<User?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(ExistingUser);

        public Task AddRefreshTokenAsync(Guid usuarioId, string tokenHash, DateTime expiresAt, CancellationToken cancellationToken)
        {
            StoredRefreshTokenHash = tokenHash;
            return Task.CompletedTask;
        }

        public Task<RefreshTokenInfo?> GetValidRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken) => Task.FromResult<RefreshTokenInfo?>(null);

        public Task SavePasswordResetTokenAsync(Guid usuarioId, string tokenHash, DateTime expiresAt, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<PasswordResetTokenInfo?> GetValidPasswordResetTokenAsync(string tokenHash, CancellationToken cancellationToken) => Task.FromResult<PasswordResetTokenInfo?>(null);

        public Task RemoveRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ConsumePasswordResetTokenAsync(string tokenHash, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpdateUserPasswordAsync(Guid usuarioId, string passwordHash, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpdateUserAsync(User user, CancellationToken cancellationToken)
        {
            LastUpdatedUser = user;
            return Task.CompletedTask;
        }

        public Task<Guid?> GetUserHogarIdAsync(Guid usuarioId, CancellationToken cancellationToken)
            => Task.FromResult<Guid?>(HogarId);
    }

    private sealed class FakeEmailService : IEmailService
    {
        public string? LastDuplicateSignupNoticeEmail { get; private set; }

        public Task SendInvitationEmailAsync(string toEmail, string hogarNombre, string invitadoPorNombre, string invitationToken, CancellationToken ct) => Task.CompletedTask;

        public Task SendPasswordResetEmailAsync(string toEmail, string resetToken, CancellationToken ct) => Task.CompletedTask;

        public Task SendGoogleOnlyInfoEmailAsync(string toEmail, CancellationToken ct) => Task.CompletedTask;

        public Task SendDuplicateSignupNoticeEmailAsync(string toEmail, CancellationToken ct)
        {
            LastDuplicateSignupNoticeEmail = toEmail;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHasher : IPasswordHasher
    {
        public string Hash(string password) => $"hashed:{password}";
        public bool Verify(string password, string hash) => hash == $"hashed:{password}";
    }

    private sealed class FakeJwt : IJwtTokenService
    {
        public string CreateToken(Guid usuarioId, Guid hogarId, string email, string nombre) => "token";
        public string CreateToken(Guid usuarioId, Guid hogarId, string email, string nombre, HouseholdPlan plan) => CreateToken(usuarioId, hogarId, email, nombre);
        public string CreateToken(Guid usuarioId, Guid hogarId, string email, string nombre, HouseholdEntitlement entitlement) => CreateToken(usuarioId, hogarId, email, nombre);
        public string GenerateRefreshToken() => "refresh";
        public string HashRefreshToken(string refreshToken) => $"hash:{refreshToken}";
        public (string AccessToken, string RefreshToken, DateTime RefreshTokenExpiresAt) CreateAuthTokens(Guid usuarioId, Guid hogarId, string email, string nombre)
            => ("token", "refresh", DateTime.UtcNow.AddDays(7));
        public (string AccessToken, string RefreshToken, DateTime RefreshTokenExpiresAt) CreateAuthTokens(Guid usuarioId, Guid hogarId, string email, string nombre, HouseholdPlan plan)
            => CreateAuthTokens(usuarioId, hogarId, email, nombre);
        public (string AccessToken, string RefreshToken, DateTime RefreshTokenExpiresAt) CreateAuthTokens(Guid usuarioId, Guid hogarId, string email, string nombre, HouseholdEntitlement entitlement)
            => CreateAuthTokens(usuarioId, hogarId, email, nombre);
    }

    private sealed class FakeProfileImageProcessor : IProfileImageProcessor
    {
        public Task<ProcessedProfileImage> ProcessAsync(RegistrationProfileImageUpload upload, CancellationToken cancellationToken)
            => Task.FromResult(new ProcessedProfileImage(upload.Content, "image/webp", 100, 100, upload.Content.Length));
    }

    private sealed class FakeFileStorageService : IFileStorageService
    {
        public int UploadCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public bool ThrowOnUpload { get; set; }
        public bool ThrowOnDelete { get; set; }
        public string? LastUploadedStorageKey { get; private set; }
        public string? LastDeletedStorageKey { get; private set; }

        public Task<FileStorageUploadResult> UploadAsync(Stream stream, string key, string contentType, CancellationToken cancellationToken)
        {
            UploadCalls++;
            LastUploadedStorageKey = key;
            if (ThrowOnUpload)
            {
                throw new InvalidOperationException("upload failed");
            }

            return Task.FromResult(new FileStorageUploadResult(key, $"https://example.com/{key}"));
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            DeleteCalls++;
            LastDeletedStorageKey = key;
            if (ThrowOnDelete)
            {
                throw new InvalidOperationException("delete failed");
            }

            return Task.CompletedTask;
        }
    }
}
