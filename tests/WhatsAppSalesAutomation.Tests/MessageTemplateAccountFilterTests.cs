using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.MessageTemplates;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Templates belong to the WhatsApp account they live on: the list can be narrowed to the connected account, an earlier one, or
/// the ones never linked, and a Sync records the connected account on what it finds or creates.</summary>
public sealed class MessageTemplateAccountFilterTests : IDisposable
{
    private const string Current = "1365927032105865";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme" };

    public MessageTemplateAccountFilterTests()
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

    private MessageTemplateService Service(WhatsAppTemplateList? list = null)
    {
        var whatsApp = Fake.Of<IWhatsAppService>((m, args) => m.Name switch
        {
            nameof(IWhatsAppService.CreateMessageTemplateAsync) => Task.FromResult(new WhatsAppTemplateSubmitResult(true, "new-id", "PENDING", null)),
            nameof(IWhatsAppService.GetTemplateListAsync) => Task.FromResult(list ?? new WhatsAppTemplateList(Array.Empty<WhatsAppRemoteTemplate>(), true)),
            _ => throw new NotImplementedException(m.Name),
        });
        var config = Fake.Of<ITenantWhatsAppConfigProvider>((m, _) => m.Name == nameof(ITenantWhatsAppConfigProvider.GetConfigForCurrentTenantAsync)
            ? Task.FromResult<TenantWhatsAppConfigDto?>(new TenantWhatsAppConfigDto("1", Current, true, true, "v25.0", "https://graph.facebook.com/", true, false, null, VerifiedName: "nayan Care"))
            : throw new NotImplementedException(m.Name));
        return new MessageTemplateService(_db, whatsApp, null!, null!, null!, whatsAppConfig: config);
    }

    private void Add(string name, string? account, string? metaId)
    {
        _db.MessageTemplates.Add(new MessageTemplate
        {
            Name = name, WhatsAppTemplateName = name, Language = "en", BodyText = "Hi", Category = TemplateCategory.Marketing,
            MetaTemplateId = metaId, LastPushedBodyText = metaId is null ? null : "Hi", WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved,
            WhatsAppBusinessAccountId = account,
        });
        _db.SaveChanges();
    }

    private async Task<string[]> Names(string? account) =>
        (await Service().GetPagedAsync(new PagedRequest { Page = 1, PageSize = 50 }, account)).Items.Select(t => t.Name).OrderBy(n => n).ToArray();

    [Fact]
    public async Task Each_account_choice_lists_only_its_own_templates()
    {
        Add("mine", Current, "m1");
        Add("brand_new", null, null);
        Add("older", "111", "o1");
        Add("legacy", null, "l1");

        Assert.Equal(new[] { "brand_new", "mine" }, await Names("current"));
        Assert.Equal(new[] { "older" }, await Names("111"));
        Assert.Equal(new[] { "legacy" }, await Names("unlinked"));
        Assert.Equal(4, (await Names(null)).Length);
    }

    [Fact]
    public async Task Accounts_lists_the_connected_account_first_then_earlier_ones()
    {
        Add("mine", Current, "m1");
        Add("older", "111", "o1");
        Add("legacy", null, "l1");

        var result = await Service().GetAccountsAsync();

        Assert.Equal(Current, result.CurrentAccountId);
        Assert.Equal(new[] { Current, "111" }, result.Accounts.Select(a => a.Id).ToArray());
        Assert.True(result.Accounts[0].IsCurrent);
        Assert.Equal("nayan Care", result.Accounts[0].Name);
        Assert.Equal(1, result.UnlinkedCount);
    }

    [Fact]
    public async Task A_sync_records_the_connected_account_on_templates_that_are_on_meta()
    {
        Add("legacy", null, "l1");
        var list = new WhatsAppTemplateList(new[] { new WhatsAppRemoteTemplate("l1", "legacy", "en", "APPROVED", "MARKETING") }, true);

        await Service(list).SyncWithMetaAsync();

        Assert.Equal(Current, (await _db.MessageTemplates.SingleAsync()).WhatsAppBusinessAccountId);
    }

    [Fact]
    public async Task A_sync_leaves_templates_of_an_earlier_account_alone()
    {
        Add("older", "111", "o1");

        await Service().SyncWithMetaAsync(); // the hourly job: never copies

        var row = await _db.MessageTemplates.SingleAsync();
        Assert.Equal("111", row.WhatsAppBusinessAccountId);
        Assert.Equal("o1", row.MetaTemplateId);
        Assert.Equal(WhatsAppTemplateStatus.Approved, row.WhatsAppTemplateStatus);
    }

    [Fact]
    public async Task Sync_all_copies_an_earlier_accounts_template_to_the_connected_account_and_keeps_the_original()
    {
        Add("older", "111", "o1");

        await Service().SyncWithMetaAsync(copyFromOtherAccounts: true);

        var rows = await _db.MessageTemplates.OrderByDescending(t => t.WhatsAppBusinessAccountId).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(Current, rows[0].WhatsAppBusinessAccountId);
        Assert.Equal("new-id", rows[0].MetaTemplateId);
        Assert.Equal("111", rows[1].WhatsAppBusinessAccountId);
        Assert.Equal("o1", rows[1].MetaTemplateId);
    }

    [Fact]
    public async Task Sync_all_imports_templates_the_connected_account_holds_but_the_app_does_not()
    {
        var list = new WhatsAppTemplateList(new[]
        {
            new WhatsAppRemoteTemplate("r1", "follow_1", "en", "APPROVED", "MARKETING", null, "Hi {{1}}, hello"),
        }, true);

        var result = await Service(list).SyncWithMetaAsync(copyFromOtherAccounts: true);

        var row = await _db.MessageTemplates.SingleAsync();
        Assert.Equal(1, result.ImportedCount);
        Assert.Equal("follow_1", row.WhatsAppTemplateName);
        Assert.Equal(Current, row.WhatsAppBusinessAccountId);
        Assert.Equal("r1", row.MetaTemplateId);
        Assert.Equal("Hi {{FirstName}}, hello", row.BodyText);
        Assert.Equal(WhatsAppTemplateStatus.Approved, row.WhatsAppTemplateStatus);
    }

    [Fact]
    public async Task The_hourly_sync_never_imports_templates()
    {
        var list = new WhatsAppTemplateList(new[] { new WhatsAppRemoteTemplate("r1", "follow_1", "en", "APPROVED", "MARKETING") }, true);

        var result = await Service(list).SyncWithMetaAsync();

        Assert.Equal(0, result.ImportedCount);
        Assert.Empty(await _db.MessageTemplates.ToListAsync());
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
