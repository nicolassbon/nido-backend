using Nido.Application.Auth;
using Nido.Application.Auth.Helpers;
using Nido.Application.Auth.Interfaces;
using Nido.Application.Auth.RefreshToken;
using Nido.Infrastructure.Auth;

namespace Nido.Infrastructure.Tests.Auth;

public sealed class BcryptPasswordHasherTests
{
    [Fact]
    public void Verify_CorrectPassword_ReturnsTrue()
    {
        var hasher = new BcryptPasswordHasher();
        var hash = hasher.Hash("Password123!");

        var result = hasher.Verify("Password123!", hash);

        Assert.True(result);
    }

    [Fact]
    public void Verify_WrongPassword_ReturnsFalse()
    {
        var hasher = new BcryptPasswordHasher();
        var hash = hasher.Hash("Password123!");

        var result = hasher.Verify("WrongPassword", hash);

        Assert.False(result);
    }

    [Fact]
    public void Hash_NewHash_UsesWorkFactor10()
    {
        var hasher = new BcryptPasswordHasher();

        var hash = hasher.Hash("Password123!");

        Assert.True(
            hash.StartsWith("$2a$10$", StringComparison.Ordinal)
            || hash.StartsWith("$2b$10$", StringComparison.Ordinal),
            $"Unexpected hash prefix: {hash[..7]}");
    }

    [Fact]
    public void Verify_ExistingWorkFactor11Hash_ReturnsTrueForRightAndFalseForWrongPassword()
    {
        var hasher = new BcryptPasswordHasher();
        var legacyHash = BCrypt.Net.BCrypt.HashPassword("Password123!", 11);

        Assert.StartsWith("$2", legacyHash, StringComparison.Ordinal);
        Assert.Contains("$11$", legacyHash, StringComparison.Ordinal);
        Assert.True(hasher.Verify("Password123!", legacyHash));
        Assert.False(hasher.Verify("WrongPassword", legacyHash));
    }
}
