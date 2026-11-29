using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Dashboard;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>The tenant home screen's numbers in one request - see <see cref="DashboardSummaryService"/> (cached 30 seconds per tenant).</summary>
[ApiController]
[Route("api/v1/dashboard")]
[Authorize]
public class DashboardController : ControllerBase
{
    private readonly IDashboardSummaryService _summary;

    public DashboardController(IDashboardSummaryService summary) => _summary = summary;

    [HttpGet("counts")]
    public async Task<ActionResult<DashboardCountsDto>> GetCounts(CancellationToken cancellationToken)
        => Ok(await _summary.GetCountsAsync(cancellationToken));
}
