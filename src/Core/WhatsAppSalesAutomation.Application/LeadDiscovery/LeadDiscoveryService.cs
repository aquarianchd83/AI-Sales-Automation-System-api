using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Billing;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Application.Tenancy;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.LeadDiscovery;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.LeadDiscovery;

public class LeadDiscoveryService : ILeadDiscoveryService
{
    /// <summary>Every stored lead passed qualification - rejected candidates are never saved.</summary>
    private const string QualifiedStatus = "Qualified";

    private readonly IApplicationDbContext _context;
    private readonly ITenantContext _tenantContext;
    private readonly IPlanLimitsService _planLimits;
    private readonly IDateTimeProvider _dateTime;
    private readonly IValidator<SaveLeadDiscoveryProfileRequest> _saveValidator;
    private readonly ITenantJobProvisioner _jobProvisioner;
    private readonly ILogger<LeadDiscoveryService> _logger;

    public LeadDiscoveryService(
        IApplicationDbContext context,
        ITenantContext tenantContext,
        IPlanLimitsService planLimits,
        IDateTimeProvider dateTime,
        IValidator<SaveLeadDiscoveryProfileRequest> saveValidator,
        ITenantJobProvisioner jobProvisioner,
        ILogger<LeadDiscoveryService> logger)
    {
        _context = context;
        _tenantContext = tenantContext;
        _planLimits = planLimits;
        _dateTime = dateTime;
        _saveValidator = saveValidator;
        _jobProvisioner = jobProvisioner;
        _logger = logger;
    }

    public async Task<LeadDiscoveryProfileDto> GetProfileAsync(CancellationToken cancellationToken = default)
    {
        var tenantId = CurrentTenantId();
        var profile = await _context.LeadDiscoveryProfiles.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var planLimit = await _planLimits.GetLeadDiscoveryBatchLimitAsync(tenantId, cancellationToken);
        var (sourceCampaignName, sourceCampaignStatus) = await ResolveSourceCampaignAsync(tenantId, profile?.SourceCampaignId, cancellationToken);

        var windowDays = await ResolveConsentWindowDaysAsync(profile?.SourceCampaignId, cancellationToken);
        return ToDto(profile ?? new LeadDiscoveryProfile(), planLimit, sourceCampaignName, sourceCampaignStatus, windowDays);
    }

