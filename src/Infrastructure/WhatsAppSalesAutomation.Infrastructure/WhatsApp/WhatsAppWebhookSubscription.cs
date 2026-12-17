using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>
/// Meta only sends delivery receipts and replies for a WhatsApp Business Account that is subscribed to the app (<c>/{waba-id}/subscribed_apps</c>).
/// An account connected by typing a token never went through that step. This asks Meta first (GET) whether this app is already on the account and,
/// when it is not (or when the list cannot be read), subscribes it (POST). Never throws; the token travels only in the Authorization header.
/// </summary>
public static class WhatsAppWebhookSubscription
{
    public enum Outcome { AlreadySubscribed, Subscribed, Failed }

    /// <param name="appId">The Meta app this system uses, when known. Without it the account is always subscribed (adding the same app twice changes nothing).</param>
    public static async Task<Outcome> EnsureAsync(HttpClient http, Uri apiRoot, string wabaId, string token, string? appId, CancellationToken cancellationToken)
    {
        var path = $"{Uri.EscapeDataString(wabaId)}/subscribed_apps";
        try
        {
            if (!string.IsNullOrWhiteSpace(appId))
            {
                using var get = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, path));
                get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var listed = await http.SendAsync(get, cancellationToken);
                if (listed.IsSuccessStatusCode && IsListed(await listed.Content.ReadAsStringAsync(cancellationToken), appId.Trim()))
                    return Outcome.AlreadySubscribed;
            }

            using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(apiRoot, path)) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(post, cancellationToken);
            return response.IsSuccessStatusCode ? Outcome.Subscribed : Outcome.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Outcome.Failed;
        }
    }

    /// <summary>True when the reply of GET subscribed_apps lists the app. Pure so it can be tested.</summary>
    public static bool IsListed(string json, string appId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var item in data.EnumerateArray())
                if (item.TryGetProperty("whatsapp_business_api_data", out var api) && api.TryGetProperty("id", out var id) && id.GetString() == appId)
                    return true;
        }
        catch (JsonException)
        {
            // Not readable: treat as not listed, so the account is subscribed.
        }

        return false;
    }
}
