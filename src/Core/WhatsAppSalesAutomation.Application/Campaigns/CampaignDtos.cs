using System.Text.Json.Serialization;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Common.Serialization;

namespace WhatsAppSalesAutomation.Application.Campaigns;

/// <summary><paramref name="ScheduledStartAt"/> is a real instant, always written as UTC with a trailing "Z"
/// (e.g. 2026-12-16T11:30:00Z); the screen shows it in the business's own timezone.
/// <paramref name="Readiness"/> says whether the campaign can start and send right now, and if not, why and what to do
/// (set by the campaigns controller for Draft, Scheduled and Running campaigns; null otherwise).</summary>
public record CampaignDto(
    Guid Id,
    string Name,
    string? Description,
    string Status,
    [property: JsonConverter(typeof(StrictUtcNullableDateTimeJsonConverter))] DateTime? ScheduledStartAt,
    Guid CreatedBy,
    DateTime? StartedAt,
    DateTime? StoppedAt,
    int AudienceCount,
    IReadOnlyList<CampaignStepDto> Steps,
    DateTime CreatedAt,
    DateTime? RetiredAt = null,
    string? RetiredReason = null,
    CampaignReadinessDto? Readiness = null,
    CampaignSuccessDto? Success = null);

/// <summary>How well a campaign is doing, counting follow-ups: <paramref name="ReachedCount"/> customers have been messaged at least once,
/// <paramref name="RepliedCount"/> of them replied, and <paramref name="RepliedAfterFollowUpCount"/> of those replied after a follow-up went out
/// (not to the first message). <paramref name="Percent"/> is replied / reached, whole percent; null while nobody has been messaged yet.</summary>
public record CampaignSuccessDto(int ReachedCount, int RepliedCount, int RepliedAfterFollowUpCount, int? Percent);

/// <summary>Why the campaign is being retired - required, at most <see cref="Max"/> characters.</summary>
public record RetireCampaignRequest(string Reason)
{
    public const int Max = 500;
}

public record CampaignStepDto(
    Guid Id,
    string StepType,
    int StepNumber,
    int DelayDaysAfterPrevious,
    string MessageText,
    Guid? MessageTemplateId,
    string? MessageTemplateName,
    bool IsActive,
    IReadOnlyList<Guid> MediaAssetIds);

/// <summary><paramref name="ScheduledStartAt"/> must carry its zone ("Z" or an offset such as +05:30); a value with no zone is
/// rejected - see <c>Campaign.ScheduledStartAt</c>.</summary>
/// <summary>The name for the copy; blank means "{original name} (copy)".</summary>
public record CloneCampaignRequest(string? Name);

public record CreateCampaignRequest(
    string Name, string? Description, [property: JsonConverter(typeof(StrictUtcNullableDateTimeJsonConverter))] DateTime? ScheduledStartAt);

/// <summary>
/// <paramref name="ScheduledStartAt"/> must carry its zone, same as on create. Passing <c>null</c> while the campaign is Scheduled drops it
/// back to Draft (see
/// <c>CampaignService.UpdateAsync</c>), since a Scheduled campaign with no date would otherwise never
/// come up for promotion again.
/// </summary>
public record UpdateCampaignRequest(
    string Name, string? Description, [property: JsonConverter(typeof(StrictUtcNullableDateTimeJsonConverter))] DateTime? ScheduledStartAt);

/// <summary><paramref name="StepType"/> is one of Initial, FollowUp1-4; a campaign may have at most one of each.
/// <paramref name="MessageText"/> is optional and no longer drives the send: customers see the approved Meta
/// template body, and its {{n}} variables are filled from that template's own body. A value given here is
/// kept only when no template is assigned yet.</summary>
public record UpsertCampaignStepRequest(
    string StepType,
    int DelayDaysAfterPrevious,
    string? MessageText,
    Guid? MessageTemplateId,
    IReadOnlyList<Guid> MediaAssetIds,
    bool IsActive = true);

/// <summary>
/// Either or both of <paramref name="TagNames"/> / <paramref name="CustomerIds"/> may be given; the
/// audience is their union. Matching is a one-time snapshot into <c>CampaignCustomers</c>, not a
/// live filter - see <c>Campaign.TargetAudienceFilterJson</c>.
/// </summary>
public record SetCampaignAudienceRequest(IReadOnlyList<string>? TagNames, IReadOnlyList<Guid>? CustomerIds);

public record SetCampaignAudienceResultDto(
    int TotalMatched,
    int AddedCount,
    int AlreadyAttachedCount,
    int NotOptedInCount);

public record CampaignProgressDto(Guid CampaignId, int TotalCustomers, IReadOnlyDictionary<string, int> ByStatus);

/// <summary>
/// One customer's row in a campaign's attached audience - the roster SetCampaignAudienceResultDto's
/// counts don't otherwise expose. <paramref name="CurrentStepNumber"/> is -1 until the first message
/// actually sends, matching CampaignCustomer's own default.
/// </summary>
public record CampaignAudienceMemberDto(
    Guid CustomerId,
    string PhoneNumberE164,
    string? FirstName,
    string? LastName,
    string Status,
    int CurrentStepNumber,
    DateTime? LastMessageSentAt,
    DateTime? NextFollowUpDueAt,
    string? StoppedReason,
    /// <summary>The customer's own opt-in status (PendingOptIn, WaitingForConsent, OptedIn, OptedOut) - separate from <paramref name="Status"/>, the campaign processing status.</summary>
    string OptInStatus);

