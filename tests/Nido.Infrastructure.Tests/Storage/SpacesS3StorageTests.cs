using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nido.Infrastructure.Storage;

namespace Nido.Infrastructure.Tests.Storage;

public sealed class SpacesS3StorageTests
{
    [Fact]
    public void CreatePutObjectRequest_BuildsPublicReadRequestWithBucketKeyAndContentType()
    {
        var options = new SpacesOptions
        {
            Bucket = "nido-dev",
            PublicBaseUrl = "https://nido-dev.nyc3.digitaloceanspaces.com"
        };
        using var stream = new MemoryStream([1, 2, 3]);

        var request = SpacesS3Storage.CreatePutObjectRequest(
            options,
            stream,
            "products/image.webp",
            "image/webp");

        Assert.Equal("nido-dev", request.BucketName);
        Assert.Equal("products/image.webp", request.Key);
        Assert.Equal("image/webp", request.ContentType);
        Assert.Equal(S3CannedACL.PublicRead, request.CannedACL);
        Assert.NotEqual(true, request.DisablePayloadSigning);
        Assert.Equal(stream.Length, request.Headers.ContentLength);
        Assert.Same(stream, request.InputStream);
    }

    [Fact]
    public async Task UploadAsync_WhenRequiredConfigurationIsMissing_ThrowsSafeConfigurationException()
    {
        var options = Options.Create(new SpacesOptions());
        var storage = new SpacesS3Storage(new Amazon.S3.AmazonS3Client("placeholder", "placeholder", Amazon.RegionEndpoint.USEast1), options);
        await using var stream = new MemoryStream([1, 2, 3]);

        var exception = await Assert.ThrowsAsync<Nido.Application.Common.Images.ImageStorageConfigurationException>(() =>
            storage.UploadAsync(stream, "products/image.webp", "image/webp", CancellationToken.None));

        Assert.Equal("El servicio de imágenes no está configurado.", exception.Message);
    }

