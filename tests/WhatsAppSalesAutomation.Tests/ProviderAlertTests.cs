using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Notifications;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

public sealed class ProviderBillingErrorTests
{
    [Theory]
    [InlineData(402, "anything", true)]
    [InlineData(429, "You exceeded your current quota, please check your plan and billing details. insufficient_quota", true)]
    [InlineData(400, "Your credit balance is too low to access the Anthropic API.", true)]
    [InlineData(429, "Too many requests, slow down", false)]
    [InlineData(500, "billing", false)]
    [InlineData(401, "invalid x-api-key", false)]
    [InlineData(null, "RESOURCE_EXHAUSTED: billing not enabled", true)]
    [InlineData(null, "", false)]
    public void Ai_funds_errors_are_told_apart_from_rate_limits_and_bad_keys(int? status, string text, bool expected)
        => Assert.Equal(expected, ProviderBillingErrors.IsAiOutOfFunds(status, text));

    [Fact]
    public void Meta_payment_error_is_recognised_by_code()
    {
        Assert.True(ProviderBillingErrors.IsMetaPaymentBlocked("[131042] Business eligibility payment issue"));
        Assert.False(ProviderBillingErrors.IsMetaPaymentBlocked("[131026] Message undeliverable"));
    }

    [Fact]
    public void Status_and_provider_are_read_from_a_lead_discovery_failure_text()
    {
        const string text = "Anthropic lead discovery request failed (402): credit balance is too low";
        Assert.Equal(402, ProviderBillingErrors.StatusFromText(text));
        Assert.Equal(ProviderNames.Anthropic, ProviderBillingErrors.AiProviderFromText(text));
    }
}

public sealed class ProviderAlertServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme" };
    private readonly FakePlatformNotifier _platform = new();
    private readonly FakeOwnerAlerts _owner = new();
    private readonly FakeTenantNotifier _tenants = new();
    private readonly ProviderAlertService _service;

    public ProviderAlertServiceTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new AmbientTenant(_tenant.Id), new NoUser()) { StampTenantId = _tenant.Id };
        _db.Database.EnsureCreated();
        _db.Tenants.Add(_tenant);
        _db.SaveChanges();
        _service = new ProviderAlertService(_db, new Clock(), _platform, _owner, _tenants, NullLogger<ProviderAlertService>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Ai_out_of_funds_tells_the_platform_admin_once_and_counts_repeats()
    {
        await _service.ReportAsync(ProviderNames.Anthropic, ProviderAlertKinds.OutOfFunds, null, "credit balance is too low");
        await _service.ReportAsync(ProviderNames.Anthropic, ProviderAlertKinds.OutOfFunds, null, "credit balance is too low");

        var alert = Assert.Single(await _service.GetAsync(false));
        Assert.Equal(2, alert.Occurrences);
        Assert.True(alert.IsOpen);
        Assert.Equal(1, _platform.Raised);
        Assert.Equal(1, _owner.Sent);
        Assert.Empty(_tenants.Requests);
    }

    [Fact]
    public async Task Meta_payment_problem_tells_the_tenant_as_well_as_the_platform_admin()
    {
        await _service.ReportAsync(ProviderNames.MetaWhatsApp, ProviderAlertKinds.PaymentBlocked, _tenant.Id, "[131042] payment issue");

        Assert.Equal(1, _platform.Raised);
        var told = Assert.Single(_tenants.Requests);
        Assert.Equal(_tenant.Id, told.TenantId);
        Assert.Equal(TenantNotificationKind.WhatsAppPaymentBlocked, told.Kind);

        var mine = await _service.GetOpenForTenantAsync(_tenant.Id);
        var alert = Assert.Single(mine);
        Assert.Equal("Acme", alert.TenantName);
    }

    [Fact]
    public async Task A_working_call_closes_the_alert_and_a_later_failure_opens_a_new_one()
    {
        await _service.ReportAsync(ProviderNames.OpenAi, ProviderAlertKinds.OutOfFunds, null, null);
        await _service.ResolveIfOpenAsync(ProviderNames.OpenAi, null);

        Assert.Empty(await _service.GetAsync(true));

        await _service.ReportAsync(ProviderNames.OpenAi, ProviderAlertKinds.OutOfFunds, null, null);
        Assert.Single(await _service.GetAsync(true));
        Assert.Equal(2, _platform.Raised);
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow => new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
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

    private sealed class FakePlatformNotifier : IPlatformNotifier
    {
        public int Raised { get; private set; }

        public Task<bool> NotifyAsync(PlatformNotificationRequest request, CancellationToken cancellationToken = default)
        {
            Raised++;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeOwnerAlerts : IPlatformSetupAlerts
    {
        public int Sent { get; private set; }

        public Task ReportSimulatedAiAsync(Guid tenantId, string area, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> SendOwnerWhatsAppAsync(string tenantName, string title, string message, CancellationToken cancellationToken = default)
        {
            Sent++;
            return Task.FromResult("whatsapp: sent to 1");
        }
    }

    private sealed class FakeTenantNotifier : ITenantNotifier
    {
        public List<TenantNotificationRequest> Requests { get; } = new();

        public Task<bool> NotifyAsync(TenantNotificationRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(true);
        }
    }
}

public sealed class PaymentBlockedAgentMessageTests
{
    [Fact]
    public void An_agent_sees_a_plain_reason_and_next_step_when_Meta_refuses_for_payment()
    {
        var text = WhatsAppSalesAutomation.Application.Platform.DeliveryFailureReasons.ExplainRaw("(#131042) Business eligibility payment issue");

        Assert.NotNull(text);
        Assert.Contains("no payment method", text);
        Assert.Contains("Ask your admin", text);
    }
}
