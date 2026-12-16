using WhatsAppSalesAutomation.Application.MessageTemplates;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Campaigns;

/// <inheritdoc cref="ICampaignReadinessService"/>
public class CampaignReadinessService : ICampaignReadinessService
{
    private readonly IApplicationDbContext _context;
    private readonly ITenantContext _tenantContext;
    private readonly IDateTimeProvider _dateTime;
    private readonly IQuotaGate _quota;
    private readonly ITenantJobScheduler _scheduler;
    private readonly ITemplateSendPolicy? _templatePolicy;
    private readonly ITenantWhatsAppConfigProvider? _whatsAppConfig;

    public CampaignReadinessService(
        IApplicationDbContext context,
        ITenantContext tenantContext,
        IDateTimeProvider dateTime,
        IQuotaGate quota,
        ITenantJobScheduler scheduler,
        ITemplateSendPolicy? templatePolicy = null,
        ITenantWhatsAppConfigProvider? whatsAppConfig = null)
    {
        _whatsAppConfig = whatsAppConfig;
        _context = context;
        _tenantContext = tenantContext;
        _dateTime = dateTime;
        _quota = quota;
        _scheduler = scheduler;
        _templatePolicy = templatePolicy;
    }

    public async Task<IReadOnlyDictionary<Guid, CampaignReadinessDto>> EvaluateAsync(
        IReadOnlyCollection<Guid> campaignIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<Guid, CampaignReadinessDto>();
        if (campaignIds.Count == 0 || _tenantContext.TenantId is not { } tenantId)
            return result;

        var evaluated = new[] { CampaignStatus.Draft, CampaignStatus.Scheduled, CampaignStatus.Running };
        var campaigns = await _context.Campaigns.AsNoTracking()
            .Include(c => c.Steps)
            .Where(c => campaignIds.Contains(c.Id) && c.RetiredAt == null && evaluated.Contains(c.Status))
            .ToListAsync(cancellationToken);
        if (campaigns.Count == 0)
            return result;

        var nowUtc = _dateTime.UtcNow;

        var templateIds = campaigns.SelectMany(c => c.Steps).Where(s => s.IsActive && s.MessageTemplateId.HasValue)
            .Select(s => s.MessageTemplateId!.Value).Distinct().ToList();
        var templates = templateIds.Count == 0
            ? new Dictionary<Guid, MessageTemplate>()
            : await _context.MessageTemplates.AsNoTracking().Where(t => templateIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);

        var currentAccount = await TemplateAccountScope.GetCurrentAccountIdAsync(_whatsAppConfig, cancellationToken);
        var ids = campaigns.Select(c => c.Id).ToList();
        var audience = await (
                from cc in _context.CampaignCustomers.AsNoTracking()
                join c in _context.Customers.AsNoTracking() on cc.CustomerId equals c.Id
                where ids.Contains(cc.CampaignId)
                group new { c.OptInStatus, c.PhoneNumberE164 } by cc.CampaignId into g
                select new
                {
                    CampaignId = g.Key,
                    Total = g.Count(),
                    Eligible = g.Count(x => x.OptInStatus == OptInStatus.OptedIn && x.PhoneNumberE164.StartsWith("+") && x.PhoneNumberE164.Length >= 9 && x.PhoneNumberE164.Length <= 16),
                    InvalidPhones = g.Count(x => !x.PhoneNumberE164.StartsWith("+") || x.PhoneNumberE164.Length < 9 || x.PhoneNumberE164.Length > 16)
                })
            .ToDictionaryAsync(x => x.CampaignId, cancellationToken);

        var shortfall = await _quota.GetShortfallAsync(tenantId, QuotaType.WhatsAppMessages, cancellationToken);
        var job = await LoadJobAsync(tenantId, cancellationToken);

        foreach (var campaign in campaigns)
        {
            var issues = new List<CampaignReadinessIssue>();
            var checks = new List<CampaignReadinessCheck>();

            CheckMessage(campaign, templates, currentAccount, issues, checks);

            // A live campaign has already worked through its audience; only one that has yet to start needs somebody to message.
            if (campaign.Status != CampaignStatus.Running)
            {
                audience.TryGetValue(campaign.Id, out var counts);
                CheckAudience(counts?.Total ?? 0, counts?.Eligible ?? 0, counts?.InvalidPhones ?? 0, issues, checks);
            }

            CheckCredits(shortfall, issues, checks);

            DateTime? nextRun = null;
            CheckJob(campaign, job, nowUtc, issues, checks, ref nextRun);

            var missed = CampaignScheduling.IsMissed(campaign, nowUtc);
            CheckStartTime(campaign, nowUtc, missed, issues, checks);

            result[campaign.Id] = new CampaignReadinessDto(issues.Count == 0, missed, nextRun, issues, checks);
        }

        return result;
    }

