using WhatsAppSalesAutomation.Domain.Common;

namespace WhatsAppSalesAutomation.Domain.Entities.Platform;

/// <summary>
/// Something that is stopping a campaign message from going out although nothing crashed: a send WhatsApp rejected, a customer stuck behind a
/// failed attempt, a switched-off background job, no credits, and so on. One row per stuck thing (<see cref="DedupeKey"/>), updated each time it
/// is seen again and closed when it clears. Platform-owned, not tenant data: <see cref="TenantId"/> is a label for filtering.
/// </summary>
public class SendIssue : BaseEntity
{
    /// <summary>"cc:{campaignCustomerId}:step{n}" for one customer's message, "job:{tenantId}:{jobType}" for a switched-off job. Unique.</summary>
    public string DedupeKey { get; set; } = string.Empty;

    public Guid TenantId { get; set; }

    public Guid? CampaignId { get; set; }

    public Guid? CampaignCustomerId { get; set; }

    public Guid? CustomerId { get; set; }

    public int? StepNumber { get; set; }

    /// <summary>Set for a job-level issue.</summary>
    public string? JobType { get; set; }

    /// <summary>One of <c>SendIssueCodes</c>.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>What is wrong, in plain words.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>What to do about it.</summary>
    public string Fix { get; set; } = string.Empty;

    /// <summary>The provider's or system's own text, when there is one.</summary>
    public string? Detail { get; set; }

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    public int Occurrences { get; set; }

    /// <summary>The code last written to Error Logs for this episode, so a problem seen every minute is logged there once.</summary>
    public string? ErrorLoggedCode { get; set; }

    /// <summary>Null while the issue is open.</summary>
    public DateTime? ResolvedAtUtc { get; set; }

    /// <summary>True when the platform admin closed it by hand. It then stays closed while the same problem goes on; once the problem has
    /// cleared, the flag is dropped so that the next time it happens it opens again.</summary>
    public bool ResolvedManually { get; set; }
}
