namespace WhatsAppSalesAutomation.Application.Campaigns;

/// <summary>A button next to a reason. <paramref name="Code"/> is what the screen acts on: TurnJobOn, ChangeJobSchedule,
/// ChangeSchedule, StartNow, OpenMessage, AddCustomers, AddCredits or ReviewPlan.</summary>
public record CampaignReadinessAction(string Code, string Label);

/// <summary>One thing stopping a campaign. <paramref name="Message"/> says what is wrong in plain words;
/// <paramref name="Suggestion"/> says what to do about it.</summary>
public record CampaignReadinessIssue(string Code, string Message, string Suggestion, CampaignReadinessAction? Action);

/// <summary>One condition that was looked at, shown in the hover list - passed or not.</summary>
public record CampaignReadinessCheck(string Code, string Label, bool Passed, string? Detail = null);

/// <summary>
/// Whether a campaign can start and send right now. <paramref name="IsReady"/> is true only when every check passes.
/// <paramref name="StartMissed"/> marks a Scheduled campaign whose start time passed by more than the grace period, so it
/// will not start by itself. <paramref name="JobNextRunAtUtc"/> is when the background job next fires after the start time
/// (UTC with Z), shown when it is too late for the campaign.
/// </summary>
public record CampaignReadinessDto(
    bool IsReady,
    bool StartMissed,
    DateTime? JobNextRunAtUtc,
    IReadOnlyList<CampaignReadinessIssue> Issues,
    IReadOnlyList<CampaignReadinessCheck> Checks);
