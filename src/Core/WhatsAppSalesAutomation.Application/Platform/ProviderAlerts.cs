using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Ai.Tasks;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Notifications;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Platform;

public static class ProviderAlertKinds
{
    /// <summary>An AI provider refused work because its account has no credit or its quota is paid up to zero.</summary>
    public const string OutOfFunds = "OutOfFunds";

    /// <summary>Meta refuses to send because the WhatsApp Business Account has no payment method, or its credit is used up (error 131042).</summary>
    public const string PaymentBlocked = "PaymentBlocked";
}

public static class ProviderNames
{
    public const string Anthropic = "Anthropic";
    public const string OpenAi = "OpenAI";
    public const string Google = "Google";
    public const string MetaWhatsApp = "Meta WhatsApp";

    /// <summary>The name a provider id from the AI settings ("anthropic", "openai", "google", "gemini") is shown under.</summary>
    public static string ForAi(string? provider) => (provider ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "anthropic" or "claude" => Anthropic,
        "openai" => OpenAi,
        "google" or "gemini" => Google,
        var other when other.Length > 0 => char.ToUpperInvariant(other[0]) + other[1..],
        _ => "AI provider"
    };
}

/// <summary>Tells "the account has no money" apart from every other failed call. A rate limit (HTTP 429 for speed) is NOT this: it clears by itself.</summary>
public static class ProviderBillingErrors
{
    private static readonly string[] AiFundsPhrases =
    {
        "insufficient_quota", "exceeded your current quota", "credit balance", "insufficient credit", "out of credit", "insufficient funds",
        "payment required", "billing", "plan and billing", "add credits", "purchase credits", "resource_exhausted", "quota exceeded for project"
    };

    /// <summary>True when an AI provider's failed call means the account has run out of money. <paramref name="httpStatus"/> is the provider's status, when known.</summary>
    public static bool IsAiOutOfFunds(int? httpStatus, string? text)
    {
        if (httpStatus == 402)
            return true;

        // Only a refusal can be a billing problem; a 5xx or a timeout never is.
        if (httpStatus is not (400 or 403 or 429 or null))
            return false;

        if (string.IsNullOrWhiteSpace(text))
            return false;

        return AiFundsPhrases.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when a Meta send error is the payment one (131042 or its wording).</summary>
    public static bool IsMetaPaymentBlocked(string? metaError) => WhatsAppPaymentHelp.IsPaymentProblem(metaError);

    /// <summary>The provider a lead-discovery failure text starts with ("Anthropic lead discovery request failed (402): ..."), or null when it names none.</summary>
    public static string? AiProviderFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (text.StartsWith("Anthropic", StringComparison.OrdinalIgnoreCase)) return ProviderNames.Anthropic;
        if (text.StartsWith("OpenAI", StringComparison.OrdinalIgnoreCase)) return ProviderNames.OpenAi;
        if (text.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Google", StringComparison.OrdinalIgnoreCase)) return ProviderNames.Google;
        return null;
    }

    /// <summary>Pulls the status out of a failure text like "Anthropic lead discovery request failed (402): ...", when it carries one.</summary>
    public static int? StatusFromText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(text, @"\((\d{3})\)|HTTP (\d{3})");
        if (!match.Success)
            return null;

        var value = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return int.TryParse(value, out var status) ? status : null;
    }
}

public record ProviderAlertDto(
    Guid Id,
    string Provider,
    string Kind,
    Guid? TenantId,
    string? TenantName,
    string Title,
    string Detail,
    string? ProviderMessage,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    int Occurrences,
    bool IsOpen,
    DateTime? ResolvedAtUtc,
    string? DeliveryNote,
    string? HelpUrl);

public record ProviderAlertSummaryDto(int OpenCount, IReadOnlyList<ProviderAlertDto> Open);

public interface IProviderAlertService
{
    /// <summary>Records that <paramref name="provider"/> refused work for lack of money. The first time (per provider and tenant) the product owner is told on the
    /// bell, by email and on WhatsApp, and a tenant-owned one tells the tenant too; repeats only update the counts. Never throws.</summary>
    Task ReportAsync(string provider, string kind, Guid? tenantId, string? providerMessage, CancellationToken cancellationToken = default);

