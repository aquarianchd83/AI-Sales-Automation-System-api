using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Platform;

public record PlatformTenantListItemDto(
    Guid Id,
    string Name,
    string Slug,
    TenantStatus Status,
    string? PlanName,
    int UserCount,
    DateTime CreatedAt,
    DateTime? TrialEndsAtUtc);

/// <summary>Search matches Name/Slug (PagedRequest.Search).</summary>
public record PlatformTenantQuery : PagedRequest
{
    public TenantStatus? Status { get; init; }
}

public record PlatformTenantDetailDto(
    Guid Id,
    string Name,
    string Slug,
    TenantStatus Status,
    DateTime CreatedAt,
    DateTime? TrialEndsAtUtc,
    Guid? OwnerUserId,
    string? OwnerEmail,
    int UserCount,
    string? PlanName,
    SubscriptionStatus? SubscriptionStatus,
    DateTime? CurrentPeriodEndUtc,
    bool WhatsAppConnected,
    int MessagesSentThisMonth,
    int? MaxMessagesPerMonth,
    int AiInteractionsThisMonth,
    decimal EstimatedAiSpendThisMonthUsd,
    string Timezone,
    string? CountryCode,
    // CurrencyCode/CurrencySymbol are this tenant's own, resolved from CountryCode - what the tenant is
    // quoted in on its own screens, so the console shows their spend the way they see it. Platform-wide
    // figures (the dashboard) use the operator's currency instead.
    string CurrencyCode,
    string CurrencySymbol,
    decimal EstimatedAiSpendThisMonthLocal,
    bool RefundRequestsEnabled,
    // The tenant's state where its country's tax splits by state (India); decides CGST + SGST versus IGST.
    string? StateCode = null,
    // The WhatsApp number the tenant gave during onboarding - what the operator connects to WhatsApp for it.
    string? WhatsAppNumber = null,
    // Where the tenant's own notices are emailed. Null means they go to the owner's address (OwnerEmail).
    string? BillingAlertEmail = null,
    // Whether the owner has confirmed their email address; false means the operator can resend the verification link.
    bool OwnerEmailConfirmed = true);

/// <summary>Outcome of asking for the owner's verification email again. Sent is false when it was not delivered
/// (no mail server set up, or no public app address configured) - the operator is told, not left to assume.</summary>
public record ResendVerificationResultDto(bool Sent, string? Reason);

public record ImpersonationSessionDto(
    string AccessToken,
    DateTime AccessTokenExpiresAtUtc,
    Guid ImpersonatedUserId,
    string ImpersonatedUserEmail,
    Guid TenantId,
    string TenantName);

/// <summary>The address a tenant's notices (quota, billing, bookings...) are emailed to. Empty clears it, so they go to the owner's address again.</summary>
public record UpdateTenantNotificationEmailRequest(string? Email);

/// <summary>Body of PUT platform/tenants/{id}/name. Only the display name changes: the slug stays as it is.</summary>
public record UpdateTenantNameRequest(string Name);

/// <summary>Where a tenant's notices go now: <paramref name="BillingAlertEmail"/> when one is set, otherwise the owner's address (<paramref name="OwnerEmail"/>).</summary>
public record TenantNotificationEmailDto(string? BillingAlertEmail, string? OwnerEmail);

/// <summary>Force-sets a tenant's plan without going through Stripe Checkout - e.g. a manually
/// negotiated enterprise deal, or support compensating a customer. Does not touch Stripe at all;
/// StripeWebhookHandler can still overwrite this the next time a real Stripe event for this tenant
/// arrives, so this is "what we show/enforce right now," not a permanent override of billing truth.</summary>
public record OverrideTenantPlanRequest(Guid PlanId);

/// <summary>
/// Operator-initiated tenant creation - the Platform Admin Console's counterpart to the self-serve
/// <c>AuthService.SignUpAsync</c> flow (same shape: a new Tenant on trial plus its first Admin
/// user), for support/sales-assisted onboarding rather than the customer signing themselves up.
/// Unlike self-serve signup, the caller here doesn't log in as the new admin afterwards - the
/// PlatformSuperAdmin sets <see cref="AdminPassword"/> as a temporary password to hand off, the
/// same "set it, then share it securely" convention <c>CreateUserRequest</c> already uses for
/// tenant-scoped user creation.
///
/// Everything after <see cref="AdminPassword"/> is optional - the Business details section of the
/// console's New tenant dialog. CountryCode and Timezone must be supported values when given (Timezone
/// defaults to TimeZoneCatalog.DefaultId like signup); the business fields follow the same rules and
/// normalization as the tenant's own Business Profile (see Tenancy.TenantBusinessDetails).
/// </summary>
public record CreatePlatformTenantRequest(
    string CompanyName,
    string? Slug,
    string AdminFullName,
    string AdminEmail,
    string AdminPassword,
    string? CountryCode = null,
    string? Timezone = null,
    string? ProductName = null,
    string? Industry = null,
    string? BusinessDescription = null,
    string? WebsiteUrl = null,
    string? SupportEmail = null,
    string? SupportPhone = null,
    IReadOnlyList<string>? DomainKeywords = null,
    string? StateCode = null) : Tenancy.ITenantBusinessDetails;

/// <summary>Permanent removal of a tenant. <see cref="ConfirmSlug"/> must equal the tenant's slug - the API's own guard against
/// a wrong id or a stray call, on top of the console asking the operator to type it.</summary>
public record PurgeTenantRequest(string ConfirmSlug);

public record PurgeTenantResultDto(int TablesAffected, int RowsDeleted);
