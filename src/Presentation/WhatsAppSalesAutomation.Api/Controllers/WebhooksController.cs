using System.Text;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using WhatsAppSalesAutomation.Api.Extensions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Compliance;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Application.Webhooks;
using WhatsAppSalesAutomation.Infrastructure.BackgroundJobs;
using WhatsAppSalesAutomation.Infrastructure.WhatsApp;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>
/// Meta calls INTO this controller - the inverse of the outbound IWhatsAppService client. GET is the
/// one-time verification handshake Meta performs when a webhook URL is registered; POST is every
/// subsequent inbound delivery (messages and status updates). Anonymous by design: Meta cannot supply
/// a bearer token, and POST's real gate is the HMAC signature check against the raw body, not JWT auth.
///
/// All tenants share one platform Meta App under BYO-WABA (Meta subscribes per-App, not per-WABA), so
/// there is exactly one webhook URL for every tenant - POST resolves *which* tenant a delivery belongs
/// to itself, off Meta's own metadata.phone_number_id, before trusting anything else about it.
/// </summary>
[ApiController]
[Route("api/v1/webhooks/whatsapp")]
[AllowAnonymous]
// Deliberately the loosest of the three budgets - see RateLimitOptions.Webhook. A 429 returned to
// Meta is a message this platform never receives, so the limit here exists to bound an abusive
// caller hammering a public URL, not to shape legitimate delivery traffic.
[EnableRateLimiting(RateLimitingServiceExtensions.WebhookPolicy)]
public class WebhooksController : ControllerBase
{
    private readonly IInboundWebhookProcessor _processor;
    private readonly IWhatsAppWebhookParser _parser;
    private readonly ITenantQualityService _quality;
    private readonly IWebhookSignatureValidator _signatureValidator;
    private readonly ITenantWhatsAppConfigProvider _tenantConfigProvider;
    private readonly WhatsAppSettings _settings;
    private readonly IOptionsSnapshot<PlatformWhatsAppOptions> _platformOptions;
    private readonly IServiceProvider _services;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly ILogger<WebhooksController> _logger;

    public WebhooksController(
        IInboundWebhookProcessor processor,
        IWhatsAppWebhookParser parser,
        ITenantQualityService quality,
        IWebhookSignatureValidator signatureValidator,
        ITenantWhatsAppConfigProvider tenantConfigProvider,
        IOptionsSnapshot<WhatsAppSettings> settings,
        IBackgroundJobClient backgroundJobClient,
        ILogger<WebhooksController> logger,
        IOptionsSnapshot<PlatformWhatsAppOptions> platformOptions,
        IServiceProvider services)
    {
        _processor = processor;
        _parser = parser;
        _quality = quality;
        _signatureValidator = signatureValidator;
        _tenantConfigProvider = tenantConfigProvider;
        _settings = settings.Value;
        _platformOptions = platformOptions;
        _services = services;
        _backgroundJobClient = backgroundJobClient;
        _logger = logger;
    }

    /// <summary>Meta's one-time verification handshake, performed when the webhook URL is registered
    /// in the Meta App dashboard. Deliberately still checks one platform-global
    /// WhatsAppSettings.WebhookVerifyToken, not anything per-tenant: Meta subscribes this handshake
    /// once per App, not once per WABA/tenant, and every tenant shares the one platform Meta App under
    /// BYO-WABA - see TenantWhatsAppConfig.WebhookVerifyToken's own doc comment for why that field
    /// exists on the entity anyway (schema completeness / a possible future per-tenant handshake) but
    /// is not what gets checked here.</summary>
    [HttpGet]
    public async Task<IActionResult> Verify(
        [FromQuery(Name = "hub.mode")] string? mode,
        [FromQuery(Name = "hub.verify_token")] string? verifyToken,
        [FromQuery(Name = "hub.challenge")] string? challenge,
        [FromServices] IWebhookActivityRecorder? activity = null)
    {
        // Meta calls one URL for both the Test and the Live app, so the handshake accepts either app's verify token (and the active copy in WhatsApp:WebhookVerifyToken).
        var accepted = new[] { _settings.WebhookVerifyToken, _settings.Test.WebhookVerifyToken, _settings.Live.WebhookVerifyToken }
            .Where(t => !string.IsNullOrEmpty(t)).ToArray();
        if (mode != "subscribe" || string.IsNullOrEmpty(verifyToken) || !accepted.Contains(verifyToken))
        {
            _logger.LogWarning("Rejected WhatsApp webhook verification attempt (mode={Mode})", mode);
            return Forbid();
        }

        if (activity is not null)
            await activity.RecordAsync(handshake: true, HttpContext.RequestAborted);

        // Must be the bare challenge string, not wrapped in JSON - Meta compares this response body
        // byte for byte against what it sent.
        return Content(challenge ?? string.Empty, "text/plain");
    }

