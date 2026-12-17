using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.MessageTemplates;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Sync always reflects the WhatsApp account connected now: a template Meta's account does not hold is "not on Meta" again and is
/// sent again, and an unreadable list or a missing connection is reported instead of looking like "everything is synced".</summary>
public sealed class MessageTemplateSyncAccountTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme" };
    private readonly List<string> _created = new();
    private WhatsAppTemplateList _list = new(Array.Empty<WhatsAppRemoteTemplate>(), true);

    public MessageTemplateSyncAccountTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new Ambient(_tenant.Id), new Nobody()) { StampTenantId = _tenant.Id };
        _db.Database.EnsureCreated();
        _db.Tenants.Add(_tenant);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private MessageTemplateService Service()
    {
        var whatsApp = Fake.Of<IWhatsAppService>((m, args) => m.Name switch
        {
            nameof(IWhatsAppService.GetTemplateListAsync) => Task.FromResult(_list),
            nameof(IWhatsAppService.CreateMessageTemplateAsync) => Create((WhatsAppTemplateSubmission)args![0]!),
            _ => throw new NotImplementedException(m.Name),
        });
        return new MessageTemplateService(_db, whatsApp, null!, null!, null!);
    }

    private Task<WhatsAppTemplateSubmitResult> Create(WhatsAppTemplateSubmission submission)
    {
        _created.Add(submission.Name);
        // Meta now holds it, so the list read back after the send shows it as in review.
        _list = _list with { Templates = _list.Templates.Append(new WhatsAppRemoteTemplate($"new-{submission.Name}", submission.Name, submission.Language, "PENDING", submission.Category)).ToList() };
        return Task.FromResult(new WhatsAppTemplateSubmitResult(true, $"new-{submission.Name}", "PENDING", null));
    }

    private MessageTemplate AddApprovedOnOldAccount(string name)
    {
        var template = new MessageTemplate
        {
            Name = name, WhatsAppTemplateName = name, Language = "en", BodyText = "Hi", Category = TemplateCategory.Marketing,
            MetaTemplateId = "old-" + name, LastPushedBodyText = "Hi", WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved,
        };
        _db.MessageTemplates.Add(template);
        _db.SaveChanges();
        return template;
    }

    [Fact]
    public async Task Refresh_copies_meta_status_without_creating_anything_on_meta()
    {
        var approvedLocally = AddApprovedOnOldAccount("promo_1");
        var notOnMeta = AddApprovedOnOldAccount("promo_2");
        _list = new WhatsAppTemplateList(new[]
        {
            new WhatsAppRemoteTemplate("old-promo_1", "promo_1", "en", "REJECTED", "MARKETING"),
        }, true);

        var changed = await Service().RefreshStatusesFromMetaAsync();

        Assert.Equal(1, changed);
        Assert.Empty(_created);
        _db.ChangeTracker.Clear();
        Assert.Equal(WhatsAppTemplateStatus.Rejected, _db.MessageTemplates.Single(x => x.Id == approvedLocally.Id).WhatsAppTemplateStatus);
        // A template Meta does not list is left exactly as it was (only Sync all resets it).
        Assert.Equal(WhatsAppTemplateStatus.Approved, _db.MessageTemplates.Single(x => x.Id == notOnMeta.Id).WhatsAppTemplateStatus);
    }

    [Fact]
    public async Task Templates_the_connected_account_does_not_hold_are_reset_and_sent_again()
    {
        AddApprovedOnOldAccount("follow_2");
        _list = new WhatsAppTemplateList(new[] { new WhatsAppRemoteTemplate("x1", "hello_world", "en_US", "APPROVED", "UTILITY") }, true);

        var result = await Service().SyncWithMetaAsync();

        Assert.Equal(1, result.MissingOnMetaCount);
        Assert.Equal(1, result.CreatedCount);
        Assert.Equal(new[] { "follow_2" }, _created);
        var saved = await _db.MessageTemplates.SingleAsync();
        Assert.Equal("new-follow_2", saved.MetaTemplateId);
        Assert.Equal(WhatsAppTemplateStatus.Pending, saved.WhatsAppTemplateStatus);
    }

    [Fact]
    public async Task A_template_the_new_account_already_holds_takes_that_accounts_id()
    {
        AddApprovedOnOldAccount("follow_2");
        _list = new WhatsAppTemplateList(new[] { new WhatsAppRemoteTemplate("new-id", "follow_2", "en", "APPROVED", "MARKETING") }, true);

        var result = await Service().SyncWithMetaAsync();

        Assert.Equal(0, result.MissingOnMetaCount);
        Assert.Equal("new-id", (await _db.MessageTemplates.SingleAsync()).MetaTemplateId);
    }

    [Fact]
    public async Task A_list_meta_would_not_give_changes_nothing_and_says_why()
    {
        AddApprovedOnOldAccount("follow_2");
        _list = new WhatsAppTemplateList(Array.Empty<WhatsAppRemoteTemplate>(), true, "Error validating access token");

        var result = await Service().SyncWithMetaAsync();

        Assert.NotNull(result.ReadError);
        Assert.Contains("access token", result.ReadError);
        Assert.Empty(_created);
        var saved = await _db.MessageTemplates.SingleAsync();
        Assert.Equal("old-follow_2", saved.MetaTemplateId);
        Assert.Equal(WhatsAppTemplateStatus.Approved, saved.WhatsAppTemplateStatus);
    }

    [Fact]
    public async Task An_account_with_no_meta_connection_is_reported_and_nothing_is_made_up()
    {
        AddApprovedOnOldAccount("follow_2");
        _list = WhatsAppTemplateList.NotConnected("This account is not connected to a WhatsApp Business Account on Meta yet.");

        var result = await Service().SyncWithMetaAsync();

        Assert.False(result.Connected);
        Assert.Contains("not connected", result.NotConnectedReason);
        Assert.Empty(_created);
        Assert.Equal("old-follow_2", (await _db.MessageTemplates.SingleAsync()).MetaTemplateId);
    }

    private sealed class Ambient : ITenantContext
    {
        private readonly Guid _id;
        public Ambient(Guid id) => _id = id;
        public Guid? TenantId => _id;
        public bool IsPlatformSuperAdmin => false;
        public void SetTenant(Guid tenantId) { }
    }

    private sealed class Nobody : ICurrentUserService
    {
        public Guid? UserId => null;
        public string? Email => null;
        public IReadOnlyList<string> Roles => Array.Empty<string>();
        public Guid? TenantId => null;
        public Guid? ImpersonatorUserId => null;
    }
}
