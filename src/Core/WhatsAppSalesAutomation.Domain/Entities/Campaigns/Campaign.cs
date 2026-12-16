using WhatsAppSalesAutomation.Domain.Common;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Domain.Entities.Campaigns;

public class Campaign : BaseEntity, ITenantOwned
{
    public Guid TenantId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public CampaignStatus Status { get; set; } = CampaignStatus.Draft;

    /// <summary>
    /// When the campaign should start, as a real instant in UTC like every other timestamp here. The API sends and accepts it
    /// with a "Z"/offset (a value with no zone is rejected) and the screens show it in the business's own timezone with a label
    /// ("5:00 PM IST"). Compared with <c>IDateTimeProvider.UtcNow</c>. Before December 2026 this held the tenant's wall-clock
    /// digits instead; the CampaignStartAtToUtc migration converted existing rows using each tenant's timezone.
    /// A Scheduled campaign more than <c>CampaignScheduling.MissedStartGrace</c> past this time is "missed" and is not
    /// started by the job - the tenant confirms first.
    /// </summary>
    public DateTime? ScheduledStartAt { get; set; }

    public Guid CreatedBy { get; set; }

    public DateTime? StartedAt { get; set; }

    /// <summary>When the campaign ended: the manual Stop, or for a Completed campaign the moment it
    /// closed itself (every audience member finished, or <see cref="ExpectedEndAt"/> passed).</summary>
    public DateTime? StoppedAt { get; set; }

    /// <summary>Set when the tenant retired the campaign: kept, with its messages and audience, as a record, but
    /// closed to every change and never reused. Lead discovery treats a retired campaign like a deleted one and
    /// creates a new one.</summary>
    public DateTime? RetiredAt { get; set; }

    /// <summary>Why the tenant retired it - required when retiring.</summary>
    public string? RetiredReason { get; set; }

    public bool IsRetired => RetiredAt is not null;

    /// <summary>StartedAt plus the delays of every active step - when the last follow-up falls due. Null
    /// until started or with no active step. Needs <see cref="Steps"/> loaded. The Angular
    /// campaignEndDate helper computes the same value; keep them in step.</summary>
    public DateTime? ExpectedEndAt()
    {
        if (StartedAt is not { } started)
            return null;

        var active = Steps.Where(s => s.IsActive).ToList();
        return active.Count == 0 ? null : started.AddDays(active.Sum(s => s.DelayDaysAfterPrevious));
    }

    /// <summary>
    /// Snapshot of how the audience was selected (e.g. tag names), kept for the record. The audience
    /// itself is materialized into <see cref="CampaignCustomers"/> at attach time and is not
    /// re-evaluated dynamically - a customer added to a tag after attachment is not swept in.
    /// </summary>
    public string? TargetAudienceFilterJson { get; set; }

    public ICollection<CampaignStep> Steps { get; set; } = new List<CampaignStep>();

    public ICollection<CampaignCustomer> CampaignCustomers { get; set; } = new List<CampaignCustomer>();
}
