using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WhatsAppSalesAutomation.Application.Common.Serialization;

/// <summary>
/// For a date and time the client sends as an instant (a campaign's scheduled start). The text must say which zone it is in -
/// a trailing "Z" or an offset such as "+05:30" - because a bare "2026-12-16T17:00:00" is ambiguous (is that the browser's
/// clock, the server's, or UTC?) and guessing is exactly what used to show times shifted by the zone offset.
/// Reading rejects a value with no zone; writing always gives UTC with "Z". Put it on the property:
/// <c>[property: JsonConverter(typeof(StrictUtcNullableDateTimeJsonConverter))]</c>, which wins over the global converter.
/// </summary>
public sealed class StrictUtcNullableDateTimeJsonConverter : JsonConverter<DateTime?>
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'";
    private static readonly Regex HasZone = new(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public override bool HandleNull => true;

    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        var text = reader.GetString();
        if (!TryParse(text, out var value))
            throw new JsonException("Date and time must include a timezone, for example 2026-12-16T11:30:00Z or 2026-12-16T17:00:00+05:30.");
        return value;
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        var utc = value.Value.Kind == DateTimeKind.Local ? value.Value.ToUniversalTime() : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);
        writer.WriteStringValue(utc.ToString(Format, CultureInfo.InvariantCulture));
    }

    /// <summary>True, with the UTC instant, only when <paramref name="text"/> is a date and time that names its zone.</summary>
    public static bool TryParse(string? text, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(text) || !HasZone.IsMatch(text.Trim()))
            return false;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        utc = DateTime.SpecifyKind(parsed.UtcDateTime, DateTimeKind.Utc);
        return true;
    }
}