    [HttpPost]
    public async Task<IActionResult> Receive(CancellationToken cancellationToken, [FromServices] IWebhookActivityRecorder? activity = null)
    {
        var result = await ReceiveCoreAsync(cancellationToken);
        // Only an accepted delivery counts for the Meta setup checklist: a refused or unsigned call proves nothing.
        if (activity is not null && result is OkResult or OkObjectResult)
            await activity.RecordAsync(handshake: false, cancellationToken);
        return result;
    }

    private async Task<IActionResult> ReceiveCoreAsync(CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var rawBody = await reader.ReadToEndAsync(cancellationToken);

        // Parse first (cheap, never throws - see WhatsAppWebhookParser's own doc comment) so the
        // tenant-routing key (metadata.phone_number_id) is available before anything else happens.
        var parsed = _parser.Parse(rawBody);

        // Account-level quality events name the WABA, not a phone_number_id, so they are routed and applied on their own.
        if (string.IsNullOrEmpty(parsed.PhoneNumberId) && parsed.QualityUpdates is { Count: > 0 } qualityUpdates)
            return await ReceiveQualityAsync(rawBody, parsed.WabaId, qualityUpdates, cancellationToken);

        if (string.IsNullOrEmpty(parsed.PhoneNumberId))
        {
            _logger.LogWarning("Rejected WhatsApp webhook POST: no metadata.phone_number_id in payload");
            return Ok(); // Not this system's problem to retry - Meta will not resend a payload it reshapes.
        }

        // The PLATFORM's own number (the one tenant notices and the Tenant conversations page use) is no tenant's: its deliveries are
        // replies from tenants to the platform admin, recorded on that page.
        // Either mode's number counts: a delivery to the Live number is still the platform's even while Test is the one in use.
        var platform = _platformOptions.Value;
        var platformPhoneIds = new[] { platform.PhoneNumberId, platform.Test.PhoneNumberId, platform.Live.PhoneNumberId }
            .Select(id => id?.Trim()).Where(id => !string.IsNullOrEmpty(id));
        if (platformPhoneIds.Contains(parsed.PhoneNumberId))
            return await ReceivePlatformAsync(rawBody, parsed, cancellationToken);

        var lookup = await _tenantConfigProvider.GetByPhoneNumberIdAsync(parsed.PhoneNumberId, cancellationToken);
        if (lookup is null)
        {
            // No tenant has connected this phone number - either a stale/misdirected delivery, or a
            // tenant mid-disconnect. A 404 (rather than 401) here is deliberately not "signature
            // invalid", it is "nobody to check a signature against" - Meta treats both as a delivery
            // failure and retries on its own schedule regardless of which one this was.
            _logger.LogWarning("Rejected WhatsApp webhook POST: no tenant connected for phone_number_id {PhoneNumberId}", parsed.PhoneNumberId);
            return NotFound();
        }

        var signatureHeader = Request.Headers["X-Hub-Signature-256"].FirstOrDefault();
        if (!_signatureValidator.IsValid(Encoding.UTF8.GetBytes(rawBody), signatureHeader, lookup.Credentials.AppSecret))
        {
            _logger.LogWarning("Rejected WhatsApp webhook POST: signature verification failed for tenant {TenantId}", lookup.TenantId);
            return Unauthorized();
        }

        // RecordAsync itself calls ITenantContext.SetTenant(lookup.TenantId) before touching anything
        // tenant-owned - see IInboundWebhookProcessor.RecordAsync's own doc comment.
        var webhookEventId = await _processor.RecordAsync(lookup.TenantId, "whatsapp_webhook", rawBody, cancellationToken);

        // Enqueued, not processed inline: Meta expects a fast 2xx and redelivers on a slow or
        // non-2xx response, and actual processing (customer creation, conversation lookup, handoff
        // creation, SignalR push) is exactly the kind of work that should not hold up the response
        // Meta is waiting on. tenantId is threaded through explicitly - this job gets its own DI scope
        // with no ambient tenant to inherit.
        _backgroundJobClient.Enqueue<InboundWebhookProcessingJob>(job => job.RunAsync(lookup.TenantId, webhookEventId));

        return Ok();
    }

