using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Refresh models: a model the provider no longer lists is removed, unless it is still chosen somewhere, and a provider that cannot be asked is never touched.</summary>
public sealed class AiModelRefreshTests : IDisposable
{
    private static readonly DateTime Now = new(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly MemoryStore _store = new();
    private readonly FakeLister _lister = new();
    private readonly RecordingAudit _audit = new();
    private readonly Clock _clock = new();

    public AiModelRefreshTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new NoTenant(), new NoUser());
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private AiModelRefreshService Service() => new(_db, _store, _lister, _audit, _clock);

    private void Add(string provider, string modelId, AiModelType type = AiModelType.Chat)
    {
        _db.AiProviderModels.Add(new AiProviderModel { Provider = provider, ModelId = modelId, DisplayName = modelId, ModelType = type });
        _db.SaveChanges();
    }

    [Fact]
    public async Task Removes_a_model_the_provider_no_longer_lists_and_keeps_the_rest()
    {
        Add("Google", "gemini-2.5-flash");
        Add("Google", "gemini-1.5-pro");
        _lister.Listed["Google"] = new[] { "gemini-2.5-flash", "gemini-2.5-pro", "gemini-2.0-flash" };

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Equal(new[] { "gemini-1.5-pro" }, result.Removed.Select(r => r.ModelId));
        Assert.Equal(new[] { "gemini-2.5-flash" }, _db.AiProviderModels.Select(m => m.ModelId).ToList());
        Assert.Contains("Google/gemini-1.5-pro", _store.Rows[AiModelRefreshService.RemovedKey]);
        Assert.Single(_audit.Entries);
    }

    [Fact]
    public async Task Moves_a_task_setting_off_a_retired_model_to_the_nearest_one_and_removes_it()
    {
        Add("Google", "gemini-2.5-flash");
        Add("Google", "gemini-2.5-pro");
        Add("Google", "gemini-2.0-flash");
        _store.Rows["AiProviders:TaskModels:CustomerReplies:Google"] = "gemini-2.0-flash";
        _lister.Listed["Google"] = new[] { "gemini-2.5-flash", "gemini-2.5-pro" };

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Equal(new[] { "gemini-2.0-flash" }, result.Removed.Select(r => r.ModelId));
        Assert.Empty(result.Kept);
        var replaced = Assert.Single(result.Replaced);
        Assert.Equal("gemini-2.5-flash", replaced.ReplacedWithModelId);
        Assert.Contains(replaced.UsedIn, p => p.StartsWith("Model by task"));
        Assert.Equal("gemini-2.5-flash", _store.Rows["AiProviders:TaskModels:CustomerReplies:Google"]);
        Assert.Equal(2, _db.AiProviderModels.Count());
    }

    [Fact]
    public async Task Keeps_a_retired_model_that_is_still_chosen_when_nothing_can_replace_it()
    {
        Add("Google", "gemini-2.0-flash");
        Add("Google", "gemini-2.5-pro");
        Add("Google", "gemini-1.5-pro");
        Add("Google", "text-embedding-004", AiModelType.Embedding);
        _store.Rows["AiProviders:Google:EmbeddingModel"] = "text-embedding-004";
        _lister.Listed["Google"] = new[] { "gemini-2.0-flash", "gemini-2.5-pro", "gemini-1.5-pro" };

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Empty(result.Removed);
        var kept = Assert.Single(result.Kept);
        Assert.Equal("text-embedding-004", kept.ModelId);
        Assert.True(kept.IsEmbedding);
        Assert.Contains(kept.Links!, l => l.Route == "/platform/knowledge" && l.Label.Contains("Embedding settings"));
        Assert.Contains(kept.Links!, l => l.Route == "/settings/ai-providers");
        Assert.Empty(result.Replaced);
        Assert.Equal(4, _db.AiProviderModels.Count());
    }

    [Fact]
    public async Task Moves_the_provider_chat_model_setting_to_a_model_of_the_same_tier()
    {
        Add("OpenAI", "gpt-5.4-nano");
        Add("OpenAI", "gpt-5.4-mini");
        Add("OpenAI", "gpt-5.4");
        Add("OpenAI", "gpt-5-mini");
        _store.Rows["AiProviders:OpenAI:ChatModel"] = "gpt-5-mini";
        _lister.Listed["OpenAI"] = new[] { "gpt-5.4-nano", "gpt-5.4-mini", "gpt-5.4" };

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Equal("gpt-5.4-mini", Assert.Single(result.Replaced).ReplacedWithModelId);
        Assert.Equal("gpt-5.4-mini", _store.Rows["AiProviders:OpenAI:ChatModel"]);
        Assert.Empty(result.Kept);
    }

    [Fact]
    public async Task Leaves_a_provider_that_cannot_be_asked_exactly_as_it_is()
    {
        Add("Anthropic", "claude-old");
        _lister.NotChecked.Add("Anthropic");

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Empty(result.Removed);
        var provider = Assert.Single(result.Providers);
        Assert.False(provider.Checked);
        Assert.Single(_db.AiProviderModels);
    }

