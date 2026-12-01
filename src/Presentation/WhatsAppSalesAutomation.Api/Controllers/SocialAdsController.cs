using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.SocialAds;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>
/// The tenant's Facebook / Instagram ad connection, which feeds the social-media side of the Revenue report. Admin only:
/// connecting hands this app read access to the tenant's ad spend. The access token is never returned by any endpoint.
/// </summary>
[ApiController]
[Route("api/v1/social-ads")]
[Authorize(Roles = AppRoles.Admin)]
[RequireMetaAds]
public class SocialAdsController : ControllerBase
{
    private readonly ISocialAdsService _socialAds;

    public SocialAdsController(ISocialAdsService socialAds)
    {
        _socialAds = socialAds;
    }

    /// <summary>Whether the platform has Meta Ads switched on. The one endpoint here that still answers when it is off: the menu asks it.</summary>
    [HttpGet("availability")]
    [MetaAdsSwitchExempt]
    public ActionResult<MetaAdsAvailabilityDto> GetAvailability([FromServices] IConfiguration configuration)
        => Ok(new MetaAdsAvailabilityDto(MetaAdsSwitch.IsEnabled(configuration)));

    [HttpGet]
    public async Task<ActionResult<SocialAdsStatusDto>> GetStatus(CancellationToken cancellationToken)
        => Ok(await _socialAds.GetStatusAsync(cancellationToken));

    /// <summary>The Facebook login address to send the tenant to. <c>redirectUri</c> is the page Facebook returns them to.</summary>
    [HttpGet("connect-url")]
    public async Task<ActionResult<SocialAdsConnectUrlDto>> GetConnectUrl([FromQuery] string redirectUri, CancellationToken cancellationToken)
        => Ok(await _socialAds.GetConnectUrlAsync(redirectUri ?? string.Empty, cancellationToken));

    [HttpPost("connect")]
    public async Task<ActionResult<SocialAdsStatusDto>> Connect([FromBody] CompleteSocialAdsConnectRequest request, CancellationToken cancellationToken)
        => Ok(await _socialAds.CompleteConnectAsync(request, cancellationToken));

    [HttpPost("select-account")]
    public async Task<ActionResult<SocialAdsStatusDto>> SelectAccount([FromBody] SelectSocialAdAccountRequest request, CancellationToken cancellationToken)
        => Ok(await _socialAds.SelectAccountAsync(request, cancellationToken));

    [HttpPost("sync")]
    public async Task<ActionResult<SocialAdsStatusDto>> Sync(CancellationToken cancellationToken)
        => Ok(await _socialAds.SyncNowAsync(cancellationToken));

    [HttpDelete]
    public async Task<IActionResult> Disconnect(CancellationToken cancellationToken)
    {
        await _socialAds.DisconnectAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>For a tenant with no ad account to connect: typed-in monthly ad spend.</summary>
    [HttpGet("manual-spend")]
    public async Task<ActionResult<IReadOnlyList<ManualAdSpendDto>>> GetManualSpend(CancellationToken cancellationToken)
        => Ok(await _socialAds.GetManualSpendAsync(cancellationToken));

    [HttpPut("manual-spend")]
    public async Task<ActionResult<ManualAdSpendDto?>> SaveManualSpend([FromBody] SaveManualAdSpendRequest request, CancellationToken cancellationToken)
        => Ok(await _socialAds.SaveManualSpendAsync(request, cancellationToken));
}

public record MetaAdsAvailabilityDto(bool Enabled);

/// <summary>Marks an action that answers even when the platform's Meta Ads switch is off.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class MetaAdsSwitchExemptAttribute : Attribute
{
}

/// <summary>Refuses every action of the controller while the platform admin has Meta Ads switched off (the server-side half of the switch: hiding the
/// menu is never the only control).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireMetaAdsAttribute : Attribute, IAsyncActionFilter
{
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var exempt = context.ActionDescriptor.EndpointMetadata.OfType<MetaAdsSwitchExemptAttribute>().Any();
        if (!exempt && !MetaAdsSwitch.IsEnabled(context.HttpContext.RequestServices.GetService<IConfiguration>()))
            throw new FeatureDisabledException(MetaAdsSwitch.OffMessage);
        return next();
    }
}
