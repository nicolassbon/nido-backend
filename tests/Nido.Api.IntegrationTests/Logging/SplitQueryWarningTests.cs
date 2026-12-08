using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Nido.Api.IntegrationTests.Auth;
using Nido.Tests.Shared;

namespace Nido.Api.IntegrationTests.Logging;

public sealed class SplitQueryWarningTests : IClassFixture<NidoTestWebAppFactory>
{
    private readonly NidoTestWebAppFactory _factory;

    public SplitQueryWarningTests(NidoTestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("/api/alacena/productos")]
    [InlineData("/api/alacena/productos/00000000-0000-0000-0000-000000000001")]
    [InlineData("/api/planificador?fechaInicio=2026-06-15")]
    public async Task Endpoints_NoAdviertenDeMultiplesIncludesDeColeccionSinSplit(string url)
    {
        var logCapture = new TestLogCapture();
        using var factory = _factory.WithLogCapture(logCapture);
        using var client = factory.CreateClient();
        await AuthenticateAsync(client);
        logCapture.Clear();

        var response = await client.GetAsync(url);

        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound,
            $"Unexpected status {response.StatusCode}");
        Assert.DoesNotContain(
            logCapture.Entries,
            entry => entry.Message.Contains("QuerySplittingBehavior", StringComparison.Ordinal));
    }

    private static async Task AuthenticateAsync(HttpClient client)
    {
        var email = $"split-{Guid.NewGuid():N}@test.com";
        using var req = RegisterMultipartRequest.Create("Test User", email, "Password123!", "U");
        var res = await client.PostAsync("/api/auth/register", req);
        var body = await res.Content.ReadFromJsonAsync<RegisterBody>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body!.AccessToken);
    }

    private sealed record RegisterBody(Guid UsuarioId, Guid HogarId, string AccessToken);
}
