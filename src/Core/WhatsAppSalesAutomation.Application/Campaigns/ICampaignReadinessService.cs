namespace WhatsAppSalesAutomation.Application.Campaigns;

/// <summary>Works out, for the calling tenant's campaigns, whether each is ready to start and send - and if not, why and what to do.</summary>
public interface ICampaignReadinessService
{
    /// <summary>Readiness for Draft, Scheduled and Running campaigns of the calling tenant. Other campaigns (and ids that are
    /// not this tenant's) are left out of the result.</summary>
    Task<IReadOnlyDictionary<Guid, CampaignReadinessDto>> EvaluateAsync(IReadOnlyCollection<Guid> campaignIds, CancellationToken cancellationToken = default);
}
