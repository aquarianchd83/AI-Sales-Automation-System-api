using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>Platform Admin Console: problems with the services the platform pays for (AI providers, Meta WhatsApp), so "no credit left" is seen when the admin signs in. PlatformSuperAdmin-only.</summary>
[ApiController]
[Route("api/v1/platform/provider-alerts")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformProviderAlertsController : ControllerBase
{
    private readonly IProviderAlertService _alerts;

    public PlatformProviderAlertsController(IProviderAlertService alerts) => _alerts = alerts;

    /// <summary><c>?openOnly=true</c> returns only the unresolved ones. Open alerts come first, newest first.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ProviderAlertDto>>> Get([FromQuery] bool openOnly, CancellationToken cancellationToken)
        => Ok(await _alerts.GetAsync(openOnly, cancellationToken));

    /// <summary>What the dashboard banner shows: how many are open, and which.</summary>
    [HttpGet("open")]
    public async Task<ActionResult<ProviderAlertSummaryDto>> GetOpen(CancellationToken cancellationToken)
        => Ok(await _alerts.GetOpenSummaryAsync(cancellationToken));

    /// <summary>Closes an alert by hand (the provider also closes it by itself the next time it works).</summary>
    [HttpPost("{id:guid}/resolve")]
    public async Task<ActionResult<ProviderAlertDto>> Resolve(Guid id, CancellationToken cancellationToken)
    {
        var result = await _alerts.ResolveAsync(id, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }
}
