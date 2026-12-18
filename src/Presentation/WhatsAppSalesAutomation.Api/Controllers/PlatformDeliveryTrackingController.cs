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

    private static DeliveryTrackingQuery Build(Guid? tenantId, Guid? campaignId, string? status, DateTime? from, DateTime? to, string? search, int page, int pageSize, string? source = null, string? sortBy = null, string? sortDir = null)
        => new(tenantId, campaignId, status,
            from is { } f ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null,
            to is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null,
            search, page, pageSize, source, sortBy, sortDir);

    /// <summary><paramref name="status"/>: queued, sent, delivered, read, failed, notdelivered, or notsent (customers whose first message never went out). Dates are UTC. <paramref name="source"/>: "platform" lists the platform's own notices and chat messages instead of campaign messages.</summary>
    [HttpGet]
    public async Task<ActionResult<DeliveryTrackingPageDto>> List([FromQuery] Guid? tenantId, [FromQuery] Guid? campaignId, [FromQuery] string? status,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        [FromQuery] string? source = null, [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, CancellationToken cancellationToken = default)
        => Ok(await _tracking.ListAsync(Build(tenantId, campaignId, status, from, to, search, page, pageSize, source, sortBy, sortDir), cancellationToken));

    [HttpGet("summary")]
    public async Task<ActionResult<DeliveryTrackingSummaryDto>> Summary([FromQuery] Guid? tenantId, [FromQuery] Guid? campaignId,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] string? search, [FromQuery] string? source = null, CancellationToken cancellationToken = default)
        => Ok(await _tracking.SummaryAsync(Build(tenantId, campaignId, null, from, to, search, 1, 1, source), cancellationToken));

    [HttpGet("campaigns")]
    public async Task<ActionResult<IReadOnlyList<DeliveryTrackingCampaignOptionDto>>> Campaigns([FromQuery] Guid? tenantId, CancellationToken cancellationToken)
        => Ok(await _tracking.CampaignsAsync(tenantId, cancellationToken));

    /// <summary>The Queued / Sent / Delivered / Read / Failed steps of one message with their times (UTC). <paramref name="source"/> "platform" looks among the platform's own messages.</summary>
    [HttpGet("{id:guid}/history")]
    public async Task<ActionResult<DeliveryHistoryDto>> History(Guid id, [FromQuery] string? source = null, CancellationToken cancellationToken = default)
    {
        var history = await _tracking.HistoryAsync(id, string.Equals(source, "platform", StringComparison.OrdinalIgnoreCase), cancellationToken);
        return history is null ? NotFound() : Ok(history);
    }

    /// <summary>Deletes one message record from Delivery Tracking. <paramref name="source"/> "platform" or "test" looks among the platform's own messages.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] string? source = null, CancellationToken cancellationToken = default)
    {
        var platform = string.Equals(source, "platform", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "test", StringComparison.OrdinalIgnoreCase);
        return await _tracking.DeleteAsync(id, platform, cancellationToken) ? NoContent() : NotFound();
    }
}
