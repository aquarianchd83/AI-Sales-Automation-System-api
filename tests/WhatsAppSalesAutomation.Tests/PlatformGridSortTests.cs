using WhatsAppSalesAutomation.Application.Credits;
using WhatsAppSalesAutomation.Application.ErrorLogs;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Domain.Entities.Billing;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Application.SendIssues;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Click-to-sort on the platform grids whose sort columns are looked up (tenant name, campaign name, customer name) rather than stored on the row.
/// Run against a real SQLite database so the lookups are proven to translate to SQL, not just to compile.</summary>
public sealed class PlatformGridSortTests : IDisposable
{
    private readonly IdentityHarness _h = new();
    private readonly Tenant _acme = new() { Name = "Acme", Slug = "acme", Status = TenantStatus.Active };
    private readonly Tenant _zeta = new() { Name = "Zeta", Slug = "zeta", Status = TenantStatus.Active };

    public PlatformGridSortTests()
    {
        _h.Db.Tenants.AddRange(_acme, _zeta);
        _h.Db.SaveChanges();
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Error_logs_sort_by_tenant_name_either_way()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        _h.Db.ErrorLogEntries.AddRange(
            new ErrorLogEntry { ErrorCode = "ERR-000001", OccurredAtUtc = now, TenantId = _zeta.Id, Message = "m1" },
            new ErrorLogEntry { ErrorCode = "ERR-000002", OccurredAtUtc = now.AddMinutes(1), TenantId = _acme.Id, Message = "m2" });
        await _h.Db.SaveChangesAsync();
        var service = new ErrorLogService(_h.Db, _h.Clock);

        var asc = await service.GetPagedAsync(new ErrorLogQuery { SortBy = "tenant", SortDir = "asc", Status = "all" });
        var desc = await service.GetPagedAsync(new ErrorLogQuery { SortBy = "tenant", SortDir = "desc", Status = "all" });
        var byCode = await service.GetPagedAsync(new ErrorLogQuery { SortBy = "errorCode", SortDir = "asc", Status = "all" });

        Assert.Equal(new[] { "ERR-000002", "ERR-000001" }, asc.Items.Select(i => i.ErrorCode).ToArray());
        Assert.Equal(new[] { "ERR-000001", "ERR-000002" }, desc.Items.Select(i => i.ErrorCode).ToArray());
        Assert.Equal(new[] { "ERR-000001", "ERR-000002" }, byCode.Items.Select(i => i.ErrorCode).ToArray());
    }

    [Fact]
    public async Task Platform_audit_log_sorts_by_target_tenant_name()
    {
        var actor = Guid.NewGuid();
        _h.Db.PlatformAuditLogEntries.AddRange(
            new PlatformAuditLogEntry { ActorUserId = actor, ActorEmail = "b@x.com", Action = "tenant.suspend", TargetTenantId = _zeta.Id },
            new PlatformAuditLogEntry { ActorUserId = actor, ActorEmail = "a@x.com", Action = "tenant.activate", TargetTenantId = _acme.Id });
        await _h.Db.SaveChangesAsync();
        var service = new PlatformAuditService(_h.Db);

        var byTarget = await service.GetPagedAsync(new PlatformAuditLogQuery { SortBy = "target", SortDir = "asc" });
        var byActor = await service.GetPagedAsync(new PlatformAuditLogQuery { SortBy = "actor", SortDir = "desc" });

        Assert.Equal(new[] { "Acme", "Zeta" }, byTarget.Items.Select(i => i.TargetTenantName).ToArray());
        Assert.Equal(new[] { "b@x.com", "a@x.com" }, byActor.Items.Select(i => i.ActorEmail).ToArray());
    }

    [Fact]
    public async Task Send_issues_sort_by_tenant_name()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        _h.Db.SendIssues.AddRange(
            new SendIssue { DedupeKey = "a", TenantId = _zeta.Id, Code = "X", Reason = "r", Fix = "f", FirstSeenUtc = now, LastSeenUtc = now, Occurrences = 1 },
            new SendIssue { DedupeKey = "b", TenantId = _acme.Id, Code = "Y", Reason = "r", Fix = "f", FirstSeenUtc = now, LastSeenUtc = now.AddMinutes(1), Occurrences = 1 });
        await _h.Db.SaveChangesAsync();
        var service = new SendIssueQueryService(_h.Db, _h.Clock);

