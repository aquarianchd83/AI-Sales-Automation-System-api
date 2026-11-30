namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>Bound from the "WhatsApp" config section.</summary>
public class WhatsAppSettings
{
    /// <summary>"Simulated" (default, no real credentials needed) or "Meta".</summary>
    public string Provider { get; set; } = "Simulated";

    public string PhoneNumberId { get; set; } = string.Empty;

    /// <summary>The WhatsApp Business Account (WABA) id - distinct from PhoneNumberId. Template
    /// review/status lives at the WABA level (one WABA can own several phone numbers), so
    /// MessageTemplateSyncJob's Meta call is keyed off this, not PhoneNumberId.</summary>
    public string WhatsAppBusinessAccountId { get; set; } = string.Empty;

    public string AccessToken { get; set; } = string.Empty;

    public string ApiVersion { get; set; } = "v19.0";

    /// <summary>Base URL for the Cloud API, with or without a trailing slash - MetaWhatsAppCloudApiClient
    /// normalizes it. Configurable rather than hardcoded so a Meta API domain change, a regional
    /// endpoint, or (for testing) a mock server can be pointed at without a code change.</summary>
    public string ApiBaseUrl { get; set; } = "https://graph.facebook.com/";

    /// <summary>0-100. Lets the retry pipeline be exercised without needing a real Meta failure.</summary>
    public int SimulatedFailureRatePercent { get; set; } = 0;

    /// <summary>Meta App Secret, used to verify the X-Hub-Signature-256 HMAC on every inbound webhook
    /// POST before any of its content is trusted (Phase 4) - genuinely confidential, unlike AppId below.
    /// No longer part of any token refresh: each tenant's token is exchanged with that tenant's own App
    /// Secret from TenantWhatsAppConfig.</summary>
    public string AppSecret { get; set; } = string.Empty;

    /// <summary>The platform Meta App's numeric App ID. Not confidential (Meta itself treats App IDs as
    /// public - they appear client-side in Meta SDKs/Login buttons), unlike AppSecret. Was the client_id
    /// of the pre-multi-tenant global token refresh; each tenant's refresh now uses that tenant's own
    /// TenantWhatsAppConfig.AppId instead.</summary>
    public string AppId { get; set; } = string.Empty;

    /// <summary>The value configured in Meta's webhook setup - echoed back on the GET verification
    /// handshake to prove this endpoint belongs to the same person who registered the webhook URL.</summary>
    public string WebhookVerifyToken { get; set; } = string.Empty;

    /// <summary>The Embedded Signup configuration id created in the Meta App dashboard (Facebook Login for Business ->
    /// Configurations). Not a secret - the browser needs it to open Meta's sign-up popup. Empty means "Connect with Meta"
    /// is not available yet.</summary>
    public string EmbeddedSignupConfigId { get; set; } = string.Empty;

    /// <summary>The platform operator's switch for "Connect with Meta". On by default, so only an explicit "off" hides it from
    /// tenants; it never replaces the three values above, it only adds a way to pause the feature without clearing them.</summary>
    public bool EmbeddedSignupEnabled { get; set; } = true;

    /// <summary>The Test mode's Meta app, bound from WhatsApp:Test:*. The flat values above always hold a copy of the ACTIVE mode's app; these
    /// are kept so a webhook from either app can still be verified (Meta calls one URL for both).</summary>
    public MetaAppSlotSettings Test { get; set; } = new();

    /// <summary>The Live mode's Meta app, bound from WhatsApp:Live:*.</summary>
    public MetaAppSlotSettings Live { get; set; } = new();
}

/// <summary>One mode's Meta app.</summary>
public class MetaAppSlotSettings
{
    public string AppId { get; set; } = string.Empty;
    public string AppSecret { get; set; } = string.Empty;
    public string EmbeddedSignupConfigId { get; set; } = string.Empty;
    public string WebhookVerifyToken { get; set; } = string.Empty;
}
