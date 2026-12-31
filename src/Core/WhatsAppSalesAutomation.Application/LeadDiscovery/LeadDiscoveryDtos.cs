using System.Text.Json.Serialization;
using WhatsAppSalesAutomation.Application.Common.Serialization;

namespace WhatsAppSalesAutomation.Application.LeadDiscovery;

public static class LeadDiscoveryLimits
{
    /// <summary>Upper bound on a profile's own batch size, whatever the plan allows - a run this large already
    /// takes many rounds of web research.</summary>
    public const int MaxBatchSize = 200;

    public const int MaxKeywords = 25;
    public const int MaxLocations = 25;
    public const int MaxAdditionalCriteria = 20;

    public const int TargetBusinessType = 200;
    public const int Description = 1000;
    public const int Keyword = 100;
    public const int Location = 200;
    public const int Criterion = 500;

    // DiscoveredLead column lengths.
    public const int BusinessName = 300;
    public const int BusinessType = 200;
    public const int ContactPerson = 200;
    public const int Address = 500;
    public const int City = 100;
    public const int State = 100;
    public const int Phone = 50;
    public const int PhoneE164 = 20;
    public const int PhoneKey = 15;
    public const int Email = 256;
    public const int Url = 2000;
    public const int ScoreRationale = 1000;

    /// <summary>LeadDiscoveryRun.Model.</summary>
    public const int Model = 100;

    /// <summary>Keeps the dedupe key indexes under SQL Server's 900-byte index key limit.</summary>
    public const int DedupeKey = 450;
}

/// <param name="PlanMaxBatchSize">The tenant's plan cap on new leads per run; null when no plan applies.</param>
/// <param name="SourceCampaignName">The configured source campaign's current name, or null when
/// <paramref name="SourceCampaignId"/> is unset or no longer resolves to an existing campaign - the UI's
/// cue to show a "campaign no longer exists" warning instead of a blank dropdown.</param>
/// <param name="SourceCampaignStatus">The source campaign's current Status (e.g. "Running", "Stopped"),
/// or null under the same conditions as <paramref name="SourceCampaignName"/>.</param>
/// <param name="AutoCampaignStartMode">"Immediate" or "NextDayWithTime" - see
/// LeadDiscoveryProfile.AutoCampaignStartMode.</param>
/// <param name="AutoCampaignStartTime">Required, and only meaningful, when
/// <paramref name="AutoCampaignStartMode"/> is "NextDayWithTime" - the tenant's own local time of day.</param>
public record LeadDiscoveryProfileDto(
    bool IsEnabled,
    string TargetBusinessType,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Locations,
    int BatchSize,
    int? PlanMaxBatchSize,
    IReadOnlyList<string> RequiredFields,
    bool PhoneRequired,
    bool EmailRequired,
    bool IndependentBusiness,
    int MinimumLeadScore,
    IReadOnlyList<string> AdditionalCriteria,
    bool AutoCampaignEnabled,
    Guid? SourceCampaignId,
    string? SourceCampaignName,
    string? SourceCampaignStatus,
    string AutoCampaignStartMode,
    TimeSpan? AutoCampaignStartTime,
    DateTime? UpdatedAt,
    string? Description = null,
    bool DndCheckEnabled = false,
    bool ConsentSmsEnabled = false,
    bool ConsentReminderEnabled = false,
    int ConsentReminderFirstDays = 3,
    int? ConsentReminderSecondDays = 7,
    /// <summary>How many days a customer has to answer the consent SMS: 14, or the length of the Auto-Campaign when that is shorter. A reminder can be set to any day before this one.</summary>
    int ConsentWindowDays = 14,
    bool AcceptsAyushmanBharat = false);

/// <summary>Body of PUT lead-discovery/profile. Replaces the whole profile. RequiredFields are
/// LeadDiscoveryFields names, in any case. <paramref name="SourceCampaignId"/> must reference an
/// existing, non-Stopped campaign whenever <paramref name="AutoCampaignEnabled"/> is true - see
/// SaveLeadDiscoveryProfileRequestValidator/LeadDiscoveryService.SaveProfileAsync.
/// <paramref name="AutoCampaignStartMode"/> is "Immediate" or "NextDayWithTime";
/// <paramref name="AutoCampaignStartTime"/> is required whenever it is "NextDayWithTime".</summary>
public record SaveLeadDiscoveryProfileRequest(
    bool IsEnabled,
    string TargetBusinessType,
    IReadOnlyList<string>? Keywords,
    IReadOnlyList<string>? Locations,
    int BatchSize,
    IReadOnlyList<string>? RequiredFields = null,
    bool PhoneRequired = true,
    bool EmailRequired = false,
    bool IndependentBusiness = false,
    int MinimumLeadScore = 60,
    IReadOnlyList<string>? AdditionalCriteria = null,
    bool AutoCampaignEnabled = false,
    Guid? SourceCampaignId = null,
    string AutoCampaignStartMode = "Immediate",
    TimeSpan? AutoCampaignStartTime = null,
    string? Description = null,
    bool DndCheckEnabled = false,
    bool ConsentSmsEnabled = false,
    bool ConsentReminderEnabled = false,
    int ConsentReminderFirstDays = 3,
    int? ConsentReminderSecondDays = 7,
    bool AcceptsAyushmanBharat = false);