        var page = await service.GetPagedAsync(new SendIssueQuery(null, null, "all", null, null, null, SortBy: "tenant", SortDir: "desc"));
        Assert.Equal(new[] { "Zeta", "Acme" }, page.Items.Select(i => i.TenantName).ToArray());
    }

    [Fact]
    public async Task Delivery_tracking_sorts_campaign_messages_by_campaign_customer_and_tenant_name()
    {
        _h.Db.StampTenantId = _acme.Id;
        var one = new Campaign { Name = "Zebra sale", Status = CampaignStatus.Running, CreatedBy = Guid.NewGuid() };
        var two = new Campaign { Name = "Alpha offer", Status = CampaignStatus.Running, CreatedBy = Guid.NewGuid() };
        _h.Db.Campaigns.AddRange(one, two);
        var first = Customer("Zoya", "9000000001");
        var second = Customer("Amit", "9000000002");
        _h.Db.Customers.AddRange(first, second);
        var m1 = new CampaignCustomer { CampaignId = one.Id, CustomerId = first.Id, Status = CampaignCustomerStatus.AwaitingResponse, CurrentStepNumber = 0 };
        var m2 = new CampaignCustomer { CampaignId = two.Id, CustomerId = second.Id, Status = CampaignCustomerStatus.AwaitingResponse, CurrentStepNumber = 0 };
        _h.Db.CampaignCustomers.AddRange(m1, m2);
        await _h.Db.SaveChangesAsync();
        _h.Db.Messages.AddRange(
            new Message { CustomerId = first.Id, CampaignCustomerId = m1.Id, CampaignStepNumber = 0, IdempotencyKey = "k1", Direction = MessageDirection.Outbound, Status = MessageStatus.Delivered },
            new Message { CustomerId = second.Id, CampaignCustomerId = m2.Id, CampaignStepNumber = 0, IdempotencyKey = "k2", Direction = MessageDirection.Outbound, Status = MessageStatus.Failed });
        await _h.Db.SaveChangesAsync();
        var tracking = new PlatformDeliveryTrackingService(_h.Db);

        async Task<string[]> Customers(string sortBy, string dir) =>
            (await tracking.ListAsync(new DeliveryTrackingQuery(null, null, null, null, null, null, SortBy: sortBy, SortDir: dir), default))
                .Items.Select(i => i.CustomerName ?? "").ToArray();

        Assert.Equal(new[] { "Amit", "Zoya" }, await Customers("campaign", "asc"));
        Assert.Equal(new[] { "Amit", "Zoya" }, await Customers("customer", "asc"));
        Assert.Equal(new[] { "Zoya", "Amit" }, await Customers("customer", "desc"));
        Assert.Equal(2, (await Customers("tenant", "asc")).Length);
        Assert.Equal(2, (await Customers("status", "desc")).Length);
        Assert.Equal(2, (await Customers("nonsense", "asc")).Length);
    }

    [Fact]
    public async Task Platform_credit_wallet_ledger_and_usage_sort_by_tenant_name_and_units()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        _h.Db.PlatformCreditEntries.AddRange(
            new PlatformCreditEntry { QuotaType = QuotaType.Credits, EntryType = PlatformCreditEntryType.Consumption, UnitsDelta = -5, BalanceAfter = 95, OperationKey = "k1", TenantId = _zeta.Id, OccurredAtUtc = now },
            new PlatformCreditEntry { QuotaType = QuotaType.Credits, EntryType = PlatformCreditEntryType.Consumption, UnitsDelta = -2, BalanceAfter = 93, OperationKey = "k2", TenantId = _acme.Id, OccurredAtUtc = now.AddMinutes(1) });
        _h.Db.CreditUsages.AddRange(
            new CreditUsage { TenantId = _zeta.Id, QuotaType = QuotaType.Credits, Units = 5, OperationKey = "u1", OccurredAtUtc = now },
            new CreditUsage { TenantId = _acme.Id, QuotaType = QuotaType.Credits, Units = 2, OperationKey = "u2", OccurredAtUtc = now.AddMinutes(1) });
        await _h.Db.SaveChangesAsync();
        var service = new CreditPayerService(_h.Db, _h.Clock, new QuotaLedgerService(_h.Db, _h.Clock));

        var ledger = await service.GetWalletLedgerAsync(new PlatformCreditEntryQuery { SortBy = "tenant", SortDir = "asc" });
        var usageDesc = await service.GetUsageAsync(new CreditUsageQuery { SortBy = "units", SortDir = "desc" });
        var usageByTenant = await service.GetUsageAsync(new CreditUsageQuery { SortBy = "tenant", SortDir = "asc" });

        Assert.Equal(new[] { "Acme", "Zeta" }, ledger.Items.Select(i => i.TenantName).ToArray());
        Assert.Equal(new[] { 5m, 2m }, usageDesc.Items.Select(i => i.Units).ToArray());
        Assert.Equal(new[] { "Acme", "Zeta" }, usageByTenant.Items.Select(i => i.TenantName).ToArray());
    }

    private static Customer Customer(string name, string phone) => new()
    {
        PhoneNumberE164 = "+91" + phone, FirstName = name, OptInStatus = OptInStatus.OptedIn, OptInTimestamp = DateTime.UtcNow,
        OptInSource = "WebForm", OptInProof = "test-proof", OptInScope = ConsentScope.Marketing,
    };
}
