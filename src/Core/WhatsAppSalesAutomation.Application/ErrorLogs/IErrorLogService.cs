using WhatsAppSalesAutomation.Application.Common.Models;

namespace WhatsAppSalesAutomation.Application.ErrorLogs;

public interface IErrorLogService
{
    Task<PagedResult<ErrorLogItemDto>> GetPagedAsync(ErrorLogQuery query, CancellationToken cancellationToken = default);

    /// <summary>One error by its Error ID; null when there is no such error.</summary>
    Task<ErrorLogDetailDto?> GetByCodeAsync(string errorCode, CancellationToken cancellationToken = default);

    /// <summary>Marks these errors (by Error ID) as resolved. Returns how many were still open.</summary>
    Task<int> ResolveAsync(IReadOnlyCollection<string> errorCodes, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetModulesAsync(CancellationToken cancellationToken = default);

    Task<ErrorLogSummaryDto> GetSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>Every error matching the filters (up to <paramref name="maxRows"/>, newest first) as one plain-text report.</summary>
    Task<string> ExportTextAsync(ErrorLogQuery query, int maxRows, CancellationToken cancellationToken = default);
}