    private void CheckMessage(
        Campaign campaign, IReadOnlyDictionary<Guid, MessageTemplate> templates, string? currentAccount,
        List<CampaignReadinessIssue> issues, List<CampaignReadinessCheck> checks)
    {
        var open = new CampaignReadinessAction("OpenMessage", "Open message");
        var initial = campaign.Steps.FirstOrDefault(s => s.StepNumber == 0 && s.IsActive);

        if (initial?.MessageTemplateId is not { } templateId || !templates.ContainsKey(templateId))
        {
            issues.Add(new CampaignReadinessIssue("NoMessage", "This campaign has no message yet.",
                "Choose an approved message for the first step.", new CampaignReadinessAction("OpenMessage", "Add message")));
            checks.Add(new CampaignReadinessCheck("Message", "Message approved", false, "No message chosen"));
            return;
        }

        // Every active step must be sendable, not just the first one - a follow-up on an unapproved message would stall later.
        MessageTemplate? firstProblem = null;
        foreach (var step in campaign.Steps.Where(s => s.IsActive && s.MessageTemplateId.HasValue).OrderBy(s => s.StepNumber))
        {
            if (templates.TryGetValue(step.MessageTemplateId!.Value, out var candidate) && !_templatePolicy.CanSend(candidate))
            {
                firstProblem = candidate;
                break;
            }
        }

        var otherAccount = campaign.Steps
            .Where(s => s.IsActive && s.MessageTemplateId.HasValue)
            .OrderBy(s => s.StepNumber)
            .Select(s => templates.GetValueOrDefault(s.MessageTemplateId!.Value))
            .FirstOrDefault(t => t is not null && !TemplateAccountScope.BelongsToAccount(t, currentAccount));
        if (otherAccount is not null)
        {
            issues.Add(new CampaignReadinessIssue("TemplateOtherAccount",
                $"The message \"{otherAccount.Name}\" belongs to a different WhatsApp account than the one connected now.",
                "Choose a message from the connected WhatsApp account.", open));
            checks.Add(new CampaignReadinessCheck("Message", "Message approved", false, $"\"{otherAccount.Name}\" is from another WhatsApp account"));
            return;
        }

        if (firstProblem is null)
        {
            checks.Add(new CampaignReadinessCheck("Message", "Message approved", true));
            return;
        }

        var why = !firstProblem.IsActive
            ? "is switched off"
            : firstProblem.WhatsAppTemplateStatus == WhatsAppTemplateStatus.Rejected
                ? "was rejected by WhatsApp"
                : "is still waiting for WhatsApp to approve it";
        var suggestion = firstProblem.WhatsAppTemplateStatus == WhatsAppTemplateStatus.Rejected
            ? "Edit the message and send it for approval again, or choose another message."
            : !firstProblem.IsActive
                ? "Switch the message on, or choose another one."
                : "Wait for the approval, or choose another message.";
        issues.Add(new CampaignReadinessIssue("TemplateNotApproved", $"The message \"{firstProblem.Name}\" {why}.", suggestion, open));
        checks.Add(new CampaignReadinessCheck("Message", "Message approved", false, $"\"{firstProblem.Name}\" {why}"));
    }

    private static void CheckAudience(int total, int eligible, int invalidPhones, List<CampaignReadinessIssue> issues, List<CampaignReadinessCheck> checks)
    {
        var add = new CampaignReadinessAction("AddCustomers", "Add customers");
        if (total == 0)
        {
            issues.Add(new CampaignReadinessIssue("NoAudience", "There is nobody to message.",
                "Add customers who have agreed to receive messages.", add));
            checks.Add(new CampaignReadinessCheck("Audience", "Customers can be messaged", false, "No customers added"));
            return;
        }

        if (eligible == 0)
        {
            var reason = invalidPhones == total
                ? "None of the customers has a valid phone number."
                : "None of the customers has agreed to receive messages yet, or their phone numbers are not valid.";
            issues.Add(new CampaignReadinessIssue("NoEligibleCustomers", reason,
                "Fix the phone numbers or collect consent, or add other customers.", add));
            checks.Add(new CampaignReadinessCheck("Audience", "Customers can be messaged", false, reason));
            return;
        }

        var detail = $"{eligible} of {total} can be messaged" + (invalidPhones > 0 ? $"; {invalidPhones} skipped because the phone number looks invalid" : string.Empty);
        checks.Add(new CampaignReadinessCheck("Audience", "Customers can be messaged", true, detail));
    }

