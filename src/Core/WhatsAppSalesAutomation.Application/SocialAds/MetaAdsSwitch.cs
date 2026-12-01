using Microsoft.Extensions.Configuration;

namespace WhatsAppSalesAutomation.Application.SocialAds;

/// <summary>
/// The platform admin's Meta Ads switch (the tenants' Facebook / Instagram ad-spend connection and the "Social media vs WhatsApp" comparison on
/// the Revenue report). On, tenants can use it; off, it disappears from every tenant's menu, the API refuses its endpoints and the daily ad-spend
/// sync stops. It is on unless a row says otherwise, so a platform that never touches the switch keeps today's behaviour. Stored in the AppSettings
/// table (no schema change) and read back through IConfiguration, so a change applies from the next request.
/// </summary>
public static class MetaAdsSwitch
{
    public const string Key = "Platform:MetaAdsSwitch:Enabled";
    public const string UpdatedKey = "Platform:MetaAdsSwitch:UpdatedAtUtc";
    public const string KeyPrefix = "Platform:MetaAdsSwitch:";

    /// <summary>The message a tenant sees when the switch is off.</summary>
    public const string OffMessage = "Meta Ads is not available right now.";

    public static bool IsEnabled(IConfiguration? configuration)
        => !string.Equals(configuration?[Key], "false", StringComparison.OrdinalIgnoreCase);
}
