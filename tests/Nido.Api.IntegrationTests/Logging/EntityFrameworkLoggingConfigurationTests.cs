using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Nido.Api.IntegrationTests.Logging;

[Collection(EnvironmentVariableCollection.Name)]
public sealed class EntityFrameworkLoggingConfigurationTests : IClassFixture<NidoTestWebAppFactory>, IDisposable
{
    private const string SqlCommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";
    private static readonly string[] AmbientPrefixes = ["Logging__", "Serilog__"];

    private readonly NidoTestWebAppFactory _factory;
    private readonly Dictionary<string, string> _ambientLoggingVariables;

    public EntityFrameworkLoggingConfigurationTests(NidoTestWebAppFactory factory)
    {
        _factory = factory;

        // These tests assert the shipped appsettings; ambient Logging__* values from the shell
        // would override them, so clear them per test and restore them afterwards.
        _ambientLoggingVariables = Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .Select(entry => (Key: (string)entry.Key, Value: (string?)entry.Value))
            .Where(entry => entry.Value is not null
                && AmbientPrefixes.Any(prefix => entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(entry => entry.Key, entry => entry.Value!);

        foreach (var name in _ambientLoggingVariables.Keys)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _ambientLoggingVariables)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void ShippedAppsettings_InProduction_LogsEntityFrameworkSqlOnlyAtWarningOrAbove()
    {
        using var factory = CreateShippedAppsettingsFactory("Production");
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(SqlCommandCategory);

        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.False(logger.IsEnabled(LogLevel.Debug));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
        Assert.True(logger.IsEnabled(LogLevel.Error));
    }

    [Fact]
    public void ShippedAppsettings_InDevelopment_StillLogsEntityFrameworkSqlAtInformation()
    {
        using var factory = CreateShippedAppsettingsFactory("Development");
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(SqlCommandCategory);

        Assert.True(logger.IsEnabled(LogLevel.Information));
    }

    private WebApplicationFactory<Program> CreateShippedAppsettingsFactory(string environment)
    {
        var connectionString = _factory.ConnectionString;

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            builder.UseSetting(WebHostDefaults.StaticWebAssetsKey, string.Empty);
            builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
            builder.UseSetting("Jwt:Key", "integration-test-jwt-key-minimum-32-bytes-long!!");
            builder.UseSetting("Jwt:Issuer", "nido-api-tests");
            builder.UseSetting("Jwt:Audience", "nido-clients-tests");
            builder.UseSetting("Google:ClientId", "test-google-client-id.apps.googleusercontent.com");
            builder.UseSetting("Frontend:BaseUrl", "https://nidoapp.online");
            builder.UseSetting("MercadoPago:Mode", "Disabled");
        });
    }
}
