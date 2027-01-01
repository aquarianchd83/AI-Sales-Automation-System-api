using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>The tenant's own account problems (its WhatsApp payment at Meta), shown on its dashboard so it finds out the moment it signs in.</summary>
[ApiController]
[Route("api/v1/provider-alerts")]
[Authorize(Roles = AppRoles.Admin)]
public class TenantProviderAlertsController : ControllerBase
{
    private readonly IProviderAlertService _alerts;
    private readonly ITenantContext _tenantContext;

    public TenantProviderAlertsController(IProviderAlertService alerts, ITenantContext tenantContext)
    {
        _alerts = alerts;
        _tenantContext = tenantContext;
    }

    [HttpGet("mine")]
    public async Task<ActionResult<IReadOnlyList<ProviderAlertDto>>> GetMine(CancellationToken cancellationToken)
    {
        if (_tenantContext.TenantId is not { } tenantId)
            return Ok(Array.Empty<ProviderAlertDto>());

        return Ok(await _alerts.GetOpenForTenantAsync(tenantId, cancellationToken));
    }
}
