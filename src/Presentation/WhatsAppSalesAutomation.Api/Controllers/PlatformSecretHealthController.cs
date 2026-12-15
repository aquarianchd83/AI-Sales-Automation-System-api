using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Settings;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>Platform Admin Console - tells the admin when saved secrets can no longer be read (lost encryption key folder).</summary>
[ApiController]
[Route("api/v1/platform/secret-health")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformSecretHealthController : ControllerBase
{
    private readonly ISecretHealthService _health;

    public PlatformSecretHealthController(ISecretHealthService health) => _health = health;

    [HttpGet]
    public async Task<ActionResult<SecretHealthDto>> Get(CancellationToken cancellationToken)
        => Ok(await _health.CheckAsync(cancellationToken));
}
