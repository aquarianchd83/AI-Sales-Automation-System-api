using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using WhatsAppSalesAutomation.Api.Caching;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Credits;
using WhatsAppSalesAutomation.Domain.Entities.Billing;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using WhatsAppSalesAutomation.Infrastructure.Persistence.Interceptors;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>The report/dashboard memo never mixes tenants or arguments, and the shared credit price list drops itself when a price is saved.</summary>
public sealed class ReadCachesTests : IDisposable
{
    private sealed class NoTenant : ITenantContext
    {
        public Guid? TenantId => null;
        public bool IsPlatformSuperAdmin => true;
        public void SetTenant(Guid tenantId) { }
    }

    private sealed class NoUser : ICurrentUserService
    {
        public Guid? UserId => null;
        public string? Email => null;
        public IReadOnlyList<string> Roles => Array.Empty<string>();
        public Guid? TenantId => null;
        public Guid? ImpersonatorUserId => null;
    }

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public void Dispose()
    {
        _memory.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task A_report_is_stored_per_tenant_and_per_argument()
    {
        var cache = new ReadModelCache(_memory);
        var loads = 0;
        Task<int> Load() => Task.FromResult(++loads);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var life = TimeSpan.FromMinutes(1);

        Assert.Equal(1, await cache.GetOrLoadAsync("lead-funnel", a, new { days = 30 }, life, false, Load));
        Assert.Equal(1, await cache.GetOrLoadAsync("lead-funnel", a, new { days = 30 }, life, false, Load));
        Assert.Equal(2, await cache.GetOrLoadAsync("lead-funnel", b, new { days = 30 }, life, false, Load));
        Assert.Equal(3, await cache.GetOrLoadAsync("lead-funnel", a, new { days = 7 }, life, false, Load));
        Assert.Equal(4, await cache.GetOrLoadAsync("revenue", a, new { days = 30 }, life, false, Load));

        // Refresh reads fresh and stores it.
        Assert.Equal(5, await cache.GetOrLoadAsync("lead-funnel", a, new { days = 30 }, life, true, Load));
        Assert.Equal(5, await cache.GetOrLoadAsync("lead-funnel", a, new { days = 30 }, life, false, Load));
    }

    [Fact]
    public async Task Saving_a_credit_price_drops_the_shared_price_list()
    {
        _connection.Open();
        var prices = new CreditPriceCache();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection)
            .AddInterceptors(new FeatureAccessInvalidationInterceptor(new FeatureAccessCache(_memory), prices)).Options;
        using var db = new SqliteApplicationDbContext(options, new NoTenant(), new NoUser());
        db.Database.EnsureCreated();

        var info = CreditScenarioCatalog.All.First(i => !i.UnitsConfigurable);

        var before = await new CreditCostService(db, prices).GetCreditsPerUnitAsync(info.Scenario);
        Assert.Equal(info.DefaultUnits, before);
        Assert.True(prices.TryGet(out _));

        db.CreditScenarioSettings.Add(new CreditScenarioSetting { Scenario = info.Scenario, CreditsPerUnit = info.DefaultUnits + 7 });
        await db.SaveChangesAsync();

        Assert.False(prices.TryGet(out _));
        Assert.Equal(info.DefaultUnits + 7, await new CreditCostService(db, prices).GetCreditsPerUnitAsync(info.Scenario));
    }

    [Fact]
    public void A_price_list_read_before_an_edit_is_not_stored()
    {
        var prices = new CreditPriceCache();
        var generation = prices.Generation;
        prices.Invalidate();

        prices.Set(new Dictionary<WhatsAppSalesAutomation.Domain.Enums.CreditScenario, decimal>(), generation);

        Assert.False(prices.TryGet(out _));
    }
}