/// <summary>
/// Query for GET campaigns/{id}/history. <see cref="PagedRequest.Search"/> matches the customer's
/// name/phone; <see cref="Status"/>/<see cref="StepNumber"/>/<see cref="TemplateName"/>/
/// <see cref="From"/>/<see cref="To"/> are additive column filters. <see cref="Status"/> is a
/// Message.Status (MessageStatus) name. From/To bound Message.CreatedAt by calendar day
/// (inclusive), regardless of the time-of-day given.
/// </summary>
public record CampaignHistoryQuery : PagedRequest
{
    public string? Status { get; init; }
    public int? StepNumber { get; init; }
    public string? TemplateName { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
}

/// <summary>One message this campaign has sent - the per-send detail behind
/// CampaignAudienceMemberDto's roster.</summary>
public record CampaignMessageHistoryEntryDto(
    Guid MessageId,
    Guid CustomerId,
    string PhoneNumberE164,
    string? FirstName,
    string? LastName,
    int? StepNumber,
    string? TemplateName,
    string? Text,
    string Status,
    string? FailureReason,
    DateTime? SentAt,
    DateTime? DeliveredAt,
    DateTime? ReadAt,
    DateTime CreatedAt);

/// <summary>Delivery outcome of one campaign step across the whole audience - who has it, who is
/// still due it, who never will. <see cref="Recipients"/> is the audience size; every other count
/// is a slice of it, so Queued+Sent+Delivered+Read+Failed+Upcoming+Blocked+WillNotReceive == Recipients.</summary>
public record CampaignStepDeliverySummaryDto(
    int StepNumber,
    string StepType,
    string? TemplateName,
    bool IsActive,
    int Recipients,
    int Queued,
    int Sent,
    int Delivered,
    int Read,
    int Failed,
    int Upcoming,
    int WillNotReceive,
    int Blocked = 0);

/// <summary>Query for GET campaigns/{id}/steps/{stepNumber}/recipients. <see cref="Outcome"/> is one of
/// the <see cref="CampaignStepOutcome"/> names.</summary>
public record CampaignStepRecipientQuery : PagedRequest
{
    public string? Outcome { get; init; }
}

/// <summary>One audience member's outcome for one step. <see cref="MessageId"/> is set once a message
/// exists for the step (the id to resend when <see cref="Outcome"/> is Failed).
/// <see cref="DueAt"/> is when an Upcoming step becomes eligible (null = next send run).
/// <see cref="Note"/> says why a WillNotReceive recipient will not get it, or why a Blocked one is being held back.</summary>
public record CampaignStepRecipientDto(
    Guid CustomerId,
    string PhoneNumberE164,
    string? FirstName,
    string? LastName,
    string Outcome,
    Guid? MessageId,
    string? FailureReason,
    DateTime? SentAt,
    DateTime? DeliveredAt,
    DateTime? ReadAt,
    DateTime? DueAt,
    string? Note);

public static class CampaignStepOutcome
{
    public const string Queued = "Queued";
    public const string Sent = "Sent";
    public const string Delivered = "Delivered";
    public const string Read = "Read";
    public const string Failed = "Failed";
    public const string Upcoming = "Upcoming";
    public const string WillNotReceive = "WillNotReceive";

    /// <summary>Due this step now, but the consent gate holds it back (no consent, incomplete record, or consent that does not
    /// cover a promotional template). Sends on its own once the customer's consent is fixed.</summary>
    public const string Blocked = "Blocked";
}

/// <summary>Who in the audience the campaign's first message cannot reach because of consent, so the tenant learns it before
/// pressing Start rather than from a campaign that silently sends nothing. <see cref="BlockedRecipients"/> is capped; <see cref="Blocked"/> is the full count.</summary>
public record CampaignConsentCheckDto(
    int StepNumber,
    string? TemplateName,
    string? TemplateCategory,
    int Recipients,
    int Blocked,
    IReadOnlyList<CampaignStepRecipientDto> BlockedRecipients);

/// <summary>One labelled fact inside a journey step.</summary>
public record CampaignJourneyDetailDto(string Label, string Value);

/// <summary>
/// One step of a customer's journey through a campaign. Dimension says which of the three separate things moved: "Consent" (the
/// customer's opt-in), "Campaign" (their processing status in this campaign) or "Message" (a send). State is the status they moved to.
/// </summary>
public record CampaignJourneyStepDto(
    string Key,
    string Title,
    string Dimension,
    string State,
    DateTime? OccurredAtUtc,
    string Summary,
    IReadOnlyList<CampaignJourneyDetailDto> Details);

/// <summary>A customer's journey through one campaign - consent, campaign status and every message - first step first.</summary>
public record CampaignCustomerJourneyDto(
    Guid CustomerId,
    string CustomerName,
    string PhoneNumberE164,
    string OptInStatus,
    string CampaignStatus,
    IReadOnlyList<CampaignJourneyStepDto> Steps);