    [Fact]
    public async Task A_dated_version_counts_as_the_alias_being_offered()
    {
        Add("Anthropic", "claude-haiku-4-5");
        Add("Anthropic", "claude-gone");
        Add("Anthropic", "claude-sonnet-5");
        _lister.Listed["Anthropic"] = new[] { "claude-haiku-4-5-20251001", "claude-sonnet-5-20260601" };

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Equal(new[] { "claude-gone" }, result.Removed.Select(r => r.ModelId));
    }

    [Fact]
    public async Task Does_not_remove_everything_when_none_of_the_provider_models_match()
    {
        Add("Google", "a");
        Add("Google", "b");
        Add("Google", "c");
        _lister.Listed["Google"] = new[] { "something-else" };

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Empty(result.Removed);
        Assert.Equal(3, _db.AiProviderModels.Count());
    }

    [Fact]
    public async Task Only_chat_and_embedding_models_are_judged()
    {
        Add("OpenAI", "gpt-5-nano");
        Add("OpenAI", "tts-old", AiModelType.Speech);
        _lister.Listed["OpenAI"] = new[] { "gpt-5-nano" };

        var result = await Service().RefreshAsync(Guid.NewGuid(), "a@b.c", automatic: false);

        Assert.Empty(result.Removed);
        Assert.Equal(2, _db.AiProviderModels.Count());
    }

    [Fact]
    public async Task Scheduled_run_waits_for_the_chosen_days_and_respects_the_switch()
    {
        Add("Google", "gemini-2.5-flash");
        Add("Google", "gemini-old");
        _lister.Listed["Google"] = new[] { "gemini-2.5-flash" };
        var service = Service();

        _store.Rows[AiModelRefreshService.EnabledKey] = "false";
        Assert.Null(await service.RunScheduledAsync());

        _store.Rows[AiModelRefreshService.EnabledKey] = "true";
        _store.Rows[AiModelRefreshService.LastRunKey] = Now.AddDays(-3).ToString("o");
        Assert.Null(await service.RunScheduledAsync());

        _store.Rows[AiModelRefreshService.LastRunKey] = Now.AddDays(-7).ToString("o");
        var result = await service.RunScheduledAsync();
        Assert.NotNull(result);
        Assert.Single(result!.Removed);
        Assert.Equal("Automatic", (await service.GetStatusAsync()).LastSource);
    }

    [Fact]
    public async Task Status_defaults_to_on_every_7_days()
    {
        var status = await Service().GetStatusAsync();

        Assert.True(status.AutoEnabled);
        Assert.Equal(7, status.EveryDays);
        Assert.Null(status.LastRefreshedAtUtc);
    }

    [Fact]
    public async Task Rejects_a_days_value_outside_1_to_90()
    {
        await Assert.ThrowsAsync<FluentValidation.ValidationException>(() =>
            Service().UpdateAutoRefreshAsync(new UpdateAiModelRefreshRequest(true, 0), Guid.NewGuid(), "a@b.c"));
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow => Now;
        public DateTime IstNow => Now.AddHours(5.5);
    }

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

    private sealed class FakeLister : IProviderModelLister
    {
        public Dictionary<string, string[]> Listed { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> NotChecked { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<ProviderModelListDto> ListAsync(string provider, CancellationToken cancellationToken) =>
            Task.FromResult(NotChecked.Contains(provider) || !Listed.ContainsKey(provider)
                ? new ProviderModelListDto(provider, false, "Could not check.", new HashSet<string>())
                : new ProviderModelListDto(provider, true, "ok", Listed[provider].ToHashSet(StringComparer.OrdinalIgnoreCase)));
    }

    private sealed class MemoryStore : IAppSettingsStore
    {
        public Dictionary<string, string?> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyDictionary<string, string?>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>(Rows, StringComparer.OrdinalIgnoreCase));

        public Task UpsertAsync(IReadOnlyDictionary<string, string?> values, Guid? updatedByUserId, CancellationToken cancellationToken = default)
        {
            foreach (var (key, value) in values)
                Rows[key] = value;
            return Task.CompletedTask;
        }

        public Task ReplacePrefixesAsync(IReadOnlyDictionary<string, string?> values, IReadOnlyCollection<string> prefixes, Guid? updatedByUserId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class RecordingAudit : IPlatformAuditService
    {
        public List<(string Action, string? Details)> Entries { get; } = new();

        public Task LogAsync(Guid actorUserId, string actorEmail, string action, Guid? targetTenantId = null, Guid? targetUserId = null, string? details = null, CancellationToken cancellationToken = default)
        {
            Entries.Add((action, details));
            return Task.CompletedTask;
        }

        public Task<PagedResult<PlatformAuditLogEntryDto>> GetPagedAsync(PlatformAuditLogQuery query, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
