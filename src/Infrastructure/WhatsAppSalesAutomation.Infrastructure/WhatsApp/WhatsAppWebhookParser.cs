using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common.Interfaces;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>
/// Parses Meta's webhook JSON shape (entry[].changes[].value.{messages[],statuses[],contacts[]})
/// into the plain <see cref="InboundWhatsAppMessage"/>/<see cref="WhatsAppStatusUpdate"/> records the
/// Application layer works with. Never throws on a malformed/unrecognised payload - an empty result
/// is exactly as valid a parse outcome as "nothing to report" here, so InboundWebhookProcessor's own
/// "processedAnything" bookkeeping already handles it without a special case.
/// </summary>
public class WhatsAppWebhookParser : IWhatsAppWebhookParser
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ILogger<WhatsAppWebhookParser> _logger;

    public WhatsAppWebhookParser(ILogger<WhatsAppWebhookParser> logger)
    {
        _logger = logger;
    }

    public WhatsAppWebhookParseResult Parse(string rawPayload)
    {
        // A delivery the QR bridge endpoint already normalized (see EvolutionWebhookNormalizer) is not Meta's shape.
        if (EvolutionWebhookNormalizer.TryParseCanonical(rawPayload, out var bridgeResult))
            return bridgeResult;

        var messages = new List<InboundWhatsAppMessage>();
        var statuses = new List<WhatsAppStatusUpdate>();
        var quality = new List<WhatsAppQualityUpdate>();
        var synced = new List<WhatsAppSyncedMessage>();
        string? phoneNumberId = null;
        string? wabaId = null;

        MetaWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<MetaWebhookPayload>(rawPayload, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "WhatsApp webhook payload was not valid JSON");
            return new WhatsAppWebhookParseResult(messages, statuses);
        }

        foreach (var entry in payload?.Entry ?? Enumerable.Empty<MetaEntry>())
        {
            wabaId ??= entry.Id;

            foreach (var change in entry.Changes ?? Enumerable.Empty<MetaChange>())
            {
                var value = change.Value;
                if (value is null)
                    continue;

                // Account-level events carry no metadata.phone_number_id; they name the number by its display
                // number and are routed by the entry's WABA id instead.
                if (string.Equals(change.Field, "phone_number_quality_update", StringComparison.OrdinalIgnoreCase)
                    && value.Event is not null)
                {
                    quality.Add(new WhatsAppQualityUpdate(
                        value.DisplayPhoneNumber ?? string.Empty, value.Event, value.CurrentLimit, value.QualityRating));
                    continue;
                }

                // Coexistence (number also on the WhatsApp Business app): echoes of messages typed on the phone, and the chat history.
                phoneNumberId ??= value.Metadata?.PhoneNumberId;
                foreach (var echo in value.MessageEchoes ?? Enumerable.Empty<MetaMessage>())
                {
                    if (echo.Id is null || echo.To is null)
                        continue;
                    synced.Add(new WhatsAppSyncedMessage(echo.Id, echo.To, true, ParseUnixTimestamp(echo.Timestamp),
                        echo.Type ?? "unknown", echo.Text?.Body, false));
                }
                foreach (var thread in value.History?.SelectMany(h => h.Threads ?? new List<MetaHistoryThread>()) ?? Enumerable.Empty<MetaHistoryThread>())
                {
                    if (thread.Id is null)
                        continue;
                    foreach (var hm in thread.Messages ?? new List<MetaMessage>())
                    {
                        if (hm.Id is null)
                            continue;
                        // In a thread, the thread id is the customer; a message not from them was written by the business.
                        var fromBusiness = !string.Equals(hm.From, thread.Id, StringComparison.Ordinal);
                        synced.Add(new WhatsAppSyncedMessage(hm.Id, thread.Id, fromBusiness, ParseUnixTimestamp(hm.Timestamp),
                            hm.Type ?? "unknown", hm.Text?.Body, true));
                    }
                }

                // Meta sends the same metadata.phone_number_id on every change under an entry - the
                // first one found is as good as any other; a payload that somehow mixed two different
                // WABAs in one delivery is not a real Meta behavior worth specially handling.
                phoneNumberId ??= value.Metadata?.PhoneNumberId;

                var contactNameByWaId = (value.Contacts ?? new List<MetaContact>())
                    .Where(c => c.WaId is not null)
                    .ToDictionary(c => c.WaId!, c => c.Profile?.Name);

                foreach (var m in value.Messages ?? Enumerable.Empty<MetaMessage>())
                {
                    if (m.Id is null || m.From is null)
                        continue;

                    contactNameByWaId.TryGetValue(m.From, out var contactName);

                    messages.Add(new InboundWhatsAppMessage(
                        m.Id,
                        m.From,
                        contactName,
                        ParseUnixTimestamp(m.Timestamp),
                        m.Type ?? "unknown",
                        // A tapped quick-reply or reply button, or a chosen list row, is not typed text, but the words on it are what the customer said.
                        m.Text?.Body ?? m.Interactive?.ButtonReply?.Title ?? m.Interactive?.ListReply?.Title ?? m.Button?.Text,
                        m.Reaction?.Emoji));
                }

                foreach (var s in value.Statuses ?? Enumerable.Empty<MetaStatus>())
                {
                    if (s.Id is null || s.Status is null)
                        continue;

                    statuses.Add(new WhatsAppStatusUpdate(s.Id, s.Status, ParseUnixTimestamp(s.Timestamp), BuildFailureReason(s.Errors)));
                }
            }
        }

        return new WhatsAppWebhookParseResult(messages, statuses, phoneNumberId, quality, wabaId, SyncedMessages: synced);
    }

    /// <summary>Meta sends Unix epoch seconds as a string. Falls back to now on anything else rather
    /// than throwing - a message that fails to parse is still worth recording with a best-effort time.</summary>
    private static DateTime ParseUnixTimestamp(string? timestamp) =>
        long.TryParse(timestamp, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : DateTime.UtcNow;

    /// <summary>Meta reports why a message failed via this array - present only on a "failed" status,
    /// e.g. code 131047 "Re-engagement message" for a template sent outside the 24-hour customer
    /// service window, or 470 for a paused template. error_data.details is the specific human-readable
    /// explanation when present; message/title are the generic fallbacks Meta always includes.</summary>
    private static string? BuildFailureReason(List<MetaStatusError>? errors)
    {
        var first = errors?.FirstOrDefault();
        if (first is null)
            return null;

        var detail = first.ErrorData?.Details ?? first.Message ?? first.Title ?? "Unknown error";
        return first.Code is { } code ? $"[{code}] {detail}" : detail;
    }

    private class MetaWebhookPayload
    {
        [JsonPropertyName("entry")]
        public List<MetaEntry>? Entry { get; set; }
    }

    private class MetaEntry
    {
        /// <summary>The WhatsApp Business Account id the change belongs to.</summary>
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("changes")]
        public List<MetaChange>? Changes { get; set; }
    }

    private class MetaChange
    {
        [JsonPropertyName("field")]
        public string? Field { get; set; }

        [JsonPropertyName("value")]
        public MetaValue? Value { get; set; }
    }

    private class MetaValue
    {
        // phone_number_quality_update fields.
        [JsonPropertyName("display_phone_number")]
        public string? DisplayPhoneNumber { get; set; }

        [JsonPropertyName("event")]
        public string? Event { get; set; }

        [JsonPropertyName("current_limit")]
        public string? CurrentLimit { get; set; }

        /// <summary>Read if Meta supplies it; the documented event names do not include a colour, so this is optional.</summary>
        [JsonPropertyName("quality_rating")]
        public string? QualityRating { get; set; }

        [JsonPropertyName("metadata")]
        public MetaMetadata? Metadata { get; set; }

        [JsonPropertyName("contacts")]
        public List<MetaContact>? Contacts { get; set; }

        [JsonPropertyName("messages")]
        public List<MetaMessage>? Messages { get; set; }

        [JsonPropertyName("statuses")]
        public List<MetaStatus>? Statuses { get; set; }

        [JsonPropertyName("message_echoes")]
        public List<MetaMessage>? MessageEchoes { get; set; }

        [JsonPropertyName("history")]
        public List<MetaHistory>? History { get; set; }
    }

    private class MetaHistory
    {
        [JsonPropertyName("threads")]
        public List<MetaHistoryThread>? Threads { get; set; }
    }

    private class MetaHistoryThread
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("messages")]
        public List<MetaMessage>? Messages { get; set; }
    }

    private class MetaMetadata
    {
        [JsonPropertyName("phone_number_id")]
        public string? PhoneNumberId { get; set; }
    }

    private class MetaContact
    {
        [JsonPropertyName("wa_id")]
        public string? WaId { get; set; }

        [JsonPropertyName("profile")]
        public MetaProfile? Profile { get; set; }
    }

    private class MetaProfile
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    private class MetaMessage
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("from")]
        public string? From { get; set; }

        /// <summary>Set on a message echo (<c>smb_message_echoes</c>): the customer the business wrote to.</summary>
        [JsonPropertyName("to")]
        public string? To { get; set; }

        [JsonPropertyName("timestamp")]
        public string? Timestamp { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("text")]
        public MetaText? Text { get; set; }

        /// <summary>Type "interactive": the customer answered one of our reply buttons or list rows.</summary>
        [JsonPropertyName("interactive")]
        public MetaInteractive? Interactive { get; set; }

        /// <summary>Type "button": the customer tapped a quick-reply button on a template.</summary>
        [JsonPropertyName("button")]
        public MetaButton? Button { get; set; }

        /// <summary>Type "reaction": the customer reacted to one of our messages with an emoji (empty emoji = reaction removed).</summary>
        [JsonPropertyName("reaction")]
        public MetaReaction? Reaction { get; set; }
    }

    private class MetaReaction
    {
        [JsonPropertyName("emoji")]
        public string? Emoji { get; set; }
    }

    private class MetaInteractive
    {
        [JsonPropertyName("button_reply")]
        public MetaReply? ButtonReply { get; set; }

        [JsonPropertyName("list_reply")]
        public MetaReply? ListReply { get; set; }
    }

    private class MetaReply
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }
    }

    private class MetaButton
    {
        [JsonPropertyName("text")]
        public string? Text { get; set; }
    }

    private class MetaText
    {
        [JsonPropertyName("body")]
        public string? Body { get; set; }
    }

    private class MetaStatus
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("timestamp")]
        public string? Timestamp { get; set; }

        [JsonPropertyName("errors")]
        public List<MetaStatusError>? Errors { get; set; }
    }

    private class MetaStatusError
    {
        [JsonPropertyName("code")]
        public int? Code { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("error_data")]
        public MetaErrorData? ErrorData { get; set; }
    }

    private class MetaErrorData
    {
        [JsonPropertyName("details")]
        public string? Details { get; set; }
    }
}
