using FluentValidation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Tenancy;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;

namespace WhatsAppSalesAutomation.Tests;

public sealed class TenantWhatsAppTestServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly Guid _tenant = Guid.NewGuid();

    public TenantWhatsAppTestServiceTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new Tenant(_tenant), new NoUser()) { StampTenantId = _tenant };
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private sealed class Tenant : ITenantContext
    {
        public Tenant(Guid id) => TenantId = id;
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

    private async Task<Guid> AddTemplateAsync(WhatsAppTemplateStatus status, string? account = "456")
    {
        var t = new MessageTemplate
        {
            TenantId = _tenant, Name = "Diwali offer", WhatsAppTemplateName = "diwali_offer", Language = "en",
            BodyText = "Hi {{FirstName}}, flat 20% off.", WhatsAppTemplateStatus = status,
            WhatsAppBusinessAccountId = account
        };
        _db.MessageTemplates.Add(t);
        await _db.SaveChangesAsync();
        return t.Id;
    }

    private static TenantWhatsAppConfigDto Config(bool connected) =>
        new("123", "456", true, false, "v25.0", "https://graph.facebook.com/", connected, false, null);

    private (TenantWhatsAppTestService Service, List<(string To, string Template, string Values)> Sent) Build(TenantWhatsAppConfigDto? config, WhatsAppSendResult result)
    {
        var sent = new List<(string, string, string)>();
        var configProvider = Fake.Of<ITenantWhatsAppConfigProvider>((m, _) =>
            m.Name == nameof(ITenantWhatsAppConfigProvider.GetConfigForCurrentTenantAsync) ? Task.FromResult(config) : throw new NotImplementedException(m.Name));
        var whatsApp = Fake.Of<IWhatsAppService>((m, a) =>
        {
            if (m.Name != nameof(IWhatsAppService.SendTemplateMessageAsync))
                throw new NotImplementedException(m.Name);
            sent.Add(((string)a![0]!, (string)a[1]!, string.Join("|", (IReadOnlyList<string>)a[3]!)));
            return Task.FromResult(result);
        });
        return (new TenantWhatsAppTestService(configProvider, whatsApp, _db), sent);
    }

    [Fact]
    public async Task Sends_the_sample_message_to_the_number_typed()
    {
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("wamid.1"));
        var result = await service.SendTestAsync("+91 98765 43210");
        Assert.True(result.Success);
        var only = Assert.Single(sent);
        Assert.Equal("hello_world", only.Template);
        Assert.Contains("9876543210", only.To);
    }

    [Fact]
    public async Task A_tenant_with_no_connection_is_told_so_and_nothing_is_sent()
    {
        var (service, sent) = Build(null, WhatsAppSendResult.Succeeded("x"));
        var result = await service.SendTestAsync("+919876543210");
        Assert.False(result.Success);
        Assert.Contains("not connected", result.Message);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_meta_refusal_comes_back_as_a_plain_failure()
    {
        var (service, _) = Build(Config(true), WhatsAppSendResult.Failed("Recipient not in allowed list."));
        var result = await service.SendTestAsync("+919876543210");
        Assert.False(result.Success);
        Assert.Contains("Recipient not in allowed list.", result.Message);
    }

    [Fact]
    public async Task A_bad_number_is_rejected_before_anything_is_sent()
    {
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("x"));
        await Assert.ThrowsAsync<ValidationException>(() => service.SendTestAsync("hello"));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Sends_the_chosen_approved_template_with_sample_values()
    {
        var id = await AddTemplateAsync(WhatsAppTemplateStatus.Approved);
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("wamid.2"));
        var result = await service.SendTestAsync("+919876543210", id);
        Assert.True(result.Success);
        var only = Assert.Single(sent);
        Assert.Equal("diwali_offer", only.Template);
        Assert.Equal("Test", only.Values);
    }

    [Fact]
    public async Task A_template_from_another_whatsapp_account_is_refused_with_the_reason()
    {
        var id = await AddTemplateAsync(WhatsAppTemplateStatus.Approved, account: "999");
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("x"));
        var result = await service.SendTestAsync("+919876543210", id);
        Assert.False(result.Success);
        Assert.Contains("not on the WhatsApp account", result.Message);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_template_with_no_recorded_account_is_still_sent()
    {
        var id = await AddTemplateAsync(WhatsAppTemplateStatus.Approved, account: null);
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("wamid.3"));
        var result = await service.SendTestAsync("+919876543210", id);
        Assert.True(result.Success);
        Assert.Single(sent);
    }

    [Fact]
    public async Task A_template_that_is_not_approved_is_refused_with_the_reason()
    {
        var id = await AddTemplateAsync(WhatsAppTemplateStatus.Pending);
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("x"));
        var result = await service.SendTestAsync("+919876543210", id);
        Assert.False(result.Success);
        Assert.Contains("not approved", result.Message);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task An_unknown_template_is_refused()
    {
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("x"));
        var result = await service.SendTestAsync("+919876543210", Guid.NewGuid());
        Assert.False(result.Success);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_missing_payment_method_is_explained_with_the_next_step()
    {
        var (service, _) = Build(Config(true), WhatsAppSendResult.Failed("(#131042) Business eligibility payment issue"));
        var result = await service.SendTestAsync("+919876543210");
        Assert.False(result.Success);
        Assert.Contains("payment method", result.Message);
        Assert.Contains("Payment settings", result.Message);
    }

    [Theory]
    [InlineData("(#131042) Business eligibility payment issue", true)]
    [InlineData("Recipient not in allowed list.", false)]
    [InlineData(null, false)]
    public void Payment_problem_is_recognised_from_meta_error_text(string? error, bool expected) =>
        Assert.Equal(expected, WhatsAppPaymentHelp.IsPaymentProblem(error));
}
