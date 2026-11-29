using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Credits;
using WhatsAppSalesAutomation.Application.Dashboard;
using WhatsAppSalesAutomation.Domain.Entities.Conversations;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Leads;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>The home screen's counts come from one request, match what the list endpoints count, never mix tenants, and are cached per tenant.</summary>
public sealed class DashboardCountsTests : IDisposable
{
    private sealed class AmbientTenant : ITenantContext
    {
        public AmbientTenant(Guid tenantId) => TenantId = tenantId;

        public Guid? TenantId { get; private set; }
        public bool IsPlatformSuperAdmin => false;
        public void SetTenant(Guid tenantId) => TenantId = tenantId;
    }

    private sealed class NoUser : ICurrentUserService
    {
        public Guid? UserId => null;
        public string? Email => null;
        public IReadOnlyList<string> Roles => Array.Empty<string>();
        public Guid? TenantId => null;
        public Guid? ImpersonatorUserId => null;
    }

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _otherTenant = Guid.NewGuid();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public DashboardCountsTests()
    {
        _connection.Open();
        using var db = Db(_tenant);
        db.Database.EnsureCreated();
        db.Tenants.AddRange(new Tenant { Id = _tenant, Name = "Clinic", Slug = "clinic" }, new Tenant { Id = _otherTenant, Name = "Other", Slug = "other" });
        db.SaveChanges();

        Seed(_tenant, customers: 3, deletedWithLead: true);
        Seed(_otherTenant, customers: 5, deletedWithLead: false);
    }

    public void Dispose()
    {
        _cache.Dispose();
        _connection.Dispose();
    }

    private SqliteApplicationDbContext Db(Guid tenant) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options, new AmbientTenant(tenant), new NoUser()) { StampTenantId = tenant };

    private DashboardSummaryService Service(SqliteApplicationDbContext db, Guid tenant) =>
        new(db, new AmbientTenant(tenant), new FeatureAccessService(db), _cache);

    private void Seed(Guid tenant, int customers, bool deletedWithLead)
    {
        using var db = Db(tenant);
        for (var i = 0; i < customers; i++)
        {
            var customer = new Customer { TenantId = tenant, FirstName = $"C{i}", PhoneNumberE164 = $"+91900000{tenant.GetHashCode() & 0xFFF:D4}{i}" };
            db.Customers.Add(customer);
            db.Conversations.Add(new Conversation { TenantId = tenant, CustomerId = customer.Id, Status = i == 0 ? ConversationStatus.Escalated : ConversationStatus.Open });
            db.Leads.Add(new Lead { TenantId = tenant, CustomerId = customer.Id, Stage = i == 0 ? LeadStage.Won : LeadStage.New, Score = i == 0 ? LeadScoreBand.Hot : LeadScoreBand.Cold });
        }

        if (deletedWithLead)
        {
            // A deleted customer's lead and conversation are not in the lists, so they are not in the counts either.
            var gone = new Customer { TenantId = tenant, FirstName = "Gone", PhoneNumberE164 = "+919999999999", IsDeleted = true };
            db.Customers.Add(gone);
            db.Conversations.Add(new Conversation { TenantId = tenant, CustomerId = gone.Id, Status = ConversationStatus.Open });
            db.Leads.Add(new Lead { TenantId = tenant, CustomerId = gone.Id, Stage = LeadStage.New, Score = LeadScoreBand.Hot });
        }

        db.NextStepBookings.Add(new NextStepBooking { TenantId = tenant, CustomerId = Guid.NewGuid(), ConversationId = Guid.NewGuid(), Kind = "Demo", Summary = "s", Status = BookingStatus.Pending });
        db.NextStepBookings.Add(new NextStepBooking { TenantId = tenant, CustomerId = Guid.NewGuid(), ConversationId = Guid.NewGuid(), Kind = "Demo", Summary = "s", Status = BookingStatus.Done });
        db.NextStepBookings.Add(new NextStepBooking { TenantId = tenant, CustomerId = Guid.NewGuid(), ConversationId = Guid.NewGuid(), Kind = "Demo", Summary = "s", Status = BookingStatus.Pending, IsTest = true });
        db.SaveChanges();
    }

    [Fact]
    public async Task Counts_only_the_tenants_own_live_rows()
    {
        using var db = Db(_tenant);
        var counts = await Service(db, _tenant).GetCountsAsync();

        Assert.Equal(3, counts.Customers);
        Assert.Equal(2, counts.OpenConversations);
        Assert.Equal(1, counts.EscalatedConversations);
        Assert.Equal(3, counts.TotalLeads);
        Assert.Equal(1, counts.LeadStages["Won"]);
        Assert.Equal(2, counts.LeadStages["New"]);
        Assert.Equal(0, counts.LeadStages["Lost"]);
        Assert.Equal(1, counts.LeadBands["Hot"]);
        Assert.Equal(2, counts.LeadBands["Cold"]);
        Assert.Equal(1, counts.DemosScheduled);
        Assert.Null(counts.Templates); // no plan in this database, so message templates are not the tenant's to see
    }

    [Fact]
    public async Task Each_tenant_gets_its_own_cached_answer()
    {
        using (var db = Db(_tenant))
            Assert.Equal(3, (await Service(db, _tenant).GetCountsAsync()).Customers);

        using (var other = Db(_otherTenant))
            Assert.Equal(5, (await Service(other, _otherTenant).GetCountsAsync()).Customers);

        Assert.True(_cache.TryGetValue(DashboardSummaryService.CacheKey(_tenant), out DashboardCountsDto? mine));
        Assert.Equal(3, mine!.Customers);
    }

    [Fact]
    public async Task A_repeat_visit_within_the_lifetime_is_served_from_the_cache()
    {
        using var db = Db(_tenant);
        var first = await Service(db, _tenant).GetCountsAsync();

        db.Customers.Add(new Customer { TenantId = _tenant, FirstName = "New", PhoneNumberE164 = "+918888888888" });
        await db.SaveChangesAsync();

        var second = await Service(db, _tenant).GetCountsAsync();
        Assert.Same(first, second);

        _cache.Remove(DashboardSummaryService.CacheKey(_tenant));
        Assert.Equal(4, (await Service(db, _tenant).GetCountsAsync()).Customers);
    }
}
