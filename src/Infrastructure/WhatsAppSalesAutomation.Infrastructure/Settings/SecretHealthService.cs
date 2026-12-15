using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Notifications;
using WhatsAppSalesAutomation.Application.Settings;
using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Infrastructure.Persistence;

namespace WhatsAppSalesAutomation.Infrastructure.Settings;

/// <summary>Where the encryption key folder is, and whether it sits inside the deployed app folder (registered once at startup).</summary>
public record SecretKeyRingInfo(string Path, bool InsideAppFolder);

/// <summary>Finds every saved secret the server can no longer decrypt: the AppSettings rows (WhatsApp, Razorpay, AI, email, SMS, storage...)
/// and the per-tenant tokens (tenant WhatsApp credentials, provider channel tokens, social-ads connections).</summary>
public class SecretHealthService : ISecretHealthService
{
    // module id, screen name, what stops working. First match on the setting's category wins.
    private static readonly Dictionary<string, (string Module, string Label, string Affects)> Modules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WhatsApp"] = ("platform-whatsapp", "Platform WhatsApp", "Connect with Meta and delivery updates"),
        ["PlatformWhatsApp"] = ("platform-whatsapp", "Platform WhatsApp", "Notices sent from the platform number"),
        ["WhatsAppProvider"] = ("platform-whatsapp", "Platform WhatsApp", "WhatsApp sending"),
        ["WhatsAppBridge"] = ("platform-whatsapp", "Platform WhatsApp", "WhatsApp bridge"),
        ["Razorpay"] = ("razorpay", "Razorpay", "Payments and wallet recharge"),
        ["Email"] = ("email", "Email", "Sign-in and notice emails"),
        ["Sms"] = ("sms", "SMS", "OTP and consent texts"),
        ["Integrations"] = ("sms", "SMS and integrations", "Consent texts and DND checks"),
        ["AiProviders"] = ("ai", "AI providers", "AI replies and content"),
        ["MediaStorage"] = ("storage", "Media storage", "Uploading and showing media"),
        ["MetaAds"] = ("meta-ads", "Meta Ads", "Facebook and Instagram ads"),
    };

    private readonly ApplicationDbContext _context;
    private readonly IDataProtectionProvider _provider;
    private readonly SecretKeyRingInfo _ring;
    private readonly IPlatformNotifier _notifier;
    private readonly IDateTimeProvider _clock;

    public SecretHealthService(
        ApplicationDbContext context, IDataProtectionProvider provider, SecretKeyRingInfo ring, IPlatformNotifier notifier, IDateTimeProvider clock)
    {
        _context = context;
        _provider = provider;
        _ring = ring;
        _notifier = notifier;
        _clock = clock;
    }

    public async Task<SecretHealthDto> CheckAsync(CancellationToken cancellationToken = default)
    {
        var protector = AppSettingsSecretProtection.CreateProtector(_provider);

        var rows = await _context.AppSettings.AsNoTracking()
            .Where(s => s.IsSecret && s.Value != null)
            .Select(s => new { s.Key, s.Value })
            .ToListAsync(cancellationToken);

        var unreadableKeys = rows.Where(r => !CanRead(protector, r.Value)).Select(r => r.Key).OrderBy(k => k).ToList();

        var items = unreadableKeys
            .GroupBy(Describe)
            .Select(g => new SecretHealthItemDto(
                g.Key.Module, g.Key.Label, g.Key.Affects, g.Count(), g.Select(Friendly).Distinct().ToList()))
            .ToList();

        // Per-tenant tokens live in their own tables, so they are not in the AppSettings check above.
        var whatsApp = await _context.TenantWhatsAppConfigs.IgnoreQueryFilters().AsNoTracking()
            .Select(c => new { c.TenantId, c.AccessToken, c.AppSecret, c.WebhookVerifyToken })
            .ToListAsync(cancellationToken);
        var whatsAppBad = whatsApp
            .Where(c => !CanRead(protector, c.AccessToken) || !CanRead(protector, c.AppSecret) || !CanRead(protector, c.WebhookVerifyToken))
            .Select(c => c.TenantId).Distinct().Count();
        if (whatsAppBad > 0)
            items.Add(new SecretHealthItemDto("tenants", "Tenant WhatsApp", "Those tenants can't send or receive WhatsApp messages",
                whatsAppBad, new[] { "WhatsApp access token or app secret (per tenant)" }));

        var channels = await _context.TenantWhatsAppChannels.IgnoreQueryFilters().AsNoTracking()
            .Select(c => new { c.TenantId, c.InstanceTokenCipher }).ToListAsync(cancellationToken);
        var channelsBad = channels.Where(c => !CanRead(protector, c.InstanceTokenCipher)).Select(c => c.TenantId).Distinct().Count();
        if (channelsBad > 0)
            items.Add(new SecretHealthItemDto("tenants", "Tenant WhatsApp channel", "Those tenants' linked WhatsApp channel stops working",
                channelsBad, new[] { "Channel token (per tenant)" }));

        var ads = await _context.SocialAdConnections.IgnoreQueryFilters().AsNoTracking()
            .Select(c => new { c.TenantId, c.AccessToken }).ToListAsync(cancellationToken);
        var adsBad = ads.Where(c => !CanRead(protector, c.AccessToken)).Select(c => c.TenantId).Distinct().Count();
        if (adsBad > 0)
            items.Add(new SecretHealthItemDto("tenants", "Tenant ad accounts", "Those tenants' Facebook / Instagram ad spend stops updating",
                adsBad, new[] { "Ad account token (per tenant)" }));

        var count = items.Sum(i => i.Count);
        var message = count == 0
            ? string.Empty
            : "Some saved secrets can no longer be read by the server, usually because its encryption key folder was lost during an update. "
              + "Please enter them again and save. Ask your server admin to keep the key folder outside the app folder so this does not repeat.";

        return new SecretHealthDto(count, unreadableKeys, _ring.InsideAppFolder, message, items.OrderBy(i => i.Label).ToList());
    }

    public async Task<bool> CheckAndNotifyAsync(CancellationToken cancellationToken = default)
    {
        var health = await CheckAsync(cancellationToken);
        if (health.UnreadableCount == 0)
            return false;

        var body = new StringBuilder();
        body.AppendLine($"After the latest update the server can no longer read {health.UnreadableCount} saved key(s). The features that use them are not working:");
        foreach (var item in health.Items ?? Array.Empty<SecretHealthItemDto>())
            body.AppendLine($"- {item.Label}: {string.Join(", ", item.Keys)} ({item.Count}). {item.Affects}.");
        body.AppendLine();
        body.AppendLine("Open the Platform dashboard, find \"Saved keys that can't be read\", and enter each one again. "
            + (health.KeysFolderInsideApp ? "To stop this happening on future updates, keep the encryption key folder outside the app folder (DataProtection:KeysPath)." : string.Empty));

        // One alert (and email) per UTC day while anything stays unreadable.
        var today = _clock.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return await _notifier.NotifyAsync(new PlatformNotificationRequest(
            PlatformNotificationKind.ConfigurationNeeded, PlatformNotificationSeverity.Critical, $"secrets-unreadable-{today}",
            "Action needed: saved keys can't be read", body.ToString()), cancellationToken);
    }

    private static bool CanRead(IDataProtector protector, string? cipher)
    {
        if (string.IsNullOrEmpty(cipher))
            return true;
        try
        {
            protector.Unprotect(cipher);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (string Module, string Label, string Affects) Describe(string key)
    {
        var category = key.Split(':')[0];
        return Modules.TryGetValue(category, out var module) ? module : ("other", category, "Features that use this key");
    }

    /// <summary>"Razorpay:Live:KeySecret" becomes "Live key secret"; "Email:Smtp:Password" becomes "Smtp password".</summary>
    private static string Friendly(string key)
    {
        var parts = key.Split(':').Skip(1).Select(p => Regex.Replace(p, "(?<=[a-z])(?=[A-Z])", " "));
        var text = string.Join(" ", parts).Trim();
        return text.Length == 0 ? key : char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant().Replace("api", "API").Replace("smtp", "SMTP").Replace("sms", "SMS");
    }
}
