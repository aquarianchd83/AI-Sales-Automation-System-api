using FluentValidation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Copilot;
using WhatsAppSalesAutomation.Application.Credits;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Leads;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Copilot reads only the calling tenant's data, is read-only, and says so plainly when no AI is switched on.</summary>
public sealed class CopilotServiceTests : IDisposable
{
    private sealed class AmbientTenant : ITenantContext
    {
        public AmbientTenant(Guid? tenantId) => TenantId = tenantId;
        public Guid? TenantId { get; private set; }
        public bool IsPlatformSuperAdmin => TenantId is null;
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

    private sealed class FixedClock : IDateTimeProvider
    {
        public DateTime UtcNow => new(2026, 12, 8, 6, 0, 0, DateTimeKind.Utc);
        public DateTime IstNow => UtcNow.AddHours(5.5);
    }

    private sealed class FakeAi : IAiTextGenerator
    {
        public string? Reply { get; set; } = "You have 2 leads.";
        public string? LastUserPrompt { get; private set; }
        public int Calls { get; private set; }

        public Task<string?> GenerateAsync(string systemPrompt, string userPrompt, int maxTokens, CancellationToken cancellationToken = default, string? provider = null)
        {
            Calls++;
            LastUserPrompt = userPrompt;
            return Task.FromResult(Reply);
        }
    }

    private sealed class FakeRouting : IAiFeatureRouting
    {
        public bool Live { get; set; } = true;
        public string? Asked { get; private set; }

        public AiFeatureChoice Resolve(string feature)
        {
            Asked = feature;
            return new AiFeatureChoice(Live, "Anthropic");
        }
    }

    private readonly FakeRouting _routing = new();
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly FakeAi _ai = new();

    public CopilotServiceTests()
    {
        _connection.Open();
        using var db = Db(_tenant);
        db.Database.EnsureCreated();
        db.Tenants.AddRange(new Tenant { Id = _tenant, Name = "Clinic", Slug = "clinic", Timezone = "Asia/Kolkata" }, new Tenant { Id = _other, Name = "Other", Slug = "other" });
        db.SaveChanges();
        Seed(_tenant, "Asha", "+919000000001");
        Seed(_other, "Zorro", "+919000000002");
    }

    public void Dispose() => _connection.Dispose();

    private SqliteApplicationDbContext Db(Guid tenant) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options, new AmbientTenant(tenant), new NoUser()) { StampTenantId = tenant };

    private void Seed(Guid tenant, string name, string phone)
    {
        using var db = Db(tenant);
        var customer = new Customer { TenantId = tenant, FirstName = name, PhoneNumberE164 = phone };
        db.Customers.Add(customer);
        db.Leads.Add(new Lead { TenantId = tenant, CustomerId = customer.Id, Stage = LeadStage.Qualified, Score = LeadScoreBand.Hot, ScoreNumeric = 90 });
        db.SaveChanges();
    }

    private CopilotService Service(SqliteApplicationDbContext db, Guid? tenant) =>
        new(db, new AmbientTenant(tenant), new FeatureAccessService(db), _ai, new FixedClock(), new CopilotChatRequestValidator(), _routing);

    private static CopilotChatRequest Ask(string text) => new(new[] { new CopilotMessageDto("user", text) });

    [Fact]
    public async Task Answer_is_built_from_this_tenants_data_only()
    {
        using var db = Db(_tenant);
        var reply = await Service(db, _tenant).AskAsync(Ask("Who are my hot leads?"));

        Assert.True(reply.Available);
        Assert.Equal("You have 2 leads.", reply.Reply);
        Assert.Contains("Asha", _ai.LastUserPrompt);
        Assert.DoesNotContain("Zorro", _ai.LastUserPrompt);
        Assert.DoesNotContain("+9190000000", _ai.LastUserPrompt);
    }

    [Fact]
    public async Task Says_plainly_when_no_ai_is_switched_on()
    {
        _ai.Reply = null;
        using var db = Db(_tenant);
        var reply = await Service(db, _tenant).AskAsync(Ask("How many leads?"));

        Assert.False(reply.Available);
        Assert.Contains("not switched on", reply.Reply);
    }

    [Fact]
    public async Task Simulator_choice_on_the_integrations_page_makes_no_ai_call()
    {
        _routing.Live = false;
        using var db = Db(_tenant);
        var reply = await Service(db, _tenant).AskAsync(Ask("How many leads?"));

        Assert.Equal(AiFeatures.Copilot, _routing.Asked);
        Assert.False(reply.Available);
        Assert.Equal(0, _ai.Calls);
    }

    [Fact]
    public async Task Platform_admin_without_a_tenant_is_refused_and_no_ai_call_is_made()
    {
        using var db = Db(_tenant);
        await Assert.ThrowsAsync<FeatureDisabledException>(() => Service(db, null).AskAsync(Ask("Anything")));
        Assert.Equal(0, _ai.Calls);
    }

    [Fact]
    public async Task Last_message_must_be_the_users_question()
    {
        using var db = Db(_tenant);
        var bad = new CopilotChatRequest(new[] { new CopilotMessageDto("user", "Hi"), new CopilotMessageDto("assistant", "Hello") });
        await Assert.ThrowsAsync<ValidationException>(() => Service(db, _tenant).AskAsync(bad));
        await Assert.ThrowsAsync<ValidationException>(() => Service(db, _tenant).AskAsync(new CopilotChatRequest(Array.Empty<CopilotMessageDto>())));
    }
}
