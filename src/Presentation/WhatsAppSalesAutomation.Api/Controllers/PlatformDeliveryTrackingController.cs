using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>Platform Admin Console's WhatsApp Delivery Tracking page - PlatformSuperAdmin-only. Which campaign messages were sent, whether they
/// reached the customer and, if not, why and where they are stuck. Reads the existing Message rows (status is kept up to date by the webhook).</summary>
[ApiController]
[Route("api/v1/platform/delivery-tracking")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformDeliveryTrackingController : ControllerBase
{
    private readonly IPlatformDeliveryTrackingService _tracking;

    public PlatformDeliveryTrackingController(IPlatformDeliveryTrackingService tracking) => _tracking = tracking;

    private static DeliveryTrackingQuery Build(Guid? tenantId, Guid? campaignId, string? status, DateTime? from, DateTime? to, string? search, int page, int pageSize)
        => new(tenantId, campaignId, status,
            from is { } f ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null,
            to is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null,
            search, page, pageSize);

    /// <summary><paramref name="status"/>: queued, sent, delivered, read, failed, notdelivered, or notsent (customers whose first message never went out). Dates are UTC.</summary>
    [HttpGet]
    public async Task<ActionResult<DeliveryTrackingPageDto>> List([FromQuery] Guid? tenantId, [FromQuery] Guid? campaignId, [FromQuery] string? status,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
        => Ok(await _tracking.ListAsync(Build(tenantId, campaignId, status, from, to, search, page, pageSize), cancellationToken));

    [HttpGet("summary")]
    public async Task<ActionResult<DeliveryTrackingSummaryDto>> Summary([FromQuery] Guid? tenantId, [FromQuery] Guid? campaignId,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] string? search, CancellationToken cancellationToken = default)
        => Ok(await _tracking.SummaryAsync(Build(tenantId, campaignId, null, from, to, search, 1, 1), cancellationToken));

    [HttpGet("campaigns")]
    public async Task<ActionResult<IReadOnlyList<DeliveryTrackingCampaignOptionDto>>> Campaigns([FromQuery] Guid? tenantId, CancellationToken cancellationToken)
        => Ok(await _tracking.CampaignsAsync(tenantId, cancellationToken));
}
