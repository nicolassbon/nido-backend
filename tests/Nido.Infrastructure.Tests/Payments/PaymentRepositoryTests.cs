using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nido.Application.Payments;
using Nido.Infrastructure.Payments;
using Nido.Infrastructure.Persistence;
using Nido.Infrastructure.Persistence.Entities;
using Nido.Tests.Shared;

namespace Nido.Infrastructure.Tests.Payments;

public sealed class PaymentRepositoryTests : IAsyncLifetime
{
    private PostgresTestDatabase? _testDatabase;
    private DbContextOptions<NidoDbContext>? _options;

    private DbContextOptions<NidoDbContext> Options => _options ?? throw new InvalidOperationException("Test database not initialized.");

    public async Task InitializeAsync()
    {
        var server = await PostgresTestServer.GetSharedAsync();
        _testDatabase = await server.CreateDatabaseAsync(nameof(PaymentRepositoryTests));

        _options = new DbContextOptionsBuilder<NidoDbContext>()
            .UseNpgsql(_testDatabase.ConnectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        await using var db = new NidoDbContext(_options);
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_testDatabase is not null)
        {
            await _testDatabase.DisposeAsync();
        }
    }

    [Fact]
    public async Task ApplyPaymentPlanUpdate_Active_ReturnsTrueAndGrantsPremium()
    {
        var hogarId = await SeedHogarAsync(paymentId: null, transitionAt: null);
        var transitionAt = DateTime.UtcNow;

        var applied = await ApplyAsync(new PaymentPlanUpdate(
            hogarId, HouseholdPlan.Premium, SubscriptionStatus.Active, "111", null, transitionAt.AddDays(30), transitionAt));

        Assert.True(applied);
        var hogar = await ReadHogarAsync(hogarId);
        Assert.Equal("premium", hogar.Plan);
        Assert.Equal("111", hogar.MercadoPagoPaymentId);
    }

    [Theory]
    [InlineData(SubscriptionStatus.Pending)]
    [InlineData(SubscriptionStatus.PastDue)]
    [InlineData(SubscriptionStatus.None)]
    public async Task ApplyPaymentPlanUpdate_NonWritingStatus_ReturnsFalseAndLeavesHogarUnchanged(SubscriptionStatus status)
    {
        var hogarId = await SeedHogarAsync(paymentId: "111", transitionAt: DateTime.UtcNow.AddMinutes(-5), plan: "premium", subscriptionStatus: "active");

        var applied = await ApplyAsync(new PaymentPlanUpdate(
            hogarId, HouseholdPlan.Free, status, "222", null, null, DateTime.UtcNow));

        Assert.False(applied);
        var hogar = await ReadHogarAsync(hogarId);
        Assert.Equal("premium", hogar.Plan);
        Assert.Equal("active", hogar.SubscriptionStatus);
        Assert.Equal("111", hogar.MercadoPagoPaymentId);
    }

    [Fact]
    public async Task ApplyPaymentPlanUpdate_OlderTransition_ReturnsFalseAndLeavesHogarUnchanged()
    {
        var storedTransition = DateTime.UtcNow;
        var hogarId = await SeedHogarAsync(paymentId: "111", transitionAt: storedTransition, plan: "premium", subscriptionStatus: "active");

        var applied = await ApplyAsync(new PaymentPlanUpdate(
            hogarId, HouseholdPlan.Premium, SubscriptionStatus.Active, "222", null, storedTransition.AddDays(30), storedTransition.AddMinutes(-1)));

        Assert.False(applied);
        Assert.Equal("111", (await ReadHogarAsync(hogarId)).MercadoPagoPaymentId);
    }

    [Theory]
    [InlineData("222", true, "free")]
    [InlineData("111", false, "premium")]
    public async Task ApplyPaymentPlanUpdate_RevokeRequiringMatchingPayment_AppliesOnlyForCurrentPayment(
        string revokedPaymentId, bool expectedApplied, string expectedPlan)
    {
        var hogarId = await SeedHogarAsync(paymentId: "222", transitionAt: DateTime.UtcNow.AddMinutes(-5), plan: "premium", subscriptionStatus: "active");

        var applied = await ApplyAsync(new PaymentPlanUpdate(
            hogarId, HouseholdPlan.Free, SubscriptionStatus.Cancelled, revokedPaymentId, null, null, DateTime.UtcNow,
            RequireMatchingPaymentIdOnCancel: true));

        Assert.Equal(expectedApplied, applied);
        Assert.Equal(expectedPlan, (await ReadHogarAsync(hogarId)).Plan);
    }

    private async Task<bool> ApplyAsync(PaymentPlanUpdate update)
    {
        await using var db = new NidoDbContext(Options);
        return await new PaymentRepository(db).ApplyPaymentPlanUpdateAsync(update, CancellationToken.None);
    }

    private async Task<Guid> SeedHogarAsync(string? paymentId, DateTime? transitionAt, string plan = "free", string subscriptionStatus = "none")
    {
        var hogar = new Hogare
        {
            Id = Guid.NewGuid(),
            Nombre = "Hogar pagos",
            CreatedAt = DateTime.UtcNow,
            Plan = plan,
            SubscriptionStatus = subscriptionStatus,
            MercadoPagoPaymentId = paymentId,
            ProviderTransitionAt = transitionAt
        };
        await using var db = new NidoDbContext(Options);
        db.Hogares.Add(hogar);
        await db.SaveChangesAsync();
        return hogar.Id;
    }

    private async Task<Hogare> ReadHogarAsync(Guid hogarId)
    {
        await using var db = new NidoDbContext(Options);
        return await db.Hogares.AsNoTracking().SingleAsync(h => h.Id == hogarId);
    }
}
