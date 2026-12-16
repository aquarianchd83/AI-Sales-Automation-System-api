using WhatsAppSalesAutomation.Application.Tenancy;

namespace WhatsAppSalesAutomation.Application.Common.Interfaces;

/// <summary>
/// The tenant-aware counterpart to <see cref="IDateTimeProvider.IstNow"/> - resolves the current
/// wall-clock time in the ambient tenant's own Tenant.Timezone, falling back to
/// Tenancy.TimeZoneCatalog.DefaultId (India Standard Time, this platform's original assumption) when
/// there's no ambient tenant (a PlatformSuperAdmin request has none by design) or the tenant hasn't
/// set one.
///
/// Campaign.ScheduledStartAt is a true UTC instant (see its doc comment), so "is it due yet" no longer
/// needs the tenant's local time; this stays for the places that genuinely think in the tenant's own
/// clock (lead follow-up send window, turning a "9:30 AM tomorrow" setting into an instant).
/// Same "resolve per call, not once per DI scope" shape as ITenantConfigOverrideProvider.
/// </summary>
public interface ITenantTimeZoneProvider
{
    Task<DateTime> GetLocalNowAsync(CancellationToken cancellationToken = default);

    /// <summary>The ambient tenant's timezone (Asia/Kolkata when it has none). The default body keeps simple test
    /// doubles compiling and behaving as the platform default; the real provider reads the tenant's own setting.</summary>
    Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(TimeZoneCatalog.Resolve(null));
}
