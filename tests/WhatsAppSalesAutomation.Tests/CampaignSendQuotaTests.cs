using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Options;
using WhatsAppSalesAutomation.Application.Compliance;
using WhatsAppSalesAutomation.Application.Conversations;
using WhatsAppSalesAutomation.Application.Messaging;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Conversations;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>The prepaid rule end to end through the real campaign sender: no quota, no send; a failed send
/// costs nothing; and a send costs its template category's weight.</summary>
public sealed class CampaignSendQuotaTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Clock _clock = new() { UtcNow = new DateTime(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc) };
    private readonly SqliteApplicationDbContext _db;
    private readonly QuotaLedgerService _ledger;
    private readonly FakeWhatsApp _whatsApp = new();
    private readonly CampaignSendService _sender;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme" };
    private readonly Guid _conversationId = Guid.NewGuid();
    private Campaign _campaign = null!;

    public CampaignSendQuotaTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new AmbientTenant(_tenant.Id), new NoUser()) { StampTenantId = _tenant.Id };
        _db.Database.EnsureCreated();

        _ledger = new QuotaLedgerService(_db, _clock);
        var gate = CreditTestDoubles.Gate(_ledger);

        var conversations = DispatchProxy.Create<IConversationService, Stub>();
        ((Stub)(object)conversations).Handler = (m, _) => m.Name == nameof(IConversationService.GetOrCreateActiveConversationIdAsync)
            ? Task.FromResult(_conversationId)
            : throw new NotImplementedException(m.Name);

        var config = DispatchProxy.Create<ITenantConfigOverrideProvider, Stub>();
        ((Stub)(object)config).Handler = (m, _) => m.Name == nameof(ITenantConfigOverrideProvider.GetMessagingOptionsAsync)
            ? Task.FromResult(new MessagingOptions())
            : throw new NotImplementedException(m.Name);

        _sender = new CampaignSendService(
            _db, _whatsApp, _clock, conversations, new AmbientTenant(_tenant.Id), gate, config,
            new LocalClock(_clock), NullLogger<CampaignSendService>.Instance);

        _db.Tenants.Add(_tenant);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private void Seed(TemplateCategory category, int customers)
    {
        var customer0 = new Customer { PhoneNumberE164 = "+919000000000", OptInStatus = OptInStatus.OptedIn, OptInTimestamp = DateTime.UtcNow, OptInSource = "WebForm", OptInProof = "test-proof", OptInScope = ConsentScope.Marketing };
        _db.Customers.Add(customer0);
        _db.Conversations.Add(new Conversation { Id = _conversationId, CustomerId = customer0.Id });

        var template = new MessageTemplate
        {
            Name = "t", WhatsAppTemplateName = "t", Category = category, BodyText = "Hi",
            WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved
        };
        _db.MessageTemplates.Add(template);

        _campaign = new Campaign { Name = "c", Status = CampaignStatus.Running, CreatedBy = Guid.NewGuid(), StartedAt = _clock.UtcNow };
        _campaign.Steps.Add(new CampaignStep { StepNumber = 0, MessageText = "Hi", MessageTemplateId = template.Id });
        _db.Campaigns.Add(_campaign);

        for (var i = 0; i < customers; i++)
        {
            var customer = i == 0 ? customer0 : new Customer { PhoneNumberE164 = $"+91900000000{i}", OptInStatus = OptInStatus.OptedIn, OptInTimestamp = DateTime.UtcNow, OptInSource = "WebForm", OptInProof = "test-proof", OptInScope = ConsentScope.Marketing };
            if (i > 0) _db.Customers.Add(customer);
            _db.CampaignCustomers.Add(new CampaignCustomer { CampaignId = _campaign.Id, CustomerId = customer.Id });
        }

        _db.SaveChanges();
    }

    private void AddSentTemplate(Guid customerId, string templateName, DateTime createdAt, MessageStatus status = MessageStatus.Sent)
    {
        _db.Messages.Add(new Message
        {
            CustomerId = customerId, ConversationId = _conversationId, Direction = MessageDirection.Outbound,
            MessageType = MessageType.Template, TemplateName = templateName, Status = status,
            IdempotencyKey = Guid.NewGuid().ToString(), CreatedAt = createdAt
        });
        _db.SaveChanges();
    }

    [Fact]
    public async Task The_daily_cap_blocks_once_reached_and_ignores_failed_and_older_messages()
    {
        Seed(TemplateCategory.Utility, customers: 1);
        var customer = _db.Customers.Single();
        var options = new MessagingOptions { DailyTemplateCap = 2 };

        AddSentTemplate(customer.Id, "t", _clock.UtcNow.AddHours(-1));
        AddSentTemplate(customer.Id, "t", _clock.UtcNow.AddHours(-30));
        AddSentTemplate(customer.Id, "t", _clock.UtcNow.AddHours(-2), MessageStatus.Failed);
        Assert.True((await SendLimits.CheckAsync(_db, _tenant.Id, customer.Id, TemplateCategory.Utility, options, _clock.UtcNow, default)).Allowed);

        AddSentTemplate(customer.Id, "t", _clock.UtcNow.AddHours(-3));
        var blocked = await SendLimits.CheckAsync(_db, _tenant.Id, customer.Id, TemplateCategory.Utility, options, _clock.UtcNow, default);

        Assert.False(blocked.Allowed);
        Assert.Contains("daily limit of 2", blocked.Reason);
    }

    [Fact]
    public async Task A_third_promotion_to_one_contact_inside_the_window_is_blocked_but_service_messages_are_not()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        var customer = _db.Customers.Single();
        var options = new MessagingOptions { MaxMarketingPerContactPerWindow = 2, MarketingWindowDays = 7 };

        AddSentTemplate(customer.Id, "t", _clock.UtcNow.AddDays(-1));
        AddSentTemplate(customer.Id, "t", _clock.UtcNow.AddDays(-6));
        AddSentTemplate(customer.Id, "t", _clock.UtcNow.AddDays(-10));

        var promo = await SendLimits.CheckAsync(_db, _tenant.Id, customer.Id, TemplateCategory.Marketing, options, _clock.UtcNow, default);
        var service = await SendLimits.CheckAsync(_db, _tenant.Id, customer.Id, TemplateCategory.Utility, options, _clock.UtcNow, default);

        Assert.False(promo.Allowed);
        Assert.Contains("promotional", promo.Reason);
        Assert.True(service.Allowed);
    }

    private Task Fund(decimal units) =>
        _ledger.AdjustAsync(_tenant.Id, QuotaType.WhatsAppMessages, units, "test funding", Guid.NewGuid());

    private async Task<decimal> BalanceAsync() =>
        (await _ledger.GetBalancesAsync(_tenant.Id)).Single(b => b.QuotaType == QuotaType.Credits).Balance;

    [Fact]
    public async Task With_no_quota_nothing_is_sent_and_nothing_is_queued()
    {
        Seed(TemplateCategory.Marketing, customers: 2);

        var result = await _sender.ProcessInitialSendsAsync();

        Assert.Equal(0, result.Sent);
        Assert.Equal(0, _whatsApp.Calls);
        Assert.Empty(await _db.Messages.ToListAsync());
    }

    [Fact]
    public async Task Each_marketing_send_spends_one_unit_and_the_campaign_stops_when_they_run_out()
    {
        Seed(TemplateCategory.Marketing, customers: 3);
        await Fund(2);

        var result = await _sender.ProcessInitialSendsAsync();

        Assert.Equal(2, result.Sent);
        Assert.Equal(2, _whatsApp.Calls);
        Assert.Equal(0m, await BalanceAsync());
        Assert.Equal(1, await _db.CampaignCustomers.CountAsync(c => c.Status == CampaignCustomerStatus.Pending));
    }

    [Fact]
    public async Task A_utility_template_costs_its_price_share_of_a_marketing_one()
    {
        Seed(TemplateCategory.Utility, customers: 1);
        await Fund(1);

        await _sender.ProcessInitialSendsAsync();

        // Utility is 0.004 against marketing's 0.025: 0.16 of a unit, so 1 unit leaves 0.84.
        Assert.Equal(0.84m, await BalanceAsync());
    }

    [Fact]
    public async Task A_send_that_fails_is_not_charged()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        await Fund(5);
        _whatsApp.Succeed = false;

        var result = await _sender.ProcessInitialSendsAsync();

        Assert.Equal(1, result.Failed);
        Assert.Equal(5m, await BalanceAsync());
        Assert.Equal(MessageStatus.Failed, (await _db.Messages.SingleAsync()).Status);
    }

    [Fact]
    public async Task A_send_whose_outcome_is_unknown_is_never_retried_and_keeps_its_spend()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        await Fund(5);
        _whatsApp.Succeed = false;
        _whatsApp.Ambiguous = true;
        await _sender.ProcessInitialSendsAsync();

        var message = await _db.Messages.SingleAsync();
        Assert.Equal(MessageStatus.Failed, message.Status);
        Assert.Null(message.NextAttemptAt);
        Assert.Contains("Outcome unknown", message.FailureReason);
        // It may well have been sent, so the spend stands rather than being given back.
        Assert.Equal(4m, await BalanceAsync());

        // Even once the bridge answers again, nothing re-sends it.
        _whatsApp.Succeed = true;
        _whatsApp.Ambiguous = false;
        _clock.UtcNow = _clock.UtcNow.AddDays(1);
        var retry = await _sender.RetryFailedSendsAsync();

        Assert.Equal(0, retry.Sent);
        Assert.Equal(1, _whatsApp.Calls);
        Assert.Equal(CampaignCustomerStatus.Failed, (await _db.CampaignCustomers.SingleAsync()).Status);
    }

    [Fact]
    public async Task Retrying_a_failed_send_charges_only_once_it_finally_succeeds()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        await Fund(5);
        _whatsApp.Succeed = false;
        await _sender.ProcessInitialSendsAsync();

        _whatsApp.Succeed = true;
        _clock.UtcNow = _clock.UtcNow.AddHours(1);
        var message = await _db.Messages.SingleAsync();
        message.NextAttemptAt = null;
        await _db.SaveChangesAsync();

        var retry = await _sender.RetryFailedSendsAsync();

        Assert.Equal(1, retry.Sent);
        Assert.Equal(4m, await BalanceAsync());
    }

    [Fact]
    public async Task Forcing_the_next_step_sends_a_follow_up_before_its_delay_has_elapsed()
    {
        Seed(TemplateCategory.Marketing, customers: 2);
        await Fund(5);
        var template = await _db.MessageTemplates.SingleAsync();
        _db.CampaignSteps.Add(new CampaignStep { CampaignId = _campaign.Id, StepNumber = 1, StepType = "FollowUp1", MessageText = "Again", DelayDaysAfterPrevious = 3, MessageTemplateId = template.Id });
        await _db.SaveChangesAsync();

        // Both already had the Initial message and are waiting three days for the follow-up.
        await SetAudienceState(CampaignCustomerStatus.AwaitingResponse);
        foreach (var cc in await _db.CampaignCustomers.ToListAsync())
        {
            cc.CurrentStepNumber = 0;
            cc.NextFollowUpDueAt = _clock.UtcNow.AddDays(3);
        }

        await _db.SaveChangesAsync();
        Assert.Equal(0, (await _sender.ProcessFollowUpsAsync()).Sent); // not due, so the scheduled job does nothing

        var only = (await _db.CampaignCustomers.ToListAsync())[0];
        var result = await _sender.ForceNextStepAsync(_campaign.Id, new[] { only.CustomerId });

        Assert.Equal(1, result.Sent);
        var message = await _db.Messages.SingleAsync();
        Assert.Equal(1, message.CampaignStepNumber);
        Assert.Equal(only.Id, message.CampaignCustomerId);
    }

    [Fact]
    public async Task Forcing_the_next_step_with_no_customers_named_sends_the_initial_step_to_everyone_pending()
    {
        Seed(TemplateCategory.Marketing, customers: 2);
        await Fund(5);

        var result = await _sender.ForceNextStepAsync(_campaign.Id, null);

        Assert.Equal(2, result.Sent);
        Assert.All(await _db.Messages.ToListAsync(), m => Assert.Equal(0, m.CampaignStepNumber));
    }

    [Fact]
    public async Task Forcing_the_next_step_with_no_credits_says_why_in_plain_words()
    {
        Seed(TemplateCategory.Marketing, customers: 1);

        var result = await _sender.ForceNextStepAsync(_campaign.Id, null);

        Assert.Equal(1, result.Skipped);
        var reason = Assert.Single(result.Reasons);
        Assert.Contains("no message credits left", reason);
    }

    [Fact]
    public async Task Forcing_the_next_step_is_refused_unless_the_campaign_is_running()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        _campaign.Status = CampaignStatus.Paused;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<WhatsAppSalesAutomation.Application.Common.Exceptions.ConflictException>(
            () => _sender.ForceNextStepAsync(_campaign.Id, null));
    }

    [Fact]
    public async Task Resending_the_last_message_sends_it_again_without_moving_the_customer()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        await Fund(5);
        var cc = await _db.CampaignCustomers.SingleAsync();
        await _sender.ForceNextStepAsync(_campaign.Id, null);
        cc = await _db.CampaignCustomers.SingleAsync();
        var due = _clock.UtcNow.AddDays(3);
        cc.Status = CampaignCustomerStatus.AwaitingResponse;
        cc.NextFollowUpDueAt = due;
        await _db.SaveChangesAsync();

        var result = await _sender.ResendLastMessageAsync(_campaign.Id, cc.CustomerId);

        Assert.Equal(1, result.Sent);
        Assert.Equal(2, await _db.Messages.CountAsync());
        var after = await _db.CampaignCustomers.SingleAsync();
        Assert.Equal(CampaignCustomerStatus.AwaitingResponse, after.Status);
        Assert.Equal(0, after.CurrentStepNumber);
        Assert.Equal(due, after.NextFollowUpDueAt);
    }

    [Fact]
    public async Task Resending_before_any_message_was_sent_says_why_in_plain_words()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        await Fund(5);
        var cc = await _db.CampaignCustomers.SingleAsync();

        var result = await _sender.ResendLastMessageAsync(_campaign.Id, cc.CustomerId);

        Assert.Equal(1, result.Skipped);
        Assert.Contains("not been sent any message", Assert.Single(result.Reasons));
        Assert.Empty(await _db.Messages.ToListAsync());
    }

    [Fact]
    public async Task Resending_is_refused_unless_the_campaign_is_running()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        _campaign.Status = CampaignStatus.Paused;
        await _db.SaveChangesAsync();
        var cc = await _db.CampaignCustomers.SingleAsync();

        await Assert.ThrowsAsync<WhatsAppSalesAutomation.Application.Common.Exceptions.ConflictException>(
            () => _sender.ResendLastMessageAsync(_campaign.Id, cc.CustomerId));
    }

    private async Task SetAudienceState(CampaignCustomerStatus status)
    {
        foreach (var cc in await _db.CampaignCustomers.ToListAsync())
        {
            cc.Status = status;
            cc.NextFollowUpDueAt = status == CampaignCustomerStatus.AwaitingResponse ? _clock.UtcNow.AddDays(1) : null;
        }

        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_campaign_closes_once_every_audience_member_has_finished()
    {
        Seed(TemplateCategory.Marketing, customers: 2);
        await SetAudienceState(CampaignCustomerStatus.Completed);

        await _sender.CompleteFinishedCampaignsAsync();

        var campaign = await _db.Campaigns.SingleAsync();
        Assert.Equal(CampaignStatus.Completed, campaign.Status);
        Assert.Equal(_clock.UtcNow, campaign.StoppedAt);
    }

    [Fact]
    public async Task The_templates_image_is_attached_when_meta_holds_the_template_with_one_and_never_otherwise()
    {
        Seed(TemplateCategory.Marketing, customers: 2);
        await Fund(5);
        var asset = new WhatsAppSalesAutomation.Domain.Entities.Media.MediaAsset
        {
            FileName = "hero.png", ContentType = "image/png", SizeBytes = 10, StorageProvider = "Local", StorageKey = "k", Url = "https://cdn.example.test/hero.png", Checksum = "x",
        };
        _db.MediaAssets.Add(asset);
        var template = await _db.MessageTemplates.SingleAsync();
        template.HeaderMediaAssetId = asset.Id; // chosen, but Meta does not hold the template with a header yet
        await _db.SaveChangesAsync();

        await _sender.ForceNextStepAsync(_campaign.Id, new[] { (await _db.CampaignCustomers.ToListAsync())[0].CustomerId });
        Assert.Equal(new string?[] { null }, _whatsApp.SentMediaUrls);

        template.HeaderOnMeta = true;
        await _db.SaveChangesAsync();
        await _sender.ForceNextStepAsync(_campaign.Id, new[] { (await _db.CampaignCustomers.ToListAsync())[1].CustomerId });
        Assert.Equal("https://cdn.example.test/hero.png", _whatsApp.SentMediaUrls.Last());
    }

    [Fact]
    public async Task The_template_variables_come_from_the_templates_body_not_the_steps_own_text()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        await Fund(5);
        var template = await _db.MessageTemplates.SingleAsync();
        template.BodyText = "Hi {{FirstName}}, call {{PhoneNumber}}";
        // A stale or unrelated step text must not change what Meta is sent: it would carry different placeholders.
        _campaign.Steps.Single().MessageText = "Something else entirely {{LastName}}";
        await _db.SaveChangesAsync();

        var result = await _sender.ProcessInitialSendsAsync();

        Assert.Equal(1, result.Sent);
        Assert.Equal(2, _whatsApp.SentParameters.Single().Count);
        Assert.Equal("+919000000000", _whatsApp.SentParameters.Single()[1]);
        Assert.StartsWith("Hi ", (await _db.Messages.SingleAsync()).Text);
    }

    [Fact]
    public async Task A_campaign_stays_running_while_someone_is_still_awaiting_a_follow_up()
    {
        Seed(TemplateCategory.Marketing, customers: 2);
        await SetAudienceState(CampaignCustomerStatus.AwaitingResponse);

        var result = await _sender.CompleteFinishedCampaignsAsync();

        Assert.Equal(CampaignStatus.Running, (await _db.Campaigns.SingleAsync()).Status);
        Assert.Empty(result.Completed);
        Assert.Equal(new[] { _campaign.Name }, result.StillRunning); // named, so the job's notice can say which campaign it left running
    }

    [Fact]
    public async Task A_campaign_with_no_audience_is_not_closed_by_the_everyone_finished_rule()
    {
        Seed(TemplateCategory.Marketing, customers: 0);

        await _sender.CompleteFinishedCampaignsAsync();

        Assert.Equal(CampaignStatus.Running, (await _db.Campaigns.SingleAsync()).Status);
    }

    [Fact]
    public async Task A_campaign_closes_once_its_end_date_has_passed_even_with_people_still_waiting()
    {
        Seed(TemplateCategory.Marketing, customers: 2);
        await SetAudienceState(CampaignCustomerStatus.AwaitingResponse);
        _campaign.StartedAt = _clock.UtcNow.AddDays(-3);
        _campaign.Steps.Single().DelayDaysAfterPrevious = 1;
        await _db.SaveChangesAsync();

        var result = await _sender.CompleteFinishedCampaignsAsync();

        Assert.Equal(CampaignStatus.Completed, (await _db.Campaigns.SingleAsync()).Status);
        Assert.Equal(new[] { _campaign.Name }, result.Completed);
        Assert.Empty(result.StillRunning);
    }

    [Fact]
    public async Task A_campaign_before_its_end_date_is_left_running()
    {
        Seed(TemplateCategory.Marketing, customers: 1);
        await SetAudienceState(CampaignCustomerStatus.AwaitingResponse);
        _campaign.StartedAt = _clock.UtcNow.AddDays(-1);
        _campaign.Steps.Single().DelayDaysAfterPrevious = 2;
        await _db.SaveChangesAsync();

        await _sender.CompleteFinishedCampaignsAsync();

        Assert.Equal(CampaignStatus.Running, (await _db.Campaigns.SingleAsync()).Status);
    }

    private sealed class FakeWhatsApp : IWhatsAppService
    {
        public bool Succeed { get; set; } = true;
        public bool Ambiguous { get; set; }
        public int Calls { get; private set; }
        public List<IReadOnlyList<string>> SentParameters { get; } = new();
        public List<string?> SentMediaUrls { get; } = new();

        public Task<WhatsAppSendResult> SendTemplateMessageAsync(
            string toPhoneNumberE164, string templateName, string languageCode, IReadOnlyList<string> parameterValues,
            string? mediaUrl = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            SentParameters.Add(parameterValues);
            SentMediaUrls.Add(mediaUrl);
            return Task.FromResult(Succeed ? new WhatsAppSendResult(true, $"wamid.{Calls}", null) : new WhatsAppSendResult(false, null, "rejected", Ambiguous: Ambiguous));
        }

        public Task<WhatsAppSendResult> SendTextMessageAsync(string toPhoneNumberE164, string text, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<string> UploadMediaAsync(Stream content, string contentType, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<WhatsAppRemoteTemplate>> GetMessageTemplatesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WhatsAppTemplateSubmitResult> CreateMessageTemplateAsync(WhatsAppTemplateSubmission submission, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WhatsAppTemplateSubmitResult> UpdateMessageTemplateAsync(string metaTemplateId, WhatsAppTemplateSubmission submission, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (m, _) => throw new NotImplementedException(m.Name);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow { get; set; }
        public DateTime IstNow => UtcNow.AddHours(5.5);
    }

    private sealed class LocalClock : ITenantTimeZoneProvider
    {
        private readonly Clock _clock;
        public LocalClock(Clock clock) => _clock = clock;
        public Task<DateTime> GetLocalNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(_clock.IstNow);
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
