using WhatsAppSalesAutomation.Application.Common.Models;

namespace WhatsAppSalesAutomation.Application.ErrorLogs;

/// <summary>Filters for the Error Logs screen, on top of PagedRequest's Page/PageSize (Search matches the Error ID and the message).</summary>
public record ErrorLogQuery : PagedRequest
{
    public Guid? TenantId { get; init; }

    /// <summary>Exact module (class) name, as returned by the modules list.</summary>
    public string? Module { get; init; }

    /// <summary>"Error" or "Fatal".</summary>
    public string? Level { get; init; }

    /// <summary>Only errors at or after this moment (UTC).</summary>
    public DateTime? From { get; init; }

    /// <summary>Only errors before this moment (UTC).</summary>
    public DateTime? To { get; init; }

    /// <summary>"open" (the default), "resolved" or "all".</summary>
    public string? Status { get; init; }
}

public record ErrorLogItemDto(
    string ErrorCode,
    DateTime OccurredAtUtc,
    string Level,
    Guid? TenantId,
    string? TenantName,
    string? Module,
    string? Method,
    string Message,
    string? RequestMethod,
    string? RequestPath,
    DateTime? ResolvedAtUtc);

public record ErrorLogDetailDto(
    string ErrorCode,
    DateTime OccurredAtUtc,
    string Level,
    Guid? TenantId,
    string? TenantName,
    string? Module,
    string? Method,
    string Message,
    string? Exception,
    string? RequestMethod,
    string? RequestPath,
    DateTime? ResolvedAtUtc,
    // The same details as one plain-text block, ready to paste to Claude or support.
    string ReportText);

public record ErrorLogSummaryDto(int ErrorsLast24Hours, int TenantsAffectedLast24Hours, string? TopModuleLast24Hours);