    private static void CheckCredits(QuotaShortfall? shortfall, List<CampaignReadinessIssue> issues, List<CampaignReadinessCheck> checks)
    {
        if (shortfall is null)
        {
            checks.Add(new CampaignReadinessCheck("Credits", "Credits available", true));
            return;
        }

        var action = shortfall.Kind == QuotaShortfallKind.InsufficientCredits
            ? new CampaignReadinessAction("AddCredits", "Add credits")
            : new CampaignReadinessAction("ReviewPlan", "Review plan");
        issues.Add(new CampaignReadinessIssue("NoCredits", shortfall.Message,
            shortfall.Kind == QuotaShortfallKind.InsufficientCredits ? "Add credits so messages can go out." : "Raise the limit or change your plan so messages can go out.", action));
        checks.Add(new CampaignReadinessCheck("Credits", "Credits available", false, shortfall.Message));
    }

    private void CheckJob(
        Campaign campaign, JobState job, DateTime nowUtc,
        List<CampaignReadinessIssue> issues, List<CampaignReadinessCheck> checks, ref DateTime? nextRun)
    {
        var turnOn = new CampaignReadinessAction("TurnJobOn", "Turn job on");

        if (!job.AccountAllowsJobs)
        {
            issues.Add(new CampaignReadinessIssue("AccountNotActive", "Your account is not active, so campaigns cannot run.",
                "Contact support to reactivate your account.", null));
            checks.Add(new CampaignReadinessCheck("Job", "Background job running", false, "Account not active"));
            return;
        }

        if (!job.IsOn)
        {
            var starts = campaign.Status == CampaignStatus.Scheduled
                ? "this campaign will not start by itself at its start time"
                : "this campaign will not be sent until it is turned on";
            issues.Add(new CampaignReadinessIssue("JobOff", $"The background job that sends campaigns is off, so {starts}.",
                "Turn the job on. Or keep the campaign and start it by hand later.", turnOn));
            checks.Add(new CampaignReadinessCheck("Job", "Background job running", false, "Job is off"));
            return;
        }

        // The job only looks at the clock when it fires, so a start time between two runs waits for the next run - and one
        // that falls past the grace period is missed. Check the first run at or after the start time.
        if (campaign.Status == CampaignStatus.Scheduled && campaign.ScheduledStartAt is { } start && start > nowUtc
            && _scheduler.GetNextOccurrenceUtc(job.Cron, start) is { } firstRun && firstRun > start + CampaignScheduling.MissedStartGrace)
        {
            nextRun = firstRun;
            issues.Add(new CampaignReadinessIssue("JobRunsTooLate",
                "The background job does not run around the start time, so this campaign would be missed.",
                "Make the job run more often (every few minutes), or change the start time.",
                new CampaignReadinessAction("ChangeJobSchedule", "Change job schedule")));
            checks.Add(new CampaignReadinessCheck("Job", "Background job running", false, "Job does not run at the start time"));
            return;
        }

        checks.Add(new CampaignReadinessCheck("Job", "Background job running", true));
    }

    private static void CheckStartTime(
        Campaign campaign, DateTime nowUtc, bool missed, List<CampaignReadinessIssue> issues, List<CampaignReadinessCheck> checks)
    {
        if (campaign.ScheduledStartAt is not { } start || campaign.Status == CampaignStatus.Running)
            return;

        var passed = campaign.Status == CampaignStatus.Scheduled ? !missed : !CampaignScheduling.IsMissed(start, nowUtc);
        if (passed)
        {
            checks.Add(new CampaignReadinessCheck("StartTime", "Start time not passed", true));
            return;
        }

        var message = campaign.Status == CampaignStatus.Scheduled
            ? "The start time passed before the campaign could start. Nothing has been sent, and nothing will be sent until you confirm."
            : "The start time you chose has already passed.";
        issues.Add(new CampaignReadinessIssue(campaign.Status == CampaignStatus.Scheduled ? "StartMissed" : "StartTimePassed", message,
            "Start it now, or pick a new start time.", new CampaignReadinessAction("StartNow", "Start now")));
        checks.Add(new CampaignReadinessCheck("StartTime", "Start time not passed", false, "Start time passed"));
    }

    private async Task<JobState> LoadJobAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var status = await _context.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => (TenantStatus?)t.Status).FirstOrDefaultAsync(cancellationToken);

        // Explicit tenant filter: TenantJobSchedules is platform-owned and not behind the tenant query filter, so without it one
        // tenant's job state could be read for another.
        var schedule = await _context.TenantJobSchedules.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.JobType == TenantJobTypes.CampaignInitialSends, cancellationToken);

        var allowed = status is { } st && TenantStatusRules.AllowsBackgroundJobs(st);
        if (schedule is null || !schedule.IsEnabled)
            return new JobState(allowed, false, string.Empty);

        var id = TenantJobCatalog.RecurringJobId(TenantJobTypes.CampaignInitialSends, tenantId);
        var registered = _scheduler.GetRegistrations(new[] { id }).ContainsKey(id);
        return new JobState(allowed, registered, schedule.CronExpression);
    }

    private sealed record JobState(bool AccountAllowsJobs, bool IsOn, string Cron);
}
