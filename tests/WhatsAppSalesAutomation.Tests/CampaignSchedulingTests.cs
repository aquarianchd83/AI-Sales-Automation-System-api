using System.Reflection;
using System.Text.Json;
using FluentValidation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.Campaigns;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Options;
using WhatsAppSalesAutomation.Application.Conversations;
using WhatsAppSalesAutomation.Application.Messaging;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Application.Tenancy;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>
/// Campaign scheduling end to end: the start time is a real UTC instant, the background job starts a Scheduled campaign only inside
/// the grace period, a missed one waits for the tenant, nothing starts twice, and "ready" says why a campaign cannot go.
/// Times: the campaign is created at 3:00 PM IST (09:30 UTC) for a 5:00 PM IST start (11:30 UTC).
/// </summary>
public sealed class CampaignSchedulingTests : IDisposable
{
    private static readonly DateTime Created = new(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 12, 16, 11, 30, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqliteApplicationDbContext _db;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme", Timezone = "Asia/Kolkata" };
    private readonly Clock _clock = new() { UtcNow = Created };
    private readonly FakeQuota _quota = new();
    private readonly FakeScheduler _scheduler = new();
    private readonly CampaignService _service;
    private readonly CampaignReadinessService _readiness;
    private readonly CampaignSendService _sender;
    private MessageTemplate _template = null!;

    public CampaignSchedulingTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        var ambient = new AmbientTenant(_tenant.Id);
        _db = new SqliteApplicationDbContext(options, ambient, new NoUser()) { StampTenantId = _tenant.Id };
        _db.Database.EnsureCreated();
        _db.Tenants.Add(_tenant);
        _db.SaveChanges();

        _service = new CampaignService(
            _db, _clock, null!, null!, null!, null!,
            new CreateCampaignRequestValidator(_clock), new UpdateCampaignRequestValidator(_clock), null!, null!, null!, NullLogger<CampaignService>.Instance);
        _readiness = new CampaignReadinessService(_db, ambient, _clock, _quota, _scheduler);

        var conversations = DispatchProxy.Create<IConversationService, Stub>();
        var config = DispatchProxy.Create<ITenantConfigOverrideProvider, Stub>();
        ((Stub)(object)config).Handler = (m, _) => m.Name == nameof(ITenantConfigOverrideProvider.GetMessagingOptionsAsync)
            ? Task.FromResult(new MessagingOptions())
            : throw new NotImplementedException(m.Name);
        var whatsApp = DispatchProxy.Create<IWhatsAppService, Stub>();
        _sender = new CampaignSendService(_db, whatsApp, _clock, conversations, ambient, _quota, config, new IstZone(), NullLogger<CampaignSendService>.Instance);

        _template = new MessageTemplate { Name = "welcome", WhatsAppTemplateName = "welcome", BodyText = "Hi", WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved };
        _db.MessageTemplates.Add(_template);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------

    private async Task<Campaign> SeedCampaignAsync(CampaignStatus status, DateTime? start, bool withAudience = false, MessageTemplate? template = null)
    {
        var campaign = new Campaign { Name = "Diwali", Status = status, ScheduledStartAt = start, CreatedBy = Guid.NewGuid() };
        campaign.Steps.Add(new CampaignStep { StepNumber = 0, MessageText = "Hi", MessageTemplateId = (template ?? _template).Id });
        _db.Campaigns.Add(campaign);
        if (withAudience)
        {
            var customer = new Customer { PhoneNumberE164 = "+919000000001", OptInStatus = OptInStatus.OptedIn, OptInTimestamp = Created, OptInSource = "WebForm", OptInProof = "p", OptInScope = ConsentScope.Marketing };
            _db.Customers.Add(customer);
            _db.CampaignCustomers.Add(new CampaignCustomer { CampaignId = campaign.Id, CustomerId = customer.Id });
        }

        await _db.SaveChangesAsync();
        return campaign;
    }

    private async Task JobOnAsync(string cron = "* * * * *")
    {
        _db.TenantJobSchedules.Add(new TenantJobSchedule { TenantId = _tenant.Id, JobType = TenantJobTypes.CampaignInitialSends, CronExpression = cron, IsEnabled = true });
        await _db.SaveChangesAsync();
        _scheduler.Registered.Add(TenantJobCatalog.RecurringJobId(TenantJobTypes.CampaignInitialSends, _tenant.Id));
    }

    private async Task<CampaignReadinessDto> ReadinessAsync(Campaign campaign) => (await _readiness.EvaluateAsync(new[] { campaign.Id }))[campaign.Id];

    private async Task<Campaign> ReloadAsync(Guid id)
    {
        _db.ChangeTracker.Clear();
        return await _db.Campaigns.SingleAsync(c => c.Id == id);
    }

    // ---- times ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_five_pm_ist_start_is_stored_and_sent_as_the_utc_instant_with_z()
    {
        var request = JsonSerializer.Deserialize<CreateCampaignRequest>("{\"name\":\"x\",\"scheduledStartAt\":\"2026-12-16T17:00:00+05:30\"}", Web)!;

        Assert.Equal(Start, request.ScheduledStartAt);

        var dto = new Campaign { Name = "x", ScheduledStartAt = Start, CreatedAt = Created }.ToDto(0, new Dictionary<Guid, string>());
        var json = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(dto, Web));
        Assert.Equal("2026-12-16T11:30:00Z", json.GetProperty("scheduledStartAt").GetString());
        Assert.Equal("2026-12-16T09:30:00Z", json.GetProperty("createdAt").GetString());
    }

