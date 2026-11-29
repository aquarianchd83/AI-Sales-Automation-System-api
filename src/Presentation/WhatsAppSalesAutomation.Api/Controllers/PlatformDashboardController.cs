using WhatsAppSalesAutomation.Api.Caching;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>Platform Admin Console's Platform Dashboard (spec item #1) - PlatformSuperAdmin-only.</summary>
[ApiController]
[Route("api/v1/platform/dashboard")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformDashboardController : ControllerBase
{
    /// <summary>Cross-tenant aggregates, so kept a minute; the screen's Refresh button passes <c>refresh=true</c> for fresh numbers.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly IPlatformDashboardService _dashboardService;
    private readonly ReadModelCache _cache;

    public PlatformDashboardController(IPlatformDashboardService dashboardService, ReadModelCache cache)
    {
        _dashboardService = dashboardService;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<PlatformDashboardDto>> Get([FromQuery] bool refresh = false, CancellationToken cancellationToken = default)
        => Ok(await _cache.GetOrLoadAsync("platform-dashboard", null, null, CacheLifetime, refresh, () => _dashboardService.GetAsync(cancellationToken)));
}
