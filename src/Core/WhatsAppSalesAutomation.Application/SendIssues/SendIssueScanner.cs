using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Options;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.SendIssues;

/// <summary>What one scan saw and closed.</summary>
public record SendIssueScanResult(int Reported, int Resolved);

public interface ISendIssueScanner
{
    Task<SendIssueScanResult> ScanAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Finds the problems no send run can report, across every tenant: a switched-off job never runs, so it never says anything, and a failed
/// message whose job is off is never looked at again. Also closes issues that have cleared and drops old closed ones. Sends nothing.
/// </summary>
public class SendIssueScanner : ISendIssueScanner
{
    private const int MaxPerRun = 500;
    private static readonly TimeSpan KeepResolved = TimeSpan.FromDays(90);

    private readonly IApplicationDbContext _context;
    private readonly ISendIssueLog _log;
    private readonly IDateTimeProvider _dateTime;
    private readonly MessagingOptions _options;

    public SendIssueScanner(IApplicationDbContext context, ISendIssueLog log, IDateTimeProvider dateTime, IOptions<MessagingOptions> options)
    {
        _context = context;
        _log = log;
        _dateTime = dateTime;
        _options = options.Value;
    }

    public async Task<SendIssueScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var resolved = await ResolveClearedAsync(cancellationToken);
        var reported = 0;

        var eligible = TenantStatusRules.BackgroundJobsEligible;
        var tenantIds = await _context.Campaigns.IgnoreQueryFilters()
            .Where(c => c.Status == CampaignStatus.Running
                && _context.Tenants.Any(t => t.Id == c.TenantId && eligible.Contains(t.Status)))
            .Select(c => c.TenantId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var disabled = (await _context.TenantJobSchedules.IgnoreQueryFilters().AsNoTracking()
                .Where(s => tenantIds.Contains(s.TenantId) && !s.IsEnabled)
                .Select(s => new { s.TenantId, s.JobType })
                .ToListAsync(cancellationToken))
            .Select(s => (s.TenantId, s.JobType))
            .ToHashSet();

        var jobKeys = new HashSet<string>();
        var staleBefore = now - ExistingMessageDiagnosis.StaleQueued;

        foreach (var tenantId in tenantIds)
        {
            var running = _context.Campaigns.IgnoreQueryFilters()
                .Where(c => c.TenantId == tenantId && c.Status == CampaignStatus.Running)
                .Select(c => c.Id);
            var members = _context.CampaignCustomers.IgnoreQueryFilters()
                .Where(cc => cc.TenantId == tenantId && running.Contains(cc.CampaignId));

            if (disabled.Contains((tenantId, TenantJobTypes.CampaignInitialSends)))
            {
                var waiting = await members.CountAsync(cc => cc.Status == CampaignCustomerStatus.Pending
                    || cc.Status == CampaignCustomerStatus.WaitingForContent, cancellationToken);
                reported += await ReportJobAsync(tenantId, TenantJobTypes.CampaignInitialSends, "Campaign initial sends", waiting,
                    "customer(s) are waiting for their first message", jobKeys, cancellationToken);
            }

            if (disabled.Contains((tenantId, TenantJobTypes.CampaignFollowUps)))
            {
                var due = await members.CountAsync(cc => cc.Status == CampaignCustomerStatus.AwaitingResponse
                    && cc.NextFollowUpDueAt != null && cc.NextFollowUpDueAt <= now, cancellationToken);
                reported += await ReportJobAsync(tenantId, TenantJobTypes.CampaignFollowUps, "Campaign follow-ups", due,
                    "follow-up message(s) are overdue", jobKeys, cancellationToken);
            }

            // Failed or cut-off campaign messages whose customer is still waiting on that very step.
            var stuck = await (
                    from m in _context.Messages.IgnoreQueryFilters().AsNoTracking()
                    join cc in members on m.CampaignCustomerId equals (Guid?)cc.Id
                    where m.TenantId == tenantId && m.CampaignStepNumber != null && m.CampaignStepNumber > cc.CurrentStepNumber
                        && (cc.Status == CampaignCustomerStatus.Pending || cc.Status == CampaignCustomerStatus.WaitingForContent
                            || cc.Status == CampaignCustomerStatus.AwaitingResponse || cc.Status == CampaignCustomerStatus.Failed)
                        && (m.Status == MessageStatus.Failed || (m.Status == MessageStatus.Queued && m.CreatedAt <= staleBefore))
                    orderby m.CreatedAt descending
                    select new
                    {
                        cc.CampaignId, CampaignCustomerId = cc.Id, cc.CustomerId, Step = m.CampaignStepNumber!.Value,
                        m.Status, m.AttemptCount, m.NextAttemptAt, m.CreatedAt, m.FailureReason,
                    })
                .Take(MaxPerRun)
                .ToListAsync(cancellationToken);

            var retryEnabled = !disabled.Contains((tenantId, TenantJobTypes.CampaignSendRetries));
            var waitingForRetry = 0;
            foreach (var s in stuck)
            {
                if (s.Status == MessageStatus.Queued || s.AttemptCount < _options.MaxRetryAttempts)
                    waitingForRetry++;

                var diagnosis = ExistingMessageDiagnosis.Diagnose(s.Status, s.AttemptCount, s.NextAttemptAt, s.CreatedAt, s.FailureReason,
                    _options.MaxRetryAttempts, retryEnabled, now);
                if (diagnosis.Code is null)
                    continue;

                await _log.ReportAsync(new SendIssueReport(
                    SendIssueReport.CustomerKey(s.CampaignCustomerId, s.Step), tenantId, diagnosis.Code, diagnosis.Reason, diagnosis.Fix,
                    s.FailureReason, s.CampaignId, s.CampaignCustomerId, s.CustomerId, s.Step), cancellationToken);
                reported++;
            }

            if (!retryEnabled)
                reported += await ReportJobAsync(tenantId, TenantJobTypes.CampaignSendRetries, "Campaign send retries", waitingForRetry,
                    "failed message(s) are waiting to be retried", jobKeys, cancellationToken);
        }

        // A job issue not seen in this scan has cleared: the job is back on, or nothing is waiting for it any more.
        var openJobKeys = await _context.SendIssues.AsNoTracking()
            .Where(i => (i.ResolvedAtUtc == null || i.ResolvedManually) && i.JobType != null)
            .Select(i => i.DedupeKey)
            .ToListAsync(cancellationToken);
        foreach (var key in openJobKeys.Where(k => !jobKeys.Contains(k)))
        {
            await _log.ResolveAsync(key, cancellationToken);
            resolved++;
        }

        await DropOldAsync(now - KeepResolved, cancellationToken);
        return new SendIssueScanResult(reported, resolved);
    }

