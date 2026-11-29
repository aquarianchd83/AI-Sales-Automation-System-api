using WhatsAppSalesAutomation.Api.Caching;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>Platform Admin Console's Revenue report - PlatformSuperAdmin-only, read-only. Built from payments; nothing here moves money.</summary>
[ApiController]
[Route("api/v1/platform/revenue")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformRevenueController : ControllerBase
{
    /// <summary>Read-only report over every payment: the same filters asked again within a minute get the stored answer.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly IPlatformRevenueService _revenue;
    private readonly ReadModelCache _cache;

    public PlatformRevenueController(IPlatformRevenueService revenue, ReadModelCache cache)
    {
        _revenue = revenue;
        _cache = cache;
    }

    [HttpGet]
    public async Task<ActionResult<PlatformRevenueReportDto>> Get([FromQuery] PlatformRevenueQuery query, [FromQuery] bool refresh = false, CancellationToken cancellationToken = default)
        => Ok(await _cache.GetOrLoadAsync("platform-revenue", null, query, CacheLifetime, refresh, () => _revenue.GetAsync(query, cancellationToken)));
}
