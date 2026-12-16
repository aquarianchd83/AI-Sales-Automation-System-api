using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Campaigns;

/// <summary>The rules for when a scheduled campaign may start by itself.</summary>
public static class CampaignScheduling
{
    /// <summary>
    /// How long after its start time a Scheduled campaign may still be started by the background job. Past this it is
    /// "missed": nothing starts on its own, and the tenant chooses between Start now and a new time. A late job (it was off,
    /// or only runs once a day) must not suddenly send to hundreds of people hours or days after the time the tenant picked.
    /// </summary>
    public static readonly TimeSpan MissedStartGrace = TimeSpan.FromMinutes(60);

    /// <summary>True when the start time is far enough in the past that the job will no longer start the campaign.</summary>
    public static bool IsMissed(DateTime? scheduledStartAtUtc, DateTime nowUtc) =>
        scheduledStartAtUtc is { } start && nowUtc > start + MissedStartGrace;

    /// <summary>A Scheduled campaign whose start time has been missed.</summary>
    public static bool IsMissed(Campaign campaign, DateTime nowUtc) =>
        campaign.Status == CampaignStatus.Scheduled && IsMissed(campaign.ScheduledStartAt, nowUtc);
}
