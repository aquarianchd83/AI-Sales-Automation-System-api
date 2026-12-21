using WhatsAppSalesAutomation.Domain.Entities.Conversations;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Conversations;

public static class ConversationMappings
{
    public static ConversationDto ToDto(this Conversation conversation, Customer customer) => new(
        conversation.Id,
        conversation.CustomerId,
        customer.PhoneNumberE164,
        customer.FullName,
        conversation.Mode.ToString(),
        conversation.Status.ToString(),
        conversation.AssignedAgentId,
        conversation.LastMessageAt,
        conversation.LastInboundMessageAt,
        conversation.CreatedAt,
        conversation.ClosedAt,
        conversation.AiConfidenceLast,
        conversation.LastDetectedIntent,
        conversation.LastLeadScore?.ToString(),
        conversation.Summary);

    public static ConversationMessageDto ToDto(this Message message) => new(
        message.Id,
        message.Direction.ToString(),
        message.MessageType.ToString(),
        message.Text,
        message.TemplateName,
        message.Status.ToString(),
        message.SentAt,
        message.DeliveredAt,
        message.ReadAt,
        message.CreatedAt,
        message.Status == MessageStatus.Failed ? FailureText(message.FailureReason) : null);

    /// <summary>What a person should read next to a Failed message: the plain reason when we know the Meta code, otherwise Meta's own words.</summary>
    private static string? FailureText(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : WhatsAppSalesAutomation.Application.Platform.DeliveryFailureReasons.ExplainRaw(raw) ?? raw.Trim();
}
