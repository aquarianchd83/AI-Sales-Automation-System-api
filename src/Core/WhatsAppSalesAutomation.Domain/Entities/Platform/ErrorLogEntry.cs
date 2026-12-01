using WhatsAppSalesAutomation.Domain.Common;

namespace WhatsAppSalesAutomation.Domain.Entities.Platform;

/// <summary>
/// One error the application hit (anything logged at Error level or above), kept in the database so the platform admin can look it up by
/// its <see cref="ErrorCode"/> - the same short code the user saw in the error toast. Phone numbers, emails and secrets are masked before
/// the row is written. Platform-owned, not tenant data: <see cref="TenantId"/> is only a label for filtering.
/// </summary>
public class ErrorLogEntry : BaseEntity
{
    /// <summary>The short code shown to the user, e.g. "ERR-8F3K2". Unique.</summary>
    public string ErrorCode { get; set; } = string.Empty;

    public DateTime OccurredAtUtc { get; set; }

    /// <summary>"Error" or "Fatal".</summary>
    public string Level { get; set; } = "Error";

    public Guid? TenantId { get; set; }

    /// <summary>The class that logged it, e.g. "WhatsAppSalesAutomation.Application.Messaging.CampaignSendService". Empty when unknown.</summary>
    public string? Module { get; set; }

    public string? Method { get; set; }

    /// <summary>The log message, masked.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Exception type, message and stack trace, masked.</summary>
    public string? Exception { get; set; }

    public string? RequestMethod { get; set; }

    public string? RequestPath { get; set; }

    /// <summary>Set when the platform admin marked the error as dealt with. Null while it is open.</summary>
    public DateTime? ResolvedAtUtc { get; set; }
}