    [Fact]
    public async Task AddNidoInfrastructure_WithDefaultSpacesConfiguration_PreservesDigitalOceanDefaults()
    {
        var config = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Spaces:Enabled"] = "true",
            ["Spaces:Bucket"] = "nido-prod",
            ["Spaces:Endpoint"] = "https://nyc3.digitaloceanspaces.com",
            ["Spaces:PublicBaseUrl"] = "https://nido-prod.nyc3.digitaloceanspaces.com",
            ["Spaces:AccessKey"] = "do-access-key",
            ["Spaces:SecretKey"] = "do-secret-key"
        });

        var services = new ServiceCollection();
        services.AddNidoInfrastructure(config);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var s3Client = scope.ServiceProvider.GetRequiredService<IAmazonS3>();
        var s3Config = Assert.IsType<AmazonS3Config>(s3Client.Config);
        Assert.Equal("https://nyc3.digitaloceanspaces.com/", s3Config.ServiceURL);
        Assert.False(s3Config.ForcePathStyle);
        Assert.True(string.IsNullOrEmpty(s3Config.AuthenticationRegion));

        var options = scope.ServiceProvider.GetRequiredService<IOptions<SpacesOptions>>();
        using var capturingClient = new CapturingAmazonS3Client();
        var storage = new SpacesS3Storage(capturingClient, options);
        await using var stream = new MemoryStream([1, 2, 3]);

        var result = await storage.UploadAsync(stream, "products/image.webp", "image/webp", CancellationToken.None);

        Assert.NotNull(capturingClient.LastPutRequest);
        Assert.Equal(S3CannedACL.PublicRead, capturingClient.LastPutRequest!.CannedACL);
        Assert.NotEqual(true, capturingClient.LastPutRequest.DisablePayloadSigning);
        Assert.Equal("products/image.webp", result.Key);
        Assert.Equal("https://nido-prod.nyc3.digitaloceanspaces.com/products/image.webp", result.PublicUrl);
    }

    [Fact]
    public void AddNidoInfrastructure_WithR2SpacesConfiguration_ConfiguresS3ClientForR2()
    {
        var config = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Spaces:Enabled"] = "true",
            ["Spaces:Bucket"] = "nido-r2",
            ["Spaces:Endpoint"] = "https://account-id.r2.cloudflarestorage.com",
            ["Spaces:PublicBaseUrl"] = "https://cdn.nidoapp.online",
            ["Spaces:AccessKey"] = "r2-access-key",
            ["Spaces:SecretKey"] = "r2-secret-key",
            ["Spaces:ForcePathStyle"] = "true",
            ["Spaces:AuthenticationRegion"] = "auto",
            ["Spaces:DisablePayloadSigning"] = "true",
            ["Spaces:UsePublicReadAcl"] = "false"
        });

        var services = new ServiceCollection();
        services.AddNidoInfrastructure(config);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var s3Client = scope.ServiceProvider.GetRequiredService<IAmazonS3>();
        var s3Config = Assert.IsType<AmazonS3Config>(s3Client.Config);
        Assert.Equal("https://account-id.r2.cloudflarestorage.com/", s3Config.ServiceURL);
        Assert.True(s3Config.ForcePathStyle);
        Assert.Equal("auto", s3Config.AuthenticationRegion);
    }

    [Fact]
    public async Task UploadAsync_WithR2SpacesConfiguration_OmitsAclDisablesPayloadSigningAndUsesPublicBaseUrl()
    {
        var config = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Spaces:Enabled"] = "true",
            ["Spaces:Bucket"] = "nido-r2",
            ["Spaces:Endpoint"] = "https://account-id.r2.cloudflarestorage.com",
            ["Spaces:PublicBaseUrl"] = "https://cdn.nidoapp.online/",
            ["Spaces:AccessKey"] = "r2-access-key",
            ["Spaces:SecretKey"] = "r2-secret-key",
            ["Spaces:ForcePathStyle"] = "true",
            ["Spaces:AuthenticationRegion"] = "auto",
            ["Spaces:DisablePayloadSigning"] = "true",
            ["Spaces:UsePublicReadAcl"] = "false"
        });

        var services = new ServiceCollection();
        services.AddNidoInfrastructure(config);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var options = scope.ServiceProvider.GetRequiredService<IOptions<SpacesOptions>>();
        using var capturingClient = new CapturingAmazonS3Client();
        var storage = new SpacesS3Storage(capturingClient, options);
        await using var stream = new MemoryStream([1, 2, 3, 4]);

        var result = await storage.UploadAsync(stream, "products/r2-image.webp", "image/webp", CancellationToken.None);

        Assert.NotNull(capturingClient.LastPutRequest);
        Assert.Equal("nido-r2", capturingClient.LastPutRequest!.BucketName);
        Assert.Equal("products/r2-image.webp", capturingClient.LastPutRequest.Key);
        Assert.Equal("image/webp", capturingClient.LastPutRequest.ContentType);
        Assert.Null(capturingClient.LastPutRequest.CannedACL);
        Assert.Equal(true, capturingClient.LastPutRequest.DisablePayloadSigning);
        Assert.Equal(stream.Length, capturingClient.LastPutRequest.Headers.ContentLength);
        Assert.Equal("products/r2-image.webp", result.Key);
        Assert.Equal("https://cdn.nidoapp.online/products/r2-image.webp", result.PublicUrl);
    }

    private static IConfiguration CreateConfiguration(Dictionary<string, string?> extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=test",
            ["Google:ClientId"] = "test-client-id"
        };

        foreach (var kv in extra)
        {
            values[kv.Key] = kv.Value;
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private sealed class CapturingAmazonS3Client()
        : AmazonS3Client(new BasicAWSCredentials("placeholder", "placeholder"), new AmazonS3Config
        {
            ServiceURL = "https://example.invalid"
        })
    {
        public PutObjectRequest? LastPutRequest { get; private set; }

        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            LastPutRequest = request;
            return Task.FromResult(new PutObjectResponse());
        }
    }
}
