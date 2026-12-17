using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.SendIssues;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

public record ResolveSendIssuesRequest(List<Guid>? Ids);

/// <summary>Platform Admin Console's Send Issues screen: messages that are not going out although nothing crashed, with why and what to do.</summary>
[ApiController]
[Route("api/v1/platform/send-issues")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformSendIssuesController : ControllerBase
{
    private readonly ISendIssueQueryService _issues;
    private readonly ISendIssueScanner _scanner;

    public PlatformSendIssuesController(ISendIssueQueryService issues, ISendIssueScanner scanner)
    {
        _issues = issues;
        _scanner = scanner;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<SendIssueDto>>> GetPaged([FromQuery] Guid? tenantId, [FromQuery] string? code, [FromQuery] string? state,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, CancellationToken cancellationToken = default)
        => Ok(await _issues.GetPagedAsync(new SendIssueQuery(tenantId, code, state,
            from is { } f ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null,
            to is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null,
            search, page, pageSize, sortBy, sortDir), cancellationToken));

    [HttpGet("summary")]
    public async Task<ActionResult<SendIssueSummaryDto>> GetSummary([FromQuery] Guid? tenantId, CancellationToken cancellationToken)
        => Ok(await _issues.GetSummaryAsync(tenantId, cancellationToken));

    /// <summary>Marks these open issues as resolved. They stay closed while the same problem goes on and open again if it clears and then happens again.</summary>
    [HttpPost("resolve")]
    public async Task<ActionResult<ResolveResultDto>> Resolve([FromBody] ResolveSendIssuesRequest request, CancellationToken cancellationToken)
        => Ok(new ResolveResultDto(await _issues.ResolveAsync((request.Ids ?? new List<Guid>()).Take(500).ToList(), cancellationToken)));

    /// <summary>Runs the scan now instead of waiting for its schedule. Sends nothing.</summary>
    [HttpPost("scan")]
    public async Task<ActionResult<SendIssueScanResult>> Scan(CancellationToken cancellationToken)
        => Ok(await _scanner.ScanAsync(cancellationToken));
}
