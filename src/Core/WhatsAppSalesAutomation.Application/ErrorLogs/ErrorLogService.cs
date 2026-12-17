using System.Text;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Application.ErrorLogs;

public class ErrorLogService : IErrorLogService
{
    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;

    public ErrorLogService(IApplicationDbContext context, IDateTimeProvider dateTime)
    {
        _context = context;
        _dateTime = dateTime;
    }

    public async Task<PagedResult<ErrorLogItemDto>> GetPagedAsync(ErrorLogQuery query, CancellationToken cancellationToken = default)
    {
        var filtered = Filter(query);

        var rows = await filtered
            .ApplySort(query, q => q.OrderByDescending(e => e.OccurredAtUtc), e => e.Id,
                ("occurredAtUtc", e => e.OccurredAtUtc),
                ("errorCode", e => e.ErrorCode),
                ("tenant", e => _context.Tenants.IgnoreQueryFilters().Where(t => t.Id == e.TenantId).Select(t => t.Name).FirstOrDefault()),
                ("module", e => e.Module),
                ("level", e => e.Level),
                ("message", e => e.Message))
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var names = await TenantNamesAsync(rows.Select(r => r.TenantId), cancellationToken);
        var items = rows.Select(r => ToItem(r, names)).ToList();
        var totalCount = await filtered.CountForPageAsync(query.Page, query.PageSize, items.Count, cancellationToken);

        return new PagedResult<ErrorLogItemDto>(items, totalCount, query.Page, query.PageSize);
    }

    public async Task<ErrorLogDetailDto?> GetByCodeAsync(string errorCode, CancellationToken cancellationToken = default)
    {
        var code = (errorCode ?? string.Empty).Trim().ToUpperInvariant();
        var row = await _context.ErrorLogEntries.AsNoTracking().FirstOrDefaultAsync(e => e.ErrorCode == code, cancellationToken);
        if (row is null)
            return null;

        var names = await TenantNamesAsync(new[] { row.TenantId }, cancellationToken);
        var tenantName = row.TenantId is { } id && names.TryGetValue(id, out var n) ? n : null;
        return new ErrorLogDetailDto(
            row.ErrorCode, AsUtc(row.OccurredAtUtc), row.Level, row.TenantId, tenantName, row.Module, row.Method, row.Message,
            row.Exception, row.RequestMethod, row.RequestPath, row.ResolvedAtUtc is { } done ? AsUtc(done) : null, BuildReport(row, tenantName));
    }

    public async Task<int> ResolveAsync(IReadOnlyCollection<string> errorCodes, CancellationToken cancellationToken = default)
    {
        var codes = errorCodes.Select(c => (c ?? string.Empty).Trim().ToUpperInvariant()).Where(c => c.Length > 0).Distinct().Take(500).ToList();
        if (codes.Count == 0)
            return 0;

        var now = _dateTime.UtcNow;
        var rows = await _context.ErrorLogEntries.Where(e => codes.Contains(e.ErrorCode) && e.ResolvedAtUtc == null).ToListAsync(cancellationToken);
        foreach (var row in rows)
            row.ResolvedAtUtc = now;

        await _context.SaveChangesAsync(cancellationToken);
        return rows.Count;
    }

    public async Task<IReadOnlyList<string>> GetModulesAsync(CancellationToken cancellationToken = default) =>
        await _context.ErrorLogEntries.AsNoTracking()
            .Where(e => e.Module != null && e.Module != "")
            .Select(e => e.Module!)
            .Distinct()
            .OrderBy(m => m)
            .ToListAsync(cancellationToken);

    public async Task<ErrorLogSummaryDto> GetSummaryAsync(CancellationToken cancellationToken = default)
    {
        var since = _dateTime.UtcNow.AddHours(-24);
        var recent = _context.ErrorLogEntries.AsNoTracking().Where(e => e.OccurredAtUtc >= since && e.ResolvedAtUtc == null);

        var count = await recent.CountAsync(cancellationToken);
        var tenants = await recent.Where(e => e.TenantId != null).Select(e => e.TenantId).Distinct().CountAsync(cancellationToken);
        var top = await recent
            .Where(e => e.Module != null && e.Module != "")
            .GroupBy(e => e.Module!)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefaultAsync(cancellationToken);

        return new ErrorLogSummaryDto(count, tenants, top);
    }