    /// <summary>A delivery to the platform's own number. Signed with the platform number's Meta App Secret (PlatformWhatsApp:AppSecret, else
    /// the platform Meta App's WhatsApp:AppSecret). Recorded inline - it is a handful of rows, and the page shows it the moment it lands.</summary>
    private async Task<IActionResult> ReceivePlatformAsync(string rawBody, WhatsAppWebhookParseResult parsed, CancellationToken cancellationToken)
    {
        // Any of the platform's Meta app secrets may have signed this: the active one, and the other mode's (one webhook URL serves both apps).
        var platform = _platformOptions.Value;
        var secrets = new[]
            {
                platform.AppSecret, _settings.AppSecret,
                platform.Test.AppSecret, platform.Live.AppSecret, _settings.Test.AppSecret, _settings.Live.AppSecret,
            }
            .Select(x => x?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToArray();
        if (secrets.Length == 0)
        {
            _logger.LogWarning("Rejected WhatsApp webhook POST for the platform number: no App Secret is set (PlatformWhatsApp or WhatsApp app secrets)");
            return Unauthorized();
        }

        var signatureHeader = Request.Headers["X-Hub-Signature-256"].FirstOrDefault();
        var bodyBytes = Encoding.UTF8.GetBytes(rawBody);
        if (!secrets.Any(secret => _signatureValidator.IsValid(bodyBytes, signatureHeader, secret!)))
        {
            _logger.LogWarning("Rejected WhatsApp webhook POST: signature verification failed for the platform number");
            return Unauthorized();
        }

        try
        {
            await _services.GetRequiredService<IPlatformConversationService>().RecordWebhookAsync(parsed, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 500 so Meta redelivers; a redelivered message is skipped by its wamid.
            _logger.LogError(ex, "Could not record a delivery to the platform WhatsApp number");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }

        return Ok();
    }

    /// <summary>Applies <c>phone_number_quality_update</c> changes to the tenant that owns the number. Authenticated the same
    /// way as a message delivery - the signature is checked against that tenant's own app secret - and answers 200 for
    /// anything it cannot place, because Meta retries a non-2xx indefinitely and a number nobody owns will never resolve.</summary>
    private async Task<IActionResult> ReceiveQualityAsync(
        string rawBody, string? wabaId, IReadOnlyList<WhatsAppQualityUpdate> updates, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(wabaId))
        {
            _logger.LogWarning("Ignored WhatsApp quality webhook: no WABA id in the payload");
            return Ok();
        }

        var signatureHeader = Request.Headers["X-Hub-Signature-256"].FirstOrDefault();
        foreach (var update in updates)
        {
            var lookup = await _tenantConfigProvider.GetByWabaIdAsync(wabaId, update.DisplayPhoneNumber, cancellationToken);
            if (lookup is null)
            {
                _logger.LogWarning("Ignored WhatsApp quality webhook for WABA {WabaId}: no single tenant owns number {Number}", wabaId, update.DisplayPhoneNumber);
                continue;
            }

            if (!_signatureValidator.IsValid(Encoding.UTF8.GetBytes(rawBody), signatureHeader, lookup.Credentials.AppSecret))
            {
                _logger.LogWarning("Rejected WhatsApp quality webhook: signature verification failed for tenant {TenantId}", lookup.TenantId);
                return Unauthorized();
            }

            await _quality.ApplyPhoneQualityEventAsync(lookup.TenantId, update.Event, update.QualityRating, cancellationToken);
        }

        return Ok();
    }
}
