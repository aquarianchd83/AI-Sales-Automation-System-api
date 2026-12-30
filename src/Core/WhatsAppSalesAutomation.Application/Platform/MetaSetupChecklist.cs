namespace WhatsAppSalesAutomation.Application.Platform;

/// <summary>One line of the "Meta setup checklist" on the Platform WhatsApp page. <c>Group</c> is "auto" (read from what is saved here or from Meta)
/// or "manual" (done inside Meta, so only the admin can say it is done). <c>Status</c> is "done" or "todo". <c>At</c> is a UTC time the line refers to
/// (when Meta last called the webhook); the page shows it in the viewer's own time zone.</summary>
public record MetaSetupStepDto(
    string Id,
    string Group,
    string Title,
    string Detail,
    string Status,
    string? MetaUrl = null,
    bool CanMarkDone = false,
    DateTime? At = null);

/// <param name="CheckedAt">UTC.</param>
public record MetaSetupChecklistDto(
    string Mode,
    DateTime CheckedAt,
    int DoneCount,
    int TotalCount,
    bool AllDone,
    IReadOnlyList<MetaSetupStepDto> Steps);

public record SetMetaSetupStepRequest(string? Mode, string Step, bool Done);

/// <summary>What the platform still needs before tenants can use "Connect with Meta", for the Test or the Live Meta app.</summary>
public interface IMetaSetupChecklistService
{
    /// <summary>Reads what is saved and asks Meta whether the app id and secret work. Never throws: a Meta problem comes back as a step still to do.</summary>
    Task<MetaSetupChecklistDto> GetAsync(string? mode, CancellationToken cancellationToken = default);

    /// <summary>Ticks or unticks one of the steps that are done inside Meta. Unknown step ids are refused.</summary>
    Task<MetaSetupChecklistDto> SetManualStepAsync(string? mode, string step, bool done, Guid? updatedByUserId, CancellationToken cancellationToken = default);
}

/// <summary>Remembers when Meta last called the WhatsApp webhook address, so the checklist can say the address and verify token really work.</summary>
public interface IWebhookActivityRecorder
{
    /// <summary>Never throws. <paramref name="handshake"/> true for Meta's one-time address check, false for a real delivery.</summary>
    Task RecordAsync(bool handshake, CancellationToken cancellationToken = default);
}

public static class MetaSetupChecklistKeys
{
    public const string LastWebhookAt = "WhatsApp:LastWebhookAt";
    public const string LastWebhookVerifiedAt = "WhatsApp:LastWebhookVerifiedAt";

    public const string StepBusinessVerification = "business-verification";
    public const string StepAppReview = "app-review";
    public const string StepLiveModeDomain = "live-mode-domain";
    public static readonly string[] ManualSteps = { StepBusinessVerification, StepAppReview, StepLiveModeDomain };

    public static string ManualKey(string mode) => $"PlatformWhatsApp:Checklist:{(PlatformWhatsAppModes.Normalize(mode) == PlatformWhatsAppModes.Live ? "Live" : "Test")}";
}
