using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Options;
using WhatsAppSalesAutomation.Application.Conversations;
using WhatsAppSalesAutomation.Application.Messaging;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Application.SendIssues;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Conversations;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>A message that is stuck without any error must say why, be recorded for the platform admin, and clear once it goes out.</summary>
public sealed class SendIssueTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Clock _clock = new() { UtcNow = new DateTime(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc) };
    private readonly SqliteApplicationDbContext _db;
    private readonly FakeWhatsApp _whatsApp = new();
    private readonly CampaignSendService _sender;
    private readonly SendIssueScanner _scanner;
    private readonly Tenant _tenant = new() { Name = "Acme", Slug = "acme", Status = TenantStatus.Active };
    private readonly Guid _conversationId = Guid.NewGuid();
    private readonly Campaign _campaign;

    public SendIssueTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new SqliteApplicationDbContext(options, new AmbientTenant(_tenant.Id), new NoUser()) { StampTenantId = _tenant.Id };
        _db.Database.EnsureCreated();

        var conversations = DispatchProxy.Create<IConversationService, CampaignSendQuotaTests.Stub>();
        ((CampaignSendQuotaTests.Stub)(object)conversations).Handler = (_, _) => Task.FromResult(_conversationId);
        var config = DispatchProxy.Create<ITenantConfigOverrideProvider, CampaignSendQuotaTests.Stub>();
        ((CampaignSendQuotaTests.Stub)(object)config).Handler = (_, _) => Task.FromResult(new MessagingOptions());

        var issues = new SendIssueLog(_db, _clock, NullLogger<SendIssueLog>.Instance);
        _sender = new CampaignSendService(
            _db, _whatsApp, _clock, conversations, new AmbientTenant(_tenant.Id),
            CreditTestDoubles.Gate(new QuotaLedgerService(_db, _clock)), config, new LocalClock(_clock),
            NullLogger<CampaignSendService>.Instance, issues: issues);
        _scanner = new SendIssueScanner(_db, issues, _clock, Options.Create(new MessagingOptions()));

        _db.Tenants.Add(_tenant);

        var customer = new Customer { PhoneNumberE164 = "+919000000000", OptInStatus = OptInStatus.OptedIn, OptInTimestamp = _clock.UtcNow, OptInSource = "WebForm", OptInProof = "test-proof", OptInScope = ConsentScope.Marketing };
        _db.Customers.Add(customer);
        _db.Conversations.Add(new Conversation { Id = _conversationId, CustomerId = customer.Id });
        var template = new MessageTemplate { Name = "t", WhatsAppTemplateName = "t", Category = TemplateCategory.Utility, BodyText = "Hi", WhatsAppTemplateStatus = WhatsAppTemplateStatus.Approved };
        _db.MessageTemplates.Add(template);
        _campaign = new Campaign { Name = "c", Status = CampaignStatus.Running, CreatedBy = Guid.NewGuid(), StartedAt = _clock.UtcNow };
        _campaign.Steps.Add(new CampaignStep { StepNumber = 0, MessageText = "Hi", MessageTemplateId = template.Id });
        _db.Campaigns.Add(_campaign);
        _db.CampaignCustomers.Add(new CampaignCustomer { CampaignId = _campaign.Id, CustomerId = customer.Id });
        _db.SaveChanges();

        new QuotaLedgerService(_db, _clock)
            .AdjustAsync(_tenant.Id, QuotaType.WhatsAppMessages, 100, "test funding", Guid.NewGuid()).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private void SwitchOffRetries()
    {
        _db.TenantJobSchedules.Add(new TenantJobSchedule { TenantId = _tenant.Id, JobType = TenantJobTypes.CampaignSendRetries, CronExpression = "*/5 * * * *", IsEnabled = false });
        _db.SaveChanges();
    }

    private List<SendIssue> Open() => _db.SendIssues.AsNoTracking().Where(i => i.ResolvedAtUtc == null).ToList();

    [Fact]
    public async Task A_failed_message_with_retries_off_is_reported_as_such_not_as_on_its_way()
    {
        _whatsApp.Succeed = false;
        await _sender.ProcessInitialSendsAsync();
        SwitchOffRetries();

        var again = await _sender.ForceNextStepAsync(_campaign.Id, null);

        var reason = Assert.Single(again.Reasons);
        Assert.DoesNotContain("on its way", reason);
        Assert.Contains("rejected", reason);
        Assert.Contains("switched off", reason);
        var issue = Assert.Single(Open());
        Assert.Equal(SendIssueCodes.RetryJobOff, issue.Code);
        Assert.Equal(2, issue.Occurrences);
        Assert.Equal(1, _whatsApp.Calls);
    }

    [Fact]
    public async Task The_issue_closes_once_a_retry_succeeds()
    {
        _whatsApp.Succeed = false;
        await _sender.ProcessInitialSendsAsync();
        Assert.Equal(SendIssueCodes.SendFailed, Assert.Single(Open()).Code);

        _whatsApp.Succeed = true;
        _clock.UtcNow = _clock.UtcNow.AddMinutes(5);
        await _sender.RetryFailedSendsAsync();

        Assert.Empty(Open());
    }

    [Fact]
    public async Task The_scan_reports_a_switched_off_job_and_closes_it_when_nothing_is_stuck_any_more()
    {
        _whatsApp.Succeed = false;
        await _sender.ProcessInitialSendsAsync();
        _db.SendIssues.RemoveRange(_db.SendIssues);
        SwitchOffRetries();

        await _scanner.ScanAsync();

        Assert.Equal(
            new[] { SendIssueCodes.JobSwitchedOff, SendIssueCodes.RetryJobOff },
            Open().Select(i => i.Code).OrderBy(c => c).ToArray());

        _campaign.Status = CampaignStatus.Stopped;
        _db.SaveChanges();
        await _scanner.ScanAsync();

        Assert.Empty(Open());
    }

    [Fact]
    public async Task A_problem_needing_action_is_written_to_the_error_log_once_not_on_every_sighting()
    {
        var logger = new ErrorCounter();
        var log = new SendIssueLog(_db, _clock, logger);
        var report = new SendIssueReport("cc:x:step0", _tenant.Id, SendIssueCodes.RetryJobOff, "why", "fix");

        await log.ReportAsync(report);
        await log.ReportAsync(report);
        await log.ReportAsync(report with { Code = SendIssueCodes.ConsentMissing });
        await log.ReportAsync(report);
        Assert.Equal(1, logger.Errors);

        await log.ResolveAsync(report.Key);
        await log.ReportAsync(report);
        Assert.Equal(2, logger.Errors);
    }

    [Theory]
    [InlineData(MessageStatus.Queued, 0, 1, null)]
    [InlineData(MessageStatus.Queued, 0, 30, SendIssueCodes.StuckInQueue)]
    [InlineData(MessageStatus.Failed, 1, 30, SendIssueCodes.WaitingForRetry)]
    [InlineData(MessageStatus.Failed, 5, 30, SendIssueCodes.GivenUp)]
    [InlineData(MessageStatus.Sent, 1, 30, null)]
    public void An_existing_message_is_diagnosed_by_its_state(MessageStatus status, int attempts, int minutesOld, string? expected)
    {
        var diagnosis = ExistingMessageDiagnosis.Diagnose(
            status, attempts, null, _clock.UtcNow.AddMinutes(-minutesOld), "boom", 5, retryJobEnabled: true, _clock.UtcNow);

        Assert.Equal(expected, diagnosis.Code);
    }

    [Fact]
    public async Task An_issue_closed_by_hand_stays_closed_while_the_problem_goes_on_and_opens_again_after_it_clears()
    {
        var log = new SendIssueLog(_db, _clock, NullLogger<SendIssueLog>.Instance);
        var queries = new SendIssueQueryService(_db, _clock);
        var report = new SendIssueReport("job:x:retries", _tenant.Id, SendIssueCodes.JobSwitchedOff, "why", "fix", JobType: "retries");

        await log.ReportAsync(report);
        var id = Assert.Single(Open()).Id;
        Assert.Equal(1, await queries.ResolveAsync(new[] { id }));
        Assert.Equal(0, await queries.ResolveAsync(new[] { id }));
        Assert.Empty(Open());

        // Still the same problem: it is seen again but stays closed.
        await log.ReportAsync(report);
        Assert.Empty(Open());

        // The problem clears, then happens again: that is a new problem.
        await log.ResolveAsync(report.Key);
        await log.ReportAsync(report);
        Assert.Single(Open());
    }

    private sealed class ErrorCounter : ILogger<SendIssueLog>
    {
        public int Errors { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                Errors++;
        }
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

    private sealed class FakeWhatsApp : IWhatsAppService
    {
        public bool Succeed { get; set; } = true;
        public int Calls { get; private set; }

        public Task<WhatsAppSendResult> SendTemplateMessageAsync(
            string toPhoneNumberE164, string templateName, string languageCode, IReadOnlyList<string> parameterValues,
            string? mediaUrl = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Succeed ? new WhatsAppSendResult(true, $"wamid.{Calls}", null) : new WhatsAppSendResult(false, null, "rejected"));
        }

        public Task<WhatsAppSendResult> SendTextMessageAsync(string toPhoneNumberE164, string text, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<string> UploadMediaAsync(Stream content, string contentType, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<WhatsAppRemoteTemplate>> GetMessageTemplatesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WhatsAppTemplateSubmitResult> CreateMessageTemplateAsync(WhatsAppTemplateSubmission submission, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WhatsAppTemplateSubmitResult> UpdateMessageTemplateAsync(string metaTemplateId, WhatsAppTemplateSubmission submission, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