    public async Task<LeadDiscoveryProfileDto> SaveProfileAsync(SaveLeadDiscoveryProfileRequest request, CancellationToken cancellationToken = default)
    {
        await _saveValidator.ValidateAndThrowAsync(request, cancellationToken);

        var tenantId = CurrentTenantId();
        var planLimit = await _planLimits.GetLeadDiscoveryBatchLimitAsync(tenantId, cancellationToken);
        if (request.BatchSize > planLimit)
            throw new PlanLimitExceededException($"Your plan allows up to {planLimit} discovered leads per run. Upgrade to raise the batch size.");

        // Only an existing, non-Stopped campaign may be the source - re-checked here (not just in the
        // UI) because this is the one place a request could turn auto campaign on with a stale or
        // never-real campaign id. The syntactic "enabled with nothing selected" case is already caught
        // by SaveLeadDiscoveryProfileRequestValidator above.
        string? sourceCampaignName = null;
        string? sourceCampaignStatus = null;
        if (request.AutoCampaignEnabled)
        {
            var sourceCampaignId = request.SourceCampaignId!.Value;
            var sourceCampaign = await _context.Campaigns.AsNoTracking()
                .Where(c => c.Id == sourceCampaignId && c.TenantId == tenantId)
                .Select(c => new { c.Name, c.Status })
                .FirstOrDefaultAsync(cancellationToken);

            if (sourceCampaign is null)
                throw new NotFoundException(nameof(Campaign), sourceCampaignId);
            if (sourceCampaign.Status == CampaignStatus.Stopped)
                throw new ConflictException($"Campaign '{sourceCampaign.Name}' is Stopped and cannot be used as an auto campaign source.");

            sourceCampaignName = sourceCampaign.Name;
            sourceCampaignStatus = sourceCampaign.Status.ToString();
        }

        // A reminder can only go while the consent link is open, and that is never longer than the Auto-Campaign: a date past its close is refused here
        // rather than saved and never sent.
        if (request.ConsentSmsEnabled && request.ConsentReminderEnabled)
        {
            var reminderWindowDays = await ResolveConsentWindowDaysAsync(request.AutoCampaignEnabled ? request.SourceCampaignId : null, cancellationToken);
            if (!Consent.ConsentWindow.Fits(request.ConsentReminderFirstDays, reminderWindowDays)
                || (request.ConsentReminderSecondDays is { } second && !Consent.ConsentWindow.Fits(second, reminderWindowDays)))
            {
                throw new FluentValidation.ValidationException(new[]
                {
                    new FluentValidation.Results.ValidationFailure(nameof(request.ConsentReminderFirstDays),
                        $"Customers have {reminderWindowDays} days to answer, so a reminder must go by day {Consent.ConsentWindow.LastReminderDay(reminderWindowDays)}.")
                });
            }
        }

        var profile = await _context.LeadDiscoveryProfiles.FirstOrDefaultAsync(cancellationToken);
        if (profile is null)
        {
            profile = new LeadDiscoveryProfile { TenantId = tenantId };
            _context.LeadDiscoveryProfiles.Add(profile);
        }

        profile.IsEnabled = request.IsEnabled;
        profile.TargetBusinessType = request.TargetBusinessType.Trim();
        profile.Description = TenantBusinessDetails.Clean(request.Description);
        profile.Keywords = TenantBusinessDetails.NormalizeKeywords(request.Keywords);
        profile.Locations = TenantBusinessDetails.NormalizeKeywords(request.Locations);
        profile.BatchSize = request.BatchSize;
        profile.RequiredFields = (request.RequiredFields ?? Array.Empty<string>())
            .Select(LeadDiscoveryFields.Canonical)
            .OfType<string>()
            .Distinct()
            .ToList();
        profile.PhoneRequired = request.PhoneRequired;
        profile.EmailRequired = request.EmailRequired;
        profile.IndependentBusiness = request.IndependentBusiness;
        profile.MinimumLeadScore = request.MinimumLeadScore;
        profile.AdditionalCriteria = TenantBusinessDetails.NormalizeKeywords(request.AdditionalCriteria);
        profile.AutoCampaignEnabled = request.AutoCampaignEnabled;
        profile.SourceCampaignId = request.SourceCampaignId;
        // Already validated as a real enum name by SaveLeadDiscoveryProfileRequestValidator.
        profile.AutoCampaignStartMode = Enum.Parse<LeadDiscoveryCampaignStartMode>(request.AutoCampaignStartMode, ignoreCase: true);
        profile.AutoCampaignStartTime = request.AutoCampaignStartTime;
        profile.DndCheckEnabled = request.DndCheckEnabled;
        profile.AcceptsAyushmanBharat = request.AcceptsAyushmanBharat;
        profile.ConsentSmsEnabled = request.ConsentSmsEnabled;
        profile.ConsentReminderEnabled = request.ConsentReminderEnabled;
        profile.ConsentReminderFirstDays = request.ConsentReminderFirstDays;
        profile.ConsentReminderSecondDays = request.ConsentReminderSecondDays;

        await _context.SaveChangesAsync(cancellationToken);

        // The lead discovery job is created with the profile - until it exists there is nothing for the job to search for.
        // Never fails the save: the profile is stored, and the daily reconcile puts the job right if Hangfire was unavailable.
        try
        {
            await _jobProvisioner.SyncTenantAsync(tenantId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not create the lead discovery job of tenant {TenantId} after its profile was saved; the next reconcile will", tenantId);
        }

        var windowDays = await ResolveConsentWindowDaysAsync(profile.SourceCampaignId, cancellationToken);
        return ToDto(profile, planLimit, sourceCampaignName, sourceCampaignStatus, windowDays);
    }

    public async Task<PagedResult<DiscoveredLeadDto>> GetDiscoveredLeadsAsync(
        PagedRequest request, int? minScore = null, string? verificationStatus = null, CancellationToken cancellationToken = default)
    {
        var query = _context.DiscoveredLeads.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim();
            query = query.Where(l => l.BusinessName.Contains(search) || l.BusinessType.Contains(search) || (l.City != null && l.City.Contains(search)));
        }

        if (minScore is { } score)
            query = query.Where(l => l.LeadScore >= score);

        if (!string.IsNullOrWhiteSpace(verificationStatus))
        {
            if (!Enum.TryParse<LeadDiscoveryVerificationStatus>(verificationStatus, ignoreCase: true, out var status))
                throw new FluentValidation.ValidationException($"Unknown verification status '{verificationStatus}'.");

            query = status == LeadDiscoveryVerificationStatus.NotChecked
                ? query.Where(l => !_context.LeadDiscoveryExecutionCustomers.Any(
                    r => r.DiscoveredLeadId == l.Id && r.VerificationStatus != LeadDiscoveryVerificationStatus.NotChecked))
                : query.Where(l => _context.LeadDiscoveryExecutionCustomers.Any(
                    r => r.DiscoveredLeadId == l.Id && r.VerificationStatus == status));
        }

        var leads = await query
            .OrderByDescending(l => l.CreatedAt)
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var totalCount = await query.CountForPageAsync(request.Page, request.PageSize, leads.Count, cancellationToken);

        return new PagedResult<DiscoveredLeadDto>(await WithResultsAsync(leads, cancellationToken), totalCount, request.Page, request.PageSize);
    }

