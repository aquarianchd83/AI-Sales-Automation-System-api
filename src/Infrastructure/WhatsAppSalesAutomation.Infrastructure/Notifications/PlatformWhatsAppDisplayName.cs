using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Infrastructure.WhatsApp;

namespace WhatsAppSalesAutomation.Infrastructure.Notifications;

/// <summary>Display name of the platform number (active Test/Live mode), read and requested with the saved platform token.</summary>
public class PlatformWhatsAppDisplayName : IPlatformWhatsAppDisplayName
{
    private readonly HttpClient _http;
    private readonly IAppSettingsStore _store;

    public PlatformWhatsAppDisplayName(HttpClient http, IAppSettingsStore store)
    {
        _http = http;
        _store = store;
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    public async Task<WhatsAppDisplayNameDto> GetAsync(CancellationToken cancellationToken = default)
    {
        var (root, phoneId, token) = await LoadAsync(cancellationToken);
        return root is null ? WhatsAppDisplayNameClient.Unavailable("Save the platform phone number id and access token first.")
            : await WhatsAppDisplayNameClient.GetAsync(_http, root, phoneId, token, cancellationToken);
    }

    public async Task<WhatsAppDisplayNameDto> RequestAsync(string displayName, CancellationToken cancellationToken = default)
    {
        var (root, phoneId, token) = await LoadAsync(cancellationToken);
        return root is null ? WhatsAppDisplayNameClient.Unavailable("Save the platform phone number id and access token first.")
            : await WhatsAppDisplayNameClient.RequestAsync(_http, root, phoneId, token, displayName, cancellationToken);
    }

    private async Task<(Uri? Root, string PhoneId, string Token)> LoadAsync(CancellationToken cancellationToken)
    {
        var stored = await _store.GetAllAsync(cancellationToken);
        string Get(string key) => stored.TryGetValue(key, out var v) ? v?.Trim() ?? string.Empty : string.Empty;
        var phoneId = Get(PlatformWhatsAppSettingsService.PhoneNumberIdKey);
        var token = Get(PlatformWhatsAppSettingsService.AccessTokenKey);
        if (phoneId.Length == 0 || token.Length == 0)
            return (null, string.Empty, string.Empty);
        var version = Get(PlatformWhatsAppSettingsService.ApiVersionKey);
        var baseUrl = Get(PlatformWhatsAppSettingsService.ApiBaseUrlKey);
        if (version.Length == 0) version = PlatformWhatsAppSettingsService.DefaultApiVersion;
        if (baseUrl.Length == 0) baseUrl = PlatformWhatsAppSettingsService.DefaultApiBaseUrl;
        return (new Uri(new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/"), version + "/"), phoneId, token);
    }
}