/// <summary>What one lead discovery run cost and produced. <paramref name="EstimatedCostUsd"/> is the figure
/// the run was priced at when it ran; <paramref name="EstimatedCostLocal"/> is that converted to the tenant's
/// own currency for display, the same treatment PlanDto gives a plan price. <paramref name="ExecutionId"/> is the
/// Lead Discovery History execution that ran it - null for an old run that could not be matched to one.
/// <paramref name="CostPerLeadUsd"/>/<paramref name="CostPerLeadLocal"/> are the run's cost divided by the leads it
/// saved (as LeadDiscoverySpendPeriodDto.CostPerLeadUsd does for a period) - zero when it saved none.</summary>
public record LeadDiscoveryRunDto(
    Guid Id,
    DateTime RanAtUtc,
    string Model,
    int Rounds,
    int CandidatesConsidered,
    int LeadsSaved,
    int Duplicates,
    int Rejected,
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheWriteTokens,
    int WebSearches,
    int WebFetches,
    decimal EstimatedCostUsd,
    decimal EstimatedCostLocal,
    Guid? ExecutionId,
    decimal CostPerLeadUsd,
    decimal CostPerLeadLocal,
    /// <summary>The web-search part of <paramref name="EstimatedCostLocal"/>; null on a run from before the split was recorded.</summary>
    decimal? SearchCostLocal = null,
    /// <summary>The token part of <paramref name="EstimatedCostLocal"/> (the total less searches); null when the split was not recorded.</summary>
    decimal? TokensCostLocal = null,
    /// <summary>What the research said about the run in the agent's own words - which rules it ran into, why it found fewer than asked for or none.
    /// One line per round. Null when it gave none, or on a run from before it was recorded.</summary>
    string? ResearchNote = null);

/// <param name="CostPerLeadUsd">Zero when the period saved no leads.</param>
public record LeadDiscoverySpendPeriodDto(
    int Runs,
    int LeadsSaved,
    decimal EstimatedCostUsd,
    decimal EstimatedCostLocal,
    decimal CostPerLeadUsd);

/// <summary>The tenant's lead discovery spend. An estimate priced from configured list rates when each run
/// happened - close, but the platform's own provider bill is the authority.</summary>
public record LeadDiscoverySpendDto(
    string CurrencyCode,
    string CurrencySymbol,
    LeadDiscoverySpendPeriodDto CurrentMonth,
    LeadDiscoverySpendPeriodDto AllTime,
    DateTime? LastRunAtUtc);

/// <summary>One discovered lead, in the output shape lead discovery promises.</summary>
public record DiscoveredLeadDto(
    Guid Id,
    string BusinessName,
    string BusinessType,
    string? ContactPerson,
    string? Address,
    string? City,
    string? State,
    string? Phone,
    string? Email,
    string? Website,
    string SourceUrl,
    bool PhoneVerified,
    string? PhoneSourceUrl,
    string QualificationStatus,
    int LeadScore,
    string? ScoreRationale,
    /// <summary>The CRM customer created for this business, or null when it had no usable phone number.</summary>
    Guid? CustomerId,
    DateTime DiscoveredAt,
    /// <summary>The Lead Discovery History execution (batch) that found this business.</summary>
    Guid? ExecutionId = null,
    /// <summary>NotChecked, Pending, Pass, Fail or Error - the DND / outreach-eligibility check on its number. Fail is a rejected number (no customer was created), Error a check that could not be completed.</summary>
    string VerificationStatus = "NotChecked",
    string? VerificationReasonCode = null,
    string? VerificationReason = null,
    DateTime? VerifiedAtUtc = null,
    /// <summary>The campaign this business's customer was most recently added to, if any.</summary>
    string? CampaignName = null);

/// <summary>One auto-campaign enrollment outcome for one discovered customer - the admin-facing audit
/// trail behind LeadDiscoveryProfile.AutoCampaignEnabled. <paramref name="Status"/> is "Started",
/// "Skipped" or "Failed"; <paramref name="Reason"/> explains a Skipped or Failed row.</summary>
public record AutoCampaignEnrollmentDto(
    Guid Id,
    Guid DiscoveredLeadId,
    string? BusinessName,
    Guid CustomerId,
    Guid? SourceCampaignId,
    string? SourceCampaignName,
    Guid? ExecutionCampaignId,
    string? ExecutionCampaignName,
    [property: JsonConverter(typeof(WallClockDateTimeJsonConverter))] DateTime ExecutionDateLocal,
    string Status,
    string? Reason,
    DateTime CreatedAt);