    [Fact]
    public void A_start_time_without_a_timezone_is_refused()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CreateCampaignRequest>("{\"name\":\"x\",\"scheduledStartAt\":\"2026-12-16T17:00:00\"}", Web));
    }

    [Theory]
    [InlineData("Asia/Kolkata", 2026, 12, 16, 17, 0, 11, 30)]
    [InlineData("America/New_York", 2026, 12, 16, 17, 0, 22, 0)]
    [InlineData("America/New_York", 2026, 7, 16, 17, 0, 21, 0)]
    [InlineData("UTC", 2026, 12, 16, 17, 0, 17, 0)]
    public void A_tenants_wall_clock_time_becomes_the_right_utc_instant_in_any_timezone(
        string zone, int y, int mo, int d, int h, int mi, int expectedH, int expectedMi)
    {
        var utc = TenantLocalTime.ToUtc(new DateTime(y, mo, d, h, mi, 0), TimeZoneCatalog.Resolve(zone));

        Assert.Equal(new DateTime(y, mo, d, expectedH, expectedMi, 0, DateTimeKind.Utc), utc);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
    }

    [Fact]
    public void A_time_that_does_not_exist_because_clocks_jump_forward_moves_to_the_next_valid_minute()
    {
        // 2:30 AM on 8 Mar 2026 does not exist in New York (clocks jump 2:00 -> 3:00).
        var utc = TenantLocalTime.ToUtc(new DateTime(2026, 3, 8, 2, 30, 0), TimeZoneCatalog.Resolve("America/New_York"));

        Assert.Equal(new DateTime(2026, 3, 8, 7, 30, 0, DateTimeKind.Utc), utc);
    }

    // ---- creating and editing ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_start_time_in_the_past_is_refused_and_a_future_one_is_accepted()
    {
        var validator = new CreateCampaignRequestValidator(_clock);

        Assert.False((await validator.ValidateAsync(new CreateCampaignRequest("x", null, Created.AddMinutes(-1)))).IsValid);
        Assert.True((await validator.ValidateAsync(new CreateCampaignRequest("x", null, Start))).IsValid);
        Assert.True((await validator.ValidateAsync(new CreateCampaignRequest("x", null, null))).IsValid);
    }

    [Fact]
    public async Task Changing_the_start_time_of_a_scheduled_campaign_moves_when_it_starts()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start);
        var later = Start.AddHours(3);

        var dto = await _service.UpdateAsync(campaign.Id, new UpdateCampaignRequest("Diwali", null, later));

        Assert.Equal("Scheduled", dto.Status);
        Assert.Equal(later, dto.ScheduledStartAt);

        // At the old time nothing happens any more; at the new time it starts.
        _clock.UtcNow = Start.AddMinutes(1);
        await _sender.ProcessInitialSendsAsync();
        Assert.Equal(CampaignStatus.Scheduled, (await ReloadAsync(campaign.Id)).Status);

        _clock.UtcNow = later.AddMinutes(1);
        await _sender.ProcessInitialSendsAsync();
        Assert.Equal(CampaignStatus.Running, (await ReloadAsync(campaign.Id)).Status);
    }

    [Fact]
    public async Task Clearing_the_start_time_of_a_scheduled_campaign_returns_it_to_draft()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start);

        var dto = await _service.UpdateAsync(campaign.Id, new UpdateCampaignRequest("Diwali", null, null));

        Assert.Equal("Draft", dto.Status);
        Assert.Null(dto.ScheduledStartAt);
    }

    [Fact]
    public async Task A_new_start_time_in_the_past_is_refused_when_editing()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start);

        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.UpdateAsync(campaign.Id, new UpdateCampaignRequest("Diwali", null, Created.AddHours(-1))));
    }

    [Fact]
    public async Task Pause_resume_and_stop_work_on_a_scheduled_campaign()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start);

        Assert.Equal("Paused", (await _service.PauseAsync(campaign.Id)).Status);

        // Resumed before its time: back to Scheduled for the same instant.
        var resumed = await _service.ResumeAsync(campaign.Id);
        Assert.Equal("Scheduled", resumed.Status);
        Assert.Equal(Start, resumed.ScheduledStartAt);

        Assert.Equal("Stopped", (await _service.StopAsync(campaign.Id)).Status);

        // A stopped campaign is never started by the job.
        _clock.UtcNow = Start.AddMinutes(1);
        await _sender.ProcessInitialSendsAsync();
        Assert.Equal(CampaignStatus.Stopped, (await ReloadAsync(campaign.Id)).Status);
    }

    // ---- a. scheduled, job running --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_scheduled_campaign_with_the_job_running_is_ready_and_starts_by_itself_at_its_time()
    {
        await JobOnAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        var readiness = await ReadinessAsync(campaign);
        Assert.True(readiness.IsReady);
        Assert.Empty(readiness.Issues);
        Assert.All(readiness.Checks, c => Assert.True(c.Passed));

        // The audience is only here for the readiness check; this test is about the start, not the sends.
        _db.CampaignCustomers.RemoveRange(_db.CampaignCustomers);
        await _db.SaveChangesAsync();

        // 3:00 PM IST: not yet.
        await _sender.ProcessInitialSendsAsync();
        Assert.Equal(CampaignStatus.Scheduled, (await ReloadAsync(campaign.Id)).Status);

        // 5:00 PM IST: starts.
        _clock.UtcNow = Start;
        await _sender.ProcessInitialSendsAsync(campaignId: campaign.Id);
        var started = await ReloadAsync(campaign.Id);
        Assert.Equal(CampaignStatus.Running, started.Status);
        Assert.Equal(Start, started.StartedAt);
    }

    // ---- b. job off ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_the_job_off_a_scheduled_campaign_is_not_ready_and_the_reason_offers_to_turn_it_on()
    {
        _db.TenantJobSchedules.Add(new TenantJobSchedule { TenantId = _tenant.Id, JobType = TenantJobTypes.CampaignInitialSends, CronExpression = "* * * * *", IsEnabled = false });
        await _db.SaveChangesAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        var readiness = await ReadinessAsync(campaign);

        Assert.False(readiness.IsReady);
        var issue = Assert.Single(readiness.Issues);
        Assert.Equal("JobOff", issue.Code);
        Assert.Equal("TurnJobOn", issue.Action!.Code);
        Assert.Contains("will not start by itself", issue.Message);
    }

    [Fact]
    public async Task A_job_that_was_never_set_up_counts_as_off()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        Assert.Contains((await ReadinessAsync(campaign)).Issues, i => i.Code == "JobOff");
    }

    [Fact]
    public async Task A_job_that_is_switched_on_but_not_registered_counts_as_off()
    {
        await JobOnAsync();
        _scheduler.Registered.Clear();
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        Assert.Contains((await ReadinessAsync(campaign)).Issues, i => i.Code == "JobOff");
    }

    [Fact]
    public async Task A_suspended_account_is_told_to_contact_support_not_to_turn_the_job_on()
    {
        await JobOnAsync();
        _tenant.Status = TenantStatus.Suspended;
        await _db.SaveChangesAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        var issue = Assert.Single((await ReadinessAsync(campaign)).Issues);

        Assert.Equal("AccountNotActive", issue.Code);
        Assert.Null(issue.Action);
    }

    [Fact]
    public async Task A_job_that_only_runs_long_after_the_start_time_is_flagged_as_too_late()
    {
        await JobOnAsync("0 6 * * *");
        _scheduler.NextRun = _ => Start.AddHours(13);
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        var readiness = await ReadinessAsync(campaign);

        var issue = Assert.Single(readiness.Issues);
        Assert.Equal("JobRunsTooLate", issue.Code);
        Assert.Equal("ChangeJobSchedule", issue.Action!.Code);
        Assert.Equal(Start.AddHours(13), readiness.JobNextRunAtUtc);
    }

    [Fact]
    public async Task A_job_that_runs_within_the_grace_period_after_the_start_time_is_fine()
    {
        await JobOnAsync("0 * * * *");
        _scheduler.NextRun = _ => Start.AddMinutes(30);
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        Assert.True((await ReadinessAsync(campaign)).IsReady);
    }

    // ---- c. missed start -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_late_job_still_starts_a_campaign_inside_the_grace_period()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start);
        _clock.UtcNow = Start.AddMinutes(45);

        await _sender.ProcessInitialSendsAsync();

        Assert.Equal(CampaignStatus.Running, (await ReloadAsync(campaign.Id)).Status);
    }

    [Fact]
    public async Task When_the_job_comes_back_after_the_grace_period_the_campaign_is_missed_and_nothing_starts()
    {
        await JobOnAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);
        _clock.UtcNow = Start.AddHours(3);

        await _sender.ProcessInitialSendsAsync();

        var after = await ReloadAsync(campaign.Id);
        Assert.Equal(CampaignStatus.Scheduled, after.Status);
        Assert.Null(after.StartedAt);

        var readiness = await ReadinessAsync(after);
        Assert.True(readiness.StartMissed);
        var issue = Assert.Single(readiness.Issues);
        Assert.Equal("StartMissed", issue.Code);
        Assert.Equal("StartNow", issue.Action!.Code);
    }

    [Fact]
    public async Task Confirming_start_now_on_a_missed_campaign_starts_it_once_and_a_second_press_changes_nothing()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start);
        _clock.UtcNow = Start.AddHours(3);

        var first = await _service.StartNowAsync(campaign.Id);
        var firstStartedAt = first.StartedAt;
        _clock.UtcNow = Start.AddHours(4);
        var second = await _service.StartNowAsync(campaign.Id);

        Assert.Equal("Running", first.Status);
        Assert.Equal("Running", second.Status);
        Assert.Equal(Start.AddHours(3), firstStartedAt);
        Assert.Equal(firstStartedAt, second.StartedAt);
    }

    [Fact]
    public async Task A_plain_start_press_on_a_missed_campaign_asks_for_confirmation_instead_of_sending()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, Start);
        _clock.UtcNow = Start.AddHours(3);

        var error = await Assert.ThrowsAsync<ConflictException>(() => _service.StartAsync(campaign.Id));

        Assert.Contains("Start now", error.Message);
        Assert.Equal(CampaignStatus.Draft, (await ReloadAsync(campaign.Id)).Status);
    }

    // ---- d. created after its start time -------------------------------------------------------------------------------

    [Fact]
    public async Task A_campaign_with_no_start_time_starts_right_away_when_started()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, null);

        var dto = await _service.StartAsync(campaign.Id);

        Assert.Equal("Running", dto.Status);
        Assert.Equal(Created, dto.StartedAt);
    }

    [Fact]
    public async Task A_start_time_that_just_passed_starts_right_away_but_a_long_gone_one_needs_a_decision()
    {
        var justPassed = await SeedCampaignAsync(CampaignStatus.Draft, Created.AddMinutes(-10));
        Assert.Equal("Running", (await _service.StartAsync(justPassed.Id)).Status);

        var longGone = await SeedCampaignAsync(CampaignStatus.Draft, Created.AddHours(-5));
        await Assert.ThrowsAsync<ConflictException>(() => _service.StartAsync(longGone.Id));
        Assert.Equal("Running", (await _service.StartNowAsync(longGone.Id)).Status);
    }

    [Fact]
    public async Task A_campaign_that_already_ran_resumes_even_though_its_old_start_time_is_long_past()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Paused, Created.AddDays(-3));
        campaign.StartedAt = Created.AddDays(-3);
        await _db.SaveChangesAsync();

        Assert.Equal("Running", (await _service.ResumeAsync(campaign.Id)).Status);
    }

    // ---- f. no double start --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Running_the_job_twice_or_after_a_restart_starts_the_campaign_only_once()
    {
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start);
        _clock.UtcNow = Start.AddMinutes(1);

        await _sender.ProcessInitialSendsAsync();
        var firstStartedAt = (await ReloadAsync(campaign.Id)).StartedAt;
        _clock.UtcNow = Start.AddMinutes(2);
        await _sender.ProcessInitialSendsAsync();
        await _sender.ProcessInitialSendsAsync(campaignId: campaign.Id);

        var after = await ReloadAsync(campaign.Id);
        Assert.Equal(CampaignStatus.Running, after.Status);
        Assert.Equal(Start.AddMinutes(1), firstStartedAt);
        Assert.Equal(firstStartedAt, after.StartedAt);
    }

    // ---- g. tenants are separate ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Another_tenants_running_job_does_not_make_this_tenants_campaign_ready()
    {
        var otherTenant = new Tenant { Name = "Other", Slug = "other" };
        _db.Tenants.Add(otherTenant);
        var other = otherTenant.Id;
        _db.TenantJobSchedules.Add(new TenantJobSchedule { TenantId = other, JobType = TenantJobTypes.CampaignInitialSends, CronExpression = "* * * * *", IsEnabled = true });
        await _db.SaveChangesAsync();
        _scheduler.Registered.Add(TenantJobCatalog.RecurringJobId(TenantJobTypes.CampaignInitialSends, other));
        var campaign = await SeedCampaignAsync(CampaignStatus.Scheduled, Start, withAudience: true);

        Assert.Contains((await ReadinessAsync(campaign)).Issues, i => i.Code == "JobOff");
    }

    [Fact]
    public async Task Readiness_is_not_given_for_a_campaign_id_that_is_not_this_tenants()
    {
        var result = await _readiness.EvaluateAsync(new[] { Guid.NewGuid() });

        Assert.Empty(result);
    }

    // ---- i. other reasons a campaign is not ready ----------------------------------------------------------------------

    [Fact]
    public async Task A_message_still_waiting_for_whatsapp_approval_is_a_reason()
    {
        await JobOnAsync();
        var pending = new MessageTemplate { Name = "promo", WhatsAppTemplateName = "promo", BodyText = "Hi", WhatsAppTemplateStatus = WhatsAppTemplateStatus.Pending };
        _db.MessageTemplates.Add(pending);
        await _db.SaveChangesAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, null, withAudience: true, template: pending);

        var issue = Assert.Single((await ReadinessAsync(campaign)).Issues);

        Assert.Equal("TemplateNotApproved", issue.Code);
        Assert.Contains("waiting for WhatsApp to approve", issue.Message);
        Assert.Equal("OpenMessage", issue.Action!.Code);
    }

    [Fact]
    public async Task A_campaign_with_nobody_in_it_is_not_ready()
    {
        await JobOnAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, null, withAudience: false);

        var issue = Assert.Single((await ReadinessAsync(campaign)).Issues);

        Assert.Equal("NoAudience", issue.Code);
        Assert.Equal("AddCustomers", issue.Action!.Code);
    }

    [Fact]
    public async Task A_campaign_whose_customers_all_have_invalid_phone_numbers_is_not_ready()
    {
        await JobOnAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, null);
        var customer = new Customer { PhoneNumberE164 = "12345", OptInStatus = OptInStatus.OptedIn, OptInTimestamp = Created, OptInSource = "WebForm", OptInProof = "p", OptInScope = ConsentScope.Marketing };
        _db.Customers.Add(customer);
        _db.CampaignCustomers.Add(new CampaignCustomer { CampaignId = campaign.Id, CustomerId = customer.Id });
        await _db.SaveChangesAsync();

        var issue = Assert.Single((await ReadinessAsync(campaign)).Issues);

        Assert.Equal("NoEligibleCustomers", issue.Code);
        Assert.Contains("valid phone number", issue.Message);
    }

    [Fact]
    public async Task Some_invalid_numbers_are_reported_in_the_checks_but_do_not_block_the_campaign()
    {
        await JobOnAsync();
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, null, withAudience: true);
        var bad = new Customer { PhoneNumberE164 = "12345", OptInStatus = OptInStatus.OptedIn, OptInTimestamp = Created, OptInSource = "WebForm", OptInProof = "p", OptInScope = ConsentScope.Marketing };
        _db.Customers.Add(bad);
        _db.CampaignCustomers.Add(new CampaignCustomer { CampaignId = campaign.Id, CustomerId = bad.Id });
        await _db.SaveChangesAsync();

        var readiness = await ReadinessAsync(campaign);

        Assert.True(readiness.IsReady);
        Assert.Contains("1 of 2 can be messaged", readiness.Checks.Single(c => c.Code == "Audience").Detail);
    }

    [Fact]
    public async Task Running_out_of_credits_is_a_reason_with_a_way_to_add_more()
    {
        await JobOnAsync();
        _quota.Shortfall = new QuotaShortfall(QuotaShortfallKind.InsufficientCredits, "You do not have enough credits to send messages.");
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, null, withAudience: true);

        var issue = Assert.Single((await ReadinessAsync(campaign)).Issues);

        Assert.Equal("NoCredits", issue.Code);
        Assert.Equal("AddCredits", issue.Action!.Code);
    }

    [Fact]
    public async Task Several_problems_are_all_listed_not_just_the_first()
    {
        _quota.Shortfall = new QuotaShortfall(QuotaShortfallKind.InsufficientCredits, "No credits.");
        var campaign = await SeedCampaignAsync(CampaignStatus.Draft, null, withAudience: false);

        var codes = (await ReadinessAsync(campaign)).Issues.Select(i => i.Code).ToList();

        Assert.Contains("NoAudience", codes);
        Assert.Contains("NoCredits", codes);
        Assert.Contains("JobOff", codes);
    }

    [Fact]
    public async Task Finished_or_retired_campaigns_get_no_readiness()
    {
        var completed = await SeedCampaignAsync(CampaignStatus.Completed, null);

        Assert.Empty(await _readiness.EvaluateAsync(new[] { completed.Id }));
    }

    // ---- fakes ---------------------------------------------------------------------------------------------------------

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

    private sealed class IstZone : ITenantTimeZoneProvider
    {
        public Task<DateTime> GetLocalNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(DateTime.UtcNow);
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

    private sealed class FakeQuota : IQuotaGate
    {
        public QuotaShortfall? Shortfall { get; set; }

        public Task<bool> TryConsumeWhatsAppTemplateAsync(Guid tenantId, TemplateCategory category, string operationKey, string referenceId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> TryConsumeAiConversationAsync(Guid tenantId, string operationKey, string referenceId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<decimal> ConsumeLeadCandidatesAsync(Guid tenantId, decimal candidates, string operationKey, string referenceId, string note, CancellationToken cancellationToken = default) => Task.FromResult(candidates);
        public Task ReleaseAsync(Guid tenantId, string operationKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AssignTrialPlanAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<decimal> GetAvailableAsync(Guid tenantId, QuotaType quotaType, CancellationToken cancellationToken = default) => Task.FromResult(Shortfall is null ? 100m : 0m);
        public Task<QuotaShortfall?> GetShortfallAsync(Guid tenantId, QuotaType quotaType, CancellationToken cancellationToken = default) => Task.FromResult(Shortfall);
    }

    private sealed class FakeScheduler : ITenantJobScheduler
    {
        public HashSet<string> Registered { get; } = new();
        public Func<DateTime, DateTime?> NextRun { get; set; } = _ => null;

        public bool IsValidCron(string cronExpression) => true;
        public void AddOrUpdateTenantJob(Guid tenantId, string jobType, string cronExpression) { }
        public void RemoveTenantJob(Guid tenantId, string jobType) { }
        public string TriggerTenantJob(Guid tenantId, string jobType, string? startedBy = null) => "job";

        public IReadOnlyDictionary<string, RecurringJobRegistrationState> GetRegistrations(IEnumerable<string> recurringJobIds) =>
            recurringJobIds.Where(Registered.Contains).ToDictionary(id => id, id => new RecurringJobRegistrationState(id, null, null, null, null, null));

        public IReadOnlyList<string> GetRegisteredTenantJobIds() => Registered.ToList();
        public IReadOnlyList<RecurringJobRegistrationState> GetPlatformJobs() => Array.Empty<RecurringJobRegistrationState>();
        public DateTime? GetNextOccurrenceUtc(string cronExpression, DateTime fromUtc) => NextRun(fromUtc);
    }
}