    public async Task<string> ExportTextAsync(ErrorLogQuery query, int maxRows, CancellationToken cancellationToken = default)
    {
        var rows = await Filter(query)
            .OrderByDescending(e => e.OccurredAtUtc)
            .Take(Math.Clamp(maxRows, 1, 1000))
            .ToListAsync(cancellationToken);

        var names = await TenantNamesAsync(rows.Select(r => r.TenantId), cancellationToken);
        var sb = new StringBuilder();
        sb.AppendLine($"Error log export - {rows.Count} error(s), newest first. Times are UTC. Phone numbers, emails and secrets are masked.");
        foreach (var row in rows)
        {
            sb.AppendLine();
            sb.AppendLine(new string('=', 60));
            var tenantName = row.TenantId is { } id && names.TryGetValue(id, out var n) ? n : null;
            sb.Append(BuildReport(row, tenantName));
        }

        return sb.ToString();
    }

    private IQueryable<ErrorLogEntry> Filter(ErrorLogQuery query)
    {
        var rows = _context.ErrorLogEntries.AsNoTracking().AsQueryable();

        if (query.TenantId is { } tenantId)
            rows = rows.Where(e => e.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(query.Module))
            rows = rows.Where(e => e.Module == query.Module);
        if (!string.IsNullOrWhiteSpace(query.Level))
            rows = rows.Where(e => e.Level == query.Level);
        if (query.From is { } from)
            rows = rows.Where(e => e.OccurredAtUtc >= from);
        if (query.To is { } to)
            rows = rows.Where(e => e.OccurredAtUtc < to);
        if (string.Equals(query.Status, "resolved", StringComparison.OrdinalIgnoreCase))
            rows = rows.Where(e => e.ResolvedAtUtc != null);
        else if (!string.Equals(query.Status, "all", StringComparison.OrdinalIgnoreCase))
            rows = rows.Where(e => e.ResolvedAtUtc == null);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            rows = rows.Where(e => e.ErrorCode.Contains(search) || e.Message.Contains(search));
        }

        return rows;
    }

    private async Task<Dictionary<Guid, string>> TenantNamesAsync(IEnumerable<Guid?> tenantIds, CancellationToken cancellationToken)
    {
        var ids = tenantIds.Where(i => i.HasValue).Select(i => i!.Value).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();

        return await _context.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Name, cancellationToken);
    }

    private static ErrorLogItemDto ToItem(ErrorLogEntry r, Dictionary<Guid, string> names) => new(
        r.ErrorCode, AsUtc(r.OccurredAtUtc), r.Level, r.TenantId,
        r.TenantId is { } id && names.TryGetValue(id, out var name) ? name : null,
        r.Module, r.Method, r.Message, r.RequestMethod, r.RequestPath, r.ResolvedAtUtc is { } done ? AsUtc(done) : null);

    // SQL Server hands datetime2 back as Kind=Unspecified; stamping it Utc makes it serialise with a "Z" so browsers show the user's own timezone.
    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static string BuildReport(ErrorLogEntry row, string? tenantName)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Error ID: {row.ErrorCode}");
        sb.AppendLine($"Time (UTC): {row.OccurredAtUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Level: {row.Level}");
        if (row.TenantId is { } tenantId)
            sb.AppendLine($"Tenant: {tenantName ?? "(unknown)"} ({tenantId})");
        if (!string.IsNullOrEmpty(row.Module))
            sb.AppendLine($"Where: {row.Module}{(string.IsNullOrEmpty(row.Method) ? "" : "::" + row.Method)}");
        if (!string.IsNullOrEmpty(row.RequestPath))
            sb.AppendLine($"Request: {row.RequestMethod} {row.RequestPath}".TrimEnd());
        sb.AppendLine($"Message: {row.Message}");
        if (!string.IsNullOrWhiteSpace(row.Exception))
        {
            sb.AppendLine("Exception:");
            sb.AppendLine(row.Exception);
        }

        return sb.ToString();
    }
}