    /// <summary>
    /// Adds to each lead what the discovery did with it: the batch (execution) that found it, how its number came out of the DND
    /// check and why, when it was checked, and the campaign its customer joined. A lead whose number was rejected has no customer and
    /// stays listed, so the paid discovery can be reconciled against what it produced.
    /// </summary>
    private async Task<List<DiscoveredLeadDto>> WithResultsAsync(List<DiscoveredLead> leads, CancellationToken cancellationToken)
    {
        var leadIds = leads.Select(l => l.Id).ToList();
        var rows = await _context.LeadDiscoveryExecutionCustomers.AsNoTracking()
            .Where(r => r.DiscoveredLeadId != null && leadIds.Contains(r.DiscoveredLeadId.Value))
            .OrderBy(r => r.CreatedAt)
            .Select(r => new { LeadId = r.DiscoveredLeadId!.Value, r.ExecutionId, r.VerificationStatus, r.VerificationReasonCode, r.VerificationReason, r.VerifiedAtUtc })
            .ToListAsync(cancellationToken);
        var byLead = rows.GroupBy(r => r.LeadId).ToDictionary(g => g.Key, g => g.ToList());

        var customerIds = leads.Where(l => l.CustomerId != null).Select(l => l.CustomerId!.Value).ToList();
        var memberships = customerIds.Count == 0
            ? new List<(Guid CustomerId, Guid CampaignId)>()
            : (await _context.CampaignCustomers.AsNoTracking()
                    .Where(cc => customerIds.Contains(cc.CustomerId))
                    .OrderByDescending(cc => cc.CreatedAt)
                    .Select(cc => new { cc.CustomerId, cc.CampaignId })
                    .ToListAsync(cancellationToken))
                .Select(m => (m.CustomerId, m.CampaignId)).ToList();
        var campaignIds = memberships.Select(m => m.CampaignId).Distinct().ToList();
        var campaignNames = campaignIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _context.Campaigns.AsNoTracking().Where(c => campaignIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);

        return leads.Select(lead =>
        {
            var dto = ToDto(lead);
            if (byLead.TryGetValue(lead.Id, out var leadRows))
            {
                // The batch is the execution that first recorded the lead; the check result is the latest one on record.
                var latest = leadRows[^1];
                dto = dto with
                {
                    ExecutionId = leadRows[0].ExecutionId,
                    VerificationStatus = latest.VerificationStatus.ToString(),
                    VerificationReasonCode = latest.VerificationReasonCode,
                    VerificationReason = latest.VerificationReason,
                    VerifiedAtUtc = latest.VerifiedAtUtc
                };
            }

            if (lead.CustomerId is { } customerId)
            {
                var membership = memberships.FirstOrDefault(m => m.CustomerId == customerId);
                if (membership != default && campaignNames.TryGetValue(membership.CampaignId, out var campaignName))
                    dto = dto with { CampaignName = campaignName };
            }

            return dto;
        }).ToList();
    }

    public async Task<PagedResult<LeadDiscoveryRunDto>> GetRunsAsync(PagedRequest request, CancellationToken cancellationToken = default)
    {
        var pricing = await ResolvePricingAsync(cancellationToken);
        var query = _context.LeadDiscoveryRuns.AsNoTracking();

        var runs = await query
            .OrderByDescending(r => r.RanAtUtc)
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var totalCount = await query.CountForPageAsync(request.Page, request.PageSize, runs.Count, cancellationToken);

        return new PagedResult<LeadDiscoveryRunDto>(
            runs.Select(r => ToDto(r, pricing)).ToList(), totalCount, request.Page, request.PageSize);
    }

