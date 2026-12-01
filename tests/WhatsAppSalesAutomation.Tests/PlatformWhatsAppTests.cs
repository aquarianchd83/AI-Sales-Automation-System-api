using FluentValidation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Options;
using WhatsAppSalesAutomation.Application.Notifications;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using WhatsAppSalesAutomation.Infrastructure.Persistence.Seed;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>The platform's own WhatsApp: a template per kind of notice, seeded and then owned by the admin, sent from the platform's number only once
/// Meta has approved it - plus the media library its images come from and the settings page that holds the number's credentials.</summary>
public sealed class PlatformWhatsAppTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly FakeTemplateAdmin _admin = new();
    private readonly FakePlatformWhatsApp _sender = new();
    private readonly MemoryStorage _storage = new();

    public PlatformWhatsAppTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new PlatformContext(), new AnonymousUser());
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private async Task SeedAsync()
    {
        var provider = new TestServices(_db);
        await PlatformTemplateSeeder.SeedAsync(provider);
    }

    private PlatformMessageTemplateService Templates() =>
        new(_db, _admin, _sender, _storage, new UpdatePlatformMessageTemplateRequestValidator());

    private Task<PlatformMessageTemplate> TemplateAsync(TenantNotificationKind kind) =>
        _db.PlatformMessageTemplates.SingleAsync(t => t.EventKey == kind.ToString());

    private static UpdatePlatformMessageTemplateRequest Edit(PlatformMessageTemplate t, string? body = null, bool? active = null, Guid? header = null, bool removeHeader = false) =>
        new(t.Name, body ?? t.BodyText, active ?? t.IsActive, header, removeHeader);

    // ── The catalog and the seeder ───────────────────────────────────────────────────────

    [Fact]
    public void Every_seeded_text_is_acceptable_to_the_editor_and_to_meta()
    {
        var validator = new UpdatePlatformMessageTemplateRequestValidator();

        foreach (var d in PlatformTemplateCatalog.All)
        {
            Assert.True(validator.Validate(new UpdatePlatformMessageTemplateRequest(d.Name, d.Body, true, null, false)).IsValid, d.Name);
            Assert.Empty(PlatformTemplateCatalog.UnknownTokens(d.Body));
            Assert.Matches("^[a-z0-9_]+$", d.WhatsAppTemplateName);

            // The worst case a body can reach: both values at their longest.
            var longest = d.Body.Replace("{{TenantName}}", new string('x', 100)).Replace("{{Message}}", new string('x', PlatformTemplateCatalog.MaxValueLength));
            Assert.True(longest.Length <= PlatformTemplateCatalog.MaxBodyLength, $"{d.Name} could exceed Meta's 1024 characters ({longest.Length})");
        }

        Assert.Equal(PlatformTemplateCatalog.All.Count, PlatformTemplateCatalog.All.Select(d => d.WhatsAppTemplateName).Distinct().Count());
        Assert.Equal(PlatformTemplateCatalog.All.Count, PlatformTemplateCatalog.All.Select(d => d.Kind).Distinct().Count());
    }

    [Fact]
    public void The_notices_a_tenant_can_get_on_whatsapp_all_have_a_template()
    {
        var kinds = PlatformTemplateCatalog.All.Select(d => d.Kind).ToHashSet();

        foreach (var needed in new[]
                 {
                     TenantNotificationKind.QuotaLow20, TenantNotificationKind.QuotaLow5, TenantNotificationKind.QuotaExhausted,
                     TenantNotificationKind.CreditsExpiring14, TenantNotificationKind.CreditsExpiring3,
                     TenantNotificationKind.PlanExpiring7, TenantNotificationKind.PlanExpiring1, TenantNotificationKind.PlanRenewalFailed,
                     TenantNotificationKind.RefundApproved, TenantNotificationKind.RefundRejected, TenantNotificationKind.RefundExpired
                 })
            Assert.Contains(needed, kinds);

        // Nothing security-sensitive is ever pushed to WhatsApp.
        Assert.DoesNotContain(TenantNotificationKind.AccountLocked, kinds);
    }

    [Fact]
    public async Task Seeding_creates_one_pending_template_per_notice_and_is_repeatable()
    {
        await SeedAsync();
        await SeedAsync();

        var all = await _db.PlatformMessageTemplates.ToListAsync();
        Assert.Equal(PlatformTemplateCatalog.All.Count, all.Count);
        Assert.All(all, t =>
        {
            Assert.Equal(WhatsAppTemplateStatus.Pending, t.WhatsAppTemplateStatus);
            Assert.Equal(TemplateCategory.Utility, t.Category);
            Assert.True(t.IsActive);
        });
    }

    [Fact]
    public async Task A_restart_never_overwrites_what_the_admin_changed()
    {
        await SeedAsync();
        var plan = await TemplateAsync(TenantNotificationKind.PlanExpiring7);
        plan.BodyText = "Hello {{TenantName}}, my own wording here. {{Message}} Thanks for being with us.";
        plan.IsActive = false;
        await _db.SaveChangesAsync();

        await SeedAsync();

        var after = await TemplateAsync(TenantNotificationKind.PlanExpiring7);
        Assert.Contains("my own wording", after.BodyText);
        Assert.False(after.IsActive);
    }

    // ── Sending a notice ─────────────────────────────────────────────────────────────────

    private async Task<PlatformNoticeResolution> ResolveAsync(TenantNotificationKind kind) =>
        await new PlatformNoticeTemplates(_db, _storage).ResolveAsync(kind, "Acme Traders", "Plan ends soon", "Your plan ends on 10 Oct.\nRenews for $99.");

    [Fact]
    public async Task An_approved_template_is_filled_with_the_tenant_and_the_message()
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.PlanExpiring7);
        t.WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        await _db.SaveChangesAsync();

        var resolution = await ResolveAsync(TenantNotificationKind.PlanExpiring7);

        Assert.NotNull(resolution.Message);
        Assert.Equal("tenant_alert_plan_expiring_7", resolution.Message!.TemplateName);
        // First-occurrence order of the tokens in the body, with the line break folded: Meta refuses a parameter holding one.
        Assert.Equal(new[] { "Acme Traders", "Your plan ends on 10 Oct. Renews for $99." }, resolution.Message.Parameters);
        Assert.Null(resolution.Message.MediaUrl);
    }

    [Theory]
    [InlineData(WhatsAppTemplateStatus.Pending)]
    [InlineData(WhatsAppTemplateStatus.Rejected)]
    public async Task A_template_meta_has_not_approved_is_skipped_with_the_reason(WhatsAppTemplateStatus status)
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.QuotaExhausted);
        t.WhatsAppTemplateStatus = status;
        await _db.SaveChangesAsync();

        var resolution = await ResolveAsync(TenantNotificationKind.QuotaExhausted);

        Assert.Null(resolution.Message);
        Assert.Contains(status.ToString(), resolution.SkipNote);
    }

    [Fact]
    public async Task A_switched_off_or_missing_template_sends_nothing()
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.QuotaLow5);
        t.WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        t.IsActive = false;
        await _db.SaveChangesAsync();

        Assert.Contains("switched off", (await ResolveAsync(TenantNotificationKind.QuotaLow5)).SkipNote);
        Assert.Contains("no WhatsApp template", (await ResolveAsync(TenantNotificationKind.JobCompleted)).SkipNote);
    }

    [Fact]
    public async Task The_image_is_attached_only_to_a_template_meta_holds_with_an_image_header()
    {
        await SeedAsync();
        var asset = new PlatformMediaAsset { FileName = "hero.png", ContentType = "image/png", SizeBytes = 10, StorageProvider = "Local", StorageKey = "hero.png", Url = "/media/hero.png", Checksum = "abc" };
        _db.PlatformMediaAssets.Add(asset);
        var t = await TemplateAsync(TenantNotificationKind.CreditsAdded);
        t.WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        t.HeaderMediaAssetId = asset.Id;
        t.HeaderOnMeta = false;
        await _db.SaveChangesAsync();

        Assert.Null((await ResolveAsync(TenantNotificationKind.CreditsAdded)).Message!.MediaUrl);

        t.HeaderOnMeta = true;
        await _db.SaveChangesAsync();
        Assert.Equal("https://cdn.example.test/hero.png", (await ResolveAsync(TenantNotificationKind.CreditsAdded)).Message!.MediaUrl);
    }

    [Fact]
    public async Task The_notifier_sends_the_notices_own_template_and_says_why_when_it_cannot()
    {
        await SeedAsync();
        var tenant = new Tenant { Name = "Acme", Slug = "acme", Status = TenantStatus.Active, BillingAlertEmail = "b@acme.test", BillingAlertPhoneE164 = "+919876543210", BillingAlertWhatsAppEnabled = true };
        _db.Tenants.Add(tenant);
        await _db.SaveChangesAsync();

        var notifier = new TenantNotifier(
            _db, null!, new FakeEmail(), _sender, new FakeNotificationBroadcaster(), new FixedOptions<BillingAlertOptions>(new()),
            NullLogger<TenantNotifier>.Instance, new PlatformNoticeTemplates(_db, _storage));

        // Still Pending: nothing goes, and the notification records why.
        await notifier.NotifyAsync(new TenantNotificationRequest(tenant.Id, TenantNotificationKind.PlanExpiring1, null, "e1", "Plan ends tomorrow", "It ends tomorrow.", AlsoWhatsApp: true));
        Assert.Empty(_sender.Sent);
        var first = await _db.TenantNotifications.IgnoreQueryFilters().SingleAsync(n => n.EpisodeKey == "e1");
        Assert.Equal(DeliveryStatus.Skipped, first.WhatsAppStatus);
        Assert.Contains("Pending", first.DeliveryNote);

        var t = await TemplateAsync(TenantNotificationKind.PlanExpiring1);
        t.WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        await _db.SaveChangesAsync();

        await notifier.NotifyAsync(new TenantNotificationRequest(tenant.Id, TenantNotificationKind.PlanExpiring1, null, "e2", "Plan ends tomorrow", "It ends tomorrow.", AlsoWhatsApp: true));
        Assert.Single(_sender.Sent);
        Assert.Equal("tenant_alert_plan_expiring_1", _sender.Templates.Single().Template);
        Assert.Equal(DeliveryStatus.Sent, (await _db.TenantNotifications.IgnoreQueryFilters().SingleAsync(n => n.EpisodeKey == "e2")).WhatsAppStatus);
    }

    // ── A booking notice: the support phone, and plain text when the template is not available ──

    private async Task<(TenantNotifier Notifier, Tenant Tenant)> BookingSetupAsync(string? supportPhone = "+91 98765 43210", bool whatsApp = true)
    {
        await SeedAsync();
        var tenant = new Tenant
        {
            Name = "Acme", Slug = "acme", Status = TenantStatus.Active, BillingAlertEmail = "b@acme.test", BillingAlertPhoneE164 = "+919000000000",
            BillingAlertWhatsAppEnabled = whatsApp, SupportPhone = supportPhone
        };
        _db.Tenants.Add(tenant);
        await _db.SaveChangesAsync();
        var notifier = new TenantNotifier(
            _db, null!, new FakeEmail(), _sender, new FakeNotificationBroadcaster(), new FixedOptions<BillingAlertOptions>(new()),
            NullLogger<TenantNotifier>.Instance, new PlatformNoticeTemplates(_db, _storage));
        return (notifier, tenant);
    }

    private static TenantNotificationRequest Booking(Guid tenantId, string episode = "b1", bool support = true, bool plainText = true) => new(
        tenantId, TenantNotificationKind.NextStepBooked, null, episode, "A customer booked a demo", "Asha (+919000000001): Demo Mon 2 Nov 4 PM IST.",
        AlsoWhatsApp: true, ToSupportPhone: support, PlainTextFallback: plainText);

    private Task<WhatsAppSalesAutomation.Domain.Entities.Billing.TenantNotification> NoticeAsync(string episode) =>
        _db.TenantNotifications.IgnoreQueryFilters().SingleAsync(n => n.EpisodeKey == episode);

    [Fact]
    public async Task A_booking_notice_goes_as_plain_text_to_the_support_phone_when_its_template_is_not_approved_yet()
    {
        var (notifier, tenant) = await BookingSetupAsync();

        await notifier.NotifyAsync(Booking(tenant.Id));

        // The template is still Pending, so the same words go as a plain message - to the support phone, normalized, not the billing alert number.
        Assert.Empty(_sender.Sent);
        var text = Assert.Single(_sender.Texts);
        Assert.Equal("+919876543210", text.To);
        Assert.Contains("A customer booked a demo", text.Text);
        Assert.Contains("Asha (+919000000001): Demo Mon 2 Nov 4 PM IST.", text.Text);
        var notice = await NoticeAsync("b1");
        Assert.Equal(DeliveryStatus.Sent, notice.WhatsAppStatus);
        Assert.Contains("plain text", notice.DeliveryNote);
    }

    [Fact]
    public async Task Once_the_template_is_approved_the_template_is_sent_and_no_plain_text()
    {
        var (notifier, tenant) = await BookingSetupAsync();
        (await TemplateAsync(TenantNotificationKind.NextStepBooked)).WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        await _db.SaveChangesAsync();

        await notifier.NotifyAsync(Booking(tenant.Id));

        Assert.Empty(_sender.Texts);
        Assert.Equal("+919876543210", Assert.Single(_sender.Sent).To);
        Assert.Equal("tenant_alert_next_step_booked", _sender.Templates.Single().Template);
    }

    [Fact]
    public async Task A_notice_that_does_not_allow_plain_text_is_still_skipped_when_its_template_is_missing()
    {
        var (notifier, tenant) = await BookingSetupAsync();

        await notifier.NotifyAsync(Booking(tenant.Id, plainText: false));

        Assert.Empty(_sender.Texts);
        Assert.Empty(_sender.Sent);
        Assert.Equal(DeliveryStatus.Skipped, (await NoticeAsync("b1")).WhatsAppStatus);
    }

    [Fact]
    public async Task A_plain_text_that_whatsapp_refuses_is_recorded_as_failed_with_the_reason()
    {
        var (notifier, tenant) = await BookingSetupAsync();
        _sender.TextFails = true; // the person has not messaged the platform number in the last 24 hours

        await notifier.NotifyAsync(Booking(tenant.Id));

        var notice = await NoticeAsync("b1");
        Assert.Equal(DeliveryStatus.Failed, notice.WhatsAppStatus);
        Assert.Contains("131047", notice.DeliveryNote);
        // The in-app notice exists whatever happened on WhatsApp.
        Assert.NotNull(notice);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a number")]
    public async Task Without_a_usable_support_phone_the_billing_alert_number_is_used(string? supportPhone)
    {
        var (notifier, tenant) = await BookingSetupAsync(supportPhone);

        await notifier.NotifyAsync(Booking(tenant.Id));

        Assert.Equal("+919000000000", Assert.Single(_sender.Texts).To);
    }

    [Fact]
    public async Task The_support_phone_is_used_only_by_a_notice_that_asks_for_it()
    {
        var (notifier, tenant) = await BookingSetupAsync();

        await notifier.NotifyAsync(Booking(tenant.Id, support: false));

        Assert.Equal("+919000000000", Assert.Single(_sender.Texts).To);
    }

    [Fact]
    public async Task A_tenant_that_switched_whatsapp_alerts_off_is_not_sent_plain_text_either()
    {
        var (notifier, tenant) = await BookingSetupAsync(whatsApp: false);

        await notifier.NotifyAsync(Booking(tenant.Id));

        Assert.Empty(_sender.Texts);
        Assert.Empty(_sender.Sent);
        Assert.Equal(DeliveryStatus.Skipped, (await NoticeAsync("b1")).WhatsAppStatus);
    }

    // ── Editing, restoring and syncing ───────────────────────────────────────────────────

    [Fact]
    public async Task Rewording_an_approved_template_sends_it_back_to_review_but_a_switch_does_not()
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.RefundApproved);
        t.WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        await _db.SaveChangesAsync();

        await Templates().UpdateAsync(t.Id, Edit(t, active: false));
        Assert.Equal(WhatsAppTemplateStatus.Approved, (await TemplateAsync(TenantNotificationKind.RefundApproved)).WhatsAppTemplateStatus);

        var dto = await Templates().UpdateAsync(t.Id, Edit(t, body: "Hi {{TenantName}}, a different sentence about your refund. {{Message}} Goodbye for now."));
        Assert.Equal("Pending", dto.Status);
    }

    [Theory]
    [InlineData("Hi {{Frist}}, hello there. {{Message}} Bye.")]
    [InlineData("{{TenantName}} your plan ends. {{Message}} Bye.")]
    [InlineData("Hi {{TenantName}}, your plan ends. {{Message}}")]
    public async Task A_body_with_an_unknown_placeholder_or_a_variable_at_either_end_is_refused(string body)
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.RefundApproved);

        await Assert.ThrowsAsync<ValidationException>(() => Templates().UpdateAsync(t.Id, Edit(t, body: body)));
    }

    [Fact]
    public async Task Restoring_the_default_puts_the_seeded_wording_back()
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.QuotaLow20);
        var original = t.BodyText;
        t.BodyText = "Hi {{TenantName}}, edited text that is long enough. {{Message}} End.";
        t.WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        await _db.SaveChangesAsync();

        var dto = await Templates().RestoreDefaultAsync(t.Id);

        Assert.Equal(original, dto.BodyText);
        Assert.Equal("Pending", dto.Status);
    }

    [Fact]
    public async Task Syncing_creates_the_templates_on_meta_then_adopts_the_review_status()
    {
        await SeedAsync();
        _admin.Statuses["tenant_alert_plan_expiring_7"] = "APPROVED";

        var result = await Templates().SyncAsync();

        Assert.True(result.Configured);
        Assert.Equal(PlatformTemplateCatalog.All.Count, result.Created);
        Assert.Empty(result.Failures);
        // Every create carried the Meta-positional body and an example for each variable.
        var plan = _admin.Created.Single(s => s.Name == "tenant_alert_plan_expiring_7");
        Assert.Contains("{{1}}", plan.MetaBodyText);
        Assert.Contains("{{2}}", plan.MetaBodyText);
        Assert.DoesNotContain("TenantName", plan.MetaBodyText);
        Assert.Equal(new[] { "Acme Traders", "Your Growth plan ends on 10 Oct 2026 and renews for USD 99.00." }, plan.ExampleValues);
        Assert.Equal("Utility", plan.Category);

        var after = await TemplateAsync(TenantNotificationKind.PlanExpiring7);
        Assert.NotNull(after.MetaTemplateId);
        Assert.Equal(WhatsAppTemplateStatus.Approved, after.WhatsAppTemplateStatus);
        Assert.Equal(WhatsAppTemplateStatus.Pending, (await TemplateAsync(TenantNotificationKind.QuotaLow5)).WhatsAppTemplateStatus);

        // A second pass has nothing left to push.
        _admin.Created.Clear();
        Assert.Equal(0, (await Templates().SyncAsync()).Created);
        Assert.Empty(_admin.Created);
    }

    [Fact]
    public async Task An_edit_after_the_first_push_is_sent_as_an_update_and_a_rejection_makes_it_unsendable()
    {
        await SeedAsync();
        await Templates().SyncAsync();
        var t = await TemplateAsync(TenantNotificationKind.QuotaExhausted);
        await Templates().UpdateAsync(t.Id, Edit(t, body: "Hi {{TenantName}}, new wording that is long enough. {{Message}} Thank you."));
        _admin.Statuses["tenant_alert_quota_exhausted"] = "REJECTED";

        var result = await Templates().SyncAsync();

        Assert.Equal(1, result.Updated);
        Assert.Single(_admin.Updated);
        Assert.Equal(WhatsAppTemplateStatus.Rejected, (await TemplateAsync(TenantNotificationKind.QuotaExhausted)).WhatsAppTemplateStatus);
    }

    [Fact]
    public async Task A_switched_off_template_is_left_out_of_the_bulk_push_and_a_failure_is_reported_not_thrown()
    {
        await SeedAsync();
        var off = await TemplateAsync(TenantNotificationKind.RefundExpired);
        off.IsActive = false;
        await _db.SaveChangesAsync();
        _admin.FailFor = "tenant_alert_refund_rejected";

        var result = await Templates().SyncAsync();

        Assert.DoesNotContain(_admin.Created, s => s.Name == "tenant_alert_refund_expired");
        Assert.Single(result.Failures);
        Assert.Contains("tenant_alert_refund_rejected", result.Failures[0]);
    }

    [Fact]
    public async Task Without_the_platform_number_nothing_is_attempted()
    {
        await SeedAsync();
        _admin.Configured = false;

        var result = await Templates().SyncAsync();

        Assert.False(result.Configured);
        Assert.Empty(_admin.Created);
        Assert.Null((await TemplateAsync(TenantNotificationKind.QuotaLow5)).MetaTemplateId);
    }

    [Fact]
    public async Task A_template_meta_no_longer_has_is_created_again_instead_of_keeping_its_old_id_and_status()
    {
        // Pushed and approved on the old WhatsApp Business Account ...
        await SeedAsync();
        _admin.Statuses["tenant_alert_quota_low_20"] = "APPROVED";
        await Templates().SyncAsync();
        var before = await TemplateAsync(TenantNotificationKind.QuotaLow20);
        Assert.Equal(WhatsAppTemplateStatus.Approved, before.WhatsAppTemplateStatus);
        var oldId = before.MetaTemplateId;

        // ... then the platform number is moved to a new account that has none of them.
        _admin.SwitchAccount();
        _admin.Statuses.Clear();
        _admin.Created.Clear();

        var one = await Templates().SyncOneAsync(before.Id);

        Assert.Equal("tenant_alert_quota_low_20", _admin.Created.Single().Name);
        Assert.NotEqual(oldId, one.MetaTemplateId);
        Assert.Equal("Pending", one.Status);

        // The bulk run picks up every other active template the same way.
        _admin.Created.Clear();
        var all = await Templates().SyncAsync();
        Assert.Equal(PlatformTemplateCatalog.All.Count - 1, all.Created);
        Assert.Equal(PlatformTemplateCatalog.All.Count - 1, all.MissingOnMeta);
        Assert.Empty(all.Failures);
    }

    [Fact]
    public async Task An_edited_template_stays_in_review_when_the_status_cannot_be_read_back()
    {
        await SeedAsync();
        _admin.Statuses["tenant_alert_quota_exhausted"] = "APPROVED";
        await Templates().SyncAsync();
        var t = await TemplateAsync(TenantNotificationKind.QuotaExhausted);
        await Templates().UpdateAsync(t.Id, Edit(t, body: "Hi {{TenantName}}, new wording that is long enough. {{Message}} Thank you."));
        _admin.ListError = "Meta is down.";
        _admin.ListReadsBeforeError = 1;

        var result = await Templates().SyncAsync();

        Assert.Equal(1, result.Updated);
        Assert.Contains("Meta is down.", Assert.Single(result.Failures));
        Assert.Equal(WhatsAppTemplateStatus.Pending, (await TemplateAsync(TenantNotificationKind.QuotaExhausted)).WhatsAppTemplateStatus);
    }

    [Fact]
    public async Task A_switched_off_template_missing_on_meta_is_reset_but_not_counted_as_sent_again()
    {
        await SeedAsync();
        await Templates().SyncAsync();
        var off = await TemplateAsync(TenantNotificationKind.RefundExpired);
        off.IsActive = false;
        await _db.SaveChangesAsync();
        _admin.SwitchAccount();

        var result = await Templates().SyncAsync();

        Assert.Equal(result.Created, result.MissingOnMeta);
        Assert.Null((await TemplateAsync(TenantNotificationKind.RefundExpired)).MetaTemplateId);
    }

    [Fact]
    public async Task A_rejection_shows_metas_reason_with_a_fix_and_clears_once_approved()
    {
        await SeedAsync();
        _admin.Statuses["tenant_alert_whatsapp_disconnected"] = "REJECTED";
        _admin.RejectedReasons["tenant_alert_whatsapp_disconnected"] = "TAG_CONTENT_MISMATCH";

        await Templates().SyncAsync();

        var dto = (await Templates().GetAllAsync()).Single(t => t.WhatsAppTemplateName == "tenant_alert_whatsapp_disconnected");
        Assert.Equal("Rejected", dto.Status);
        Assert.Equal("TAG_CONTENT_MISMATCH", dto.RejectionReason);
        Assert.Equal("Wording does not match category or language", dto.RejectionTitle);
        Assert.Contains("English", dto.RejectionTip);

        _admin.Statuses["tenant_alert_whatsapp_disconnected"] = "APPROVED";
        _admin.RejectedReasons.Clear();
        await Templates().SyncAsync();

        dto = (await Templates().GetAllAsync()).Single(t => t.WhatsAppTemplateName == "tenant_alert_whatsapp_disconnected");
        Assert.Null(dto.RejectionReason);
        Assert.Null(dto.RejectionTip);
    }

    [Fact]
    public async Task A_rejection_without_a_code_still_explains_where_to_look()
    {
        var explained = MetaRejectionReasons.Explain("NONE");
        Assert.Equal("Rejected by Meta", explained.Title);
        Assert.Contains("WhatsApp Manager", explained.Tip);
        Assert.Equal("Format problem", MetaRejectionReasons.Explain("invalid_format").Title);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_failed_create_is_kept_on_the_template_until_a_push_succeeds()
    {
        await SeedAsync();
        _admin.FailFor = "tenant_alert_refund_rejected";
        await Templates().SyncAsync();

        Assert.Equal("Meta said no.", (await TemplateAsync(TenantNotificationKind.RefundRejected)).LastSyncError);

        _admin.FailFor = null;
        await Templates().SyncAsync();
        Assert.Null((await TemplateAsync(TenantNotificationKind.RefundRejected)).LastSyncError);
    }

    [Fact]
    public async Task A_template_list_meta_refuses_to_give_is_a_failure_not_an_empty_account()
    {
        await SeedAsync();
        await Templates().SyncAsync();
        _admin.Created.Clear();
        _admin.ListError = "Error validating access token: The session is invalid because the user logged out.";

        var result = await Templates().SyncAsync();

        Assert.Contains("user logged out", Assert.Single(result.Failures));
        Assert.Empty(_admin.Created);
        Assert.NotNull((await TemplateAsync(TenantNotificationKind.QuotaLow5)).MetaTemplateId);

        var t = await TemplateAsync(TenantNotificationKind.QuotaLow5);
        var ex = await Assert.ThrowsAsync<ConflictException>(() => Templates().SyncOneAsync(t.Id));
        Assert.Contains("user logged out", ex.Message);
    }

    [Fact]
    public async Task A_test_send_needs_an_approved_template_and_a_proper_number()
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.CreditsExpiring3);

        var notYet = await Templates().SendTestAsync(t.Id, "+919876543210");
        Assert.False(notYet.Success);
        Assert.Contains("Pending", notYet.Message);
        Assert.Empty(_sender.Sent);

        await Assert.ThrowsAsync<ValidationException>(() => Templates().SendTestAsync(t.Id, "9876543210"));

        t.WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved;
        await _db.SaveChangesAsync();
        var sent = await Templates().SendTestAsync(t.Id, "+91 98765 43210");
        Assert.True(sent.Success);
        Assert.Equal("+919876543210", _sender.Sent.Single().To);
        Assert.Equal("Acme Traders", _sender.Sent.Single().Parameters[0]);
    }

    // ── Images ───────────────────────────────────────────────────────────────────────────

    private async Task<PlatformMediaAsset> AssetAsync(string name = "hero.png", string type = "image/png", long size = 100)
    {
        var asset = new PlatformMediaAsset { FileName = name, ContentType = type, SizeBytes = size, StorageProvider = "Local", StorageKey = name, Url = "/media/" + name, Checksum = Guid.NewGuid().ToString("N") };
        _db.PlatformMediaAssets.Add(asset);
        await _db.SaveChangesAsync();
        _storage.Files[name] = new byte[] { 1, 2, 3 };
        return asset;
    }

    [Fact]
    public async Task Only_a_small_jpeg_png_or_video_can_be_a_template_header()
    {
        await SeedAsync();
        var t = await TemplateAsync(TenantNotificationKind.CreditsAdded);

        var gif = await AssetAsync("clip.gif", "image/gif");
        var huge = await AssetAsync("huge.png", "image/png", 6 * 1024 * 1024);
        var hugeVideo = await AssetAsync("huge.mp4", "video/mp4", 17 * 1024 * 1024);
        var video = await AssetAsync("clip.mp4", "video/mp4", 10 * 1024 * 1024);
        var good = await AssetAsync();

        await Assert.ThrowsAsync<ConflictException>(() => Templates().UpdateAsync(t.Id, Edit(t, header: gif.Id)));
        await Assert.ThrowsAsync<ConflictException>(() => Templates().UpdateAsync(t.Id, Edit(t, header: huge.Id)));
        await Assert.ThrowsAsync<ConflictException>(() => Templates().UpdateAsync(t.Id, Edit(t, header: hugeVideo.Id)));

        var withVideo = await Templates().UpdateAsync(t.Id, Edit(t, header: video.Id));
        Assert.Equal(video.Id, withVideo.HeaderMediaAssetId);

        var dto = await Templates().UpdateAsync(t.Id, Edit(t, header: good.Id));
        Assert.Equal(good.Id, dto.HeaderMediaAssetId);
        Assert.Equal("hero.png", dto.HeaderFileName);
        Assert.Equal("https://cdn.example.test/hero.png", dto.HeaderUrl);
    }

    [Fact]
    public async Task The_first_push_sends_the_image_to_meta_and_fixes_the_header_there()
    {
        await SeedAsync();
        var good = await AssetAsync();
        var t = await TemplateAsync(TenantNotificationKind.CreditsAdded);
        await Templates().UpdateAsync(t.Id, Edit(t, header: good.Id));

        await Templates().SyncAsync();

        Assert.NotNull(_admin.Created.Single(s => s.Name == "tenant_alert_credits_added").HeaderImage);
        Assert.True((await TemplateAsync(TenantNotificationKind.CreditsAdded)).HeaderOnMeta);

        // Swapping the image is fine; removing it is not - Meta fixed the header at creation.
        var other = await AssetAsync("other.png");
        var t2 = await TemplateAsync(TenantNotificationKind.CreditsAdded);
        await Templates().UpdateAsync(t2.Id, Edit(t2, header: other.Id));
        await Assert.ThrowsAsync<ConflictException>(() => Templates().UpdateAsync(t2.Id, Edit(t2, removeHeader: true)));
    }

    [Fact]
    public async Task An_image_a_template_shows_cannot_be_deleted()
    {
        await SeedAsync();
        var good = await AssetAsync();
        var t = await TemplateAsync(TenantNotificationKind.CreditsAdded);
        await Templates().UpdateAsync(t.Id, Edit(t, header: good.Id));
        var media = new PlatformMediaService(_db, _storage, new FixedOptions<MediaOptions>(new() { MaxSizeBytes = 1000, AllowedContentTypes = new[] { "image/png" } }));

        var ex = await Assert.ThrowsAsync<ConflictException>(() => media.DeleteAsync(good.Id));
        Assert.Contains(t.Name, ex.Message);

        await Templates().UpdateAsync(t.Id, Edit(t, removeHeader: true));
        await media.DeleteAsync(good.Id);
        Assert.Empty(await _db.PlatformMediaAssets.ToListAsync());
    }

    [Fact]
    public async Task The_media_library_checks_type_and_size_and_stores_identical_bytes_once()
    {
        var media = new PlatformMediaService(_db, _storage, new FixedOptions<MediaOptions>(new() { MaxSizeBytes = 10, AllowedContentTypes = new[] { "image/png" } }));

        await Assert.ThrowsAsync<ValidationException>(() => media.UploadAsync(new MemoryStream(new byte[5]), "a.gif", "image/gif", 5, null));
        await Assert.ThrowsAsync<ValidationException>(() => media.UploadAsync(new MemoryStream(new byte[50]), "a.png", "image/png", 50, null));
        await Assert.ThrowsAsync<ValidationException>(() => media.UploadAsync(new MemoryStream(), "a.png", "image/png", 0, null));

        var first = await media.UploadAsync(new MemoryStream(new byte[] { 1, 2, 3 }), "a.png", "image/png", 3, Guid.NewGuid());
        var again = await media.UploadAsync(new MemoryStream(new byte[] { 1, 2, 3 }), "copy.png", "image/png", 3, null);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(1, _storage.Uploads);
        Assert.Single(await media.GetAllAsync(null));
        Assert.Single(await media.GetAllAsync("a.p"));
        Assert.Empty(await media.GetAllAsync("zzz"));

        var replaced = await media.ReplaceAsync(first.Id, new MemoryStream(new byte[] { 9, 9 }), "b.png", "image/png", 2);
        Assert.Equal(first.Id, replaced.Id);
        Assert.Equal("b.png", replaced.FileName);
    }

    // ── The number's settings ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Saving_the_number_stores_it_masks_the_token_and_keeps_it_when_not_resent()
    {
        var store = new MemoryStore();
        var service = new PlatformWhatsAppSettingsService(store, new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        Assert.False((await service.GetAsync()).IsConfigured);

        var saved = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "123456789012345", "987654321098765", "EAAB-secret-token-9876", "v19.0", ""), null);

        Assert.True(saved.IsConfigured);
        Assert.True(saved.CanManageTemplates);
        Assert.Equal("••••9876", saved.AccessTokenHint);
        Assert.Equal("EAAB-secret-token-9876", store.Rows[PlatformWhatsAppSettingsService.AccessTokenKey]);
        Assert.Equal(PlatformWhatsAppSettingsService.DefaultApiBaseUrl, saved.ApiBaseUrl);

        var kept = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "123456789012345", "987654321098765", null, "v20.0", ""), null);
        Assert.Equal("EAAB-secret-token-9876", store.Rows[PlatformWhatsAppSettingsService.AccessTokenKey]);
        Assert.Equal("v20.0", kept.ApiVersion);

        var paused = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(false, "123456789012345", "987654321098765", null, "v20.0", ""), null);
        Assert.False(paused.IsConfigured);
        Assert.True(paused.HasAccessToken);
    }

    [Fact]
    public async Task Frontend_and_backend_urls_are_saved_for_the_platform_without_a_trailing_slash_and_kept_when_not_resent()
    {
        var store = new MemoryStore();
        var service = new PlatformWhatsAppSettingsService(store, new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        var saved = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(false, "", "", null, "v19.0", "",
            FrontendUrl: " https://login.aisaarthi.in/ ", BackendUrl: "https://api.aisaarthi.in/"), null);
        Assert.Equal("https://login.aisaarthi.in", saved.FrontendUrl);
        Assert.Equal("https://api.aisaarthi.in", saved.BackendUrl);
        Assert.Equal("https://login.aisaarthi.in", store.Rows[PlatformWhatsAppSettingsService.FrontendUrlKey]);
        Assert.Equal("https://api.aisaarthi.in", store.Rows[PlatformWhatsAppSettingsService.BackendUrlKey]);

        var kept = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(false, "", "", null, "v19.0", ""), null);
        Assert.Equal("https://api.aisaarthi.in", kept.BackendUrl);

        var cleared = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(false, "", "", null, "v19.0", "", BackendUrl: ""), null);
        Assert.Equal(string.Empty, cleared.BackendUrl);
        Assert.Equal("https://login.aisaarthi.in", cleared.FrontendUrl);
    }

    [Theory]
    [InlineData("http://api.aisaarthi.in")]
    [InlineData("api.aisaarthi.in")]
    [InlineData("https://api.aisaarthi.in/api/v1")]
    [InlineData("https://api.aisaarthi.in/?x=1")]
    public async Task A_frontend_or_backend_url_that_is_not_a_plain_https_site_address_is_refused(string url)
    {
        var service = new PlatformWhatsAppSettingsService(new MemoryStore(), new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        await Assert.ThrowsAsync<ValidationException>(() => service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(false, "", "", null, "v19.0", "", BackendUrl: url), null));
        await Assert.ThrowsAsync<ValidationException>(() => service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(false, "", "", null, "v19.0", "", FrontendUrl: url), null));
    }

    [Fact]
    public async Task Test_and_live_numbers_are_kept_apart_and_switching_never_changes_either()
    {
        var store = new MemoryStore();
        var service = new PlatformWhatsAppSettingsService(store, new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "111111111", "", "TEST-token-1111", "v19.0", "", Mode: "test"), null);
        var both = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "222222222", "", "LIVE-token-2222", "v19.0", "", Mode: "live"), null);

        // Saving Live did not move the platform off Test, and Test is untouched.
        Assert.Equal("test", both.ActiveMode);
        Assert.Equal("111111111", both.PhoneNumberId);
        Assert.Equal("TEST-token-1111", store.Rows[PlatformWhatsAppSettingsService.AccessTokenKey]);
        Assert.Equal("111111111", both.Test!.PhoneNumberId);
        Assert.Equal("222222222", both.Live!.PhoneNumberId);
        Assert.True(both.Live.IsSaved);

        var live = await service.SetActiveModeAsync("live", null);
        Assert.Equal("live", live.ActiveMode);
        Assert.Equal("222222222", store.Rows[PlatformWhatsAppSettingsService.PhoneNumberIdKey]);
        Assert.Equal("LIVE-token-2222", store.Rows[PlatformWhatsAppSettingsService.AccessTokenKey]);

        // Editing Test while Live is active leaves what the platform sends from alone.
        await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "333333333", "", null, "v19.0", "", Mode: "test"), null);
        Assert.Equal("222222222", store.Rows[PlatformWhatsAppSettingsService.PhoneNumberIdKey]);

        var back = await service.SetActiveModeAsync("test", null);
        Assert.Equal("333333333", back.PhoneNumberId);
        Assert.Equal("TEST-token-1111", store.Rows[PlatformWhatsAppSettingsService.AccessTokenKey]);
        Assert.Equal("222222222", store.Rows[PlatformWhatsAppModes.SlotKey("live", "PhoneNumberId")]);
        Assert.Equal("LIVE-token-2222", store.Rows[PlatformWhatsAppModes.SlotKey("live", "AccessToken")]);
    }

    [Fact]
    public async Task A_number_saved_before_test_and_live_existed_keeps_working_as_the_test_number()
    {
        var store = new MemoryStore();
        store.Rows[PlatformWhatsAppSettingsService.PhoneNumberIdKey] = "444444444";
        store.Rows[PlatformWhatsAppSettingsService.AccessTokenKey] = "OLD-token-4444";
        var service = new PlatformWhatsAppSettingsService(store, new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        var before = await service.GetAsync();
        Assert.True(before.IsConfigured);
        Assert.Equal("test", before.ActiveMode);
        Assert.True(before.Test!.IsSaved);
        Assert.False(before.Live!.IsSaved);

        // Saving the Live number moves the old one into the Test slot and loses nothing.
        await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "555555555", "", "LIVE-token-5555", "v19.0", "", Mode: "live"), null);
        Assert.Equal("444444444", store.Rows[PlatformWhatsAppModes.SlotKey("test", "PhoneNumberId")]);
        Assert.Equal("OLD-token-4444", store.Rows[PlatformWhatsAppModes.SlotKey("test", "AccessToken")]);
        Assert.Equal("444444444", store.Rows[PlatformWhatsAppSettingsService.PhoneNumberIdKey]);
    }

    [Fact]
    public async Task Test_and_live_meta_apps_are_kept_apart_and_the_flat_app_follows_the_active_mode()
    {
        var store = new MemoryStore();
        var service = new PlatformWhatsAppSettingsService(store, new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(
            true, "111111111", "", "TEST-token-1111", "v19.0", "", Mode: "test",
            MetaAppId: "1000001", MetaAppSecret: "test-app-secret", EmbeddedSignupConfigId: "5000001", WebhookVerifyToken: "test-verify"), null);
        var both = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(
            true, "222222222", "", "LIVE-token-2222", "v19.0", "", Mode: "live",
            MetaAppId: "2000002", MetaAppSecret: "live-app-secret", EmbeddedSignupConfigId: "5000002", WebhookVerifyToken: "live-verify"), null);

        // Saving Live changes only the Live app; the app everything reads still follows Test.
        Assert.Equal("1000001", store.Rows["WhatsApp:AppId"]);
        Assert.Equal("test-app-secret", store.Rows["WhatsApp:AppSecret"]);
        Assert.Equal("test-verify", store.Rows["WhatsApp:WebhookVerifyToken"]);
        Assert.Equal("5000001", store.Rows["WhatsApp:EmbeddedSignupConfigId"]);
        Assert.Equal("1000001", both.Test!.MetaAppId);
        Assert.Equal("2000002", both.Live!.MetaAppId);
        Assert.True(both.Test.IsMetaAppSaved);
        Assert.True(both.Live.IsMetaAppSaved);
        Assert.Equal("••••cret", both.Live.MetaAppSecretHint);

        // Switching to Live moves the flat app to the Live app without touching either saved app.
        await service.SetActiveModeAsync("live", null);
        Assert.Equal("2000002", store.Rows["WhatsApp:AppId"]);
        Assert.Equal("live-app-secret", store.Rows["WhatsApp:AppSecret"]);
        Assert.Equal("live-verify", store.Rows["WhatsApp:WebhookVerifyToken"]);
        Assert.Equal("1000001", store.Rows["WhatsApp:Test:AppId"]);
        Assert.Equal("test-app-secret", store.Rows["WhatsApp:Test:AppSecret"]);

        // A blank secret keeps the saved one; an empty string clears only that mode's.
        var kept = await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "111111111", "", null, "v19.0", "", Mode: "test", MetaAppId: "1000009"), null);
        Assert.Equal("test-app-secret", store.Rows["WhatsApp:Test:AppSecret"]);
        Assert.Equal("1000009", kept.Test!.MetaAppId);
        Assert.Equal("2000002", store.Rows["WhatsApp:AppId"]);
        await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "111111111", "", null, "v19.0", "", Mode: "test", MetaAppSecret: ""), null);
        Assert.Equal("", store.Rows["WhatsApp:Test:AppSecret"]);
        Assert.Equal("live-app-secret", store.Rows["WhatsApp:Live:AppSecret"]);
    }

    [Fact]
    public async Task A_meta_app_saved_before_the_split_keeps_working_as_the_test_app()
    {
        var store = new MemoryStore();
        store.Rows["WhatsApp:AppId"] = "3000003";
        store.Rows["WhatsApp:AppSecret"] = "old-app-secret";
        store.Rows["WhatsApp:EmbeddedSignupConfigId"] = "7000003";
        store.Rows["WhatsApp:WebhookVerifyToken"] = "old-verify";
        var service = new PlatformWhatsAppSettingsService(store, new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        var before = await service.GetAsync();
        Assert.True(before.Test!.IsMetaAppSaved);
        Assert.Equal("3000003", before.Test.MetaAppId);
        Assert.True(before.Test.HasWebhookVerifyToken);
        Assert.False(before.Live!.IsMetaAppSaved);

        // Saving the Live app moves the old one into the Test slot first, so nothing is lost.
        await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(
            false, "", "", null, "v19.0", "", Mode: "live", MetaAppId: "4000004", MetaAppSecret: "live-app-secret", EmbeddedSignupConfigId: "8000004"), null);
        Assert.Equal("3000003", store.Rows["WhatsApp:Test:AppId"]);
        Assert.Equal("old-app-secret", store.Rows["WhatsApp:Test:AppSecret"]);
        Assert.Equal("old-verify", store.Rows["WhatsApp:Test:WebhookVerifyToken"]);
        Assert.Equal("3000003", store.Rows["WhatsApp:AppId"]);
    }

    [Theory]
    [InlineData("not-a-number", null)]
    [InlineData(null, "abc")]
    public async Task A_meta_app_id_or_config_id_that_cannot_be_right_is_refused(string? appId, string? configId)
    {
        var service = new PlatformWhatsAppSettingsService(new MemoryStore(), new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        await Assert.ThrowsAsync<ValidationException>(() => service.UpdateAsync(
            new UpdatePlatformWhatsAppSettingsRequest(false, "", "", null, "v19.0", "", MetaAppId: appId, EmbeddedSignupConfigId: configId), null));
    }

    [Fact]
    public async Task Switching_to_a_mode_with_no_saved_number_is_refused()
    {
        var service = new PlatformWhatsAppSettingsService(new MemoryStore(), new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);
        await service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(true, "111111111", "", "TEST-token-1111", "v19.0", ""), null);

        await Assert.ThrowsAsync<ValidationException>(() => service.SetActiveModeAsync("live", null));
    }

    [Theory]
    [InlineData(true, "", "", null)]
    [InlineData(true, "123456789012345", "", "")]
    [InlineData(false, "+919876543210", "", "tok")]
    [InlineData(false, "123456789012345", "not-a-number", "tok")]
    public async Task A_number_that_cannot_work_is_refused(bool enabled, string phoneId, string waba, string? token)
    {
        var service = new PlatformWhatsAppSettingsService(new MemoryStore(), new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        await Assert.ThrowsAsync<ValidationException>(() =>
            service.UpdateAsync(new UpdatePlatformWhatsAppSettingsRequest(enabled, phoneId, waba, token, "v19.0", ""), null));
    }

    [Fact]
    public async Task The_connection_test_sends_metas_sample_template_and_explains_an_unconfigured_number()
    {
        var service = new PlatformWhatsAppSettingsService(new MemoryStore(), new UpdatePlatformWhatsAppSettingsRequestValidator(), _sender);

        var ok = await service.SendTestAsync("+919876543210");
        Assert.True(ok.Success);
        Assert.Equal("hello_world", _sender.Templates.Single().Template);

        _sender.Configured = false;
        var skipped = await service.SendTestAsync("+919876543210");
        Assert.False(skipped.Success);
        Assert.Contains("isn't set up", skipped.Message);

        await Assert.ThrowsAsync<ValidationException>(() => service.SendTestAsync("12345"));
    }

    // ── Test doubles ─────────────────────────────────────────────────────────────────────

    private sealed class TestServices : IServiceProvider
    {
        private readonly ApplicationDbContext _db;
        public TestServices(ApplicationDbContext db) => _db = db;
        public object? GetService(Type serviceType) => serviceType == typeof(ApplicationDbContext) ? _db : null;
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

    /// <summary>Stands in for Meta: remembers what was created or updated, and answers the review status a test chose.</summary>
    private sealed class FakeTemplateAdmin : IPlatformWhatsAppTemplateAdmin
    {
        public bool Configured { get; set; } = true;
        public Dictionary<string, string> Statuses { get; } = new();
        public Dictionary<string, string> RejectedReasons { get; } = new();
        public string? FailFor { get; set; }
        public List<WhatsAppTemplateSubmission> Created { get; } = new();
        public List<WhatsAppTemplateSubmission> Updated { get; } = new();
        private readonly Dictionary<string, (string Id, string Language, string Category)> _remote = new();
        private int _creates; // never reset, so a re-create gets a new id even after a test clears Created

        public Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default) => Task.FromResult(Configured);

        /// <summary>Set to make reading Meta's template list fail, the way a logged-out token does.</summary>
        public string? ListError { get; set; }

        /// <summary>The platform number moved to another WhatsApp Business Account: none of the templates pushed so far are there.</summary>
        public void SwitchAccount() => _remote.Clear();

        /// <summary>Lets this many list reads succeed, then fails every later one with <see cref="ListError"/>.</summary>
        public int? ListReadsBeforeError { get; set; }

        public Task<PlatformRemoteTemplates> GetTemplatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ListError is not null && (ListReadsBeforeError is null || ListReadsBeforeError-- <= 0)
                ? PlatformRemoteTemplates.Failed(ListError)
                : new PlatformRemoteTemplates(_remote
                    .Select(r => new WhatsAppRemoteTemplate(r.Value.Id, r.Key, r.Value.Language, Statuses.GetValueOrDefault(r.Key, "PENDING"), r.Value.Category,
                        RejectedReasons.GetValueOrDefault(r.Key, "NONE")))
                    .ToList(), null));

        public Task<WhatsAppTemplateSubmitResult> CreateTemplateAsync(WhatsAppTemplateSubmission submission, CancellationToken cancellationToken = default)
        {
            if (submission.Name == FailFor)
                return Task.FromResult(new WhatsAppTemplateSubmitResult(false, null, null, "Meta said no."));

            Created.Add(submission);
            var id = $"meta-{++_creates}-{submission.Name}";
            _remote[submission.Name] = (id, submission.Language, submission.Category.ToUpperInvariant());
            return Task.FromResult(new WhatsAppTemplateSubmitResult(true, id, "PENDING", null));
        }

        public Task<WhatsAppTemplateSubmitResult> UpdateTemplateAsync(string metaTemplateId, WhatsAppTemplateSubmission submission, CancellationToken cancellationToken = default)
        {
            Updated.Add(submission);
            return Task.FromResult(new WhatsAppTemplateSubmitResult(true, metaTemplateId, null, null));
        }
    }

    private sealed class MemoryStorage : IMediaStorageService
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public int Uploads { get; private set; }

        public Task<MediaStorageResult> UploadAsync(Stream content, string fileName, string contentType, CancellationToken cancellationToken = default)
        {
            Uploads++;
            using var copy = new MemoryStream();
            content.CopyTo(copy);
            var key = $"{Guid.NewGuid():N}-{fileName}";
            Files[key] = copy.ToArray();
            return Task.FromResult(new MediaStorageResult(key, GetPublicUrl(key)));
        }

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            Files.Remove(storageKey);
            return Task.CompletedTask;
        }

        public string GetLocalPath(string storageKey) => $"/media/{storageKey}";

        public string GetPublicUrl(string storageKey) => $"https://cdn.example.test/{storageKey}";

        public bool IsPublicUrl(string url) => url.StartsWith("https://cdn.example.test");

        public Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Files.TryGetValue(storageKey, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes))
                : throw new FileNotFoundException(storageKey);
    }
}
