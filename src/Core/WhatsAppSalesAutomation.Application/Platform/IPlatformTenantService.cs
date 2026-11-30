using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Tenancy;

namespace WhatsAppSalesAutomation.Application.Platform;

/// <summary>
/// Platform Admin Console's Tenants screen (spec item #2) - list/search every organization, view a
/// detail roll-up, and the destructive/support actions a PlatformSuperAdmin can take on one. Every
/// mutating method here is audited via <see cref="IPlatformAuditService"/> as part of the same call.
/// </summary>
public interface IPlatformTenantService
{
    Task<PagedResult<PlatformTenantListItemDto>> GetPagedAsync(PlatformTenantQuery query, CancellationToken cancellationToken = default);

    Task<PlatformTenantDetailDto> GetDetailAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>Operator-initiated tenant creation - see <see cref="CreatePlatformTenantRequest"/>'s
    /// own doc comment. Throws <c>ConflictException</c> if the admin email or the requested slug is
    /// already taken, the same as self-serve signup.</summary>
    Task<PlatformTenantDetailDto> CreateAsync(CreatePlatformTenantRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Emails the tenant owner a fresh link to verify their address. Throws a validation error if the owner has
    /// already verified. Audited.</summary>
    Task<ResendVerificationResultDto> ResendOwnerVerificationAsync(Guid tenantId, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Locks the tenant out (login already refuses Suspended tenants - see
    /// AuthService.LoginAsync) without touching any of its data.</summary>
    Task SuspendAsync(Guid tenantId, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Reverses Suspend, or un-deletes a tenant that was previously soft-deleted - both land
    /// back on <see cref="Domain.Enums.TenantStatus.Active"/>.</summary>
    Task ReactivateAsync(Guid tenantId, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Terminal status change only (see <see cref="Domain.Enums.TenantStatus.Deleted"/>'s own
    /// doc comment) - never a physical cascade-delete of the tenant's data.</summary>
    Task DeleteAsync(Guid tenantId, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Irreversibly removes the tenant and everything it owns (users, configuration, background jobs, data) -
    /// see <see cref="ITenantDataPurger"/>. Refused unless <see cref="PurgeTenantRequest.ConfirmSlug"/> equals the tenant's slug.</summary>
    Task<PurgeTenantResultDto> PurgeAsync(Guid tenantId, PurgeTenantRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Issues a short-lived, no-refresh-token access token for the tenant's own admin (see
    /// <c>IJwtTokenService.GenerateImpersonationAccessToken</c> and the returned
    /// <c>impersonated_by</c> claim), for a support session. Picks <c>Tenant.OwnerUserId</c> when it
    /// is still an active user, otherwise the tenant's longest-standing active Admin/SuperAdmin user.</summary>
    Task<ImpersonationSessionDto> ImpersonateAsync(Guid tenantId, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Force-sets <c>Subscription.PlanId</c> without Stripe - see
    /// <see cref="OverrideTenantPlanRequest"/>'s own doc comment.</summary>
    Task OverridePlanAsync(Guid tenantId, OverrideTenantPlanRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>PlatformSuperAdmin-initiated timezone change for one tenant - a support-facing
    /// counterpart to ITenantService.UpdateTimezoneForCurrentTenantAsync's self-service path; both
    /// write the same <c>Tenant.Timezone</c> column.</summary>
    Task<TenantProfileDto> UpdateTimezoneAsync(Guid tenantId, UpdateTenantTimezoneRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>PlatformSuperAdmin-initiated country change for one tenant - a support-facing
    /// counterpart to ITenantService.UpdateCountryForCurrentTenantAsync's self-service path; both
    /// write the same <c>Tenant.CountryCode</c> column. The typical use: fixing a tenant's plan
    /// pricing currency (see Billing.RegionalPricingCatalog.Resolve) on their behalf.</summary>
    /// <summary>Sets (or clears) the address a tenant's notices are emailed to. A platform operator's call: the tenant's own owner may never have set one, and the notices
    /// then go to whoever created the tenant. Audited.</summary>
    Task<TenantNotificationEmailDto> UpdateNotificationEmailAsync(Guid tenantId, UpdateTenantNotificationEmailRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    Task<TenantProfileDto> UpdateCountryAsync(Guid tenantId, UpdateTenantCountryRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Renames a tenant (its display name, the same <c>Tenant.Name</c> column the tenant's own Admin edits as
    /// "Company name" in Business profile). The slug is left as it is. Audited.</summary>
    Task<TenantProfileDto> UpdateNameAsync(Guid tenantId, UpdateTenantNameRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);
}
