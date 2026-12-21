namespace WhatsAppSalesAutomation.Application.Conversations;

/// <summary>
/// <paramref name="AiConfidenceLast"/>/<paramref name="LastDetectedIntent"/>/
/// <paramref name="LastLeadScore"/>/<paramref name="Summary"/> are Phase 5 (ConversationOrchestrator)
/// fields - null until the AI has taken at least one turn on this conversation (e.g. Mode has stayed
/// Human throughout, or it predates Phase 5). Not a substitute for the underlying AiInteraction rows,
/// which this DTO does not expose - there is no endpoint for those yet.
/// </summary>
public record ConversationDto(
    Guid Id,
    Guid CustomerId,
    string CustomerPhoneNumberE164,
    string CustomerName,
    string Mode,
    string Status,
    Guid? AssignedAgentId,
    DateTime? LastMessageAt,
    DateTime? LastInboundMessageAt,
    DateTime CreatedAt,
    DateTime? ClosedAt,
    double? AiConfidenceLast,
    string? LastDetectedIntent,
    string? LastLeadScore,
    string? Summary,
    /// <summary>Hybrid mode: the reply the AI wrote but held back for the agent. Only set on the single
    /// conversation read, and only while it is still unanswered - once an agent (or anyone) sends a
    /// message after it, it is no longer a suggestion.</summary>
    string? SuggestedReply = null);

public record ConversationMessageDto(
    Guid Id,
    string Direction,
    string MessageType,
    string? Text,
    string? TemplateName,
    string Status,
    DateTime? SentAt,
    DateTime? DeliveredAt,
    DateTime? ReadAt,
    DateTime CreatedAt,
    string? FailureReason = null);

public record ChangeConversationModeRequest(string Mode);

public record AssignConversationRequest(Guid AgentId);

/// <summary>
/// Exactly one of <paramref name="Text"/> or <paramref name="MessageTemplateId"/> must be given.
/// Free text is only accepted inside the customer service window (see
/// MessagingOptions.CustomerServiceWindowHours); a template works at any time, which is the entire
/// reason WhatsApp templates exist. A template's {{Placeholder}} tokens are resolved from the
/// customer automatically (same as a campaign step) rather than asking the agent to type parameter
/// values by hand.
/// </summary>
public record SendConversationMessageRequest(string? Text, Guid? MessageTemplateId);
