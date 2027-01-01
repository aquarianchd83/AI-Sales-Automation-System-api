using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WhatsAppSalesAutomation.Application.Common.Interfaces;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>
/// Reads and requests a WhatsApp display name through Meta's Graph API: <c>GET /{phone-number-id}?fields=...</c> and
/// <c>POST /{phone-number-id}</c> with <c>new_display_name</c>. Shared by the tenant and platform numbers, which only differ in where
/// the token comes from. The token travels in the Authorization header, never the URL.
/// </summary>
public static class WhatsAppDisplayNameClient
{
    public const int MaxNameLength = 75;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static WhatsAppDisplayNameDto Unavailable(string message) =>
        new(WhatsAppDisplayNameStates.Unavailable, null, null, null, message, false);

    public static async Task<WhatsAppDisplayNameDto> GetAsync(
        HttpClient http, Uri root, string phoneNumberId, string token, CancellationToken cancellationToken)
    {
        var uri = new Uri(root, $"{Uri.EscapeDataString(phoneNumberId)}?fields=display_phone_number,verified_name,name_status,new_display_name,new_name_status,account_mode");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return Unavailable($"Meta did not share the display name right now: {DescribeMetaError(body)}");
            var phone = JsonSerializer.Deserialize<MetaPhone>(body, JsonOptions);
            return phone is null ? Unavailable("Meta did not share the display name right now.") : Map(phone);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is JsonException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Unavailable("Could not reach Meta to read the display name. Please try again in a moment.");
        }
    }

    /// <summary>Checks the typed name, asks Meta for it, then returns the fresh state.</summary>
    public static async Task<WhatsAppDisplayNameDto> RequestAsync(
        HttpClient http, Uri root, string phoneNumberId, string token, string displayName, CancellationToken cancellationToken)
    {
        var name = (displayName ?? string.Empty).Trim();
        var problem = Validate(name);
        var before = await GetAsync(http, root, phoneNumberId, token, cancellationToken);
        if (problem is not null)
            return before with { Message = problem };
        if (before.State == WhatsAppDisplayNameStates.Unavailable || !before.CanRequest)
            return before;

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, Uri.EscapeDataString(phoneNumberId)))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { new_display_name = name }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return before with { Message = $"Meta did not accept the new name: {DescribeMetaError(body)}. Check that your business is verified in Meta and the name matches your business, then try again." };
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return before with { Message = "Could not reach Meta to send the new name. Please try again in a moment." };
        }

        var after = await GetAsync(http, root, phoneNumberId, token, cancellationToken);
        // Meta can take a moment to show the request; the name was accepted, so never show the old state as if nothing happened.
        return after.State == WhatsAppDisplayNameStates.Pending
            ? after
            : after with
            {
                State = WhatsAppDisplayNameStates.Pending,
                RequestedName = name,
                CanRequest = true,
                Message = "Your request was sent to Meta. Meta usually replies within a few days. Until it is approved, customers may still see your number.",
            };
    }

    public static string? Validate(string name)
    {
        if (name.Length < 3)
            return "Type the business name customers should see (at least 3 characters).";
        if (name.Length > MaxNameLength)
            return $"The display name can be at most {MaxNameLength} characters.";
        if (name.Any(c => char.IsSurrogate(c) || (!char.IsLetterOrDigit(c) && " .,&'-".IndexOf(c) < 0)))
            return "Use only letters, numbers and simple marks like . , & ' - in the name. No emojis or other symbols.";
        if (name.Contains("official", StringComparison.OrdinalIgnoreCase) || name.Contains("whatsapp", StringComparison.OrdinalIgnoreCase))
            return "Meta does not allow words like \"official\" or \"WhatsApp\" in a display name. Use your exact business name.";
        return null;
    }

    private static WhatsAppDisplayNameDto Map(MetaPhone p)
    {
        var number = p.DisplayPhoneNumber;
        var current = string.IsNullOrWhiteSpace(p.VerifiedName) ? null : p.VerifiedName.Trim();
        var requested = string.IsNullOrWhiteSpace(p.NewDisplayName) ? null : p.NewDisplayName.Trim();
        var nameStatus = (p.NameStatus ?? string.Empty).ToUpperInvariant();
        var newStatus = (p.NewNameStatus ?? string.Empty).ToUpperInvariant();

        if (string.Equals(p.AccountMode, "SANDBOX", StringComparison.OrdinalIgnoreCase))
            return new(WhatsAppDisplayNameStates.Unavailable, number, current, null,
                "This is a Test number, and test numbers cannot have a display name. Switch to your Live number to set one.", false);

        if (newStatus == "PENDING_REVIEW" || nameStatus == "PENDING_REVIEW")
            return new(WhatsAppDisplayNameStates.Pending, number, current, requested,
                "Meta is reviewing the new name. This usually takes a few days. Until it is approved, customers may still see your number.", true);

        if (newStatus == "DECLINED" || nameStatus == "DECLINED")
            return new(WhatsAppDisplayNameStates.Declined, number, current, requested,
                (requested is null ? "Meta did not approve the display name." : $"Meta did not approve \"{requested}\".")
                + " Try your exact business name, as on your website or registration papers.", true);

        if (nameStatus is "APPROVED" or "AVAILABLE_WITHOUT_REVIEW")
            return new(WhatsAppDisplayNameStates.Approved, number, current, null,
                current is null ? "Your display name is approved." : $"Customers see \"{current}\" as your business name.", true);

        return new(WhatsAppDisplayNameStates.NotSet, number, current, requested,
            "No display name is approved for this number yet. Until then, customers may see your number instead of your business name. Type your business name below to ask Meta for it.", true);
    }

    private static string DescribeMetaError(string body)
    {
        try
        {
            var error = JsonSerializer.Deserialize<MetaErrorEnvelope>(body, JsonOptions)?.Error;
            var text = !string.IsNullOrWhiteSpace(error?.ErrorUserMessage) ? error.ErrorUserMessage : error?.Message;
            if (!string.IsNullOrWhiteSpace(text))
                return text.Length > 250 ? text[..250] : text;
        }
        catch (JsonException)
        {
            // Fall through.
        }

        return "Meta gave no reason";
    }

    private sealed class MetaPhone
    {
        [JsonPropertyName("display_phone_number")] public string? DisplayPhoneNumber { get; set; }
        [JsonPropertyName("verified_name")] public string? VerifiedName { get; set; }
        [JsonPropertyName("name_status")] public string? NameStatus { get; set; }
        [JsonPropertyName("new_display_name")] public string? NewDisplayName { get; set; }
        [JsonPropertyName("new_name_status")] public string? NewNameStatus { get; set; }
        [JsonPropertyName("account_mode")] public string? AccountMode { get; set; }
    }

    private sealed class MetaErrorEnvelope { [JsonPropertyName("error")] public MetaError? Error { get; set; } }

    private sealed class MetaError
    {
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("error_user_msg")] public string? ErrorUserMessage { get; set; }
    }
}
