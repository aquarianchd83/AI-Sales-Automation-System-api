using System.Globalization;
using FluentValidation;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>
/// Builds the "Meta setup checklist" of the Platform WhatsApp page for the Test or the Live Meta app: five lines read from what is saved here (and from Meta for
/// the app id and secret) and three that only happen inside Meta (business verification, App Review, Live mode and allowed domain), which the admin ticks.
/// The typed client's loggers are removed (see DependencyInjection): the app secret travels in the request.
/// </summary>
public class MetaSetupChecklistService : IMetaSetupChecklistService
{
    private readonly HttpClient _httpClient;
    private readonly IAppSettingsStore _store;
    private readonly IDateTimeProvider _clock;

    public MetaSetupChecklistService(HttpClient httpClient, IAppSettingsStore store, IDateTimeProvider clock)
    {
        _httpClient = httpClient;
        _store = store;
        _clock = clock;
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
    }

    public async Task<MetaSetupChecklistDto> GetAsync(string? mode, CancellationToken cancellationToken = default)
    {
        var stored = await _store.GetAllAsync(cancellationToken);
        return Build(stored, mode, await ProbeAppAsync(stored, mode, cancellationToken));
    }

    public async Task<MetaSetupChecklistDto> SetManualStepAsync(string? mode, string step, bool done, Guid? updatedByUserId, CancellationToken cancellationToken = default)
    {
        if (!MetaSetupChecklistKeys.ManualSteps.Contains(step))
            throw new ValidationException(new[] { new FluentValidation.Results.ValidationFailure("Step", "That step cannot be ticked here.") });

        var stored = await _store.GetAllAsync(cancellationToken);
        var m = ResolveMode(stored, mode);
        var key = MetaSetupChecklistKeys.ManualKey(m);
        var ticked = Ticked(stored, m);
        if (done) ticked.Add(step); else ticked.Remove(step);
        await _store.UpsertAsync(new Dictionary<string, string?> { [key] = string.Join(',', MetaSetupChecklistKeys.ManualSteps.Where(ticked.Contains)) }, updatedByUserId, cancellationToken);
        return await GetAsync(m, cancellationToken);
    }

    private static string ResolveMode(IReadOnlyDictionary<string, string?> stored, string? mode) =>
        PlatformWhatsAppModes.Normalize(mode) ?? PlatformWhatsAppModes.ActiveMode(stored);

