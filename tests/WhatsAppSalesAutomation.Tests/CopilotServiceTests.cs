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
        public bool Api { get; set; } = true;
        public string? Asked { get; private set; }

        public AiFeatureChoice Resolve(string feature)
        {
            Asked = feature;
            return new AiFeatureChoice(Live, "OpenAI", ApiRequested: Api);
        }
    }

    private sealed class FakeConfig : IPlatformAiConfigProvider
    {
        public bool HasKey { get; set; } = true;

        public AiCredentials Get() => new("OpenAI", "OpenAI", null, "m", "v", "https://a/", HasKey ? "key" : null, "gpt", "emb", "https://o/", null, "g", "e", "https://g/");
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<CopilotService>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private readonly FakeConfig _config = new();
    private readonly CapturingLogger _log = new();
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
        new(db, new AmbientTenant(tenant), new FeatureAccessService(db), _ai, new FixedClock(), new CopilotChatRequestValidator(), _routing, _config, _log);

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
        _routing.Live = false;
        _routing.Api = false;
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
    public async Task Simulator_mode_tells_the_business_it_is_not_switched_on_and_logs_the_exact_setting_for_the_admin()
    {
        _routing.Live = false;
        _routing.Api = false;
        using var db = Db(_tenant);
        var reply = await Service(db, _tenant).AskAsync(Ask("How many leads?"));

        Assert.Contains("not switched on", reply.Reply);
        var entry = Assert.Single(_log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, entry.Level);
        Assert.Contains("set to Simulator", entry.Message);
        Assert.Contains("Integrations > AI features > Copilot", entry.Message);
    }

    [Fact]
    public async Task Missing_key_is_reported_to_the_admin_and_the_business_gets_a_try_again_message()
    {
        _routing.Live = true;
        _config.HasKey = false;
        _ai.Reply = null;
        using var db = Db(_tenant);
        var reply = await Service(db, _tenant).AskAsync(Ask("How many leads?"));

        Assert.False(reply.Available);
        Assert.DoesNotContain("not switched on", reply.Reply);
        Assert.Contains("no ChatGPT key is saved", Assert.Single(_log.Entries).Message);
    }

    [Fact]
    public async Task Provider_call_failure_with_a_saved_key_is_a_warning_not_a_setup_error()
    {
        _ai.Reply = null;
        using var db = Db(_tenant);
        await Service(db, _tenant).AskAsync(Ask("How many leads?"));

        var entry = Assert.Single(_log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains("did not return an answer", entry.Message);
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
