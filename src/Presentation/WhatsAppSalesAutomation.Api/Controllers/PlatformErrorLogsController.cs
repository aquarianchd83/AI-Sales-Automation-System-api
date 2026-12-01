using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.ErrorLogs;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

public record ResolveErrorLogsRequest(List<string>? ErrorCodes);

public record ResolveResultDto(int Resolved);

/// <summary>Platform Admin Console's Error Logs screen: every error the app logged, looked up by the Error ID the user saw in the toast.
/// Read-only; rows are written by the Serilog error sink, never through this API.</summary>
[ApiController]
[Route("api/v1/platform/error-logs")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformErrorLogsController : ControllerBase
{
    private readonly IErrorLogService _errorLogs;

    public PlatformErrorLogsController(IErrorLogService errorLogs)
    {
        _errorLogs = errorLogs;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<ErrorLogItemDto>>> GetPaged([FromQuery] ErrorLogQuery query, CancellationToken cancellationToken)
        => Ok(await _errorLogs.GetPagedAsync(query, cancellationToken));

    [HttpGet("summary")]
    public async Task<ActionResult<ErrorLogSummaryDto>> GetSummary(CancellationToken cancellationToken)
        => Ok(await _errorLogs.GetSummaryAsync(cancellationToken));

    [HttpGet("modules")]
    public async Task<ActionResult<IReadOnlyList<string>>> GetModules(CancellationToken cancellationToken)
        => Ok(await _errorLogs.GetModulesAsync(cancellationToken));

    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] ErrorLogQuery query, CancellationToken cancellationToken)
    {
        var text = await _errorLogs.ExportTextAsync(query, 500, cancellationToken);
        return File(Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", $"error-logs-{DateTime.UtcNow:yyyyMMdd-HHmm}.txt");
    }

    /// <summary>Marks these errors as resolved so they drop out of the default (Open) list.</summary>
    [HttpPost("resolve")]
    public async Task<ActionResult<ResolveResultDto>> Resolve([FromBody] ResolveErrorLogsRequest request, CancellationToken cancellationToken)
        => Ok(new ResolveResultDto(await _errorLogs.ResolveAsync(request.ErrorCodes ?? new List<string>(), cancellationToken)));

    [HttpGet("{errorCode}")]
    public async Task<ActionResult<ErrorLogDetailDto>> GetByCode(string errorCode, CancellationToken cancellationToken)
    {
        var detail = await _errorLogs.GetByCodeAsync(errorCode, cancellationToken);
        return detail is null ? NotFound(new ProblemDetails { Title = "No error with that Error ID.", Status = StatusCodes.Status404NotFound }) : Ok(detail);
    }
}