    private static HashSet<string> Ticked(IReadOnlyDictionary<string, string?> stored, string mode) =>
        PlatformWhatsAppModes.Get(stored, MetaSetupChecklistKeys.ManualKey(mode))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>null: nothing to ask (id or secret missing); "" : Meta accepted them; otherwise Meta's reason in plain words.</summary>
    private async Task<string?> ProbeAppAsync(IReadOnlyDictionary<string, string?> stored, string? mode, CancellationToken cancellationToken)
    {
        var app = PlatformWhatsAppModes.MetaSlot(stored, ResolveMode(stored, mode));
        if (app["AppId"].Length == 0 || app["AppSecret"].Length == 0)
            return null;

        var version = PlatformWhatsAppSettingsService.DefaultApiVersion;
        var configured = PlatformWhatsAppModes.Get(stored, PlatformWhatsAppSettingsService.ApiVersionKey);
        if (configured.Length > 0) version = configured;
        var baseUrl = PlatformWhatsAppModes.Get(stored, PlatformWhatsAppSettingsService.ApiBaseUrlKey);
        if (baseUrl.Length == 0) baseUrl = PlatformWhatsAppSettingsService.DefaultApiBaseUrl;
        var root = new Uri(new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/"), version + "/");

        try
        {
            var url = new Uri(root, $"{Uri.EscapeDataString(app["AppId"])}?fields=name&access_token={Uri.EscapeDataString(app["AppId"] + "|" + app["AppSecret"])}");
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            return response.IsSuccessStatusCode
                ? string.Empty
                : "Meta did not accept this App ID and App Secret. Check both in your Meta app (Settings > Basic) and save them again.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return "Meta could not be reached just now, so the App ID and App Secret could not be checked. Press Check again in a moment.";
        }
    }

    /// <summary>Pure: the checklist from what is saved and the answer of the Meta probe. Public for tests.</summary>
    public MetaSetupChecklistDto Build(IReadOnlyDictionary<string, string?> stored, string? mode, string? appProbe)
    {
        var m = ResolveMode(stored, mode);
        var app = PlatformWhatsAppModes.MetaSlot(stored, m);
        var number = PlatformWhatsAppModes.Slot(stored, m);
        var ticked = Ticked(stored, m);
        var appId = app["AppId"];
        var appUrl = appId.Length > 0 ? $"https://developers.facebook.com/apps/{Uri.EscapeDataString(appId)}/" : "https://developers.facebook.com/apps/";

        var steps = new List<MetaSetupStepDto>();

        // 1. App id and secret
        if (app["AppId"].Length == 0 || app["AppSecret"].Length == 0)
            steps.Add(Auto("app-credentials", "Meta app ID and app secret", "Not saved yet. Copy both from your Meta app (Settings > Basic) into the Meta app card above.", false, appUrl));
        else if (!string.IsNullOrEmpty(appProbe))
            steps.Add(Auto("app-credentials", "Meta app ID and app secret", appProbe, false, appUrl));
        else if (appProbe is null)
            steps.Add(Auto("app-credentials", "Meta app ID and app secret", "Saved. Press Check again to ask Meta whether they work.", false, appUrl));
        else
            steps.Add(Auto("app-credentials", "Meta app ID and app secret", "Saved and accepted by Meta.", true));

        // 2. Embedded Signup configuration id
        steps.Add(app["EmbeddedSignupConfigId"].Length > 0
            ? Auto("config-id", "Embedded Signup configuration ID", "Saved.", true)
            : Auto("config-id", "Embedded Signup configuration ID",
                "Not saved yet. Create it in Meta (WhatsApp > Embedded Signup Builder), then paste the ID in the Meta app card above.", false, appUrl));

        // 3. Website addresses
        var backend = PlatformWhatsAppModes.Get(stored, PlatformWhatsAppSettingsService.BackendUrlKey);
        steps.Add(backend.Length > 0
            ? Auto("website-addresses", "Website addresses", $"Backend address is set: {backend}", true)
            : Auto("website-addresses", "Website addresses", "The Backend address is not saved yet. Add it in the Website addresses card above - Meta's webhook address is built from it.", false));

        // 4. Webhook
        var lastPost = ParseUtc(PlatformWhatsAppModes.Get(stored, MetaSetupChecklistKeys.LastWebhookAt));
        var lastHandshake = ParseUtc(PlatformWhatsAppModes.Get(stored, MetaSetupChecklistKeys.LastWebhookVerifiedAt));
        if (lastPost is not null)
            steps.Add(Auto("webhook", "Webhook address and verify token", "Meta has called this address successfully. Last message received:", true, at: lastPost));
        else if (lastHandshake is not null)
            steps.Add(Auto("webhook", "Webhook address and verify token", "Meta has checked this address and verify token successfully. No message has arrived through it yet.", true, at: lastHandshake));
        else
            steps.Add(Auto("webhook", "Webhook address and verify token",
                "Meta has not called this address yet. In your Meta app (WhatsApp > Configuration) paste the webhook address shown above and the verify token, then press Verify and save.", false, appUrl));

        // 5. Platform number
        steps.Add(number["PhoneNumberId"].Length > 0 && number["AccessToken"].Length > 0
            ? Auto("platform-number", "Platform number connected",
                number["DisplayPhoneNumber"].Length > 0 ? $"{Mask(number["DisplayPhoneNumber"])} is ready for notices to tenants." : "The platform number is saved and ready for notices to tenants.", true)
            : Auto("platform-number", "Platform number connected", "The phone number ID and access token are not both saved yet. Add them in the number card above.", false));

        // Manual steps
        steps.Add(Manual(MetaSetupChecklistKeys.StepBusinessVerification, "Business verification approved",
            "Meta Business Settings > Security Center. Needed so other businesses can connect.", ticked, "https://business.facebook.com/settings/security"));
        steps.Add(Manual(MetaSetupChecklistKeys.StepAppReview, "App Review approved",
            "Advanced access for whatsapp_business_management and whatsapp_business_messaging.", ticked,
            appId.Length > 0 ? $"https://developers.facebook.com/apps/{Uri.EscapeDataString(appId)}/app-review/permissions/" : "https://developers.facebook.com/apps/"));
        steps.Add(Manual(MetaSetupChecklistKeys.StepLiveModeDomain,
            "App is switched to Live mode, and aisaarthi.in is added to \u201cAllowed domains for the JavaScript SDK\u201d",
            "Without this the Meta popup will not open on your website.", ticked, appUrl));

        var done = steps.Count(s => s.Status == "done");
        return new MetaSetupChecklistDto(m, _clock.UtcNow, done, steps.Count, done == steps.Count, steps);
    }

    private static MetaSetupStepDto Auto(string id, string title, string detail, bool done, string? url = null, DateTime? at = null) =>
        new(id, "auto", title, detail, done ? "done" : "todo", done ? null : url, false, at);

    private static MetaSetupStepDto Manual(string id, string title, string detail, HashSet<string> ticked, string url) =>
        new(id, "manual", title, detail, ticked.Contains(id) ? "done" : "todo", url, true);

    private static DateTime? ParseUtc(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
            : null;

    private static string Mask(string number)
    {
        var digits = number.Trim();
        return digits.Length <= 8 ? digits : digits[..^8] + "\u2022\u2022\u2022\u2022" + digits[^4..];
    }
}
