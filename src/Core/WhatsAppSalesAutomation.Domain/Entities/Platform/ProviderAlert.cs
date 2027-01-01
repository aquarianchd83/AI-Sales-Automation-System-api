using WhatsAppSalesAutomation.Domain.Common;

namespace WhatsAppSalesAutomation.Domain.Entities.Platform;

/// <summary>
/// A service we depend on (an AI provider, Meta WhatsApp) has refused work because its account has no money or credit behind it. One row per
/// (provider, kind, tenant) while the problem lasts: each repeat only bumps <see cref="LastSeenUtc"/> and <see cref="Occurrences"/>, and the row is
/// closed when the provider works again or an operator marks it done. Platform-owned, not tenant data: <see cref="TenantId"/> is set only when the
/// money belongs to one tenant (its own WhatsApp Business Account), so that tenant can be told too.
/// </summary>
public class ProviderAlert : BaseEntity
{
    /// <summary>"Anthropic", "OpenAI", "Google" or "Meta WhatsApp".</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>One of <c>ProviderAlertKinds</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    public Guid? TenantId { get; set; }

    /// <summary>What is wrong, in plain words.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>What it stops, and what to do about it.</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>The provider's own short error text, scrubbed, when it gave one.</summary>
    public string? ProviderMessage { get; set; }

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    public int Occurrences { get; set; }

    /// <summary>Null while the alert is open.</summary>
    public DateTime? ResolvedAtUtc { get; set; }

    /// <summary>How the platform admin and the tenant were told: one short line per channel.</summary>
    public string? DeliveryNote { get; set; }
}
