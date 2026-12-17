using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Application.SendIssues;

/// <summary><paramref name="State"/>: open (default), resolved or all. <paramref name="From"/> and <paramref name="To"/> filter on last seen, UTC.</summary>
public record SendIssueQuery(Guid? TenantId, string? Code, string? State, DateTime? From, DateTime? To, string? Search, int Page = 1, int PageSize = 50, string? SortBy = null, string? SortDir = null);

public record SendIssueDto(
    Guid Id,
    Guid TenantId,
    string TenantName,
    Guid? CampaignId,
    string? CampaignName,
    string? CustomerName,
    string? MaskedPhone,
    int? StepNumber,
    string? JobType,
    string Code,
    string Reason,
    string Fix,
    string? Detail,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    int Occurrences,
    DateTime? ResolvedAtUtc);

public record SendIssueCodeCountDto(string Code, int Count);

/// <summary>The open issues right now.</summary>
public record SendIssueSummaryDto(int Open, int TenantsAffected, IReadOnlyList<SendIssueCodeCountDto> ByCode);

public interface ISendIssueQueryService
{
    Task<PagedResult<SendIssueDto>> GetPagedAsync(SendIssueQuery query, CancellationToken cancellationToken = default);

    Task<SendIssueSummaryDto> GetSummaryAsync(Guid? tenantId, CancellationToken cancellationToken = default);

    /// <summary>Closes these open issues by hand. Returns how many were open (already closed ones are skipped).</summary>
    Task<int> ResolveAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}

public class SendIssueQueryService : ISendIssueQueryService
{
    private const int MaxPageSize = 100;
    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;

    public SendIssueQueryService(IApplicationDbContext context, IDateTimeProvider dateTime)
    {
        _context = context;
        _dateTime = dateTime;
    }

    public async Task<PagedResult<SendIssueDto>> GetPagedAsync(SendIssueQuery q, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, q.Page);
        var size = Math.Clamp(q.PageSize <= 0 ? 50 : q.PageSize, 1, MaxPageSize);
        var filtered = Filter(q);

        var rows = await filtered
            .ApplySort(q.SortBy, q.SortDir, o => o.OrderByDescending(i => i.LastSeenUtc).ThenBy(i => i.Id), i => i.Id,
                ("lastSeen", i => i.LastSeenUtc),
                ("tenant", i => _context.Tenants.IgnoreQueryFilters().Where(t => t.Id == i.TenantId).Select(t => t.Name).FirstOrDefault()),
                ("problem", i => i.Code),
                ("state", i => i.ResolvedAtUtc != null))
            .Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken);

        var tenantIds = rows.Select(r => r.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Name, cancellationToken);
        var campaignIds = rows.Where(r => r.CampaignId != null).Select(r => r.CampaignId!.Value).Distinct().ToList();
        var campaigns = await _context.Campaigns.IgnoreQueryFilters().AsNoTracking().Where(c => campaignIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);
        var customerIds = rows.Where(r => r.CustomerId != null).Select(r => r.CustomerId!.Value).Distinct().ToList();
        var customers = await _context.Customers.IgnoreQueryFilters().AsNoTracking().Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.PhoneNumberE164 }).ToDictionaryAsync(c => c.Id, cancellationToken);

        var items = rows.Select(r =>
        {
            var customer = r.CustomerId is { } cu ? customers.GetValueOrDefault(cu) : null;
            var name = customer is null ? null : $"{customer.FirstName} {customer.LastName}".Trim();
            return new SendIssueDto(
                r.Id, r.TenantId, tenants.GetValueOrDefault(r.TenantId, "-"), r.CampaignId,
                r.CampaignId is { } c ? campaigns.GetValueOrDefault(c) : null,
                customer is null ? null : string.IsNullOrEmpty(name) ? "(no name)" : name,
                customer is null ? null : DeliveryFailureReasons.MaskPhone(customer.PhoneNumberE164),
                r.StepNumber, r.JobType, r.Code, r.Reason, r.Fix, r.Detail,
                AsUtc(r.FirstSeenUtc), AsUtc(r.LastSeenUtc), r.Occurrences,
                r.ResolvedAtUtc is { } done ? AsUtc(done) : null);
        }).ToList();

        var total = await filtered.CountForPageAsync(page, size, items.Count, cancellationToken);
        return new PagedResult<SendIssueDto>(items, total, page, size);
    }

    public async Task<SendIssueSummaryDto> GetSummaryAsync(Guid? tenantId, CancellationToken cancellationToken = default)
    {
        var open = _context.SendIssues.AsNoTracking().Where(i => i.ResolvedAtUtc == null);
        if (tenantId is { } id)
            open = open.Where(i => i.TenantId == id);

        var byCode = await open.GroupBy(i => i.Code).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        var tenants = await open.Select(i => i.TenantId).Distinct().CountAsync(cancellationToken);

        return new SendIssueSummaryDto(
            byCode.Sum(c => c.Count), tenants,
            byCode.OrderByDescending(c => c.Count).ThenBy(c => c.Key).Select(c => new SendIssueCodeCountDto(c.Key, c.Count)).ToList());
    }

    public async Task<int> ResolveAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
            return 0;

        var rows = await _context.SendIssues.Where(i => ids.Contains(i.Id) && i.ResolvedAtUtc == null).ToListAsync(cancellationToken);
        var now = _dateTime.UtcNow;
        foreach (var row in rows)
        {
            row.ResolvedAtUtc = now;
            row.ResolvedManually = true;
        }

        await _context.SaveChangesAsync(cancellationToken);
        return rows.Count;
    }

    private IQueryable<SendIssue> Filter(SendIssueQuery q)
    {
        var rows = _context.SendIssues.AsNoTracking().AsQueryable();

        if (q.TenantId is { } tenantId)
            rows = rows.Where(i => i.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(q.Code))
            rows = rows.Where(i => i.Code == q.Code);
        if (string.Equals(q.State, "resolved", StringComparison.OrdinalIgnoreCase))
            rows = rows.Where(i => i.ResolvedAtUtc != null);
        else if (!string.Equals(q.State, "all", StringComparison.OrdinalIgnoreCase))
            rows = rows.Where(i => i.ResolvedAtUtc == null);
        if (q.From is { } from)
            rows = rows.Where(i => i.LastSeenUtc >= from);
        if (q.To is { } to)
            rows = rows.Where(i => i.LastSeenUtc < to);

        var term = q.Search?.Trim();
        if (!string.IsNullOrEmpty(term))
            rows = rows.Where(i => i.Reason.Contains(term) || _context.Customers.IgnoreQueryFilters().Any(c => c.Id == i.CustomerId &&
                (c.PhoneNumberE164.Contains(term) || (c.FirstName != null && c.FirstName.Contains(term)) || (c.LastName != null && c.LastName.Contains(term)))));

        return rows;
    }

    // SQL Server hands datetime2 back as Kind=Unspecified; stamping it Utc makes it serialise with a "Z".
    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
