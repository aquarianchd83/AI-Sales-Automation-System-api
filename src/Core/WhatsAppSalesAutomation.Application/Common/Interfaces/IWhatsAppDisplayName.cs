namespace WhatsAppSalesAutomation.Application.Common.Interfaces;

/// <summary>Where a WhatsApp display name stands with Meta, in words the screen can show as a chip.</summary>
public static class WhatsAppDisplayNameStates
{
    public const string Approved = "Approved";
    public const string Pending = "Pending";
    public const string Declined = "Declined";
    public const string NotSet = "NotSet";
    /// <summary>Nothing to show: no number saved yet, a Test number, or Meta could not be reached.</summary>
    public const string Unavailable = "Unavailable";
}

/// <param name="State"><see cref="WhatsAppDisplayNameStates"/>.</param>
/// <param name="CurrentName">The name customers see now (Meta's verified name), when there is one.</param>
/// <param name="RequestedName">The name asked for that Meta is reviewing, or turned down.</param>
/// <param name="Message">Plain-English line for the screen, including the next step.</param>
/// <param name="CanRequest">Whether a new name can be requested right now.</param>
public record WhatsAppDisplayNameDto(
    string State, string? DisplayPhoneNumber, string? CurrentName, string? RequestedName, string Message, bool CanRequest);

public record RequestWhatsAppDisplayNameRequest(string DisplayName);

/// <summary>The tenant's own number. Uses the tenant's stored token; never throws for a Meta-side problem, the result says what happened.</summary>
public interface ITenantWhatsAppDisplayName
{
    Task<WhatsAppDisplayNameDto> GetAsync(Guid tenantId, CancellationToken cancellationToken = default);
    Task<WhatsAppDisplayNameDto> RequestAsync(Guid tenantId, string displayName, CancellationToken cancellationToken = default);
}

/// <summary>The platform number (active Test/Live mode). Uses the saved platform token.</summary>
public interface IPlatformWhatsAppDisplayName
{
    Task<WhatsAppDisplayNameDto> GetAsync(CancellationToken cancellationToken = default);
    Task<WhatsAppDisplayNameDto> RequestAsync(string displayName, CancellationToken cancellationToken = default);
}
