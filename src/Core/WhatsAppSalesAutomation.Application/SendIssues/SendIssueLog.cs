using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Application.SendIssues;

public static class SendIssueCodes
{
    public const string SendFailed = "SendFailed";
    public const string OutcomeUnknown = "OutcomeUnknown";
    public const string WaitingForRetry = "WaitingForRetry";
    public const string RetryJobOff = "RetryJobOff";
    public const string GivenUp = "GivenUp";
    public const string StuckInQueue = "StuckInQueue";
    public const string ConsentMissing = "ConsentMissing";
    public const string TemplateNotReady = "TemplateNotReady";
    public const string SendLimit = "SendLimit";
    public const string NoCredits = "NoCredits";
    public const string JobSwitchedOff = "JobSwitchedOff";

    /// <summary>The ones where something is broken and somebody has to act, so they also go to Error Logs. The rest (waiting for a retry,
    /// consent, a sending limit) clear by themselves or are the system working as intended.</summary>
    public static readonly IReadOnlySet<string> AlsoErrorLogged = new HashSet<string>
    {
        SendFailed, OutcomeUnknown, RetryJobOff, GivenUp, StuckInQueue, TemplateNotReady, NoCredits, JobSwitchedOff,
    };
}

/// <summary>One sighting of a problem. <see cref="Key"/> identifies the stuck thing, so repeats update one row.</summary>
public record SendIssueReport(
    string Key,
    Guid TenantId,
    string Code,
    string Reason,
    string Fix,
    string? Detail = null,
    Guid? CampaignId = null,
    Guid? CampaignCustomerId = null,
    Guid? CustomerId = null,
    int? StepNumber = null,
    string? JobType = null)
{
    public static string CustomerKey(Guid campaignCustomerId, int stepNumber) => $"cc:{campaignCustomerId}:step{stepNumber}";

    public static string JobKey(Guid tenantId, string jobType) => $"job:{tenantId}:{jobType}";
}

public interface ISendIssueLog
{
    /// <summary>Opens the issue, or notes it was seen again. Never throws: logging a problem must not stop a send run.</summary>
    Task ReportAsync(SendIssueReport report, CancellationToken cancellationToken = default);

    /// <summary>Closes the issue with this key if it is open. Never throws.</summary>
    Task ResolveAsync(string key, CancellationToken cancellationToken = default);
}

public class SendIssueLog : ISendIssueLog
{
    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;
    private readonly ILogger<SendIssueLog> _logger;

    public SendIssueLog(IApplicationDbContext context, IDateTimeProvider dateTime, ILogger<SendIssueLog> logger)
    {
        _context = context;
        _dateTime = dateTime;
        _logger = logger;
    }

    public async Task ReportAsync(SendIssueReport report, CancellationToken cancellationToken = default)
    {
        SendIssue? row = null;
        try
        {
            var now = _dateTime.UtcNow;
            row = await _context.SendIssues.FirstOrDefaultAsync(i => i.DedupeKey == report.Key, cancellationToken);
            if (row is null)
            {
                row = new SendIssue { DedupeKey = report.Key, FirstSeenUtc = now };
                _context.SendIssues.Add(row);
            }
            else if (row.ResolvedAtUtc is not null && row.ResolvedManually)
            {
                // Closed by hand and still going on: keep it closed, just note it was seen.
                row.LastSeenUtc = now;
                await _context.SaveChangesAsync(cancellationToken);
                return;
            }
            else if (row.ResolvedAtUtc is not null)
            {
                // It came back after being cleared: a new episode.
                row.ResolvedAtUtc = null;
                row.FirstSeenUtc = now;
                row.Occurrences = 0;
                row.ErrorLoggedCode = null;
            }

            row.TenantId = report.TenantId;
            row.CampaignId = report.CampaignId;
            row.CampaignCustomerId = report.CampaignCustomerId;
            row.CustomerId = report.CustomerId;
            row.StepNumber = report.StepNumber;
            row.JobType = report.JobType;
            row.Code = report.Code;
            row.Reason = Cut(report.Reason, 1000)!;
            row.Fix = Cut(report.Fix, 1000)!;
            row.Detail = Cut(report.Detail, 1000);
            row.LastSeenUtc = now;
            row.Occurrences++;
            var logAsError = SendIssueCodes.AlsoErrorLogged.Contains(report.Code) && row.ErrorLoggedCode != report.Code;
            if (logAsError)
                row.ErrorLoggedCode = report.Code;
            await _context.SaveChangesAsync(cancellationToken);
            if (logAsError)
                LogAsError(report);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Forget(row);
            _logger.LogWarning(ex, "Could not record the send issue {Key}", report.Key);
        }
    }

    public async Task ResolveAsync(string key, CancellationToken cancellationToken = default)
    {
        SendIssue? row = null;
        try
        {
            row = await _context.SendIssues.FirstOrDefaultAsync(i => i.DedupeKey == key && (i.ResolvedAtUtc == null || i.ResolvedManually), cancellationToken);
            if (row is null)
                return;

            // Closed by hand: the problem has now cleared, so the next sighting is a new problem and opens it again.
            if (row.ResolvedAtUtc is null)
                row.ResolvedAtUtc = _dateTime.UtcNow;
            row.ResolvedManually = false;
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Forget(row);
            _logger.LogWarning(ex, "Could not close the send issue {Key}", key);
        }
    }

    // Error level is what puts it on the Error Logs screen, with an Error ID; the tenant scope fills that screen's Tenant column.
    private void LogAsError(SendIssueReport report)
    {
        using var scope = TenantLogScope.Begin(_logger, report.TenantId);
        // ":l" prints the text as it is - without it Serilog wraps every string in quotes and escapes the ones inside it.
        if (report.CampaignCustomerId is null)
            _logger.LogError("Background job problem: {Reason:l} What to do: {Fix:l} (job {JobType:l})", report.Reason, report.Fix, report.JobType ?? "unknown");
        else
            _logger.LogError(
                "Message not sent: {Reason:l} What to do: {Fix:l} (campaign {CampaignId}, campaign customer {CampaignCustomerId}, step {StepNumber})",
                report.Reason, report.Fix, report.CampaignId, report.CampaignCustomerId, report.StepNumber);
    }

    // A row that failed to save must not stay tracked, or the caller's next save would fail with it.
    private void Forget(SendIssue? row)
    {
        if (row is not null)
            _context.SendIssues.Entry(row).State = EntityState.Detached;
    }

    private static string? Cut(string? value, int max) => value is not null && value.Length > max ? value[..max] : value;
}
