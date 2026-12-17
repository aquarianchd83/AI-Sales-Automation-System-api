using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using WhatsAppSalesAutomation.Infrastructure.Settings;
using WhatsAppSalesAutomation.Infrastructure.Tenancy;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>
/// Verifies a tenant's WhatsApp connection the cheapest way Meta allows: <c>GET /{version}/{phone-number-id}</c>
/// with the stored token. A 200 proves the token is valid and can reach that exact number; the reply's
/// display number and verified name are kept so the screen shows which number is connected.
///
/// The token travels in the Authorization header, never the URL, and the typed HttpClient has its loggers removed
/// anyway (see DependencyInjection.AddWhatsAppClient) - the same care TenantWhatsAppTokenRefreshService takes.
/// </summary>
public class TenantWhatsAppConnectionVerifier : ITenantWhatsAppConnectionVerifier
{
    private const int MaxErrorLength = 300;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly ApplicationDbContext _context;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly IDateTimeProvider _dateTime;
    private readonly IAppSettingsStore? _store;

    public TenantWhatsAppConnectionVerifier(
        HttpClient httpClient, ApplicationDbContext context, IDataProtectionProvider dataProtectionProvider, IDateTimeProvider dateTime,
        IAppSettingsStore? store = null)
    {
        _store = store;
        _httpClient = httpClient;
        _context = context;
        _dataProtectionProvider = dataProtectionProvider;
        _dateTime = dateTime;
        _httpClient.Timeout = TimeSpan.FromSeconds(20);
    }