    /// <summary>The provider worked again: closes its open alert(s), if any. Cheap to call on every success. Never throws.</summary>
    Task ResolveIfOpenAsync(string provider, Guid? tenantId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProviderAlertDto>> GetAsync(bool openOnly, CancellationToken cancellationToken = default);

    Task<ProviderAlertSummaryDto> GetOpenSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>The open alerts of one tenant's own accounts (its WhatsApp payment), for its dashboard.</summary>
    Task<IReadOnlyList<ProviderAlertDto>> GetOpenForTenantAsync(Guid tenantId, CancellationToken cancellationToken = default);

    Task<ProviderAlertDto?> ResolveAsync(Guid id, CancellationToken cancellationToken = default);
}

public class ProviderAlertService : IProviderAlertService
{
    // "Is there an open alert for this (provider, tenant)?" answered once per process, then kept current by Report/Resolve, so the success path of every
    // AI call costs a dictionary lookup, not a query.
    private static readonly ConcurrentDictionary<string, bool> OpenCache = new();

    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;
    private readonly IPlatformNotifier _platformNotifier;
    private readonly IPlatformSetupAlerts _ownerAlerts;
    private readonly ITenantNotifier _tenantNotifier;
    private readonly ILogger<ProviderAlertService> _logger;

    public ProviderAlertService(
        IApplicationDbContext context, IDateTimeProvider dateTime, IPlatformNotifier platformNotifier, IPlatformSetupAlerts ownerAlerts,
        ITenantNotifier tenantNotifier, ILogger<ProviderAlertService> logger)
    {
        _context = context;
        _dateTime = dateTime;
        _platformNotifier = platformNotifier;
        _ownerAlerts = ownerAlerts;
        _tenantNotifier = tenantNotifier;
        _logger = logger;
    }

    private static string CacheKey(string provider, Guid? tenantId) => $"{provider}|{tenantId}";

    public async Task ReportAsync(string provider, string kind, Guid? tenantId, string? providerMessage, CancellationToken cancellationToken = default)
    {
        try
        {
            var now = _dateTime.UtcNow;
            var message = Clean(providerMessage, 400);

            var existing = await _context.ProviderAlerts
                .FirstOrDefaultAsync(a => a.Provider == provider && a.Kind == kind && a.TenantId == tenantId && a.ResolvedAtUtc == null, cancellationToken);
            if (existing is not null)
            {
                existing.LastSeenUtc = now;
                existing.Occurrences++;
                if (message is not null)
                    existing.ProviderMessage = message;
                await _context.SaveChangesAsync(cancellationToken);
                OpenCache[CacheKey(provider, tenantId)] = true;
                return;
            }

            var (title, detail) = Words(provider, kind);
            var alert = new ProviderAlert
            {
                Provider = provider,
                Kind = kind,
                TenantId = tenantId,
                Title = title,
                Detail = detail,
                ProviderMessage = message,
                FirstSeenUtc = now,
                LastSeenUtc = now,
                Occurrences = 1
            };
            _context.ProviderAlerts.Add(alert);
            await _context.SaveChangesAsync(cancellationToken);
            OpenCache[CacheKey(provider, tenantId)] = true;

            string? tenantName = null;
            if (tenantId is { } id)
                tenantName = await _context.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.Id == id).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken);

            var notes = new List<string>();
            var ownerTitle = tenantName is null ? title : $"{title} ({tenantName})";
            var ownerBody = tenantName is null
                ? detail
                : $"{detail} This is {tenantName}'s own account, so they have been told on their dashboard too. You can also message them from Tenant conversations.";

            var raised = await _platformNotifier.NotifyAsync(new PlatformNotificationRequest(
                PlatformNotificationKind.ConfigurationNeeded, PlatformNotificationSeverity.Critical, alert.Id.ToString(), ownerTitle, ownerBody, tenantId), cancellationToken);
            notes.Add(raised ? "owner in-app and email: sent" : "owner in-app and email: not raised");
            notes.Add("owner " + await _ownerAlerts.SendOwnerWhatsAppAsync(tenantName ?? "the platform", ownerTitle, ownerBody, cancellationToken));

            if (tenantId is { } notifyTenant && kind == ProviderAlertKinds.PaymentBlocked)
            {
                var sent = await _tenantNotifier.NotifyAsync(new TenantNotificationRequest(
                    notifyTenant, TenantNotificationKind.WhatsAppPaymentBlocked, null, alert.Id.ToString(),
                    "WhatsApp cannot send your messages: Meta payment is not set up",
                    WhatsAppPaymentHelp.Blocked,
                    AlsoWhatsApp: true, PlainTextFallback: true,
                    WhatsAppBody: "Your WhatsApp messages are not going out because Meta needs a payment method on your WhatsApp Business Account. Open your AiSaarthi dashboard for the steps."),
                    cancellationToken);
                notes.Add(sent ? "tenant: told" : "tenant: not raised");
            }

