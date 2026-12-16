using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;

namespace WhatsAppSalesAutomation.Application.MessageTemplates;

/// <summary>
/// A template belongs to one WhatsApp account (WABA). Only the connected account's templates can be used for sending; a template that is still
/// not linked to any account (never synced) is allowed so older data keeps working. When no account is connected there is nothing to compare with.
/// </summary>
public static class TemplateAccountScope
{
    public static async Task<string?> GetCurrentAccountIdAsync(ITenantWhatsAppConfigProvider? provider, CancellationToken cancellationToken)
    {
        if (provider is null) return null;
        var config = await provider.GetConfigForCurrentTenantAsync(cancellationToken);
        return config is { IsConnected: true } && !string.IsNullOrWhiteSpace(config.WhatsAppBusinessAccountId) ? config.WhatsAppBusinessAccountId!.Trim() : null;
    }

    public static bool BelongsToAccount(MessageTemplate template, string? currentAccountId) =>
        currentAccountId is null || template.WhatsAppBusinessAccountId is null || template.WhatsAppBusinessAccountId == currentAccountId;

    public const string OtherAccountMessage =
        "This template belongs to a different WhatsApp account than the one connected now. Choose a template from the connected account.";

    /// <summary>Plain-words reason a template cannot be sent, for people who do not know WhatsApp's review process.</summary>
    public static string WhyNotSendable(MessageTemplate template) =>
        !template.IsActive ? "is switched off"
        : template.WhatsAppTemplateStatus == WhatsAppSalesAutomation.Domain.Enums.WhatsAppTemplateStatus.Rejected ? "was rejected by WhatsApp"
        : "is still waiting for WhatsApp to approve it";

    /// <summary>"first message" or "follow-up message 2", from a step type such as Initial or FollowUp2.</summary>
    public static string StepLabel(string stepType) =>
        stepType.StartsWith("FollowUp", StringComparison.OrdinalIgnoreCase) && stepType.Length > 8 ? $"follow-up message {stepType[8..]}" : "first message";
}