    public async Task<TenantWhatsAppConfigDto> VerifyAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        // By explicit tenant id: the caller is either that tenant's Admin or a PlatformSuperAdmin.
        var row = await _context.TenantWhatsAppConfigs.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId, cancellationToken);

        if (row is null || string.IsNullOrWhiteSpace(row.PhoneNumberId) || row.AccessToken is null)
            throw new ConflictException("Save the phone number ID and access token first, then verify the connection.");

        var (ok, displayNumber, verifiedName, error) = await AskMetaAsync(row, cancellationToken);

        row.VerifiedAtUtc = ok ? _dateTime.UtcNow : null;
        row.VerificationError = ok ? null : Cap(error ?? "Meta did not confirm the connection.");
        row.VerifiedDisplayPhoneNumber = ok ? displayNumber : null;
        row.VerifiedName = ok ? verifiedName : null;
        await _context.SaveChangesAsync(cancellationToken);

        // Meta only sends delivery receipts and replies for an account that is subscribed to this app. A manually entered token never did that
        // step, so a verified connection is subscribed here (best effort: it never changes the verify result).
        row.WebhookWarning = null;
        if (ok)
        {
            var subscribed = await TrySubscribeAsync(row, cancellationToken);
            if (!subscribed)
            {
                row.WebhookWarning = "Your number is connected, but WhatsApp could not be told to send delivery updates and replies to AiSaarthi. Message statuses may stay on \"Sent\" until this is fixed. Press Verify to try again, or ask support to help.";
                await _context.SaveChangesAsync(cancellationToken);
            }
        }

        return TenantWhatsAppConfigProvider.ToDto(row);
    }

    /// <summary>True when the account is on this app afterwards (already, or just subscribed). A missing WhatsApp Business Account id counts as not subscribed.</summary>
    private async Task<bool> TrySubscribeAsync(TenantWhatsAppConfig row, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(row.WhatsAppBusinessAccountId) || row.AccessToken is null)
            return false;
        try
        {
            var token = AppSettingsSecretProtection.CreateProtector(_dataProtectionProvider).Unprotect(row.AccessToken);
            var baseUrl = row.ApiBaseUrl.EndsWith('/') ? row.ApiBaseUrl : $"{row.ApiBaseUrl}/";
            string? appId = null;
            if (_store is not null)
                appId = (await _store.GetAllAsync(cancellationToken)).GetValueOrDefault("WhatsApp:AppId")?.Trim();
            var outcome = await WhatsAppWebhookSubscription.EnsureAsync(_httpClient, new Uri($"{baseUrl}{row.ApiVersion}/"), row.WhatsAppBusinessAccountId, token, appId, cancellationToken);
            return outcome != WhatsAppWebhookSubscription.Outcome.Failed;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    public async Task<WhatsAppPaymentStatusDto> CheckPaymentMethodAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var notConfirmed = new WhatsAppPaymentStatusDto(WhatsAppPaymentStatuses.NotConfirmed,
            "We could not confirm a payment method on your WhatsApp Business Account. Meta will not send messages without one. " + WhatsAppPaymentHelp.NextStep);

        var row = await _context.TenantWhatsAppConfigs.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId, cancellationToken);
        if (row is null || row.AccessToken is null || string.IsNullOrWhiteSpace(row.WhatsAppBusinessAccountId))
            return notConfirmed;

        string token;
        try
        {
            token = AppSettingsSecretProtection.CreateProtector(_dataProtectionProvider).Unprotect(row.AccessToken);
        }
        catch (Exception)
        {
            return notConfirmed;
        }

        var baseUrl = row.ApiBaseUrl.EndsWith('/') ? row.ApiBaseUrl : $"{row.ApiBaseUrl}/";
        var uri = new Uri(new Uri($"{baseUrl}{row.ApiVersion}/"), $"{Uri.EscapeDataString(row.WhatsAppBusinessAccountId)}?fields=primary_funding_id");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return notConfirmed;

            var funding = JsonSerializer.Deserialize<MetaFunding>(await response.Content.ReadAsStringAsync(cancellationToken), JsonOptions);
            return string.IsNullOrWhiteSpace(funding?.PrimaryFundingId)
                ? notConfirmed
                : new WhatsAppPaymentStatusDto(WhatsAppPaymentStatuses.Confirmed, "A payment method is added to your WhatsApp Business Account.");
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is JsonException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return notConfirmed;
        }
    }

    private sealed class MetaFunding
    {
        [JsonPropertyName("primary_funding_id")]
        public string? PrimaryFundingId { get; set; }
    }

    private async Task<(bool Ok, string? DisplayNumber, string? VerifiedName, string? Error)> AskMetaAsync(
        TenantWhatsAppConfig row, CancellationToken cancellationToken)
    {
        string token;
        try
        {
            token = AppSettingsSecretProtection.CreateProtector(_dataProtectionProvider).Unprotect(row.AccessToken!);
        }
        catch (Exception)
        {
            return (false, null, null, "The stored access token could not be decrypted - enter it again and save.");
        }

        var baseUrl = row.ApiBaseUrl.EndsWith('/') ? row.ApiBaseUrl : $"{row.ApiBaseUrl}/";
        var uri = new Uri(new Uri($"{baseUrl}{row.ApiVersion}/"),
            $"{Uri.EscapeDataString(row.PhoneNumberId)}?fields=display_phone_number,verified_name");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return (false, null, null, $"Meta rejected the connection ({(int)response.StatusCode}): {DescribeMetaError(body)}");

            var phone = JsonSerializer.Deserialize<MetaPhoneNumber>(body, JsonOptions);
            return (true, phone?.DisplayPhoneNumber, phone?.VerifiedName, null);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is JsonException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (false, null, null, $"Could not reach Meta: {ex.Message}");
        }
    }

    private static string DescribeMetaError(string body)
    {
        try
        {
            var error = JsonSerializer.Deserialize<MetaErrorEnvelope>(body, JsonOptions)?.Error;
            if (!string.IsNullOrWhiteSpace(error?.Message))
                return error.Code is null ? error.Message : $"{error.Message} (code {error.Code})";
        }
        catch (JsonException)
        {
            // Fall through.
        }

        return "no error message in the response";
    }

    private static string Cap(string value) => value.Length > MaxErrorLength ? value[..MaxErrorLength] : value;

    private sealed class MetaPhoneNumber
    {
        [JsonPropertyName("display_phone_number")]
        public string? DisplayPhoneNumber { get; set; }

        [JsonPropertyName("verified_name")]
        public string? VerifiedName { get; set; }
    }

    private sealed class MetaErrorEnvelope
    {
        [JsonPropertyName("error")]
        public MetaError? Error { get; set; }
    }

    private sealed class MetaError
    {
        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("code")]
        public int? Code { get; set; }
    }
}