            alert.DeliveryNote = Clean(string.Join("; ", notes), 490);
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not record the {Kind} alert for {Provider}", kind, provider);
        }
    }

    public async Task ResolveIfOpenAsync(string provider, Guid? tenantId, CancellationToken cancellationToken = default)
    {
        try
        {
            var key = CacheKey(provider, tenantId);
            if (OpenCache.TryGetValue(key, out var open) && !open)
                return;

            var rows = await _context.ProviderAlerts
                .Where(a => a.Provider == provider && a.TenantId == tenantId && a.ResolvedAtUtc == null)
                .ToListAsync(cancellationToken);

            if (rows.Count > 0)
            {
                var now = _dateTime.UtcNow;
                foreach (var row in rows)
                    row.ResolvedAtUtc = now;
                await _context.SaveChangesAsync(cancellationToken);
            }

            OpenCache[key] = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not close the alert for {Provider}", provider);
        }
    }

    public async Task<IReadOnlyList<ProviderAlertDto>> GetAsync(bool openOnly, CancellationToken cancellationToken = default)
    {
        var query = _context.ProviderAlerts.AsNoTracking();
        if (openOnly)
            query = query.Where(a => a.ResolvedAtUtc == null);

        var rows = await query.OrderBy(a => a.ResolvedAtUtc != null).ThenByDescending(a => a.LastSeenUtc).Take(200).ToListAsync(cancellationToken);
        return await ToDtosAsync(rows, cancellationToken);
    }

    public async Task<ProviderAlertSummaryDto> GetOpenSummaryAsync(CancellationToken cancellationToken = default)
    {
        var open = await GetAsync(true, cancellationToken);
        return new ProviderAlertSummaryDto(open.Count, open);
    }

    public async Task<IReadOnlyList<ProviderAlertDto>> GetOpenForTenantAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var rows = await _context.ProviderAlerts.AsNoTracking()
            .Where(a => a.TenantId == tenantId && a.ResolvedAtUtc == null)
            .OrderByDescending(a => a.LastSeenUtc)
            .ToListAsync(cancellationToken);
        return await ToDtosAsync(rows, cancellationToken);
    }

    public async Task<ProviderAlertDto?> ResolveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var row = await _context.ProviderAlerts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (row is null)
            return null;

        if (row.ResolvedAtUtc is null)
        {
            row.ResolvedAtUtc = _dateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
        }

        OpenCache.TryRemove(CacheKey(row.Provider, row.TenantId), out _);
        return (await ToDtosAsync(new[] { row }, cancellationToken))[0];
    }

    private async Task<IReadOnlyList<ProviderAlertDto>> ToDtosAsync(IReadOnlyList<ProviderAlert> rows, CancellationToken cancellationToken)
    {
        var tenantIds = rows.Where(r => r.TenantId != null).Select(r => r.TenantId!.Value).Distinct().ToList();
        var names = tenantIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _context.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => tenantIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, cancellationToken);

        return rows.Select(r => new ProviderAlertDto(
            r.Id, r.Provider, r.Kind, r.TenantId, r.TenantId is { } t && names.TryGetValue(t, out var n) ? n : null,
            r.Title, r.Detail, r.ProviderMessage, r.FirstSeenUtc, r.LastSeenUtc, r.Occurrences, r.ResolvedAtUtc == null, r.ResolvedAtUtc, r.DeliveryNote, HelpUrl(r.Provider))).ToList();
    }

    /// <summary>Where the person goes to add money, for the providers that have one page for it.</summary>
    private static string? HelpUrl(string provider) => provider switch
    {
        ProviderNames.Anthropic => "https://console.anthropic.com/settings/billing",
        ProviderNames.OpenAi => "https://platform.openai.com/settings/organization/billing/overview",
        ProviderNames.Google => "https://console.cloud.google.com/billing",
        ProviderNames.MetaWhatsApp => "https://business.facebook.com/billing_hub/payment_settings",
        _ => null
    };

    private static (string Title, string Detail) Words(string provider, string kind) => kind switch
    {
        ProviderAlertKinds.PaymentBlocked => (
            "Meta cannot send WhatsApp messages: payment method is missing",
            "Meta will not send messages from this WhatsApp Business Account until a payment method is added or its credit is topped up. Campaign and inbox messages are not going out. " + WhatsAppPaymentHelp.NextStep),
        _ => (
            $"{provider} has run out of credit. AI features are not working.",
            $"{provider} is refusing requests because its account has no credit left. Customers get a fallback reply and chats move to your team until credit is added. Add credit in the {provider} billing page, then this alert closes by itself.")
    };

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = AiLogScrubber.Scrub(value.Trim(), max);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
