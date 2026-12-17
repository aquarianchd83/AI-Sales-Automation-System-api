using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.Billing;
using WhatsAppSalesAutomation.Application.Campaigns;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Cloning a campaign: a new Draft with the same steps and opted-in audience, nothing of the original's schedule or results.</summary>
public sealed class CampaignCloneTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly CampaignService _service;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme" };
    private readonly FakeLimits _limits = new();

    public CampaignCloneTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        var ambient = new AmbientTenant(_tenant.Id);
        _db = new SqliteApplicationDbContext(options, ambient, new NoUser()) { StampTenantId = _tenant.Id };
        _db.Database.EnsureCreated();
        _db.Tenants.Add(_tenant);
        _db.SaveChanges();
        _service = new CampaignService(_db, new Clock(), ambient, _limits, null!, null!, null!, null!, null!, null!, null!, NullLogger<CampaignService>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private async Task<Campaign> SeedSourceAsync()
    {
        var source = new Campaign
        {
            Name = "Diwali Offer", Description = "festive", Status = CampaignStatus.Completed, CreatedBy = Guid.NewGuid(),
            ScheduledStartAt = new DateTime(2026, 10, 1), StartedAt = new DateTime(2026, 10, 1), StoppedAt = new DateTime(2026, 10, 9)
        };
        _db.Campaigns.Add(source);
        var initial = new CampaignStep { CampaignId = source.Id, StepNumber = 0, StepType = "Initial", MessageText = "Hello" };
        var follow = new CampaignStep { CampaignId = source.Id, StepNumber = 1, StepType = "FollowUp1", MessageText = "Again", DelayDaysAfterPrevious = 3, IsActive = false };
        _db.CampaignSteps.AddRange(initial, follow);

        var optedIn = new Customer { PhoneNumberE164 = "+919800000001", OptInStatus = OptInStatus.OptedIn };
        var optedOut = new Customer { PhoneNumberE164 = "+919800000002", OptInStatus = OptInStatus.OptedOut };
        _db.Customers.AddRange(optedIn, optedOut);
        _db.CampaignCustomers.AddRange(
            new CampaignCustomer { CampaignId = source.Id, CustomerId = optedIn.Id, Status = CampaignCustomerStatus.Completed },
            new CampaignCustomer { CampaignId = source.Id, CustomerId = optedOut.Id, Status = CampaignCustomerStatus.Completed });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return source;
    }

    [Fact]
    public async Task Clone_is_a_fresh_draft_with_the_same_steps_and_only_opted_in_customers()
    {
        var source = await SeedSourceAsync();

        var dto = await _service.CloneAsync(source.Id, new CloneCampaignRequest(null), Guid.NewGuid());

        Assert.NotEqual(source.Id, dto.Id);
        Assert.Equal("Diwali Offer (copy)", dto.Name);
        Assert.Equal("festive", dto.Description);
        Assert.Equal("Draft", dto.Status);
        Assert.Null(dto.ScheduledStartAt);
        Assert.Null(dto.StartedAt);
        Assert.Equal(new[] { 0, 1 }, dto.Steps.Select(s => s.StepNumber));
        Assert.Equal(3, dto.Steps[1].DelayDaysAfterPrevious);
        Assert.False(dto.Steps[1].IsActive);
        Assert.Equal(1, dto.AudienceCount);
        var rows = await _db.CampaignCustomers.Where(cc => cc.CampaignId == dto.Id).ToListAsync();
        Assert.All(rows, r => Assert.Equal(CampaignCustomerStatus.Pending, r.Status));
        Assert.Equal(2, await _db.CampaignCustomers.CountAsync(cc => cc.CampaignId == source.Id));
    }

    [Fact]
    public async Task Clone_uses_the_name_given()
    {
        var source = await SeedSourceAsync();

        var dto = await _service.CloneAsync(source.Id, new CloneCampaignRequest("  Holi push "), Guid.NewGuid());

        Assert.Equal("Holi push", dto.Name);
    }

    [Fact]
    public async Task Clone_counts_against_the_campaign_limit()
    {
        var source = await SeedSourceAsync();
        _limits.Block = true;

        await Assert.ThrowsAsync<ConflictException>(() => _service.CloneAsync(source.Id, new CloneCampaignRequest(null), Guid.NewGuid()));
        Assert.Equal(1, await _db.Campaigns.CountAsync());
    }

    private sealed class FakeLimits : IPlanLimitsService
    {
        public bool Block { get; set; }
        public Task EnsureCanCreateCampaignAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Block ? throw new ConflictException("Campaign limit reached.") : Task.CompletedTask;
        public Task EnsureCanAddUserAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EnsureCanSendMessageAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EnsureCanCreateKnowledgeBaseArticleAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int?> GetLeadDiscoveryBatchLimitAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult<int?>(null);
        public Task<TenantMessageUsageDto> GetMessageUsageAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow => new(2026, 10, 15, 6, 0, 0);
        public DateTime IstNow => UtcNow.AddHours(5.5);
    }

    private sealed class AmbientTenant : ITenantContext
    {
        private readonly Guid _tenantId;
        public AmbientTenant(Guid tenantId) => _tenantId = tenantId;
        public Guid? TenantId => _tenantId;
        public bool IsPlatformSuperAdmin => false;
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
}
