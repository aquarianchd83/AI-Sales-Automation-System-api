namespace WhatsAppSalesAutomation.Application.Tenancy;

/// <summary>Turns a time on a tenant's own wall clock into the real (UTC) instant it means.</summary>
public static class TenantLocalTime
{
    /// <summary>
    /// The UTC instant for <paramref name="local"/> read on the clock of <paramref name="zone"/>. The Kind on
    /// <paramref name="local"/> is ignored (only its digits count). A time that does not exist because clocks jumped
    /// forward is moved to the first valid minute after the gap; an ambiguous one (clocks went back) takes the first occurrence.
    /// </summary>
    public static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            unspecified = unspecified.AddHours(1);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), DateTimeKind.Utc);
    }
}
