using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Credits;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Dashboard;

/// <summary>
/// Every count the tenant home screen shows, in one answer. Each number is the same one the matching list endpoint's
/// <c>totalCount</c> gives (same tenant filter, same join to live customers, same status/stage/score filter), so the screen
/// reads the same as before, from one request instead of fourteen.
/// </summary>
/// <param name="Templates">Null when the tenant's plan does not let it see message templates (the list endpoint answers 403 then).</param>
public sealed record DashboardCountsDto(
    int Customers,
    int OpenConversations,
    int EscalatedConversations,
    int PendingHandoffs,
    int? Templates,
    int DemosScheduled,
    int TotalLeads,
    IReadOnlyDictionary<string, int> LeadStages,
    IReadOnlyDictionary<string, int> LeadBands);

public interface IDashboardSummaryService
{
    Task<DashboardCountsDto> GetCountsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Builds <see cref="DashboardCountsDto"/> in a handful of grouped queries and keeps it for <see cref="Lifetime"/> per tenant, so a
/// team that keeps opening the home screen costs the database one round of counts every half minute, not one per visit.
/// The cache key always carries the tenant id; a request with no tenant (the platform admin) is never cached.
/// </summary>
public sealed class DashboardSummaryService : IDashboardSummaryService
{
    /// <summary>How old a dashboard number can be at most. Short, because nothing invalidates it: a new customer shows up within this.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly IApplicationDbContext _context;
    private readonly ITenantContext _tenant;
    private readonly IFeatureAccessService _features;
    private readonly IMemoryCache _cache;

    public DashboardSummaryService(IApplicationDbContext context, ITenantContext tenant, IFeatureAccessService features, IMemoryCache cache)
    {
        _context = context;
        _tenant = tenant;
        _features = features;
        _cache = cache;
    }

    public static string CacheKey(Guid tenantId) => $"dashboard-counts:{tenantId:N}";

    public async Task<DashboardCountsDto> GetCountsAsync(CancellationToken cancellationToken = default)
    {
        if (_tenant.TenantId is not { } tenantId)
            return await LoadAsync(null, cancellationToken);

        var key = CacheKey(tenantId);
        if (_cache.TryGetValue(key, out DashboardCountsDto? cached) && cached is not null)
            return cached;

        var counts = await LoadAsync(tenantId, cancellationToken);
        _cache.Set(key, counts, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime, Size = 1 });
        return counts;
    }

    private async Task<DashboardCountsDto> LoadAsync(Guid? tenantId, CancellationToken ct)
    {
        // Every query below goes through the ordinary tenant query filter, exactly like the list endpoints. Queries run one
        // after another: a DbContext does not allow two at once.
        var customers = await _context.Customers.AsNoTracking().CountAsync(ct);

        var conversationsByStatus = await (
                from c in _context.Conversations.AsNoTracking()
                join cust in _context.Customers.AsNoTracking() on c.CustomerId equals cust.Id
                where c.Status == ConversationStatus.Open || c.Status == ConversationStatus.Escalated
                group c by c.Status into g
                select new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var pendingHandoffs = await _context.HumanHandoffs.AsNoTracking().CountAsync(h => h.Status == HandoffStatus.Pending, ct);

        int? templates = null;
        if (tenantId is null || await _features.CanViewAsync(tenantId.Value, PlatformFeature.WhatsAppMessaging, ct))
            templates = await _context.MessageTemplates.AsNoTracking().CountAsync(ct);

        // Same as GET /bookings?outstanding=true: test bookings left out, Done ones are no longer "scheduled".
        var demosScheduled = await _context.NextStepBookings.AsNoTracking().CountAsync(b => !b.IsTest && b.Status != BookingStatus.Done, ct);

        var leadRows = await (
                from l in _context.Leads.AsNoTracking()
                join cust in _context.Customers.AsNoTracking() on l.CustomerId equals cust.Id
                group l by new { l.Stage, l.Score } into g
                select new { g.Key.Stage, g.Key.Score, Count = g.Count() })
            .ToListAsync(ct);

        var stages = Enum.GetValues<LeadStage>().ToDictionary(s => s.ToString(), s => leadRows.Where(r => r.Stage == s).Sum(r => r.Count));
        var bands = Enum.GetValues<LeadScoreBand>().ToDictionary(b => b.ToString(), b => leadRows.Where(r => r.Score == b).Sum(r => r.Count));

        return new DashboardCountsDto(
            customers,
            conversationsByStatus.FirstOrDefault(r => r.Status == ConversationStatus.Open)?.Count ?? 0,
            conversationsByStatus.FirstOrDefault(r => r.Status == ConversationStatus.Escalated)?.Count ?? 0,
            pendingHandoffs,
            templates,
            demosScheduled,
            leadRows.Sum(r => r.Count),
            stages,
            bands);
    }
}