    private async Task<int> ReportJobAsync(
        Guid tenantId, string jobType, string jobName, int waiting, string what, HashSet<string> seen, CancellationToken cancellationToken)
    {
        if (waiting == 0)
            return 0;

        var key = SendIssueReport.JobKey(tenantId, jobType);
        seen.Add(key);
        await _log.ReportAsync(new SendIssueReport(key, tenantId, SendIssueCodes.JobSwitchedOff,
            $"\"{jobName}\" is switched off and {waiting} {what}.",
            $"Switch on \"{jobName}\" for this tenant (Platform > Background jobs).", JobType: jobType), cancellationToken);
        return 1;
    }

    /// <summary>A customer issue is over once the step went out, the customer left the flow, or the campaign is no longer live.</summary>
    private async Task<int> ResolveClearedAsync(CancellationToken cancellationToken)
    {
        var cleared = await _context.SendIssues.AsNoTracking()
            .Where(i => (i.ResolvedAtUtc == null || i.ResolvedManually) && i.CampaignCustomerId != null)
            .Where(i => !_context.CampaignCustomers.IgnoreQueryFilters().Any(cc => cc.Id == i.CampaignCustomerId
                && cc.CurrentStepNumber < i.StepNumber
                && (cc.Status == CampaignCustomerStatus.Pending || cc.Status == CampaignCustomerStatus.WaitingForContent
                    || cc.Status == CampaignCustomerStatus.AwaitingResponse || cc.Status == CampaignCustomerStatus.Failed)
                && _context.Campaigns.IgnoreQueryFilters().Any(c => c.Id == cc.CampaignId
                    && (c.Status == CampaignStatus.Running || c.Status == CampaignStatus.Paused))))
            .OrderBy(i => i.LastSeenUtc)
            .Select(i => i.DedupeKey)
            .Take(MaxPerRun)
            .ToListAsync(cancellationToken);

        foreach (var key in cleared)
            await _log.ResolveAsync(key, cancellationToken);

        return cleared.Count;
    }

    private async Task DropOldAsync(DateTime before, CancellationToken cancellationToken)
    {
        var old = await _context.SendIssues.Where(i => i.ResolvedAtUtc != null && !i.ResolvedManually && i.ResolvedAtUtc < before)
            .Take(MaxPerRun).ToListAsync(cancellationToken);
        if (old.Count == 0)
            return;

        _context.SendIssues.RemoveRange(old);
        await _context.SaveChangesAsync(cancellationToken);
    }
}