    public async Task<PagedResult<AutoCampaignEnrollmentDto>> GetAutoCampaignEnrollmentsAsync(PagedRequest request, CancellationToken cancellationToken = default)
    {
        var query = _context.AutoCampaignEnrollments.AsNoTracking();

        var page = await query
            .OrderByDescending(e => e.CreatedAt)
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var totalCount = await query.CountForPageAsync(request.Page, request.PageSize, page.Count, cancellationToken);

        var leadIds = page.Select(e => e.DiscoveredLeadId).Distinct().ToList();
        var campaignIds = page.SelectMany(e => new[] { e.SourceCampaignId, e.ExecutionCampaignId })
            .OfType<Guid>().Distinct().ToList();

        var businessNamesByLeadId = await _context.DiscoveredLeads.AsNoTracking()
            .Where(l => leadIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.BusinessName, cancellationToken);

        var campaignNamesById = await _context.Campaigns.AsNoTracking()
            .Where(c => campaignIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);

        var items = page.Select(e => new AutoCampaignEnrollmentDto(
            e.Id,
            e.DiscoveredLeadId,
            businessNamesByLeadId.GetValueOrDefault(e.DiscoveredLeadId),
            e.CustomerId,
            e.SourceCampaignId,
            e.SourceCampaignId is { } srcId ? campaignNamesById.GetValueOrDefault(srcId) : null,
            e.ExecutionCampaignId,
            e.ExecutionCampaignId is { } execId ? campaignNamesById.GetValueOrDefault(execId) : null,
            e.ExecutionDateLocal,
            e.Status.ToString(),
            e.Reason,
            e.CreatedAt)).ToList();

        return new PagedResult<AutoCampaignEnrollmentDto>(items, totalCount, request.Page, request.PageSize);
    }

    public async Task<LeadDiscoverySpendDto> GetSpendAsync(CancellationToken cancellationToken = default)
    {
        var pricing = await ResolvePricingAsync(cancellationToken);
        var runs = _context.LeadDiscoveryRuns.AsNoTracking();

        // Start of the current UTC calendar month - the same "resets on the 1st" definition
        // PlanLimitsService uses for the monthly message allowance, so the two read alike.
        var now = _dateTime.UtcNow;
        var monthStartUtc = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var currentMonth = await SummariseAsync(runs.Where(r => r.RanAtUtc >= monthStartUtc), pricing, cancellationToken);
        var allTime = await SummariseAsync(runs, pricing, cancellationToken);

        var lastRunAtUtc = allTime.Runs == 0 ? (DateTime?)null : await runs.MaxAsync(r => r.RanAtUtc, cancellationToken);

        return new LeadDiscoverySpendDto(pricing.CurrencyCode, pricing.CurrencySymbol, currentMonth, allTime, lastRunAtUtc);
    }

    /// <summary>Aggregated with scalar queries rather than one grouped projection - see this codebase's
    /// EF Core note about operators chained after a projection.</summary>
    private static async Task<LeadDiscoverySpendPeriodDto> SummariseAsync(
        IQueryable<LeadDiscoveryRun> runs, RegionalPricing pricing, CancellationToken cancellationToken)
    {
        var count = await runs.CountAsync(cancellationToken);
        if (count == 0)
            return new LeadDiscoverySpendPeriodDto(0, 0, 0m, 0m, 0m);

        var leads = await runs.SumAsync(r => r.LeadsSaved, cancellationToken);
        var usd = await runs.SumAsync(r => r.EstimatedCostUsd, cancellationToken);

        return new LeadDiscoverySpendPeriodDto(
            count,
            leads,
            usd,
            ToLocal(usd, pricing),
            leads == 0 ? 0m : Math.Round(usd / leads, 6, MidpointRounding.AwayFromZero));
    }

    /// <summary>The tenant's own currency, from its Country - falls back to USD like every other price in
    /// this application (see RegionalPricingCatalog.Resolve).</summary>
    private async Task<RegionalPricing> ResolvePricingAsync(CancellationToken cancellationToken)
    {
        var tenantId = CurrentTenantId();

        var countryCode = await _context.Tenants
            .Where(t => t.Id == tenantId)
            .Select(t => t.CountryCode)
            .FirstOrDefaultAsync(cancellationToken);

        return RegionalPricingCatalog.Resolve(countryCode);
    }

    private static decimal ToLocal(decimal usd, RegionalPricing pricing) =>
        Math.Round(usd * pricing.RateToUsd, 2, MidpointRounding.AwayFromZero);

    private Guid CurrentTenantId() =>
        _tenantContext.TenantId ?? throw new InvalidOperationException("Lead discovery requires a tenant in scope.");

