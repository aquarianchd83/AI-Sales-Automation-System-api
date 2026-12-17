using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Campaigns;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Campaign list "Success" column: replied / messaged, follow-ups counted, sortable.</summary>
public sealed class CampaignSuccessTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly CampaignService _service;
    private int _phone;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme" };

    public CampaignSuccessTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new AmbientTenant(_tenant.Id), new NoUser()) { StampTenantId = _tenant.Id };
        _db.Database.EnsureCreated();
        _db.Tenants.Add(_tenant);
        _db.SaveChanges();
        _service = new CampaignService(_db, new Clock(), null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private async Task<Campaign> SeedAsync(string name, int notMessaged, int messagedNoReply, int repliedFirst, int repliedFollowUp)
    {
        var campaign = new Campaign { Name = name, Status = CampaignStatus.Running, CreatedBy = Guid.NewGuid() };
        _db.Campaigns.Add(campaign);
        await _db.SaveChangesAsync();
        void Add(int step, bool sent, bool replied)
        {
            var customer = new Customer { PhoneNumberE164 = "+91900" + (++_phone).ToString("D7"), OptInStatus = OptInStatus.OptedIn, OptInTimestamp = DateTime.UtcNow, OptInSource = "WebForm", OptInProof = "p", OptInScope = ConsentScope.Marketing };
            _db.Customers.Add(customer);
            _db.CampaignCustomers.Add(new CampaignCustomer
            {
                CampaignId = campaign.Id, CustomerId = customer.Id, CurrentStepNumber = step,
                LastMessageSentAt = sent ? DateTime.UtcNow : null, LastCustomerResponseAt = replied ? DateTime.UtcNow : null
            });
        }
        for (var i = 0; i < notMessaged; i++) Add(-1, false, false);
        for (var i = 0; i < messagedNoReply; i++) Add(0, true, false);
        for (var i = 0; i < repliedFirst; i++) Add(0, true, true);
        for (var i = 0; i < repliedFollowUp; i++) Add(1, true, true);
        await _db.SaveChangesAsync();
        return campaign;
    }

    [Fact]
    public async Task Success_counts_replies_against_customers_messaged_and_splits_follow_up_replies()
    {
        var c = await SeedAsync("a", notMessaged: 5, messagedNoReply: 5, repliedFirst: 2, repliedFollowUp: 1);

        var dto = await _service.GetByIdAsync(c.Id);

        Assert.Equal(new CampaignSuccessDto(8, 3, 1, 38), dto.Success);
    }

    [Fact]
    public async Task Success_has_no_percent_until_somebody_is_messaged()
    {
        var c = await SeedAsync("a", notMessaged: 3, messagedNoReply: 0, repliedFirst: 0, repliedFollowUp: 0);

        var page = await _service.GetPagedAsync(new PagedRequest());

        Assert.Null(page.Items.Single(x => x.Id == c.Id).Success);
    }

    [Fact]
    public async Task Campaign_list_sorts_by_success()
    {
        await SeedAsync("low", 0, 9, 1, 0);
        await SeedAsync("high", 0, 1, 3, 0);
        await SeedAsync("none", 4, 0, 0, 0);

        var asc = await _service.GetPagedAsync(new PagedRequest { SortBy = "success", SortDir = "asc" });
        var desc = await _service.GetPagedAsync(new PagedRequest { SortBy = "success", SortDir = "desc" });

        Assert.Equal(new[] { "none", "low", "high" }, asc.Items.Select(x => x.Name).ToArray());
        Assert.Equal(new[] { "high", "low", "none" }, desc.Items.Select(x => x.Name).ToArray());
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