    /// <summary>Both null when <paramref name="sourceCampaignId"/> is null or no longer resolves to an
    /// existing campaign for this tenant - the UI's cue to show a "campaign no longer exists" warning
    /// rather than a blank name.</summary>
    private async Task<(string? Name, string? Status)> ResolveSourceCampaignAsync(
        Guid tenantId, Guid? sourceCampaignId, CancellationToken cancellationToken)
    {
        if (sourceCampaignId is not { } id)
            return (null, null);

        var campaign = await _context.Campaigns.AsNoTracking()
            .Where(c => c.Id == id && c.TenantId == tenantId)
            .Select(c => new { c.Name, c.Status })
            .FirstOrDefaultAsync(cancellationToken);

        return campaign is null ? (null, null) : (campaign.Name, campaign.Status.ToString());
    }

    /// <summary>The days a customer has to answer the consent SMS for the Auto-Campaign chosen: the default, cut to the campaign's own length when
    /// that is shorter (see <see cref="Consent.ConsentWindow"/>). The reminder days the profile offers never reach past it.</summary>
    private async Task<int> ResolveConsentWindowDaysAsync(Guid? sourceCampaignId, CancellationToken cancellationToken)
    {
        var defaultDays = new Consent.ConsentPageOptions().TokenLifetimeDays;
        if (sourceCampaignId is not { } id)
            return defaultDays;
        var delays = await _context.CampaignSteps.AsNoTracking()
            .Where(s => s.CampaignId == id && s.IsActive)
            .Select(s => s.DelayDaysAfterPrevious)
            .ToListAsync(cancellationToken);
        return Consent.ConsentWindow.Days(defaultDays, delays);
    }

    private static LeadDiscoveryProfileDto ToDto(LeadDiscoveryProfile p, int? planLimit, string? sourceCampaignName, string? sourceCampaignStatus, int consentWindowDays) => new(
        p.IsEnabled, p.TargetBusinessType, p.Keywords, p.Locations, p.BatchSize, planLimit, p.RequiredFields,
        p.PhoneRequired, p.EmailRequired, p.IndependentBusiness, p.MinimumLeadScore, p.AdditionalCriteria,
        p.AutoCampaignEnabled, p.SourceCampaignId, sourceCampaignName, sourceCampaignStatus,
        p.AutoCampaignStartMode.ToString(), p.AutoCampaignStartTime,
        p.UpdatedAt ?? (p.CreatedAt == default ? null : p.CreatedAt), p.Description, p.DndCheckEnabled, p.ConsentSmsEnabled,
        p.ConsentReminderEnabled, p.ConsentReminderFirstDays, p.ConsentReminderSecondDays, consentWindowDays, p.AcceptsAyushmanBharat);

    private static DiscoveredLeadDto ToDto(DiscoveredLead l) => new(
        l.Id, l.BusinessName, l.BusinessType, l.ContactPerson, l.Address, l.City, l.State, l.Phone, l.Email,
        l.Website, l.SourceUrl, l.PhoneVerified, l.PhoneSourceUrl, QualifiedStatus, l.LeadScore, l.ScoreRationale,
        l.CustomerId, l.CreatedAt);

    /// <summary>Shared with LeadDiscoveryHistoryService, which shows an execution's run on its detail.</summary>
    internal static LeadDiscoveryRunDto ToDto(LeadDiscoveryRun r, RegionalPricing pricing) => new(
        r.Id, r.RanAtUtc, r.Model, r.Rounds, r.CandidatesConsidered, r.LeadsSaved, r.Duplicates, r.Rejected,
        r.InputTokens, r.OutputTokens, r.CacheReadTokens, r.CacheWriteTokens, r.WebSearches, r.WebFetches,
        r.EstimatedCostUsd, ToLocal(r.EstimatedCostUsd, pricing), r.ExecutionId,
        CostPerLead(r.EstimatedCostUsd, r.LeadsSaved, 1m, decimals: 6),
        CostPerLead(r.EstimatedCostUsd, r.LeadsSaved, pricing.RateToUsd, decimals: 4),
        r.SearchCostUsd is { } searchUsd ? ToLocal(searchUsd, pricing) : null,
        r.SearchCostUsd is { } searchPart ? ToLocal(r.EstimatedCostUsd - searchPart, pricing) : null,
        r.ResearchNote);

    /// <summary>Six places in USD, like the spend summary's CostPerLeadUsd; four in the local currency rather
    /// than ToLocal's two, because a cheap run's per-lead cost can be a fraction of a cent.</summary>
    private static decimal CostPerLead(decimal usd, int leads, decimal rate, int decimals) =>
        leads == 0 ? 0m : Math.Round(usd * rate / leads, decimals, MidpointRounding.AwayFromZero);
}
